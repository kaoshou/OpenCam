// SPDX-License-Identifier: AGPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;
using ScreenRecorder.Core.Enums;
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Core.Interfaces;
using ScreenRecorder.Core.Models;
using ScreenRecorder.Core.State;
using ScreenRecorder.Media.Capture;
using ScreenRecorder.Media.Encoders;
using ScreenRecorder.Infrastructure.Projects;
using ScreenRecorder.Infrastructure.Session;
using Serilog;

namespace ScreenRecorder.Recorder.Services;

public partial class RecordingOrchestrator : IAsyncDisposable
{
    private readonly IRecordingStateMachine _stateMachine;
    private readonly IStorageService _storageService;
    private readonly IRecordingSessionStore _sessionStore;
    private readonly IDiskSpaceMonitor _diskMonitor;
    private readonly IStreamCopyRemuxer _remuxer;
    private readonly IMediaProbeService _mediaProbe;
    private readonly IDisplayService _displayService;
    private readonly IFFmpegPlatformProvider _ffmpegPlatformProvider;
    private readonly ISystemAudioLoopbackCapture? _systemAudioLoopbackCapture;
    private readonly IMicrophoneCapture? _microphoneCapture;
    private readonly IMicrophoneLevelObserver? _microphoneLevelObserver;
    private readonly IDisplayChangeMonitor? _displayChangeMonitor;
    private readonly ICursorHighlightService? _cursorHighlightService;
    private CursorEffectMode _requestedCursorEffect;
    private int _cursorEffectHealth; // 0=not requested/unknown, 1=ready, 2=unavailable

    private IScreenRecorderEngine? _engine;
    private readonly RecordingCaptureLease _captureLease;
    private IAsyncDisposable? _captureOwnership;
    private volatile bool _startingSegment;
    private string? _startupEngineError;
    private string? _unconfirmedAttemptPath;
    private readonly IEncoderSelectionService _encoderSelectionService;
    private readonly ICaptureHealthMonitor? _captureHealthMonitor;
    private readonly IRecordingEngineFactory _engineFactory;
    private RecordingSession? _currentSession;
    private string? _projectDisplaySignature;
    private ProjectSessionDirectory? _projectSessionDirectory;
    private FileStream? _projectOutput;
    private PointerTrackCollector? _pointerTrack;
    private string? _pointerMediaLeaf;
    private CancellationTokenSource? _watchdogCts;
    private Task? _watchdogTask;
    private TimeSpan _accumulatedDuration = TimeSpan.Zero;
    private int _segmentIndex = 0;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _sessionStoreGate = new(1, 1);
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly RecorderHealthTracker _healthTracker = new();
    private readonly object _healthLock = new();
    private string? _lastPublishedHealthWarning;

    public bool UseSyntheticCaptureSource { get; set; }

    public RecordingState CurrentState => _stateMachine.CurrentState;
    public RecordingSession? CurrentSession => _currentSession;

    // Only a fully released, empty failed startup may return to Ready. Keep all
    // files for diagnosis; nonempty/unreadable attempts still require recovery.
    internal bool IsReleasedEmptyStartup(RecordingSession expected)
    {
        if (!ReferenceEquals(expected, _currentSession) || CurrentState != RecordingState.Failed ||
            _engine is not null || _captureOwnership is not null || _unconfirmedAttemptPath is not null ||
            expected.SegmentFilePaths.Count != 0) return false;
        try { return !Directory.EnumerateFiles(expected.WorkingDirectory, "*.mkv")
            .Any(path => new FileInfo(path).Length > 0); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public event EventHandler<string>? WatchdogWarningOccurred;
    public event EventHandler<string>? EmergencyStopTriggered;

    public RecordingOrchestrator(
        IRecordingStateMachine stateMachine,
        IStorageService storageService,
        IRecordingSessionStore sessionStore,
        IDiskSpaceMonitor diskMonitor,
        IStreamCopyRemuxer remuxer,
        IMediaProbeService mediaProbe,
        IDisplayService displayService,
        IFFmpegPlatformProvider ffmpegPlatformProvider,
        ISystemAudioLoopbackCapture? systemAudioLoopbackCapture = null,
        IDisplayChangeMonitor? displayChangeMonitor = null,
        ICursorHighlightService? cursorHighlightService = null,
        IMicrophoneCapture? microphoneCapture = null,
        IMicrophoneLevelObserver? microphoneLevelObserver = null,
        IEncoderSelectionService? encoderSelectionService = null,
        IRecordingEngineFactory? engineFactory = null,
        ICaptureHealthMonitor? captureHealthMonitor = null,
        RecordingCaptureLease? captureLease = null)
    {
        _stateMachine = stateMachine;
        _captureLease = captureLease ?? new RecordingCaptureLease();
        _storageService = storageService;
        _sessionStore = sessionStore;
        _diskMonitor = diskMonitor;
        _remuxer = remuxer;
        _mediaProbe = mediaProbe;
        _displayService = displayService;
        _ffmpegPlatformProvider = ffmpegPlatformProvider;
        _systemAudioLoopbackCapture = systemAudioLoopbackCapture;
        _microphoneCapture = microphoneCapture;
        _microphoneLevelObserver = microphoneLevelObserver;
        _encoderSelectionService = encoderSelectionService ?? new FFmpegEncoderDetector(ffmpegPlatformProvider);
        _captureHealthMonitor = captureHealthMonitor;
        _engineFactory = engineFactory ?? new RecordingEngineFactory(ffmpegPlatformProvider,
            _encoderSelectionService, systemAudioLoopbackCapture, microphoneCapture, microphoneLevelObserver,
            displayService: displayService);
        _displayChangeMonitor = displayChangeMonitor;
        _cursorHighlightService = cursorHighlightService;
        if (_cursorHighlightService is IPresentationPointerOverlay overlay)
            overlay.OverlayFailed += OnCursorOverlayFailed;

        _diskMonitor.DiskSpaceCriticalTriggered += OnDiskSpaceCritical;

        if (_displayChangeMonitor != null)
        {
            _displayChangeMonitor.DisplayChanged += OnDisplayChanged;
            _displayChangeMonitor.Start();
        }
    }

    public async Task<(bool Success, string? ErrorMessage, string? SessionId)> StartRecordingAsync(
        RecordingConfiguration config, 
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            return await StartRecordingCoreAsync(config, cancellationToken);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task<(bool Success, string? ErrorMessage, string? SessionId)> StartProjectRecordingAsync(
        RecordingConfiguration configuration, ProjectSessionOwnership ownership, CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct);
        try
        {
            if (ownership.Handle.NeedsRecoveryConfirmation)
                return (false, "Project needs recovery confirmation.", null);
            var config = System.Text.Json.JsonSerializer.Deserialize<RecordingConfiguration>(
                System.Text.Json.JsonSerializer.Serialize(configuration))!;
            config.OutputDirectory = Path.Combine(ownership.Handle.ProjectDirectory, "sessions");
            config.DeleteWorkingFileAfterSuccessfulRemux = false;
            return await StartRecordingCoreAsync(config, ct, ownership);
        }
        finally { _lifecycleGate.Release(); }
    }

    private async Task<(bool Success, string? ErrorMessage, string? SessionId)> StartRecordingCoreAsync(
        RecordingConfiguration config,
        CancellationToken cancellationToken,
        ProjectSessionOwnership? ownership = null)
    {
        if (LivePointerRecordingPolicy.Apply(config))
            Log.Information("Legacy editable-pointer preference ignored for new recording; normal video/audio capture is retained.");
        if ((_engine != null || _unconfirmedAttemptPath != null) && _stateMachine.CurrentState == RecordingState.Failed)
        {
            try { await DisposeCurrentEngineAsync(); }
            catch (Exception ex)
            {
                Log.Error(ex, "先前錄影引擎尚未清理完成，不啟動另一個工作階段");
                return (false, ex.Message, null);
            }
        }
        lock (_lock)
        {
            if (_stateMachine.CurrentState == RecordingState.Completed || _stateMachine.CurrentState == RecordingState.Failed)
            {
                _stateMachine.Reset();
            }

            if (!_stateMachine.CanTransitionTo(RecordingState.Preparing))
            {
                return (false, $"目前狀態 {_stateMachine.CurrentState} 無法啟動錄影", null);
            }
        }

        try { _captureOwnership ??= await _captureLease.AcquireAsync(Guid.NewGuid(), cancellationToken); }
        catch (InvalidOperationException ex) { return (false, ex.Message, null); }
        var rootPath = string.IsNullOrWhiteSpace(config.OutputDirectory) 
            ? _storageService.GetDefaultRecordingsPath() 
            : config.OutputDirectory;

        // 磁碟空間檢查 (至少 1 GB)
        if (!_storageService.IsDiskSpaceSufficient(rootPath, 1L * 1024 * 1024 * 1024))
        {
            await ReleaseCaptureOwnershipAsync();
            return (false, "目標磁碟空間不足 (至少需要 1 GB)", null);
        }

        _stateMachine.TryTransition(RecordingState.Preparing, "開始初始化錄影管線");

        try
        {
            // Paused sessions are split into multiple files and later joined
            // with stream copy. Keep an AAC stereo track in every segment so
            // enabling or disabling audio while paused never changes the
            // stream layout and silently drops later audio during concat.
            config.MaintainSegmentAudioTrack = true;
            _requestedCursorEffect = config.CursorEffect;
            Volatile.Write(ref _cursorEffectHealth, 0);
            ResetRecorderHealth(config);

            // 計算實際擷取幾何範圍
            var actualBounds = ResolveCaptureBounds(config);
            _projectDisplaySignature = ownership is null ? null : GetProjectDisplaySignature(config);

            var sessionId = ownership?.PreparedSessionId ??
                DateTimeOffset.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N")[..6];
            _projectSessionDirectory?.Dispose();
            _projectSessionDirectory = ownership is null ? null : ProjectSessionDirectory.Create(ownership.Handle, sessionId);
            var sessionDir = _projectSessionDirectory?.Directory.CurrentPath ?? _storageService.CreateSessionDirectory(rootPath, sessionId);
            _accumulatedDuration = TimeSpan.Zero;
            _segmentIndex = -1;
            var workingMvk = Path.Combine(sessionDir, "segment_000.mkv");
            var finalMp4 = ownership is null ? _storageService.GetFinalFilePath(rootPath, DateTimeOffset.Now) : string.Empty;
            var sessionLog = _storageService.GetSessionLogFilePath(sessionDir);

            var session = new RecordingSession
            {
                ProjectId = ownership?.Handle.Current.ProjectId,
                CompletionPolicy = ownership is null ? ProjectCompletionPolicy.QuickMp4 : ProjectCompletionPolicy.KeepProjectSources,
                SessionId = sessionId,
                StartTime = DateTimeOffset.Now,
                LastHeartbeatTime = DateTimeOffset.Now,
                State = RecordingState.Preparing,
                Configuration = config,
                OutputWidth = actualBounds.Width,
                OutputHeight = actualBounds.Height,
                WorkingDirectory = sessionDir,
                WorkingFilePath = workingMvk,
                SegmentFilePaths = new List<string>(),
                FinalFilePath = finalMp4,
                LogFilePath = sessionLog
            };

            await SaveSessionAsync(session, cancellationToken);
            _currentSession = session;

            await PrepareCursorDecorationAsync(session.Configuration, cancellationToken);
            await StartSegmentAsync(session, actualBounds, cancellationToken);

            await SaveSessionAsync(session, cancellationToken);
            EnsureRecordingIsLive();

            ApplyDiskGuardThresholds(config);
            _diskMonitor.StartMonitoring(rootPath, TimeSpan.FromSeconds(2));

            _watchdogCts?.Cancel();
            _watchdogCts?.Dispose();
            _watchdogCts = new CancellationTokenSource();
            _watchdogTask = ScheduleWatchdog(session, _watchdogCts.Token);

            Log.Information("錄影工作階段啟動成功: {SessionId}, 解析度: {W}x{H}, 輸出檔: {Output}", 
                sessionId, actualBounds.Width, actualBounds.Height, finalMp4);

            return (true, null, sessionId);
        }
        catch (Exception ex)
        {
            RecordRecorderEngineError(ex.Message);
            Log.Error(ex, "啟動錄影失敗");
            try { await StopWatchdogAsync(); }
            catch (Exception cleanupError)
            {
                Log.Warning(cleanupError, "清理啟動失敗的錄影監控時發生錯誤");
            }
            _diskMonitor.StopMonitoring();
            StopCursorDecoration();
            if (_engine != null || _captureOwnership != null)
            {
                try { await DisposeCurrentEngineAsync(); }
                catch (Exception cleanupError)
                {
                    Log.Warning(cleanupError, "清理啟動失敗的錄影引擎時發生錯誤");
                }
            }
            _stateMachine.ForceTransition(RecordingState.Failed, ex.Message);
            if (_currentSession != null)
            {
                _currentSession.State = RecordingState.Failed;
                _currentSession.ErrorMessage = ex.Message;
                try { await TrySaveAfterFailureAsync(_currentSession); }
                catch (Exception saveError)
                {
                    Log.Warning(saveError, "啟動錄影失敗後儲存工作階段狀態失敗");
                }
            }
            return (false, ex.Message, null);
        }
    }


    private async Task StartSegmentAsync(RecordingSession session, CaptureRegion bounds, CancellationToken token)
    {
        // An unsuccessful cleanup retains ownership; never overlap it with a new encoder.
        if (_engine != null || _unconfirmedAttemptPath != null) await DisposeCurrentEngineAsync();
        var selectionClock = System.Diagnostics.Stopwatch.StartNew();
        var selection = session.EncoderSelection ??
            await _encoderSelectionService.SelectAsync(session.Configuration.EncoderType, token);
        Log.Information("Recording startup stage: Stage={Stage}, ElapsedMs={ElapsedMs}, Pinned={Pinned}",
            "encoder_selection", selectionClock.Elapsed.TotalMilliseconds, session.EncoderSelection is not null);
        var capture = session.CaptureSelection;
        var captureRetried = false;
        var encoderRetried = false;
        while (true)
        {
            try
            {
                await StartSegmentAttemptAsync(session, bounds, selection, token, capture);
                return;
            }
            catch (CaptureStartupException error) when (!RecordingBuildProfile.NativeOnlyTest && !token.IsCancellationRequested &&
                session.SegmentFilePaths.Count == 0 && !captureRetried)
            {
                captureRetried = true;
                capture = new(error.CompatibilityBackend, CaptureFallbackReason.StartupFailed, null, null, null,
                    new(bounds.X, bounds.Y, bounds.Width & ~1, bounds.Height & ~1));
                Log.Warning("Initial capture setup failed; one fresh-path compatibility fallback: {Backend}.", error.CompatibilityBackend);
            }
            catch (EncoderStartupException) when (!token.IsCancellationRequested &&
                session.SegmentFilePaths.Count == 0 && !encoderRetried && selection.Encoder != HardwareEncoderType.SoftwareCpu)
            {
                encoderRetried = true;
                _encoderSelectionService.ReportStartupFailure(selection.Encoder);
                selection = new(HardwareEncoderType.SoftwareCpu, EncoderFallbackReason.HardwareStartupFailed);
            }
            catch (EncoderStartupException)
            {
                _encoderSelectionService.ReportStartupFailure(selection.Encoder);
                throw;
            }
        }
    }

    private async Task StartSegmentAttemptAsync(RecordingSession session, CaptureRegion bounds,
        EncoderSelection selection, CancellationToken token, CaptureSelection? capture = null)
    {
        _projectSessionDirectory?.Refresh(session);
        var previousPath = session.WorkingFilePath;
        string path;
        do { path = Path.Combine(session.WorkingDirectory, $"segment_{++_segmentIndex:D3}.mkv"); }
        while (Path.Exists(path) || new FileInfo(path).LinkTarget != null);
        var confirmed = false;
        lock (_lock) { _startingSegment = true; _startupEngineError = null; }
        try
        {
            token.ThrowIfCancellationRequested();
            _captureOwnership ??= await _captureLease.AcquireAsync(Guid.NewGuid(), token);
            session.WorkingFilePath = path;
            // Durable pending path allows crash recovery before the first-frame commit.
            await SaveSessionAsync(session, token);
            BeginRecorderHealthSegment();
            _unconfirmedAttemptPath = path;
            _engine = _engineFactory.Create(selection.Encoder, capture);
            if (_projectSessionDirectory is not null)
            {
                if (_engine is not IBoundRecordingOutput boundOutput)
                    throw new InvalidOperationException("Recording engine does not support bound project output.");
                _projectOutput = _projectSessionDirectory.Directory.CreateNew(Path.GetFileName(path));
                boundOutput.OutputStream = _projectOutput;
            }
            if(session.Configuration.EditablePointerEnabled)
            {
                if(!session.Configuration.NativeCaptureEnabled || _projectSessionDirectory is null ||
                    _engine is not INativePointerCapture pointer)
                    throw new InvalidOperationException("Editable pointer requires owned native project capture.");
                _pointerMediaLeaf=Path.GetFileName(path);
                _pointerTrack=_projectSessionDirectory.CreatePointerTrack(_pointerMediaLeaf,bounds.Width & ~1,bounds.Height & ~1);
                pointer.PointerMetadata+=OnPointerMetadata;
                pointer.PointerIncomplete+=OnPointerIncomplete;
            }
            _engine.UseSyntheticCaptureSource = UseSyntheticCaptureSource;
            _engine.EngineErrorOccurred += OnEngineError;
            _engine.EngineWarningOccurred += OnEngineWarning;
            _engine.AudioDeviceLost += OnAudioDeviceLost;
            await _engine.StartRecordingAsync(path, session.Configuration, bounds, token);
            token.ThrowIfCancellationRequested();
            if (!_engine.IsRunning) throw new EncoderStartupException("Encoder exited during startup.");
            session.EncoderSelection ??= selection with { Encoder = _engine.ActiveEncoder };
            session.CaptureSelection = _engine.ActiveCapture;
            lock (_lock) session.SegmentFilePaths.Add(path);
            confirmed = true;
            _unconfirmedAttemptPath = null;
            session.ErrorMessage = null;
            await SaveSessionAsync(session, token);
            lock (_lock)
            {
                if (_startupEngineError != null || !_engine.IsRunning)
                    throw new InvalidOperationException(_startupEngineError ?? "Encoder exited before recording could be confirmed.");
                if (!_stateMachine.TryTransition(RecordingState.Recording, "錄影分段確認成功"))
                    throw new InvalidOperationException("Recording state changed during startup.");
                session.State = RecordingState.Recording;
                // Handoff and error-event routing share the same lock.
                _startingSegment = false;
            }
            Log.Information("Recording segment started: encoder={Encoder}; fallback={FallbackReason}; path={SegmentPath}",
                session.EncoderSelection.Encoder, session.EncoderSelection.FallbackReason, path);
        }
        catch
        {
            if (confirmed && _engine != null)
            {
                // A metadata-save failure after the first frame must not discard a valid segment.
                await _engine.StopRecordingAsync();
                _accumulatedDuration += _engine.CurrentRecordedTime;
                session.TotalVideoFramesRecorded += _engine.CurrentFramesRecorded;
            }
            await DisposeCurrentEngineAsync();
            if (!confirmed && session.SegmentFilePaths.Count != 0)
                session.WorkingFilePath = previousPath;
            await TrySaveAfterFailureAsync(session);
            throw;
        }
        finally { lock (_lock) _startingSegment = false; }
    }

    private void EnsureRecordingIsLive()
    {
        if (_stateMachine.CurrentState != RecordingState.Recording || _engine?.IsRunning != true)
            throw new InvalidOperationException("Encoder stopped before startup confirmation finished.");
    }

    private void OnEngineError(object? sender, string error)
    {
        Log.Error("錄影引擎報告錯誤: {Error}", error);
        // Startup owns its error path. A failed attempt must not poison CPU fallback or resume.
        lock (_lock)
        {
            if (!ReferenceEquals(sender, _engine)) return;
            if (_startingSegment) { _startupEngineError = error; return; }
        }
        RecordRecorderEngineError(error);
        _stateMachine.ForceTransition(RecordingState.Failed, error);
        StopCursorDecoration();
        if (_currentSession != null)
        {
            _currentSession.State = RecordingState.Failed;
            _currentSession.ErrorMessage = error;
            TrySaveAfterFailureAsync(_currentSession).GetAwaiter().GetResult();
        }
    }

    private static void OnEngineWarning(object? sender, string warning) =>
        Log.Warning("錄影引擎發出警告: {Warning}", warning);

    private async Task DisposeCurrentEngineAsync()
    {
        var engine = _engine;
        if (engine == null)
        {
            if (QuarantineFailedAttempt() && _currentSession != null)
                await TrySaveAfterFailureAsync(_currentSession);
            await ReleaseCaptureOwnershipAsync();
            return;
        }
        engine.EngineErrorOccurred -= OnEngineError;
        engine.EngineWarningOccurred -= OnEngineWarning;
        engine.AudioDeviceLost -= OnAudioDeviceLost;
        try
        {
            await engine.DisposeAsync();
            if (engine.IsRunning) throw new IOException("Capture shutdown is unconfirmed.");
            if (_projectOutput is not null)
            {
                _projectOutput.Flush(flushToDisk: true);
                _projectOutput.Dispose();
                _projectOutput = null;
            }
            if(engine is INativePointerCapture pointer)
            {
                pointer.PointerMetadata-=OnPointerMetadata;
                pointer.PointerIncomplete-=OnPointerIncomplete;
            }
            if(_pointerTrack is {} track)
            {
                try
                {
                    using var video=_projectSessionDirectory!.Directory.Read(_pointerMediaLeaf!);
                    var hash=Convert.ToHexString(await SHA256.HashDataAsync(video));
                    if(_unconfirmedAttemptPath!=null) track.MarkIncomplete();
                    if(!await track.CompleteAsync(new(video.Length,hash)))
                        Log.Warning("Editable pointer track is incomplete; original video is retained.");
                }
                catch(Exception ex) when(ex is IOException or InvalidDataException)
                { track.MarkIncomplete(); Log.Warning("Editable pointer could not be sealed; original video is retained."); }
                finally { await track.DisposeAsync(); _pointerTrack=null; _pointerMediaLeaf=null; }
            }
            if (ReferenceEquals(_engine, engine)) _engine = null;
            await ReleaseCaptureOwnershipAsync();
            if (QuarantineFailedAttempt() && _currentSession != null)
                await TrySaveAfterFailureAsync(_currentSession);
        }
        catch (Exception ex)
        {
            _pointerTrack?.MarkIncomplete();
            // Do not start a second encoder while cleanup of the first is uncertain.
            throw new InvalidOperationException("Recording engine cleanup failed; no fallback was started.", ex);
        }
    }

    private void OnPointerMetadata(object? sender, NativePointerEvent item)=>_pointerTrack?.TryAppend(item);
    private void OnPointerIncomplete(object? sender, string reason)=>_pointerTrack?.MarkIncomplete();

    private async Task ReleaseCaptureOwnershipAsync()
    {
        if (_captureOwnership is { } ownership)
        {
            await ownership.DisposeAsync();
            _captureOwnership = null;
        }
    }

    private bool QuarantineFailedAttempt()
    {
        var path = _unconfirmedAttemptPath;
        if (path == null) return false;
        if (_projectSessionDirectory is not null)
        {
            // Never resolve an old absolute path after a project move. Keep the
            // unconfirmed attempt untouched; only confirmed sources enter the manifest.
            _unconfirmedAttemptPath = null;
            if (_currentSession is not null)
            {
                _projectSessionDirectory.Refresh(_currentSession);
                _currentSession.WorkingFilePath = _currentSession.SegmentFilePaths.LastOrDefault()
                    ?? Path.Combine(_currentSession.WorkingDirectory, "recording.mkv");
            }
            return true;
        }
        // Only reached after successful engine cleanup. Unknown crash-time candidates
        // retain segment_* names and remain discoverable by existing recovery.
        if (File.Exists(path))
        {
            var diagnostic = Path.Combine(Path.GetDirectoryName(path)!,
                $"failed_attempt_{Path.GetFileNameWithoutExtension(path)}_{Guid.NewGuid():N}.mkv");
            File.Move(path, diagnostic, overwrite: false);
            Log.Warning("Unconfirmed attempt retained for diagnosis: {DiagnosticPath}", diagnostic);
        }
        if (_currentSession?.WorkingFilePath == path)
            _currentSession.WorkingFilePath = _currentSession.SegmentFilePaths.LastOrDefault() ??
                Path.Combine(_currentSession.WorkingDirectory, "recording.mkv");
        _unconfirmedAttemptPath = null;
        return true;
    }

    private async Task<bool> TryCleanupAfterFailureAsync()
    {
        try { await DisposeCurrentEngineAsync(); return true; }
        catch (Exception cleanupError)
        {
            await PreserveCleanupFailureAsync(cleanupError);
            return false;
        }
    }

    private async Task PreserveCleanupFailureAsync(Exception error)
    {
        // Decoration ownership does not depend on successful encoder cleanup.
        StopCursorDecoration();
        Log.Error(error, "錄影清理尚未完成，保留引擎所有權並阻止新錄影");
        RecordRecorderEngineError(error.Message);
        _stateMachine.ForceTransition(RecordingState.Failed, error.Message);
        if (_currentSession != null)
        {
            _currentSession.State = RecordingState.Failed;
            _currentSession.ErrorMessage = error.Message;
            await TrySaveAfterFailureAsync(_currentSession);
        }
    }

    private async Task TrySaveAfterFailureAsync(RecordingSession session)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await SaveSessionAsync(session, cleanup.Token); }
        catch (Exception ex) { Log.Warning(ex, "失敗後保留工作階段中繼資料時發生錯誤"); }
    }

    private void ApplyDiskGuardThresholds(RecordingConfiguration config)
    {
        config.NormalizeDiskGuardThresholds();
        _diskMonitor.WarningThresholdBytes = config.DiskWarningThresholdBytes;
        _diskMonitor.CriticalThresholdBytes = config.DiskCriticalThresholdBytes;
    }

    public async Task<(bool Success, string? ErrorMessage)> UpdatePausedConfigurationAsync(
        RecordingConfiguration updates,
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            return await UpdatePausedConfigurationCoreAsync(updates, cancellationToken);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task<(bool Success, string? ErrorMessage)> UpdatePausedConfigurationCoreAsync(
        RecordingConfiguration updates,
        CancellationToken cancellationToken)
    {
        RecordingSession session;
        lock (_lock)
        {
            if (_currentSession == null ||
                _stateMachine.CurrentState != RecordingState.Paused)
            {
                return (false, "只有在錄影暫停時才能更新音訊與游標設定");
            }

            _currentSession.Configuration.ApplyPausedSettings(updates);
            _requestedCursorEffect = updates.CursorEffect;
            ResetRecorderHealth(_currentSession.Configuration);
            session = _currentSession;
        }

        try
        {
            await SaveSessionAsync(session, cancellationToken);
            Log.Information(
                "使用者更新暫停期間設定: AudioSource={AudioSource}, Mic={Mic}, Cursor={Cursor}",
                session.Configuration.AudioSource,
                session.Configuration.MicrophoneDeviceId,
                session.Configuration.CursorEffect);
            return (true, null);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "儲存暫停期間設定失敗");
            return (false, ex.Message);
        }
    }

    public async Task<(bool Success, string? ErrorMessage)> PauseRecordingAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            return await PauseRecordingCoreAsync(cancellationToken);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task<(bool Success, string? ErrorMessage)> PauseRecordingCoreAsync(
        CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_currentSession == null || !_stateMachine.CanTransitionTo(RecordingState.Pausing))
            {
                return (false, $"目前狀態 {_stateMachine.CurrentState} 無法暫停錄影");
            }

            _stateMachine.TryTransition(RecordingState.Pausing, "使用者要求暫停錄影");
        }

        StopCursorDecoration();

        try
        {
            if (_engine != null)
            {
                await _engine.StopRecordingAsync(cancellationToken);
                _accumulatedDuration += _engine.CurrentRecordedTime;
                if (_currentSession != null)
                {
                    _currentSession.TotalVideoFramesRecorded += _engine.CurrentFramesRecorded;
                }
                await DisposeCurrentEngineAsync();
            }

            lock (_lock)
            {
                _stateMachine.TryTransition(RecordingState.Paused, "錄影已安全暫停");
                if (_currentSession != null)
                {
                    _currentSession.State = RecordingState.Paused;
                }
            }

            if (_currentSession != null)
            {
                await SaveSessionAsync(_currentSession, cancellationToken);
                Log.Information("錄影已成功暫停，累計時長: {Elapsed}, 分段數: {Count}", 
                    _accumulatedDuration, _currentSession.SegmentFilePaths.Count);
            }

            return (true, null);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "暫停錄影處置發生錯誤");
            // A failed segment close must not leave a producer running behind a
            // paused project. Only flush its bound output after confirmed shutdown.
            if (_engine != null && _currentSession is { CompletionPolicy: ProjectCompletionPolicy.KeepProjectSources } failed)
            {
                RecordRecorderEngineError(ex.Message);
                _stateMachine.ForceTransition(RecordingState.Failed, ex.Message);
                failed.State = RecordingState.Failed;
                failed.ErrorMessage = ex.Message;
                if (await TryCleanupAfterFailureAsync()) await TrySaveAfterFailureAsync(failed);
            }
            return (false, ex.Message);
        }
    }

    public async Task<(bool Success, string? ErrorMessage)> ResumeRecordingAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            return await ResumeRecordingCoreAsync(cancellationToken);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task<(bool Success, string? ErrorMessage)> ResumeRecordingCoreAsync(
        CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_currentSession == null || !_stateMachine.CanTransitionTo(RecordingState.Recording))
            {
                return (false, $"目前狀態 {_stateMachine.CurrentState} 無法繼續錄影");
            }
        }

        try
        {
            var session = _currentSession!;
            if (session.CompletionPolicy == ProjectCompletionPolicy.KeepProjectSources &&
                _projectDisplaySignature != GetProjectDisplaySignature(session.Configuration))
                throw new InvalidOperationException("Displays changed while paused. Finish this session and confirm the capture target before recording again.");
            var actualBounds = ResolveCaptureBounds(session.Configuration);
            await PrepareCursorDecorationAsync(session.Configuration, cancellationToken);
            await StartSegmentAsync(session, actualBounds, cancellationToken);
            var nextSegment = session.WorkingFilePath;

            await SaveSessionAsync(session, cancellationToken);
            EnsureRecordingIsLive();

            if (_watchdogTask == null || _watchdogTask.IsCompleted)
            {
                _watchdogCts?.Cancel();
                _watchdogCts?.Dispose();
                _watchdogCts = new CancellationTokenSource();
                _watchdogTask = ScheduleWatchdog(session, _watchdogCts.Token);
            }

            Log.Information("錄影已繼續，開始錄製分段 {Index}: {Path}", _segmentIndex, nextSegment);
            return (true, null);
        }
        catch (Exception ex)
        {
            RecordRecorderEngineError(ex.Message);
            Log.Error(ex, "繼續錄影失敗；保留既有片段並維持暫停");
            StopCursorDecoration();
            if (!await TryCleanupAfterFailureAsync()) return (false, _currentSession?.ErrorMessage ?? ex.Message);
            _stateMachine.ForceTransition(RecordingState.Paused, ex.Message);
            if (_currentSession != null)
            {
                _currentSession.State = RecordingState.Paused;
                _currentSession.ErrorMessage = ex.Message;
                await TrySaveAfterFailureAsync(_currentSession);
            }
            return (false, ex.Message);
        }
    }

    public async Task<(bool Success, string? ErrorMessage, string? FinalFilePath)> StopRecordingAsync(
        string reason = "User requested stop", 
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            return await StopRecordingCoreAsync(reason, cancellationToken);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task<(bool Success, string? ErrorMessage, string? FinalFilePath)> FinishProjectSessionAsync(
        RecordingSession expected, ProjectSessionOwnership ownership, CancellationToken ct)
    {
        await _lifecycleGate.WaitAsync(ct);
        try
        {
            if (_currentSession != expected || expected.ProjectId != ownership.Handle.Current.ProjectId ||
                expected.CompletionPolicy != ProjectCompletionPolicy.KeepProjectSources)
                return (false, "Project recording ownership changed.", null);
            // Only the owning project may retry finalization. StopCore still shuts
            // down any retained engine before validating/persisting the sources.
            return await StopRecordingCoreAsync("Finish project recording", ct, retryProject: true);
        }
        finally { _lifecycleGate.Release(); }
    }

    private async Task<(bool Success, string? ErrorMessage, string? FinalFilePath)> StopRecordingCoreAsync(
        string reason,
        CancellationToken cancellationToken, bool retryProject = false)
    {
        lock (_lock)
        {
            if (_currentSession is not null && retryProject && _stateMachine.CurrentState == RecordingState.Failed)
                _stateMachine.ForceTransition(RecordingState.Stopping, reason);
            else if (_currentSession == null || !_stateMachine.TryTransition(RecordingState.Stopping, reason))
            {
                return (false, $"目前狀態 {_stateMachine.CurrentState} 無法停止錄影", null);
            }

        }
        _diskMonitor.StopMonitoring();

        StopCursorDecoration();

        var session = _currentSession;
        session.EndTime = DateTimeOffset.Now;
        session.StopReason = reason;

        try
        {
            session.State = RecordingState.Stopping;
            if (session.CompletionPolicy != ProjectCompletionPolicy.KeepProjectSources)
                await SaveSessionAsync(session, cancellationToken);

            // 1. 安全關閉 MKV 錄影引擎 (若在 Paused 狀態下停止，_engine 已為 null)
            if (_engine != null)
            {
                await _engine.StopRecordingAsync(cancellationToken);
                _accumulatedDuration += _engine.CurrentRecordedTime;
                session.TotalVideoFramesRecorded += _engine.CurrentFramesRecorded;
                await DisposeCurrentEngineAsync();
            }

            if (session.CompletionPolicy == ProjectCompletionPolicy.KeepProjectSources)
            {
                if (session.ProjectId is null)
                    throw new InvalidDataException("Project session has no owner.");
                // A failed startup may contain no confirmed segment. Finishing
                // after successful engine cleanup closes that empty session;
                // unconfirmed attempt files remain untouched, never published as clips.
                _stateMachine.TryTransition(RecordingState.Finalizing, "保存專案錄影素材");
                session.State = RecordingState.Finalizing;
                await SaveSessionAsync(session, cancellationToken);
                foreach (var source in session.SegmentFilePaths)
                {
                    var media = await _mediaProbe.ProbeAsync(source, cancellationToken);
                    // Streamed MKV has no seek-back duration header. The project
                    // committer validates positive packet PTS bounds before publication.
                    if (!media.IsValid || media.VideoStreamCount < 1)
                        throw new InvalidDataException("Project source validation failed; MKV retained.");
                }
                session.State = RecordingState.Completed;
                await SaveSessionAsync(session, cancellationToken);
                _stateMachine.TryTransition(RecordingState.Completed, "專案素材已保存");
                _currentSession = null;
                _accumulatedDuration = TimeSpan.Zero;
                _segmentIndex = 0;
                return (true, null, null);
            }

            // 2. 切換為 Finalizing
            _stateMachine.TryTransition(RecordingState.Finalizing, "開始 Remux MKV -> MP4");
            session.State = RecordingState.Finalizing;
            await SaveSessionAsync(session, cancellationToken);

            // 3. 無損轉碼 Stream Copy Remux (支援單段或多段無損 Concat 拼接)
            bool remuxSuccess;
            if (session.SegmentFilePaths.Count > 1)
            {
                Log.Information("正在執行多段 MKV -> MP4 無損 Concat 拼接: 共 {Count} 段 -> {Mp4}", session.SegmentFilePaths.Count, session.FinalFilePath);
                remuxSuccess = await _remuxer.ConcatAndRemuxToMp4Async(session.SegmentFilePaths, session.FinalFilePath, null, cancellationToken);
            }
            else
            {
                var inputMkv = session.SegmentFilePaths.FirstOrDefault() ?? session.WorkingFilePath;
                if (!File.Exists(inputMkv))
                {
                    throw new FileNotFoundException($"工作檔 MKV 不存在: {inputMkv}");
                }
                Log.Information("正在執行單段 MKV -> MP4 無損封裝轉換: {Mkv} -> {Mp4}", inputMkv, session.FinalFilePath);
                remuxSuccess = await _remuxer.RemuxToMp4Async(inputMkv, session.FinalFilePath, null, cancellationToken);
            }

            if (!remuxSuccess || !File.Exists(session.FinalFilePath))
            {
                throw new InvalidOperationException("Remux 轉換失敗或未產生 MP4 成品");
            }

            // 4. ffprobe 探針驗證
            var probeResult = await _mediaProbe.ProbeAsync(session.FinalFilePath, cancellationToken);
            if (!probeResult.IsValid || probeResult.VideoStreamCount < 1)
            {
                throw new InvalidOperationException("生成的 MP4 檔案驗證無效 (無有效視訊流)");
            }

            Log.Information("MP4 檔案驗證成功: 時長 {Duration}, 解析度 {W}x{H}, 大小 {Bytes} bytes",
                probeResult.Duration, probeResult.Width, probeResult.Height, probeResult.FileSizeBytes);

            session.FileSizeBytes = probeResult.FileSizeBytes;

            // 5. 依設定處理工作檔 (預設保留原始 MKV 以防萬一)
            if (session.Configuration.DeleteWorkingFileAfterSuccessfulRemux)
            {
                foreach (var seg in session.SegmentFilePaths)
                {
                    try { if (File.Exists(seg)) File.Delete(seg); } catch { }
                }
            }

            _stateMachine.TryTransition(RecordingState.Completed, "錄影與驗收全數完成");
            session.State = RecordingState.Completed;
            await SaveSessionAsync(session, cancellationToken);

            var finalPath = session.FinalFilePath;

            // 完全重置錄影工作階段狀態，確保下一次錄影乾淨無殘留
            _currentSession = null;
            _accumulatedDuration = TimeSpan.Zero;
            _segmentIndex = 0;

            return (true, null, finalPath);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "停止錄影或 Remux 過程發生錯誤");
            _stateMachine.ForceTransition(RecordingState.Failed, ex.Message);
            session.State = RecordingState.Failed;
            session.ErrorMessage = ex.Message;
            try { await SaveSessionAsync(session, cancellationToken); }
            catch (Exception saveError)
            {
                Log.Warning(saveError, "停止或封裝失敗後儲存工作階段狀態失敗");
            }

            // 確保原始 MKV 被保留
            return (false, ex.Message, null);
        }
        finally
        {
            await StopWatchdogAsync();
            if (_currentSession is null && session.CompletionPolicy == ProjectCompletionPolicy.KeepProjectSources)
            {
                _projectSessionDirectory?.Dispose();
                _projectSessionDirectory = null;
            }
        }
    }

    public AudioLevelsSnapshot GetAudioLevels(DateTimeOffset now)
    {
        var session = _currentSession;
        if (session is null)
        {
            return RecordingAudioLevelResolver.Resolve(AudioSourceType.None,
                _stateMachine.CurrentState, null, null, now);
        }

        (AudioLevelSample? SystemAudio, AudioLevelSample? Microphone) input = default;
        try
        {
            if (_engine is IRecordingAudioLevelSource source)
            {
                input = source.ReadInputLevels(now);
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "讀取錄影音訊健康樣本失敗");
        }

        return RecordingAudioLevelResolver.Resolve(session.Configuration.AudioSource,
            _stateMachine.CurrentState, input.SystemAudio, input.Microphone, now);
    }

    internal long GetBookmarkOffset(RecordingSession expectedSession)
    {
        lock (_lock)
        {
            if (_currentSession != expectedSession || _stateMachine.CurrentState != RecordingState.Recording || _engine is not { IsRunning: true })
                throw new InvalidOperationException("Recording source is no longer active.");
            // A marker needs only the active source clock, not file sizes or a disk-space query.
            return Math.Max(0, _engine.CurrentRecordedTime.Ticks);
        }
    }

    private readonly RecordingTelemetryStorage _telemetryStorage = new();

    internal TimeSpan ElapsedRecordingTime => _currentSession is null ? TimeSpan.Zero :
        _stateMachine.CurrentState == RecordingState.Paused ? _accumulatedDuration :
        _accumulatedDuration + (_engine?.CurrentRecordedTime ?? TimeSpan.Zero);

    public async Task<LiveMixStatus?> SetLiveMixAsync(LiveMix mix, CancellationToken ct = default)
    {
        if (!await _lifecycleGate.WaitAsync(0, ct)) return null;
        try
        {
            if (CurrentState != RecordingState.Recording || _engine is not ILiveMixEngine live) return null;
            return await live.SetMixAsync(mix, ct);
        }
        finally { _lifecycleGate.Release(); }
    }

    public RecorderTelemetry GetTelemetry()
    {
        var session = _currentSession;
        if (session == null)
        {
            return new RecorderTelemetry { State = _stateMachine.CurrentState };
        }

        var elapsed = ElapsedRecordingTime;
        var totalFileSize = _telemetryStorage.Measure(session, _lock, Environment.TickCount64, RecordingTelemetryStorage.Length);
        var freeSpace = _storageService.GetAvailableFreeSpaceBytes(session.WorkingDirectory);
        var health = SnapshotRecorderHealth(DateTimeOffset.UtcNow);

        return new RecorderTelemetry
        {
            SessionId = session.SessionId,
            EncoderSelection = session.EncoderSelection,
            CaptureSelection = session.CaptureSelection,
            State = _stateMachine.CurrentState,
            ElapsedTime = elapsed,
            WorkingFilePath = session.WorkingFilePath,
            FinalFilePath = session.FinalFilePath,
            CurrentFileSizeBytes = totalFileSize,
            LiveAudio = (_engine as ILiveMixEngine)?.MixStatus is { } status
                ? status with { RecoverySilence = session.Configuration.IsRecoverySilenceMode } : null,
            DroppedFrames = health.DroppedFrames,
            AvailableDiskSpaceBytes = freeSpace,
            IsVideoCaptureHealthy = health.VideoHealthy,
            IsSystemAudioHealthy = health.SystemAudioHealthy,
            IsMicrophoneHealthy = health.MicrophoneHealthy,
            IsEncoderHealthy = health.EncoderHealthy,
            IsCursorEffectHealthy = GetCursorEffectHealth(),
            HealthWarning = health.Warning
        };
    }

    private string GetProjectDisplaySignature(RecordingConfiguration config)
    {
        var monitors = _displayService.GetMonitors();
        if (monitors.Count == 0 || config.CaptureSource == CaptureSourceType.Monitor &&
            (config.MonitorIndex < 0 || config.MonitorIndex >= monitors.Count))
            throw new InvalidOperationException("Select an available recording display.");
        return System.Text.Json.JsonSerializer.Serialize(monitors);
    }

    private CaptureRegion ResolveCaptureBounds(RecordingConfiguration config)
    {
        var monitors = _displayService.GetMonitors();

        if (config.CaptureSource == CaptureSourceType.CustomRegion)
        {
            var r = config.Region;
            return new CaptureRegion(r.X, r.Y, r.Width, r.Height);
        }

        if (config.CaptureSource == CaptureSourceType.Monitor && 
            config.MonitorIndex >= 0 && 
            config.MonitorIndex < monitors.Count)
        {
            return monitors[config.MonitorIndex].Bounds;
        }

        // 全螢幕或預設主螢幕
        var primary = _displayService.GetPrimaryMonitor() ?? monitors.FirstOrDefault();
        return primary?.Bounds ?? new CaptureRegion(0, 0, 1920, 1080);
    }

    private int _audioRecoveryInFlight;

    private async void OnAudioDeviceLost(object? sender, EventArgs e)
    {
        try { await RecoverFromAudioDeviceLossAsync(sender); }
        catch (Exception ex)
        {
            // No secondary cleanup or notification failure may escape an async-void event.
            await PreserveCleanupFailureAsync(ex);
        }
    }

    private async Task RecoverFromAudioDeviceLossAsync(object? sender)
    {
        if (Interlocked.CompareExchange(ref _audioRecoveryInFlight, 1, 0) != 0)
        {
            return;
        }

        var requiresEmergencyStop = false;
        await _lifecycleGate.WaitAsync();

        try
        {
            if (_currentSession == null ||
                (sender != null && !ReferenceEquals(sender, _engine)) ||
                _stateMachine.CurrentState != RecordingState.Recording)
            {
                return;
            }

            Log.Warning("偵測到音訊裝置拔除或異常崩潰，準備觸發安全靜音補償接續錄製...");
            RecordAudioDeviceLost();

            var session = _currentSession;
            session.Configuration.IsRecoverySilenceMode = true;

            _stateMachine.TryTransition(RecordingState.Pausing, "音訊失效，準備接續分段");
            if (_engine != null)
            {
                await _engine.StopRecordingAsync();
                _accumulatedDuration += _engine.CurrentRecordedTime;
                session.TotalVideoFramesRecorded += _engine.CurrentFramesRecorded;
                await DisposeCurrentEngineAsync();
            }
            _stateMachine.TryTransition(RecordingState.Paused, "音訊失效，已保留目前分段");
            session.State = RecordingState.Paused;
            var actualBounds = ResolveCaptureBounds(session.Configuration);
            await StartSegmentAsync(session, actualBounds, CancellationToken.None);
            var nextSegment = session.WorkingFilePath;
            await SaveSessionAsync(session);
            EnsureRecordingIsLive();

            Log.Information("已成功切換至靜音補償模式，繼續錄製分段 {Index}: {Path}", _segmentIndex, nextSegment);
        }
        catch (Exception ex)
        {
            RecordRecorderEngineError(ex.Message);
            Log.Error(ex, "音訊裝置拔除自動恢復發生錯誤");
            if (!await TryCleanupAfterFailureAsync()) return;
            _stateMachine.ForceTransition(RecordingState.Paused, ex.Message);
            if (_currentSession != null)
            {
                _currentSession.State = RecordingState.Paused;
                _currentSession.ErrorMessage = ex.Message;
                await TrySaveAfterFailureAsync(_currentSession);
            }
            EmergencyStopTriggered?.Invoke(this, $"音訊裝置拔除後無法自動恢復錄影: {ex.Message}");
            requiresEmergencyStop = true;
        }
        finally
        {
            _lifecycleGate.Release();
            Interlocked.Exchange(ref _audioRecoveryInFlight, 0);
        }

        if (requiresEmergencyStop)
        {
            await StopRecordingAsync("音訊裝置異常觸發安全停機");
        }
    }

    private async void OnDiskSpaceCritical(object? sender, long remainingBytes)
    {
        Log.Warning("磁碟空間觸及臨界門檻 ({Bytes} bytes)，啟動主動安全停止", remainingBytes);
        try
        {
            await StopRecordingAsync("磁碟剩餘空間不足觸發安全停機");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "磁碟不足安全停機處置發生錯誤");
        }
    }

    private static void TraceWatchdogSchedule(string phase, long queuedAt)
    {
        if (!Log.IsEnabled(Serilog.Events.LogEventLevel.Debug)) return;
        ThreadPool.GetAvailableThreads(out var available, out _);
        ThreadPool.GetMinThreads(out var minimum, out _);
        ThreadPool.GetMaxThreads(out var maximum, out _);
        Log.Debug("Watchdog schedule {Phase}: elapsedMs={ElapsedMs}, thread={Thread}, workers={Workers}, available={Available}, min={Minimum}, max={Maximum}, pending={Pending}, completed={Completed}",
            phase, System.Diagnostics.Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds,
            Environment.CurrentManagedThreadId, ThreadPool.ThreadCount, available, minimum, maximum,
            ThreadPool.PendingWorkItemCount, ThreadPool.CompletedWorkItemCount);
    }

    private Task ScheduleWatchdog(RecordingSession session, CancellationToken ct)
    {
        var queuedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        TraceWatchdogSchedule("queued", queuedAt);
        return Task.Run(() => WatchdogLoopAsync(session, ct, queuedAt));
    }

    private async Task WatchdogLoopAsync(RecordingSession session, CancellationToken ct, long queuedAt)
    {
        TraceWatchdogSchedule("entered", queuedAt);
        var iterations = 0;
        long? previousResident = null;
        long lastSample = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (iterations < 2) TraceWatchdogSchedule("delay-start", queuedAt);
                await Task.Delay(2000, ct);
                if (iterations++ < 2) TraceWatchdogSchedule("delay-finished", queuedAt);

                var currentState = _stateMachine.CurrentState;
                if (currentState is not RecordingState.Recording and
                    not RecordingState.Pausing and
                    not RecordingState.Paused and
                    not RecordingState.Stopping and
                    not RecordingState.Finalizing)
                {
                    break;
                }

                session.LastHeartbeatTime = DateTimeOffset.UtcNow;
                try
                {
                    await SaveSessionAsync(session, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Log.Warning(
                        ex,
                        "寫入錄影工作階段心跳失敗，下一輪將自動重試: {SessionId}",
                        session.SessionId);
                }

                if (currentState != RecordingState.Recording)
                {
                    continue;
                }

                if (session.CaptureSelection?.Backend is CaptureBackend.DesktopDuplication or CaptureBackend.WindowsGraphicsCapture &&
                    _captureHealthMonitor != null && !_captureHealthMonitor.Check(session.CaptureSelection))
                {
                    // Do not await stop from this watchdog: stop joins the watchdog.
                    _ = StopLostCaptureAsync(session);
                    return;
                }

                long currentSize = 0;
                try
                {
                    if (File.Exists(session.WorkingFilePath))
                    {
                        currentSize = new FileInfo(session.WorkingFilePath).Length;
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "看門狗讀取目前錄影分段大小失敗: {Path}", session.WorkingFilePath);
                }

                var health = ObserveRecorderHealth(new RecorderProgressObservation(
                    _engine?.IsRunning == true,
                    _engine?.CurrentFramesRecorded ?? 0,
                    _engine?.CurrentRecordedTime ?? TimeSpan.Zero,
                    currentSize));
                if (!string.IsNullOrWhiteSpace(health.Warning) &&
                    !string.Equals(health.Warning, _lastPublishedHealthWarning, StringComparison.Ordinal))
                {
                    _lastPublishedHealthWarning = health.Warning;
                    Log.Warning("看門狗監測：{HealthWarning}", health.Warning);
                    WatchdogWarningOccurred?.Invoke(this, health.Warning);
                }

                // Keep optional diagnostics off the capture path and separate from safety decisions.
                var now = Environment.TickCount64;
                if (previousResident is null || now - lastSample >= 60000)
                {
                    lastSample = now;
                    try
                    {
                        var resident = Environment.WorkingSet;
                        Log.Information("Recorder sample: resident {ResidentBytes}, delta {ResidentDelta}, managed {ManagedBytes}, active segment {SegmentBytes}, helper resident {HelperBytes}",
                            resident, resident - (previousResident ?? resident), GC.GetTotalMemory(false), currentSize,
                            (_engine as ObsScreenRecorderEngine)?.HelperResidentBytes);
                        previousResident = resident;
                    }
                    catch (Exception ex) { Log.Debug(ex, "Recorder resource sample unavailable."); }
                }
                if (Environment.WorkingSet > 2L * 1024 * 1024 * 1024)
                    Log.Warning("看門狗監測：主程序記憶體用量偏高: {MB} MB", Environment.WorkingSet / (1024 * 1024));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Warning(ex, "看門狗背景監測發生非致命例外");
        }
    }

    internal RecorderTelemetryHealth ObserveRecorderHealth(RecorderProgressObservation observation)
    {
        if (_stateMachine.CurrentState == RecordingState.Recording)
        {
            lock (_healthLock)
            {
                _healthTracker.ObserveProgress(observation);
            }
        }

        return SnapshotRecorderHealth(DateTimeOffset.UtcNow);
    }

    private async Task StopLostCaptureAsync(RecordingSession session)
    {
        await _lifecycleGate.WaitAsync();
        try
        {
            if (!ReferenceEquals(_currentSession, session) || CurrentState != RecordingState.Recording) return;
            const string reason = "Capture output or interactive desktop became unavailable; recording safely stopped.";
            Log.Warning("{CaptureWarning}", reason);
            WatchdogWarningOccurred?.Invoke(this, reason);
            await StopRecordingCoreAsync(reason, CancellationToken.None);
        }
        catch (Exception ex) { Log.Error(ex, "Failed to safely stop unavailable capture output."); }
        finally { _lifecycleGate.Release(); }
    }

    private void ResetRecorderHealth(RecordingConfiguration configuration)
    {
        lock (_healthLock)
        {
            _healthTracker.Reset(configuration);
            _lastPublishedHealthWarning = null;
        }
    }

    private void BeginRecorderHealthSegment()
    {
        lock (_healthLock)
        {
            _healthTracker.BeginSegment();
            _lastPublishedHealthWarning = null;
        }
    }

    private void RecordRecorderEngineError(string message)
    {
        lock (_healthLock)
        {
            _healthTracker.RecordEngineError(message);
        }
    }

    private void RecordAudioDeviceLost()
    {
        lock (_healthLock)
        {
            _healthTracker.RecordAudioDeviceLost();
        }
    }

    private RecorderTelemetryHealth SnapshotRecorderHealth(DateTimeOffset now)
    {
        var audioLevels = GetAudioLevels(now);
        lock (_healthLock)
        {
            return _healthTracker.CreateTelemetryHealth(audioLevels);
        }
    }

    private async Task SaveSessionAsync(
        RecordingSession session,
        CancellationToken cancellationToken = default)
    {
        await _sessionStoreGate.WaitAsync(cancellationToken);
        try
        {
            if (session.CompletionPolicy == ProjectCompletionPolicy.KeepProjectSources)
            {
                if (_projectSessionDirectory is null || _sessionStore is not IBoundRecordingSessionStore boundStore)
                    throw new InvalidOperationException("Bound project session storage is required.");
                _projectSessionDirectory.Refresh(session);
                await boundStore.SaveBoundAsync(session, _projectSessionDirectory.Directory, cancellationToken);
            }
            else await _sessionStore.SaveSessionAsync(session, cancellationToken);
        }
        finally
        {
            _sessionStoreGate.Release();
        }
    }

    private async Task StopWatchdogAsync()
    {
        var cancellation = _watchdogCts;
        var task = _watchdogTask;

        cancellation?.Cancel();
        if (task != null)
        {
            try
            {
                await task;
            }
            catch (OperationCanceledException)
            {
            }
        }

        cancellation?.Dispose();
        if (ReferenceEquals(_watchdogCts, cancellation))
        {
            _watchdogCts = null;
        }
        if (ReferenceEquals(_watchdogTask, task))
        {
            _watchdogTask = null;
        }
    }

    private async void OnDisplayChanged(object? sender, EventArgs e)
    {
        if (_stateMachine.CurrentState != RecordingState.Recording || _currentSession == null)
        {
            return;
        }

        Log.Warning("監測到 Windows 顯示設定或螢幕熱插拔變更，正在評估錄影邊界安全性");

        try
        {
            var monitors = _displayService.GetMonitors();
            var cfg = _currentSession.Configuration;

            bool isInvalid = false;
            if (cfg.CaptureSource == CaptureSourceType.Monitor)
            {
                if (cfg.MonitorIndex < 0 || cfg.MonitorIndex >= monitors.Count)
                {
                    isInvalid = true;
                }
            }
            else if (cfg.CaptureSource == CaptureSourceType.CustomRegion)
            {
                var virtualBounds = _displayService.GetVirtualScreenBounds();
                if (cfg.Region.X + cfg.Region.Width > virtualBounds.X + virtualBounds.Width ||
                    cfg.Region.Y + cfg.Region.Height > virtualBounds.Y + virtualBounds.Height)
                {
                    isInvalid = true;
                }
            }

            if (isInvalid)
            {
                Log.Warning("錄影目標螢幕或自訂選區已因顯示變更超出合法範圍，立即執行緊急安全停止");
                EmergencyStopTriggered?.Invoke(this, "偵測到螢幕解析度或顯示設定變更，已安全收斂停止並保存當前錄影。");
                await StopRecordingAsync("螢幕解析度變更觸發安全停機");
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "螢幕熱插拔安全處置發生錯誤");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycleGate.WaitAsync();
        try
        {
            _diskMonitor.DiskSpaceCriticalTriggered -= OnDiskSpaceCritical;
            if (_displayChangeMonitor != null)
            {
                _displayChangeMonitor.DisplayChanged -= OnDisplayChanged;
                _displayChangeMonitor.Stop();
            }

            if (_stateMachine.CurrentState is
                RecordingState.Recording or
                RecordingState.Pausing or
                RecordingState.Paused)
            {
                await StopRecordingCoreAsync("Orchestrator 處置退出", default);
            }

            if (_engine != null || _unconfirmedAttemptPath != null || _captureOwnership != null)
                await DisposeCurrentEngineAsync();

            await StopWatchdogAsync();
            StopCursorDecoration();
            if (_cursorHighlightService is IPresentationPointerOverlay overlay)
                overlay.OverlayFailed -= OnCursorOverlayFailed;
            _diskMonitor.Dispose();
            _sessionStoreGate.Dispose();
            _projectSessionDirectory?.Dispose();
            GC.SuppressFinalize(this);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }
}
