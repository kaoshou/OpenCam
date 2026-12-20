// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScreenRecorder.Core.Enums;
using ScreenRecorder.Core.Interfaces;
using ScreenRecorder.Platform.Windows.Display;
using ScreenRecorder.Platform.Windows.Audio;
using ScreenRecorder.Core.Models;
using ScreenRecorder.Infrastructure.IPC;
using ScreenRecorder.Infrastructure.Recovery;
using ScreenRecorder.Infrastructure.Session;
using ScreenRecorder.Infrastructure.Storage;
using ScreenRecorder.Media.Probe;
using ScreenRecorder.Media.Remux;

// Removed duplicate usings
using ScreenRecorder.Platform.Windows.Hotkey;
using ScreenRecorder.Core.Localization;
using ScreenRecorder.Infrastructure.Settings;
using ScreenRecorder.Media.Encoders;
using ScreenRecorder.Platform.macOS;
using ScreenRecorder.UI.Localization;
using ScreenRecorder.UI.Services;
using ScreenRecorder.UI.Preflight;
using ScreenRecorder.UI.Views;
using Serilog;
using ScreenRecorder.Core;

namespace ScreenRecorder.UI.ViewModels;

internal enum RecoveryOutcome
{
    NoRecoverable,
    Success,
    PartialSuccess,
    Failed
}

public partial class MainViewModel : ObservableObject
{
    public LanguageManager Strings => LanguageManager.Instance;

    [RelayCommand]
    public void ToggleLanguage()
    {
        Strings.ToggleLanguage();
        PersistUserSettings();
    }

    private NamedPipeIpcClient _ipcClient;
    private readonly DispatcherTimer _telemetryTimer;
    private readonly DispatcherTimer _audioMeterTimer;
    private readonly AudioWaveformHistory _systemWaveform = new();
    private readonly AudioWaveformHistory _microphoneWaveform = new();
    private AudioMeterState _systemMeterState = AudioMeterState.Off;
    private AudioMeterState _microphoneMeterState = AudioMeterState.Off;
    private readonly IRecordingRecoveryService _recoveryService;
    private readonly IStorageService _storageService;
    private readonly IDisplayService _displayService;
    private readonly IAudioDeviceService _audioDeviceService;
    private readonly ISettingsService _settingsService;
    private readonly bool _forScreenshot;
    private readonly IEncoderDetector _encoderDetector;
    private readonly IGlobalHotkeyService? _globalHotkeyService;
    private readonly IMacOsScreenCapturePermissionService? _macOsScreenCapturePermissionService;
    private Process? _recorderProcess;
    private int _telemetryPollInFlight;
    private int _audioMeterPollInFlight;
    private int _audioMeterGeneration;

    public IReadOnlyList<AudioWaveformBar> SystemWaveformBars => _systemWaveform.Bars;
    public IReadOnlyList<AudioWaveformBar> MicrophoneWaveformBars => _microphoneWaveform.Bars;
    public string SystemAudioMeterStateText => LiveSystemMuted ? Strings["LiveMuted"] : MeterStateText(_systemMeterState);
    public string MicrophoneMeterStateText => LiveMicMuted ? Strings["LiveMuted"] : MeterStateText(_microphoneMeterState);

    private string MeterStateText(AudioMeterState state) => Strings[state switch
    {
        AudioMeterState.Live => "AudioMeterLive",
        AudioMeterState.Silent => "AudioMeterSilent",
        AudioMeterState.Paused => "AudioMeterPaused",
        AudioMeterState.Unavailable => "AudioMeterUnavailable",
        _ => "AudioMeterOff"
    }];

    public ISettingsService SettingsService => _settingsService;
    private bool _openFolderOnFinished = false;
    private RecordingPreflightMode _recordingPreflightMode = RecordingPreflightMode.StartOnly;
    private bool _deleteWorkingFileAfterRemux = false;
    private uint _startStopHotkeyModifiers = 2;
    private string _startStopHotkeyKey = "F9";
    private uint _pauseResumeHotkeyModifiers = 0;
    private string _pauseResumeHotkeyKey = "F9";
    private uint _bookmarkHotkeyModifiers = 6;
    private string _bookmarkHotkeyKey = "M";
    private string _videoQualityPreset = "Standard";
    private WindowsCaptureMode _windowsCaptureMode = WindowsCaptureMode.Automatic;
    private bool _nativeCaptureEnabled = OperatingSystem.IsMacOS() && RecordingBuildProfile.NativeOnlyTest;
    private double _diskWarningThresholdGb = 2.0;
    private double _diskCriticalThresholdMb = 500.0;
    private long _activeDiskWarningThresholdBytes = RecordingConfiguration.DefaultDiskWarningThresholdBytes;

    private bool _isLoadingSettings = true;
    private bool _updatingCapturePreferences;
    private Task _settingsSaveTail = Task.CompletedTask;
    internal bool HasPendingUserSettings => !_settingsSaveTail.IsCompleted;
    internal async Task FlushPendingUserSettingsAsync()
    {
        Task pending;
        do { pending = _settingsSaveTail; await pending; }
        while (!ReferenceEquals(pending, _settingsSaveTail));
    }
    private WebPlayerLanguageOptions _webPlayerLanguages = new();
    private bool _isDiskSpaceWarningActive;
    private bool _startupStatusUnconfirmed;
    private bool _unconfirmedStopFailed;
    private bool _forceQuitAuthorized;

    public event EventHandler? RequestMinimizeWindow;
    public event EventHandler? RequestRestoreWindow;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpenScreenAnnotations))]
    private bool _isRecording;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpenScreenAnnotations))]
    private bool _isPreparing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpenScreenAnnotations))]
    private bool _isPaused;

    [ObservableProperty]
    private bool _minimizeOnRecord;

    [ObservableProperty]
    private string _statusMessage = LanguageManager.Instance["StatusReady"];

    [ObservableProperty]
    private string _elapsedTimeText = "00:00:00";

    [ObservableProperty]
    private string _fileSizeText = "0 MB";

    [ObservableProperty]
    private string _diskRemainingText = "-- GB";

    [ObservableProperty]
    private bool _isMonitorSelected = true;

    [ObservableProperty]
    private bool _isCustomRegion;

    [ObservableProperty]
    private int _regionX = 100;

    [ObservableProperty]
    private int _regionY = 100;

    [ObservableProperty]
    private int _regionWidth = 1280;

    [ObservableProperty]
    private int _regionHeight = 720;

    [ObservableProperty]
    private int _selectedFps = 20;

    public ObservableCollection<int> FpsOptions { get; } = new(OperatingSystem.IsLinux()
        ? ScreenRecorder.Platform.Linux.LinuxRecordingLimits.FpsOptions : new[]{5,10,20,30,40});

    public record EncoderOption(HardwareEncoderType Type, string DisplayName);
    private EncoderSelection? _actualEncoder;
    public string ActualEncoderText => EncoderStatusFormatter.Format(_actualEncoder, LocalizationService.Instance);
    private CaptureSelection? _actualCapture;
    public string ActualCaptureText => CaptureStatusFormatter.Format(_actualCapture, LocalizationService.Instance);
    public bool IsLinuxTestBuild => OperatingSystem.IsLinux();
    public bool ShowCaptureStatus => OperatingSystem.IsWindows() || OperatingSystem.IsLinux() ||
        (OperatingSystem.IsMacOS() && _nativeCaptureEnabled);
    private void SetActualCapture(CaptureSelection? value)
    {
        var previousBounds = MonitorCaptureBounds;
        _actualCapture = value;
        if (previousBounds != MonitorCaptureBounds) OnPropertyChanged(nameof(MonitorCaptureBounds));
        OnPropertyChanged(nameof(ActualCaptureText));
    }

    internal void ApplyEncoderTelemetry(RecorderTelemetry telemetry)
    {
        // A late response from the previous session must not repopulate a new start.
        if (IsPreparing && !IsRecording && !IsPaused) return;
        SetActualEncoder(telemetry.State is RecordingState.Recording or RecordingState.Paused &&
            !string.IsNullOrEmpty(telemetry.SessionId) ? telemetry.EncoderSelection : null);
        SetActualCapture(telemetry.State is RecordingState.Recording or RecordingState.Paused &&
            !string.IsNullOrEmpty(telemetry.SessionId) ? telemetry.CaptureSelection : null);
    }

    private void SetActualEncoder(EncoderSelection? value)
    {
        if (_actualEncoder == value) return;
        _actualEncoder = value;
        OnPropertyChanged(nameof(ActualEncoderText));
    }
    public ObservableCollection<EncoderOption> AvailableEncoders { get; } = new();

    [ObservableProperty]
    private EncoderOption? _selectedEncoder;

    public record CursorEffectOption(CursorEffectMode Mode, string DisplayName);
    public ObservableCollection<CursorEffectOption> AvailableCursorEffects { get; } = new();

    [ObservableProperty]
    private CursorEffectOption? _selectedCursorEffect;

    public ObservableCollection<MonitorDisplayOption> AvailableMonitors { get; } = new();

    [ObservableProperty]
    private MonitorDisplayOption? _selectedMonitor;

    public ObservableCollection<AudioDeviceOption> AvailableMicrophones { get; } = new();

    [ObservableProperty]
    private AudioDeviceOption? _selectedMicrophone;

    [ObservableProperty]
    private bool _recordSystemAudio = true;

    [ObservableProperty]
    private bool _recordMicrophone = false;

    [ObservableProperty]
    private string _outputDirectory;

    [ObservableProperty]
    private string? _lastOutputFilePath;

    [ObservableProperty]
    private int _recoverableSessionCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpenScreenAnnotations))]
    private bool _isRecovering;

    [ObservableProperty]
    private bool _isProjectWorkspaceOpen;
    public List<string> RecentProjectPaths { get; private set; } = [];
    [ObservableProperty] private string _nextProjectName = "";

    partial void OnIsProjectWorkspaceOpenChanged(bool value)
    {
        foreach (var name in new[] { nameof(CanStartRecording), nameof(CanStopRecording), nameof(CanPauseOrResume), nameof(CanRecoverSessions),
            nameof(CanManageRecordingProject), nameof(CanExportRecordingContent), nameof(CanChangeProjectExportPolicy) })
            OnPropertyChanged(name);
    }

    public bool CanStartRecording => !IsSelectingLinuxSource && (!UsesLinuxPortal || LinuxPortalSelection is not null) && !IsProjectWorkspaceOpen && (_content?.CanStartNew ?? true) && CanStartRecordingForState(
        IsRecording,
        IsPaused,
        IsPreparing,
        IsRecovering);
    public bool CanStopRecording => !IsProjectWorkspaceOpen && (_startupStatusUnconfirmed || (_content?.CanStop ?? true)) && (IsRecording || IsPaused) && !IsPreparing;
    public bool CanPauseOrResume => !_sending && !IsProjectWorkspaceOpen && (_content is null || _content.CanPause || _content.CanResume) && (IsRecording || IsPaused) && !IsPreparing && !_startupStatusUnconfirmed;
    public bool CanRecoverSessions => !IsProjectWorkspaceOpen && CanRecoverSessionsForState(
        IsRecording,
        IsPaused,
        IsPreparing,
        IsRecovering);
    public bool CanEditRecordingSettings => !IsSelectingLinuxSource && CanEditRecordingSettingsForState(
        IsRecording,
        IsPaused,
        IsPreparing,
        IsRecovering);
    public bool CanEditPausedSettings => CanEditPausedSettingsForState(
        IsRecording,
        IsPaused,
        IsPreparing,
        IsRecovering);
    public bool CanSelectMonitor => CanEditRecordingSettings && IsMonitorSelected;
    public IReadOnlyList<MonitorInfo> GetCurrentMonitors() => _displayService.GetMonitors();
    public bool CanConfigureCustomRegion => CanEditRecordingSettings && IsCustomRegion;
    public bool CanSelectMicrophone => CanEditPausedSettings && RecordMicrophone;
    public bool SupportsSystemAudio => OperatingSystem.IsLinux() || SupportsSystemAudioOnPlatform(
        OperatingSystem.IsWindows(),
        OperatingSystem.IsMacOS(),
        Environment.OSVersion.Version,
        AppContext.BaseDirectory);
    public bool CanRecordSystemAudio =>
        SupportsSystemAudio && CanEditPausedSettings;
    public string SystemAudioLabel => Strings[
        SupportsSystemAudio ? "AudioSystem" : "AudioSystemUnsupportedMac"];
    public string DisplayVersion => ProductInfo.DisplayVersion;
    public string VersionLabelText => Strings.GetFormatted("VersionLabel", ProductInfo.PackageDisplayVersion);
    public string VersionAndAboutText => Strings.GetFormatted("VersionAndAbout", DisplayVersion);

    internal static bool SupportsSystemAudioOnPlatform(
        bool isWindows,
        bool isMacOS,
        Version osVersion,
        string baseDirectory) =>
        isWindows ||
        (isMacOS && MacOsSystemAudioSupport.IsSupported(
            osVersion,
            baseDirectory));

    internal static bool CanStartRecordingForState(
        bool isRecording,
        bool isPaused,
        bool isPreparing,
        bool isRecovering) =>
        !isRecording && !isPaused && !isPreparing && !isRecovering;

    internal static bool ShouldBlockApplicationClose(
        bool isRecording,
        bool isPaused,
        bool isPreparing) =>
        isRecording || isPaused || isPreparing;

    internal static (bool IsRecording, bool IsPaused) ResolveStateAfterStopResponse(
        bool stopSucceeded,
        bool wasRecording,
        bool wasPaused) =>
        stopSucceeded
            ? (false, false)
            : (wasRecording, wasPaused);

    public bool IsApplicationCloseBlocked => ShouldBlockApplicationClose(
        IsRecording,
        IsPaused,
        IsPreparing) && !_forceQuitAuthorized;

    public bool CanForceQuitUnconfirmed =>
        ((_startupStatusUnconfirmed && _unconfirmedStopFailed) ||
         (_content?.Workspace.StatusUnconfirmed == true && _telemetryFailures >= 6)) && !_forceQuitAuthorized;

    internal void MarkUnconfirmedStopFailure()
    {
        if (!_startupStatusUnconfirmed) return;
        _unconfirmedStopFailed = true;
        OnPropertyChanged(nameof(CanForceQuitUnconfirmed));
    }

    internal bool TryAuthorizeForceQuit()
    {
        if (!CanForceQuitUnconfirmed) return false;
        _forceQuitAuthorized = true;
        OnPropertyChanged(nameof(CanForceQuitUnconfirmed));
        OnPropertyChanged(nameof(IsApplicationCloseBlocked));
        return true;
    }

    private void ClearUnconfirmedStartup()
    {
        _startupStatusUnconfirmed = false;
        MonitorAlert = null;
        _unconfirmedStopFailed = false;
        OnPropertyChanged(nameof(CanForceQuitUnconfirmed));
        OnPropertyChanged(nameof(CanPauseOrResume));
    }

    internal static bool CanEditRecordingSettingsForState(
        bool isRecording,
        bool isPaused,
        bool isPreparing,
        bool isRecovering = false) =>
        !isRecording && !isPaused && !isPreparing && !isRecovering;

    internal static bool CanEditPausedSettingsForState(
        bool isRecording,
        bool isPaused,
        bool isPreparing,
        bool isRecovering = false) =>
        !isRecording && !isPreparing && !isRecovering;

    internal static bool CanRecoverSessionsForState(
        bool isRecording,
        bool isPaused,
        bool isPreparing,
        bool isRecovering) =>
        !isRecording && !isPaused && !isPreparing && !isRecovering;

    internal static RecoveryOutcome ResolveRecoveryOutcome(
        int recoveredCount,
        int partialCount,
        int failedCount) =>
        (recoveredCount, partialCount, failedCount) switch
        {
            (0, 0, 0) => RecoveryOutcome.NoRecoverable,
            (> 0, 0, 0) => RecoveryOutcome.Success,
            (_, > 0, _) => RecoveryOutcome.PartialSuccess,
            (> 0, 0, > 0) => RecoveryOutcome.PartialSuccess,
            _ => RecoveryOutcome.Failed
        };

    public string TimerForeground => IsPaused ? "#F59E0B" : (IsRecording ? "#34D399" : "#475569");

    public string StatusBadgeColor => IsPaused || LiveNeedsCheck || LiveVideoOnly ? "#F59E0B" : (IsRecording ? "#10B981" : "#64748B");
    public string StatusBadgeBoxShadow => IsPaused || LiveNeedsCheck || LiveVideoOnly ? "0 0 8 #F59E0B" : (IsRecording ? "0 0 8 #10B981" : "0 0 0 #00000000");
    public string StatusBadgeTextColor => IsPaused || LiveNeedsCheck || LiveVideoOnly ? "#FBBF24" : (IsRecording ? "#34D399" : "#94A3B8");
    public string StatusBadgeText => IsPaused ? Strings["StatusPaused"] :
        LiveNeedsCheck ? Strings["LiveChecking"] : LiveVideoOnly ? Strings["LiveVideoOnly"] :
        Strings[IsRecording ? "StatusRecording" : "StatusIdle"];

    public static string FormatHotkey(uint modifiers, string key)
    {
        var parts = new List<string>();
        if ((modifiers & 2) != 0) parts.Add("Ctrl");
        if ((modifiers & 1) != 0) parts.Add("Alt");
        if ((modifiers & 4) != 0) parts.Add("Shift");
        if (!string.IsNullOrWhiteSpace(key))
        {
            parts.Add(key);
        }
        return parts.Count > 0 ? string.Join(" + ", parts) : key;
    }

    internal static AudioSourceType ResolveAudioSource(
        bool supportsSystemAudio,
        bool recordSystemAudio,
        bool recordMicrophone)
    {
        return (supportsSystemAudio && recordSystemAudio, recordMicrophone) switch
        {
            (true, true) => AudioSourceType.SystemAndMicrophone,
            (true, false) => AudioSourceType.SystemOnly,
            (false, true) => AudioSourceType.MicrophoneOnly,
            _ => AudioSourceType.None
        };
    }

    public string StartStopHotkeyText => FormatHotkey(_startStopHotkeyModifiers, _startStopHotkeyKey);
    public string PauseResumeHotkeyText => FormatHotkey(_pauseResumeHotkeyModifiers, _pauseResumeHotkeyKey);

    public string StartRecordingTooltipText => Strings.GetFormatted("TooltipStartFormat", StartStopHotkeyText);
    public string StopRecordingTooltipText => Strings.GetFormatted("TooltipStopFormat", StartStopHotkeyText);

    public string PauseResumeButtonText => IsPaused ? Strings["ResumeRecording"] : Strings["PauseRecording"];
    public string PauseResumeTooltipText => IsPaused
        ? Strings.GetFormatted("TooltipResumeFormat", PauseResumeHotkeyText)
        : Strings.GetFormatted("TooltipPauseFormat", PauseResumeHotkeyText);

    public void RefreshHotkeyTooltips()
    {
        OnPropertyChanged(nameof(StartStopHotkeyText));
        OnPropertyChanged(nameof(PauseResumeHotkeyText));
        OnPropertyChanged(nameof(StartRecordingTooltipText));
        OnPropertyChanged(nameof(StopRecordingTooltipText));
        OnPropertyChanged(nameof(PauseResumeTooltipText));
        OnPropertyChanged(nameof(PauseResumeButtonText));
    }

    public bool MatchesStartStopHotkey(Avalonia.Input.Key key, Avalonia.Input.KeyModifiers modifiers)
    {
        return MatchesHotkey(key, modifiers, _startStopHotkeyModifiers, _startStopHotkeyKey);
    }

    public bool MatchesPauseResumeHotkey(Avalonia.Input.Key key, Avalonia.Input.KeyModifiers modifiers)
    {
        return MatchesHotkey(key, modifiers, _pauseResumeHotkeyModifiers, _pauseResumeHotkeyKey);
    }

    private static bool MatchesHotkey(Avalonia.Input.Key key, Avalonia.Input.KeyModifiers modifiers, uint expectedModifiers, string expectedKey)
    {
        if (string.IsNullOrWhiteSpace(expectedKey)) return false;

        if (!key.ToString().Equals(expectedKey, StringComparison.OrdinalIgnoreCase))
            return false;

        bool expectedCtrl = (expectedModifiers & 2) != 0;
        bool expectedAlt = (expectedModifiers & 1) != 0;
        bool expectedShift = (expectedModifiers & 4) != 0;

        bool actualCtrl = (modifiers & Avalonia.Input.KeyModifiers.Control) != 0;
        bool actualAlt = (modifiers & Avalonia.Input.KeyModifiers.Alt) != 0;
        bool actualShift = (modifiers & Avalonia.Input.KeyModifiers.Shift) != 0;

        return expectedCtrl == actualCtrl && expectedAlt == actualAlt && expectedShift == actualShift;
    }

    public string CustomRegionDisplayText => Strings.GetFormatted("RegionSizeFormat", RegionWidth, RegionHeight, RegionX, RegionY);

    public string CurrentTargetSummary
    {
        get
        {
            if (IsCustomRegion) return Strings.GetFormatted("TargetCustomRegion", RegionWidth, RegionHeight, RegionX, RegionY);
            return Strings.GetFormatted("TargetMonitor", SelectedMonitor?.DisplayName ?? "1");
        }
    }

    partial void OnIsRecordingChanged(bool value)
    {
        _recordingMicId = value && RecordMicrophone ? SelectedMicrophone?.Id : null;
        ResetLiveAudio();
        ResetMicrophoneSilenceReminder();
        OnPropertyChanged(nameof(CanOpenContentEditor));
        OnPropertyChanged(nameof(CanStartRecording));
        OnPropertyChanged(nameof(CanStopRecording));
        OnPropertyChanged(nameof(CanPauseOrResume));
        OnPropertyChanged(nameof(CanRecoverSessions));
        RecoverSessionsCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanEditRecordingSettings));
        OnPropertyChanged(nameof(CanEditPausedSettings));
        OnPropertyChanged(nameof(CanSelectMonitor));
        OnPropertyChanged(nameof(CanConfigureCustomRegion));
        OnPropertyChanged(nameof(CanSelectMicrophone));
        OnPropertyChanged(nameof(CanRecordSystemAudio));
        OnPropertyChanged(nameof(TimerForeground));
        OnPropertyChanged(nameof(StatusBadgeColor));
        OnPropertyChanged(nameof(StatusBadgeBoxShadow));
        OnPropertyChanged(nameof(StatusBadgeTextColor));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(PauseResumeButtonText));
        OnPropertyChanged(nameof(PauseResumeTooltipText));
    }

    partial void OnIsPausedChanged(bool value)
    {
        ResetMicrophoneSilenceReminder();
        NotifyMonitorMeters();
        OnPropertyChanged(nameof(CanOpenContentEditor));
        OnPropertyChanged(nameof(CanStartRecording));
        OnPropertyChanged(nameof(CanStopRecording));
        OnPropertyChanged(nameof(CanPauseOrResume));
        OnPropertyChanged(nameof(CanRecoverSessions));
        RecoverSessionsCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanEditRecordingSettings));
        OnPropertyChanged(nameof(CanEditPausedSettings));
        OnPropertyChanged(nameof(CanSelectMonitor));
        OnPropertyChanged(nameof(CanConfigureCustomRegion));
        OnPropertyChanged(nameof(CanSelectMicrophone));
        OnPropertyChanged(nameof(CanRecordSystemAudio));
        OnPropertyChanged(nameof(TimerForeground));
        OnPropertyChanged(nameof(StatusBadgeColor));
        OnPropertyChanged(nameof(StatusBadgeBoxShadow));
        OnPropertyChanged(nameof(StatusBadgeTextColor));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(PauseResumeButtonText));
        OnPropertyChanged(nameof(PauseResumeTooltipText));
    }

    partial void OnIsPreparingChanged(bool value)
    {
        NotifyLiveAudio();
        OnPropertyChanged(nameof(CanOpenContentEditor));
        if (value && !IsRecording && !IsPaused) { SetActualEncoder(null); SetActualCapture(null); }
        OnPropertyChanged(nameof(CanStartRecording));
        OnPropertyChanged(nameof(CanStopRecording));
        OnPropertyChanged(nameof(CanPauseOrResume));
        OnPropertyChanged(nameof(CanRecoverSessions));
        RecoverSessionsCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanEditRecordingSettings));
        OnPropertyChanged(nameof(CanEditPausedSettings));
        OnPropertyChanged(nameof(CanSelectMonitor));
        OnPropertyChanged(nameof(CanConfigureCustomRegion));
        OnPropertyChanged(nameof(CanSelectMicrophone));
        OnPropertyChanged(nameof(CanRecordSystemAudio));
        OnPropertyChanged(nameof(StatusBadgeColor));
        OnPropertyChanged(nameof(StatusBadgeBoxShadow));
        OnPropertyChanged(nameof(StatusBadgeTextColor));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(PauseResumeButtonText));
        OnPropertyChanged(nameof(PauseResumeTooltipText));
    }

    partial void OnIsRecoveringChanged(bool value)
    {
        OnPropertyChanged(nameof(CanStartRecording));
        OnPropertyChanged(nameof(CanEditRecordingSettings));
        OnPropertyChanged(nameof(CanEditPausedSettings));
        OnPropertyChanged(nameof(CanSelectMonitor));
        OnPropertyChanged(nameof(CanConfigureCustomRegion));
        OnPropertyChanged(nameof(CanSelectMicrophone));
        OnPropertyChanged(nameof(CanRecordSystemAudio));
        OnPropertyChanged(nameof(CanRecoverSessions));
        RecoverSessionsCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsMonitorSelectedChanged(bool value)
    {
        if (value)
        {
            IsCustomRegion = false;
        }
        OnPropertyChanged(nameof(CanSelectMonitor));
        OnPropertyChanged(nameof(CurrentTargetSummary));
    }

    partial void OnIsCustomRegionChanged(bool value)
    {
        if (value)
        {
            IsMonitorSelected = false;
        }
        OnPropertyChanged(nameof(CanConfigureCustomRegion));
        OnPropertyChanged(nameof(CurrentTargetSummary));
    }

    partial void OnSelectedMonitorChanged(MonitorDisplayOption? value)
    {
        OnPropertyChanged(nameof(CurrentTargetSummary));
        PersistUserSettings();
    }

    partial void OnRegionWidthChanged(int value) => OnCustomRegionChanged();
    partial void OnRegionHeightChanged(int value) => OnCustomRegionChanged();
    partial void OnRegionXChanged(int value) => OnCustomRegionChanged();
    partial void OnRegionYChanged(int value) => OnCustomRegionChanged();

    private void OnCustomRegionChanged()
    {
        OnPropertyChanged(nameof(CurrentTargetSummary));
        OnPropertyChanged(nameof(CustomRegionDisplayText));
        PersistUserSettings();
    }

    partial void OnSelectedFpsChanged(int value)
    {
        if(OperatingSystem.IsLinux()&&ScreenRecorder.Platform.Linux.LinuxRecordingLimits.NormalizeFps(value) is var supported&&supported!=value)
        {SelectedFps=supported;return;}
        PersistUserSettings();
    }
    partial void OnSelectedEncoderChanged(EncoderOption? value) => PersistUserSettings();
    partial void OnSelectedCursorEffectChanged(CursorEffectOption? value)
    {
        OnPropertyChanged(nameof(ShowPresentationPointerOptions));
        PersistUserSettings();
    }
    partial void OnMinimizeOnRecordChanged(bool value) => PersistUserSettings();

    partial void OnRecordSystemAudioChanged(bool value)
    {
        OnPropertyChanged(nameof(NoSelectedAudio));
        OnPropertyChanged(nameof(CanSwitchSources));
        PersistUserSettings();
        if (IsPaused) SetMeterStatesForPausedSelection();
    }

    partial void OnRecordMicrophoneChanged(bool value)
    {
        OnPropertyChanged(nameof(NoSelectedAudio));
        OnPropertyChanged(nameof(CanSwitchSources));
        OnPropertyChanged(nameof(ShowMicRetry));
        OnPropertyChanged(nameof(CanRetryMicrophone));
        ResetMicrophoneSilenceReminder();
        OnPropertyChanged(nameof(CanSelectMicrophone));
        PersistUserSettings();
        if (IsPaused) SetMeterStatesForPausedSelection();
    }

    partial void OnSelectedMicrophoneChanged(AudioDeviceOption? value)
    {
        OnPropertyChanged(nameof(CanSwitchSources));
        OnPropertyChanged(nameof(ShowMicRetry));
        OnPropertyChanged(nameof(CanRetryMicrophone));
        ResetMicrophoneSilenceReminder();
        PersistUserSettings();
    }

    private int _systemAudioVolumePercent = 100, _microphoneVolumePercent = 100;

    public RecordingConfiguration BuildProjectConfiguration() => ApplyRuntimeSettings(new RecordingConfiguration
    {
        ProjectName = NextProjectName,
        InterfaceLanguage = Strings.CurrentLanguage,
        WindowsCaptureMode = OperatingSystem.IsWindows() ? _windowsCaptureMode : WindowsCaptureMode.CompatibleGdi,
        NativeCaptureEnabled = !OperatingSystem.IsWindows() && _nativeCaptureEnabled,
        EditablePointerEnabled = false,
        Fps = SelectedFps,
        EncoderType = SelectedEncoder?.Type ?? HardwareEncoderType.Auto,
        CursorEffect = SelectedCursorEffect?.Mode ?? CursorEffectMode.Default,
        PresentationPointer = CurrentPresentationPointer,
        OutputDirectory = OutputDirectory,
        CaptureSource = IsCustomRegion ? CaptureSourceType.CustomRegion : CaptureSourceType.Monitor,
        MonitorIndex = SelectedMonitor?.Index ?? 0,
        ExpectedPortalSourceId = LinuxPortalSelection?.SourceId,
        Region = new CaptureRegion(RegionX, RegionY, RegionWidth, RegionHeight),
        MicrophoneDeviceId = RecordMicrophone ? SelectedMicrophone?.Id : null,
        SystemAudioVolumePercent = _systemAudioVolumePercent,
        MicrophoneVolumePercent = _microphoneVolumePercent,
        AudioSource = ResolveAudioSource(SupportsSystemAudio, RecordSystemAudio, RecordMicrophone)
    }, _videoQualityPreset, _deleteWorkingFileAfterRemux, _diskWarningThresholdGb, _diskCriticalThresholdMb);

    public async Task<ScreenRecorder.UI.Projects.ProjectWorkspaceViewModel> PrepareProjectWorkspaceAsync()
    {
        if (_content is not null)
        {
            if (!_content.CanOpenEditor || IsRecovering || IsPreparing) throw new InvalidOperationException(Strings["ProjectFinishBeforeClose"]);
            await _ensureContentRecorder!();
            // A hotkey may start/resume capture while the connection is being established.
            if (!_content.CanOpenEditor || IsRecovering || IsPreparing) throw new InvalidOperationException(Strings["ProjectFinishBeforeClose"]);
            IsProjectWorkspaceOpen = true;
            return _content.Workspace;
        }
        if (IsProjectWorkspaceOpen || !CanStartRecording) throw new InvalidOperationException(Strings["ProjectFinishBeforeClose"]);
        await EnsureRecorderProcessAsync();
        var workspace = new ScreenRecorder.UI.Projects.ProjectWorkspaceViewModel(new ScreenRecorder.UI.Projects.ProjectClient(
            (command, request, ct) => _ipcClient.SendCommandAsync(command, request, timeoutMs: 45000, cancellationToken: ct),
            (request, ct) => _ipcClient.SendProjectFrameAsync(request, ct)));
        IsProjectWorkspaceOpen = true;
        workspace.LoadWebPlayerLanguages = async () => (await _settingsService.LoadSettingsAsync()).WebPlayerLanguages;
        workspace.StateChanged += (_, _) => {
            IsPreparing = workspace.IsBusy || workspace.StatusUnconfirmed;
            IsRecording = workspace.State.Mode == ScreenRecorder.Core.Projects.ProjectMode.Recording;
            IsPaused = workspace.State.Mode is ScreenRecorder.Core.Projects.ProjectMode.Paused or ScreenRecorder.Core.Projects.ProjectMode.SaveFailed;
            if (IsRecording) _telemetryTimer.Start();
            else _telemetryTimer.Stop();
            if (workspace.State.ProjectId is not null && workspace.State.Directory is not null)
            {
                var path = Path.Combine(workspace.State.Directory, "project.opencam");
                if (!RecentProjectPaths.Contains(path))
                {
                    RecentProjectPaths.Insert(0, path);
                    RecentProjectPaths = RecentProjectPaths.Take(20).ToList();
                    PersistUserSettings();
                }
            }
        };
        return workspace;
    }

    public bool CheckProjectScreenPermission()
    {
        if (_macOsScreenCapturePermissionService is not null && !_macOsScreenCapturePermissionService.HasPermission() &&
            !_macOsScreenCapturePermissionService.RequestPermission())
        { StatusMessage = Strings["StatusScreenPermissionRequired"]; return false; }
        return true;
    }

    private RecordingConfiguration BuildPausedConfiguration() =>
        new()
        {
            AudioSource = ResolveAudioSource(
                SupportsSystemAudio,
                RecordSystemAudio,
                RecordMicrophone),
            MicrophoneDeviceId = RecordMicrophone ? SelectedMicrophone?.Id : null,
            SystemAudioDeviceId = null,
            SystemAudioVolumePercent = _systemAudioVolumePercent,
            MicrophoneVolumePercent = _microphoneVolumePercent,
            CursorEffect = SelectedCursorEffect?.Mode ?? CursorEffectMode.Default,
            PresentationPointer = CurrentPresentationPointer
        };

    public static RecordingConfiguration ApplyRuntimeSettings(
        RecordingConfiguration config,
        string videoQualityPreset,
        bool deleteWorkingFileAfterRemux,
        double diskWarningThresholdGb,
        double diskCriticalThresholdMb)
    {
        ArgumentNullException.ThrowIfNull(config);

        config.VideoQualityPreset = videoQualityPreset;
        config.DeleteWorkingFileAfterSuccessfulRemux = deleteWorkingFileAfterRemux;
        config.DiskWarningThresholdBytes = ConvertThresholdToBytes(
            diskWarningThresholdGb,
            1024d * 1024d * 1024d,
            RecordingConfiguration.DefaultDiskWarningThresholdBytes);
        config.DiskCriticalThresholdBytes = ConvertThresholdToBytes(
            diskCriticalThresholdMb,
            1024d * 1024d,
            RecordingConfiguration.DefaultDiskCriticalThresholdBytes);
        config.NormalizeDiskGuardThresholds();
        return config;
    }

    public static bool IsDiskSpaceWarning(
        RecordingState state,
        long availableBytes,
        long warningThresholdBytes) =>
        state is RecordingState.Recording or RecordingState.Paused &&
        availableBytes >= 0 &&
        warningThresholdBytes > 0 &&
        availableBytes <= warningThresholdBytes;

    internal static string? MonitorHealthWarningKey(string status)
    {
        if (MatchesFormattedStatus(status, "StatusDiskSpaceWarning")) return "StatusDiskSpaceWarning";
        return MatchesFormattedStatus(status, "StatusRecorderHealthWarning") ? status : null;
    }

    internal static string ResolveRecorderHealthStatus(
        RecorderTelemetry telemetry,
        string currentStatus)
    {
        if (MatchesFormattedStatus(currentStatus, "StatusDiskSpaceWarning"))
        {
            return currentStatus;
        }

        var hasConfirmedFailure = telemetry.IsVideoCaptureHealthy == false ||
                                  telemetry.IsSystemAudioHealthy == false ||
                                  telemetry.IsMicrophoneHealthy == false ||
                                  telemetry.IsEncoderHealthy == false;
        if (hasConfirmedFailure && !string.IsNullOrWhiteSpace(telemetry.HealthWarning))
        {
            var strings = LanguageManager.Instance;
            var message = telemetry.HealthWarning switch
            {
                RecorderTelemetry.AudioDeviceLostWarning => strings["MonitorDeviceLost"],
                RecorderTelemetry.AudioSamplesMissingWarning => strings[(telemetry.IsMicrophoneHealthy, telemetry.IsSystemAudioHealthy) switch
                {
                    (false, not false) => "MonitorMicrophoneMissing",
                    (not false, false) => "MonitorSystemMissing",
                    _ => "MonitorAudioMissing"
                }],
                _ => telemetry.HealthWarning
            };
            return strings.GetFormatted("StatusRecorderHealthWarning", message);
        }

        if (telemetry.IsCursorEffectHealthy == false && telemetry.State == RecordingState.Recording)
            return LanguageManager.Instance["StatusCursorEffectUnavailable"];

        if (MatchesFormattedStatus(currentStatus, "StatusRecorderHealthWarning") ||
            MatchesFormattedStatus(currentStatus, "StatusCursorEffectUnavailable"))
        {
            return telemetry.State == RecordingState.Paused
                ? LanguageManager.Instance["StatusPausedMsg"]
                : LanguageManager.Instance["StatusRecordingActive"];
        }

        return currentStatus;
    }

    internal static string ResolveTerminalTelemetryStatus(
        RecorderTelemetry telemetry,
        string currentStatus)
    {
        if (telemetry.State is not (RecordingState.Failed or RecordingState.Interrupted))
        {
            return currentStatus;
        }

        var reason = !string.IsNullOrWhiteSpace(telemetry.HealthWarning)
            ? telemetry.HealthWarning
            : telemetry.LastError;
        return string.IsNullOrWhiteSpace(reason)
            ? currentStatus
            : LanguageManager.Instance.GetFormatted(
                "StatusRecorderStoppedUnexpectedly",
                reason);
    }

    internal void SetIpcClientForTesting(NamedPipeIpcClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _ipcClient = client;
    }

    private static bool MatchesFormattedStatus(string value, string resourceKey)
    {
        var template = LanguageManager.Instance[resourceKey];
        var placeholder = template.IndexOf('{');
        var prefix = placeholder >= 0 ? template[..placeholder] : template;
        return prefix.Length > 0 && value.StartsWith(prefix, StringComparison.Ordinal);
    }

    private static long ConvertThresholdToBytes(
        double value,
        double multiplier,
        long fallback)
    {
        if (!double.IsFinite(value) || value <= 0 || value > long.MaxValue / multiplier)
        {
            return fallback;
        }

        return (long)Math.Round(value * multiplier, MidpointRounding.AwayFromZero);
    }

    public MainViewModel(bool forScreenshot = false)
    {
        _forScreenshot = forScreenshot;
        _storageService = new StorageService();
        _outputDirectory = forScreenshot
            ? Path.Combine(OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(),
                "OpenCam-Preview", "Recordings")
            : _storageService.GetDefaultRecordingsPath();
        _settingsService = forScreenshot
            ? new SettingsService(Path.Combine(Path.GetTempPath(), "OpenCam-Preview",
                $"settings-{Environment.ProcessId}.json"))
            : new SettingsService();
        
        IFFmpegPlatformProvider ffmpegPlatformProvider = OperatingSystem.IsWindows() ? new ScreenRecorder.Platform.Windows.WindowsFFmpegProvider()
            : OperatingSystem.IsLinux() ? new ScreenRecorder.Platform.Linux.LinuxFFmpegProvider() : new ScreenRecorder.Platform.macOS.MacOsFFmpegProvider();

        _encoderDetector = OperatingSystem.IsLinux()
            ? new ScreenRecorder.Platform.Linux.LinuxEncoderSelectionService()
            : new FFmpegEncoderDetector(ffmpegPlatformProvider);
        _displayService = OperatingSystem.IsWindows() ? new ScreenRecorder.Platform.Windows.Display.WindowsDisplayService()
            : OperatingSystem.IsLinux() ? new ScreenRecorder.Platform.Linux.LinuxDesktopCatalog() : new ScreenRecorder.Platform.macOS.MacOsDisplayService();
        _audioDeviceService = OperatingSystem.IsWindows() ? new ScreenRecorder.Platform.Windows.Audio.WindowsAudioDeviceService()
            : OperatingSystem.IsLinux() ? new ScreenRecorder.Platform.Linux.LinuxDesktopCatalog() : new ScreenRecorder.Platform.macOS.MacOsAudioDeviceService();
        _macOsScreenCapturePermissionService = OperatingSystem.IsMacOS()
            ? new MacOsScreenCapturePermissionService()
            : null;

        _ipcClient = new NamedPipeIpcClient(NamedPipeConstants.PipeBaseName, AuthenticatedIpc.CreateKey());

        // 注入 Recovery 服務
        _recoveryService = new RecordingRecoveryService(
            new JsonRecordingSessionStore(),
            new StreamCopyRemuxer(),
            new MediaFileProbe(),
            _storageService);

        _telemetryTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _telemetryTimer.Tick += OnTelemetryTimerTick;
        _audioMeterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _audioMeterTimer.Tick += OnAudioMeterTimerTick;

        // Both supported platforms share the record-first project/export lifecycle.
        // Capture engines, audio selection and cursor policy remain platform-owned.
        if (!forScreenshot && (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() || OperatingSystem.IsLinux()))
            ConfigureRecordingContent(new ScreenRecorder.UI.Projects.ProjectClient(
                (command, request, ct) => _ipcClient.SendCommandAsync(command, request, timeoutMs: 45000, cancellationToken: ct),
                (request, ct) => _ipcClient.SendProjectFrameAsync(request, ct)), CheckProjectScreenPermission, EnsureRecorderProcessAsync);

        // 動態偵測所有實體顯示器
        Strings.PropertyChanged += OnLanguageChanged;

        // 動態偵測所有音訊輸入裝置
        LoadMonitors();

        // 非同步掃描未完成之錄影
        LoadMicrophones();

        // 非同步掃描未完成之錄影
        LoadCursorEffects(CursorEffectMode.Default);
        RefreshTeachingPointerOptions(TeachingPointerOptions.Default);

        // 非同步掃描未完成之錄影
        AvailableEncoders.Clear();
        if (!OperatingSystem.IsLinux())
            AvailableEncoders.Add(new EncoderOption(HardwareEncoderType.Auto, Strings["EncoderAuto"]));
        AvailableEncoders.Add(new EncoderOption(HardwareEncoderType.SoftwareCpu, Strings["EncoderCpu"]));
        SelectedEncoder = AvailableEncoders[0];

        // 載入使用者持久化設定 (包含介面語系、FPS、音訊、儲存位置與快捷鍵)
        if (forScreenshot)
        {
            // Documentation captures must not read or overwrite personal
            // preferences, output paths, or unfinished recording sessions.
            RecordSystemAudio = false;
            _isLoadingSettings = false;
        }
        // 非同步掃描未完成之錄影
        if (!forScreenshot) _ = CheckRecoverableSessionsAsync();

        // 立即探測目標存放磁碟之剩餘空間 (更新介面顯示 -- GB)
        UpdateDiskSpaceRemaining();

        // Native desktop shortcuts; XWayland does not imply global Wayland input.
        if (!forScreenshot && (OperatingSystem.IsWindows() || (OperatingSystem.IsMacOS() || ScreenRecorder.Platform.Linux.LinuxX11InputPolicy.IsX11) &&
            Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime))
        {
            try
            {
                _globalHotkeyService = OperatingSystem.IsWindows() ? new WindowsGlobalHotkeyService() :
                    OperatingSystem.IsMacOS() ? new MacOsGlobalHotkeyService() : new ScreenRecorder.Platform.Linux.LinuxX11HotkeyService();
                if(_globalHotkeyService is ScreenRecorder.Platform.Linux.LinuxX11HotkeyService linuxHotkeys)
                    linuxHotkeys.Unavailable+=(_,_)=>Avalonia.Threading.Dispatcher.UIThread.Post(InvalidateHotkeyRegistrations);
                _globalHotkeyService.HotkeyTriggered += async (s, hotkeyId) =>
                {
                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        if (hotkeyId == 9001) // 開始 / 停止
                        {
                            if (CanStartRecording)
                            {
                                await StartRecordingAsync();
                            }
                            else if ((IsRecording || IsPaused) && !IsPreparing)
                            {
                                await StopRecordingAsync();
                            }
                        }
                        else if (hotkeyId == 9003) await AddBookmarkAsync();
                        else if (hotkeyId == 9004 && CanOpenScreenAnnotations) RequestScreenAnnotations?.Invoke();
                        else if (hotkeyId is >=9005 and <=9009 && CanOpenScreenAnnotations)
                            RequestAnnotationCommand?.Invoke(hotkeyId switch {9005=>"togglePen",9006=>"pen",9007=>"line",9008=>"rectangle",_=>"ellipse"});
                        else if (hotkeyId == 9002) // 暫停 / 繼續
                        {
                            if ((IsRecording || IsPaused) && !IsPreparing)
                            {
                                await TogglePauseResumeAsync();
                            }
                        }
                    });
                };
                // LoadUserSettings registers the full binding set transactionally.
            }
            catch (Exception ex) { _hotkeyInitializationError = Strings["HotkeyUnavailable"]; Log.Warning(ex, "Global shortcut initialization failed"); }
        }
        // Initialize the service before loading settings, including synchronously completed loads.
        if (!forScreenshot) LoadUserSettings();
    }

    private void OnLanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        // LanguageManager also raises indexer and derived-property notifications.
        // Only the language itself requires rebuilding device choices.
        if (args.PropertyName != nameof(LanguageManager.CurrentLanguage)) return;
        var loading = _isLoadingSettings;
        _isLoadingSettings = true;
        try { RefreshLanguageLabels(); }
        finally { _isLoadingSettings = loading; }
    }

    private void RefreshLanguageLabels()
    {
        OnPropertyChanged(nameof(Strings));
        OnPropertyChanged(nameof(CurrentRecordingProjectName));
        OnPropertyChanged(nameof(CurrentRecordingProjectDetails));
        OnPropertyChanged(nameof(PreparationBadgeText));
        OnPropertyChanged(nameof(CurrentTargetSummary));
        OnPropertyChanged(nameof(CustomRegionDisplayText));
        RefreshHotkeyTooltips();
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(SystemAudioLabel));
        OnPropertyChanged(nameof(SystemAudioMeterStateText));
        OnPropertyChanged(nameof(MicrophoneMeterStateText));
        NotifyMonitorMeters();
        OnPropertyChanged(nameof(VersionLabelText));
        OnPropertyChanged(nameof(VersionAndAboutText));
        OnPropertyChanged(nameof(ActualEncoderText));
        OnPropertyChanged(nameof(ActualCaptureText));
        LoadMonitors();
        RefreshEncoderDisplayNames();
        RefreshCursorEffectDisplayNames();
        RefreshTeachingPointerOptions();
        if (!IsRecording && !IsPreparing)
            StatusMessage = RecoverableSessionCount > 0
                ? Strings.GetFormatted("StatusRecoverableDetected", RecoverableSessionCount)
                : Strings["StatusReady"];
    }

    private async void LoadUserSettings()
    {
        try
        {
            var s = await _settingsService.LoadSettingsAsync();
            _newProjectAutoExport = s.AutoExportRecordingOnStop;
            OnPropertyChanged(nameof(AutoExportRecordingOnStop));
            _webPlayerLanguages = s.WebPlayerLanguages;
            _recordingPreflightMode = s.RecordingPreflightMode;
            RecentProjectPaths = (s.RecentProjectPaths ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().Take(20).ToList();
            SelectedFps = FpsOptions.Contains(s.Fps) ? s.Fps : 20;
            RecordSystemAudio = SupportsSystemAudio && s.RecordSystemAudio;
            RecordMicrophone = s.RecordMicrophone;
            _systemAudioVolumePercent = s.SystemAudioVolumePercent;
            _microphoneVolumePercent = s.MicrophoneVolumePercent;
            MinimizeOnRecord = s.MinimizeOnRecord;
            MonitorBarEnabled = s.MonitorBarEnabled;
            MonitorBarPinned = s.MonitorBarPinned;
            MonitorBarOffset = s.MonitorBarOffset;
            MicrophoneSilenceReminderEnabled = s.MicrophoneSilenceReminderEnabled;
            ApplyAnnotationSettings(s);
            Strings.CurrentLanguage = s.Language;

            _startStopHotkeyModifiers = s.StartStopHotkeyModifiers;
            _startStopHotkeyKey = s.StartStopHotkeyKey;
            _pauseResumeHotkeyModifiers = s.PauseResumeHotkeyModifiers;
            _pauseResumeHotkeyKey = s.PauseResumeHotkeyKey;
            _bookmarkHotkeyModifiers = s.BookmarkHotkeyModifiers;
            _bookmarkHotkeyKey = s.BookmarkHotkeyKey;
            _videoQualityPreset = s.VideoQualityPreset;
            _windowsCaptureMode = RecordingBuildProfile.NativeOnlyTest ? WindowsCaptureMode.Automatic : s.WindowsCaptureMode;
            _nativeCaptureEnabled = NormalizeNativeCapturePreference(s.NativeCaptureEnabled);
            OnPropertyChanged(nameof(ShowCaptureStatus));
            _openFolderOnFinished = s.OpenFolderOnFinished;
            _deleteWorkingFileAfterRemux = s.DeleteWorkingFileAfterSuccessfulRemux;
            _diskWarningThresholdGb = s.DiskWarningThresholdGb;
            _diskCriticalThresholdMb = s.DiskCriticalThresholdMb;

            RegisterHotkeys(s);
            RefreshHotkeyTooltips();

            if (!string.IsNullOrWhiteSpace(s.CustomOutputDirectory) && Directory.Exists(s.CustomOutputDirectory))
            {
                OutputDirectory = s.CustomOutputDirectory;
                UpdateDiskSpaceRemaining(s.CustomOutputDirectory);
            }

            RegionX = s.RegionX;
            RegionY = s.RegionY;
            RegionWidth = s.RegionWidth;
            RegionHeight = s.RegionHeight;

            // The selected monitor is also meaningful for a restored custom region.
            SelectedMonitor = AvailableMonitors.FirstOrDefault(m => m.Index == s.SelectedMonitorIndex)
                ?? SelectedMonitor;

            if (s.CaptureRangeMode == "CustomRegion")
            {
                IsCustomRegion = true;
                IsMonitorSelected = false;
            }
            else if (s.CaptureRangeMode == "Monitor" || s.CaptureRangeMode == "FullScreen") // fallback FullScreen to Monitor
            {
                IsMonitorSelected = true;
                IsCustomRegion = false;
            }

            if (!string.IsNullOrWhiteSpace(s.SelectedMicrophoneId))
            {
                var match = AvailableMicrophones.FirstOrDefault(m => m.Id == s.SelectedMicrophoneId);
                if (match != null) SelectedMicrophone = match;
            }

            await LoadEncodersAsync(s.EncoderType);
            LoadCursorEffects(s.CursorEffect);
            RefreshTeachingPointerOptions(s.PresentationPointer);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "載入使用者設定失敗，將使用預設值");
        }
        finally
        {
            _isLoadingSettings = false;
        }
    }

    private void RefreshCursorEffectDisplayNames()
    {
        var currentMode = SelectedCursorEffect?.Mode ?? CursorEffectMode.Default;
        var previous = _refreshingTeachingPointerOptions;
        _refreshingTeachingPointerOptions = true;
        try
        {
        var updated = new List<CursorEffectOption>();
        foreach (var opt in AvailableCursorEffects)
        {
            string label = opt.Mode switch
            {
                CursorEffectMode.Default => Strings["CursorDefault"],
                CursorEffectMode.HighlightHalo => Strings["CursorHighlight"],
                CursorEffectMode.HaloWithClickRipple => Strings["CursorClickRipple"],
                CursorEffectMode.Hidden => Strings["CursorHidden"],
                CursorEffectMode.PresentationStick => Strings["CursorPresentationStick"],
                _ => opt.DisplayName
            };
            updated.Add(new CursorEffectOption(opt.Mode, label));
        }

        AvailableCursorEffects.Clear();
        foreach (var opt in updated)
        {
            AvailableCursorEffects.Add(opt);
        }
        SelectedCursorEffect = AvailableCursorEffects.FirstOrDefault(e => e.Mode == currentMode) ?? AvailableCursorEffects.FirstOrDefault();
        }
        finally { _refreshingTeachingPointerOptions=previous; }
    }

    private void LoadCursorEffects(CursorEffectMode preferred)
    {
        AvailableCursorEffects.Clear();
        AvailableCursorEffects.Add(new CursorEffectOption(CursorEffectMode.Default, Strings["CursorDefault"]));
        if (OperatingSystem.IsLinux())
        {
            if(ScreenRecorder.Platform.Linux.LinuxX11InputPolicy.IsX11)
                AvailableCursorEffects.Add(new CursorEffectOption(CursorEffectMode.PresentationStick,Strings["CursorPresentationStick"]));
            AvailableCursorEffects.Add(new CursorEffectOption(CursorEffectMode.Hidden, Strings["CursorHidden"]));
            SelectedCursorEffect = AvailableCursorEffects.FirstOrDefault(c => c.Mode == preferred) ?? AvailableCursorEffects[0];
            return;
        }
        AvailableCursorEffects.Add(new CursorEffectOption(CursorEffectMode.PresentationStick, Strings["CursorPresentationStick"]));
        AvailableCursorEffects.Add(new CursorEffectOption(CursorEffectMode.HighlightHalo, Strings["CursorHighlight"]));
        AvailableCursorEffects.Add(new CursorEffectOption(CursorEffectMode.HaloWithClickRipple, Strings["CursorClickRipple"]));
        AvailableCursorEffects.Add(new CursorEffectOption(CursorEffectMode.Hidden, Strings["CursorHidden"]));

        SelectedCursorEffect = AvailableCursorEffects.FirstOrDefault(c => c.Mode == preferred)
                               ?? AvailableCursorEffects.FirstOrDefault();
    }

    private void RefreshEncoderDisplayNames()
    {
        var currentType = SelectedEncoder?.Type ?? HardwareEncoderType.Auto;
        var updated = new List<EncoderOption>();
        foreach (var opt in AvailableEncoders)
        {
            string label = opt.Type switch
            {
                HardwareEncoderType.Auto => Strings["EncoderAuto"],
                HardwareEncoderType.SoftwareCpu => Strings["EncoderCpu"],
                HardwareEncoderType.NvidiaNvenc => Strings["EncoderNvenc"],
                HardwareEncoderType.IntelQsv => Strings["EncoderQsv"],
                HardwareEncoderType.AmdAmf => Strings["EncoderAmf"],
                _ => opt.DisplayName
            };
            updated.Add(new EncoderOption(opt.Type, label));
        }

        if (updated.Count == 0)
        {
            if (!OperatingSystem.IsLinux())
                updated.Add(new EncoderOption(HardwareEncoderType.Auto, Strings["EncoderAuto"]));
            updated.Add(new EncoderOption(HardwareEncoderType.SoftwareCpu, Strings["EncoderCpu"]));
        }

        AvailableEncoders.Clear();
        foreach (var opt in updated)
        {
            AvailableEncoders.Add(opt);
        }
        SelectedEncoder = AvailableEncoders.FirstOrDefault(e => e.Type == currentType) ?? AvailableEncoders.FirstOrDefault();
    }

    private async Task LoadEncodersAsync(HardwareEncoderType preferred)
    {
        try
        {
            var capabilities = await _encoderDetector.DetectAvailableEncodersAsync();
            AvailableEncoders.Clear();
            foreach (var cap in capabilities.Where(c => c.IsAvailable))
            {
                string label = cap.Type switch
                {
                    HardwareEncoderType.Auto => Strings["EncoderAuto"],
                    HardwareEncoderType.SoftwareCpu => Strings["EncoderCpu"],
                    HardwareEncoderType.NvidiaNvenc => Strings["EncoderNvenc"],
                    HardwareEncoderType.IntelQsv => Strings["EncoderQsv"],
                    HardwareEncoderType.AmdAmf => Strings["EncoderAmf"],
                    _ => cap.DisplayName
                };
                AvailableEncoders.Add(new EncoderOption(cap.Type, label));
            }

            SelectedEncoder = AvailableEncoders.FirstOrDefault(e => e.Type == preferred) 
                              ?? AvailableEncoders.FirstOrDefault();
        }
        catch
        {
            AvailableEncoders.Clear();
            if (!OperatingSystem.IsLinux())
                AvailableEncoders.Add(new EncoderOption(HardwareEncoderType.Auto, Strings["EncoderAuto"]));
            AvailableEncoders.Add(new EncoderOption(HardwareEncoderType.SoftwareCpu, Strings["EncoderCpu"]));
            SelectedEncoder = AvailableEncoders.First();
        }
    }

    public void PersistUserSettings()
    {
        if (_isLoadingSettings || _refreshingTeachingPointerOptions || _updatingCapturePreferences) return;
        try
        {
            var rangeMode = "Monitor";
            if (IsCustomRegion) rangeMode = "CustomRegion";

            var settings = new UserSettings
            {
                WebPlayerLanguages = _webPlayerLanguages,
                RecentProjectPaths = RecentProjectPaths.Take(20).ToList(),
                AutoExportRecordingOnStop = _newProjectAutoExport,
                Fps = SelectedFps,
                Language = Strings.CurrentLanguage,
                EncoderType = SelectedEncoder?.Type ?? HardwareEncoderType.Auto,
                CursorEffect = SelectedCursorEffect?.Mode ?? CursorEffectMode.Default,
                PresentationPointer = CurrentPresentationPointer,
                RecordSystemAudio = RecordSystemAudio,
                RecordMicrophone = RecordMicrophone,
                SystemAudioVolumePercent = _systemAudioVolumePercent,
                MicrophoneVolumePercent = _microphoneVolumePercent,
                SelectedMicrophoneId = SelectedMicrophone?.Id,
                CaptureRangeMode = rangeMode,
                SelectedMonitorIndex = SelectedMonitor?.Index ?? 0,
                RegionX = RegionX,
                RegionY = RegionY,
                RegionWidth = RegionWidth,
                RegionHeight = RegionHeight,
                CustomOutputDirectory = OutputDirectory,
                MinimizeOnRecord = MinimizeOnRecord,
                RecordingPreflightMode = _recordingPreflightMode,
                MonitorBarEnabled = MonitorBarEnabled,
                MonitorBarPinned = MonitorBarPinned,
                MonitorBarOffset = MonitorBarOffset,
                MicrophoneSilenceReminderEnabled = MicrophoneSilenceReminderEnabled,
                ScreenAnnotationsEnabled = ScreenAnnotationsEnabled,
                ScreenAnnotationColor = ScreenAnnotationColor,
                ScreenAnnotationWidth = ScreenAnnotationWidth,
                AnnotationShortcuts = _annotationShortcuts,
                StartStopHotkeyModifiers = _startStopHotkeyModifiers,
                StartStopHotkeyKey = _startStopHotkeyKey,
                PauseResumeHotkeyModifiers = _pauseResumeHotkeyModifiers,
                PauseResumeHotkeyKey = _pauseResumeHotkeyKey,
                BookmarkHotkeyModifiers = _bookmarkHotkeyModifiers,
                BookmarkHotkeyKey = _bookmarkHotkeyKey,
                VideoQualityPreset = _videoQualityPreset,
                WindowsCaptureMode = _windowsCaptureMode,
                NativeCaptureEnabled = !OperatingSystem.IsWindows() && _nativeCaptureEnabled,
                EditablePointerEnabled = false,
                OpenFolderOnFinished = _openFolderOnFinished,
                DeleteWorkingFileAfterSuccessfulRemux = _deleteWorkingFileAfterRemux,
                DiskWarningThresholdGb = _diskWarningThresholdGb,
                DiskCriticalThresholdMb = _diskCriticalThresholdMb
            };
            _settingsSaveTail = SaveUserSettingsInOrderAsync(_settingsSaveTail, settings);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "建立使用者設定快照失敗");
        }
    }

    private async Task SaveUserSettingsInOrderAsync(Task previous, UserSettings snapshot)
    {
        try
        {
            await previous.ConfigureAwait(false);
            await _settingsService.SaveSettingsAsync(snapshot).ConfigureAwait(false);
        }
        catch (Exception ex) { Log.Warning(ex, "儲存使用者設定失敗"); }
    }

    private static bool NormalizeNativeCapturePreference(bool requested) => !OperatingSystem.IsWindows() &&
        (requested || OperatingSystem.IsMacOS() && RecordingBuildProfile.NativeOnlyTest);

    public void ApplyNewSettings(UserSettings newSettings, bool alreadyCommitted = false)
    {
        var loading = _isLoadingSettings;
        _isLoadingSettings = true;
        try { ApplyPreferenceValues(newSettings); }
        finally { _isLoadingSettings = loading; }
        // The modal dialog already registered the shortcuts and committed its complete snapshot.
        if (!alreadyCommitted)
        {
            RegisterHotkeys(newSettings);
            PersistUserSettings();
        }
        RefreshHotkeyTooltips();
    }

    private void ApplyPreferenceValues(UserSettings newSettings)
    {
        _systemAudioVolumePercent = newSettings.SystemAudioVolumePercent;
        _microphoneVolumePercent = newSettings.MicrophoneVolumePercent;
        NotifyMonitorMeters();
        _newProjectAutoExport = newSettings.AutoExportRecordingOnStop;
        OnPropertyChanged(nameof(AutoExportRecordingOnStop));
        ApplyAnnotationSettings(newSettings);
        _webPlayerLanguages = newSettings.WebPlayerLanguages;
        if (CanEditPausedSettings) RefreshTeachingPointerOptions(newSettings.PresentationPointer);
        _recordingPreflightMode = newSettings.RecordingPreflightMode;
        _startStopHotkeyModifiers = newSettings.StartStopHotkeyModifiers;
        _startStopHotkeyKey = newSettings.StartStopHotkeyKey;
        _pauseResumeHotkeyModifiers = newSettings.PauseResumeHotkeyModifiers;
        _pauseResumeHotkeyKey = newSettings.PauseResumeHotkeyKey;
        _bookmarkHotkeyModifiers = newSettings.BookmarkHotkeyModifiers;
        _bookmarkHotkeyKey = newSettings.BookmarkHotkeyKey;
        _videoQualityPreset = newSettings.VideoQualityPreset;
        if (CanEditRecordingSettings) _windowsCaptureMode = RecordingBuildProfile.NativeOnlyTest
            ? WindowsCaptureMode.Automatic : newSettings.WindowsCaptureMode;
        if (CanEditRecordingSettings) _nativeCaptureEnabled = NormalizeNativeCapturePreference(newSettings.NativeCaptureEnabled);
        OnPropertyChanged(nameof(ShowCaptureStatus));
        _openFolderOnFinished = newSettings.OpenFolderOnFinished;
        _deleteWorkingFileAfterRemux = newSettings.DeleteWorkingFileAfterSuccessfulRemux;
        _diskWarningThresholdGb = newSettings.DiskWarningThresholdGb;
        _diskCriticalThresholdMb = newSettings.DiskCriticalThresholdMb;
        MonitorBarEnabled = newSettings.MonitorBarEnabled;
        MicrophoneSilenceReminderEnabled = newSettings.MicrophoneSilenceReminderEnabled;
        MinimizeOnRecord = newSettings.MinimizeOnRecord;

        Strings.CurrentLanguage = newSettings.Language;
    }

    private static int ResolveVirtualKey(string keyName)
    {
        if (string.IsNullOrWhiteSpace(keyName)) return 0;
        return keyName.ToUpperInvariant() switch
        {
            "F1" => 0x70,
            "F2" => 0x71,
            "F3" => 0x72,
            "F4" => 0x73,
            "F5" => 0x74,
            "F6" => 0x75,
            "F7" => 0x76,
            "F8" => 0x77,
            "F9" => 0x78,
            "F10" => 0x79,
            "F11" => 0x7A,
            "F12" => 0x7B,
            "R" => 0x52,
            "S" => 0x53,
            "P" => 0x50,
            "M" => 0x4D,
            "SPACE" => 0x20,
            "INSERT" => 0x2D,
            "HOME" => 0x24,
            "END" => 0x23,
            "PAGEUP" => 0x21,
            "PAGEDOWN" => 0x22,
            _ => 0
        };
    }

    public void RegisterHotkeys(UserSettings s)
    {
        if (TryApplyHotkeys(s) is { } error) StatusMessage = error;
    }

    private void LoadMonitors()
    {
        try
        {
            var monitors = _displayService.GetMonitors();
            var prevIndex = SelectedMonitor?.Index ?? 0;
            AvailableMonitors.Clear();
            foreach (var m in monitors)
            {
                var title = m.IsPrimary 
                    ? Strings.GetFormatted("MonitorPrimaryFormat", m.Index + 1)
                    : Strings.GetFormatted("MonitorSecondaryFormat", m.Index + 1);
                AvailableMonitors.Add(new MonitorDisplayOption(m.Index, title, m.Bounds.Width, m.Bounds.Height, m.IsPrimary));
            }

            if (AvailableMonitors.Count > 0)
            {
                SelectedMonitor = AvailableMonitors.FirstOrDefault(m => m.Index == prevIndex)
                                  ?? AvailableMonitors.FirstOrDefault(m => m.IsPrimary) 
                                  ?? AvailableMonitors[0];
            }
        }
        catch
        {
            if (!OperatingSystem.IsLinux() && AvailableMonitors.Count == 0)
            {
                AvailableMonitors.Add(new MonitorDisplayOption(0, Strings.GetFormatted("MonitorPrimaryFormat", 1), 1920, 1080, true));
                SelectedMonitor = AvailableMonitors[0];
            }
        }
    }

    private void LoadMicrophones()
    {
        try
        {
            var mics = _audioDeviceService.GetRecordingDevices();
            AvailableMicrophones.Clear();
            foreach (var mic in mics)
            {
                AvailableMicrophones.Add(mic);
            }

            if (AvailableMicrophones.Count > 0)
            {
                SelectedMicrophone = AvailableMicrophones.FirstOrDefault(m => m.IsDefault) ?? AvailableMicrophones[0];
            }
        }
        catch
        {
            if (!OperatingSystem.IsLinux() && AvailableMicrophones.Count == 0)
            {
                var defaultMic = new AudioDeviceOption("default_mic", Strings["DefaultMicOption"], true, true);
                AvailableMicrophones.Add(defaultMic);
                SelectedMicrophone = defaultMic;
            }
        }
    }

    public async Task CheckRecoverableSessionsAsync()
    {
        try
        {
            var sessions = await _recoveryService.ScanForRecoverableSessionsAsync(OutputDirectory);
            RecoverableSessionCount = sessions.Count;
            if (RecoverableSessionCount > 0)
            {
                StatusMessage = Strings.GetFormatted("StatusRecoverableDetected", RecoverableSessionCount);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "掃描可救援錄影工作階段失敗: {OutputDirectory}", OutputDirectory);
        }
    }

    [RelayCommand]
    public async Task StartRecordingAsync()
    {
        if (_content is not null) { if (CanStartRecording) await CaptureContentAsync(_content.Workspace.State.ProjectId is null); return; }
        if (!CanStartRecording) return;

        IsPreparing = true;
        StatusMessage = Strings["StatusInitializing"];
        var startSent = false;
        try
        {
            if (_macOsScreenCapturePermissionService is not null &&
                !_macOsScreenCapturePermissionService.HasPermission() &&
                !_macOsScreenCapturePermissionService.RequestPermission())
            {
                StatusMessage = Strings["StatusScreenPermissionRequired"];
                return;
            }

            await EnsureRecorderProcessAsync();

            var captureSource = CaptureSourceType.Monitor;
            if (IsCustomRegion) captureSource = CaptureSourceType.CustomRegion;

            var config = ApplyRuntimeSettings(new RecordingConfiguration
            {
                InterfaceLanguage = Strings.CurrentLanguage,
                WindowsCaptureMode = OperatingSystem.IsWindows() ? _windowsCaptureMode : WindowsCaptureMode.CompatibleGdi,
                NativeCaptureEnabled = !OperatingSystem.IsWindows() && _nativeCaptureEnabled,
                Fps = SelectedFps,
                EncoderType = SelectedEncoder?.Type ?? HardwareEncoderType.Auto,
                CursorEffect = SelectedCursorEffect?.Mode ?? CursorEffectMode.Default,
                PresentationPointer = CurrentPresentationPointer,
                OutputDirectory = OutputDirectory,
                CaptureSource = captureSource,
                MonitorIndex = SelectedMonitor?.Index ?? 0,
                ExpectedPortalSourceId = LinuxPortalSelection?.SourceId,
                Region = new CaptureRegion(RegionX, RegionY, RegionWidth, RegionHeight),
                MicrophoneDeviceId = RecordMicrophone ? SelectedMicrophone?.Id : null,
                SystemAudioVolumePercent = _systemAudioVolumePercent,
                MicrophoneVolumePercent = _microphoneVolumePercent,
                AudioSource = ResolveAudioSource(
                    SupportsSystemAudio,
                    RecordSystemAudio,
                    RecordMicrophone)
            },
            _videoQualityPreset,
            _deleteWorkingFileAfterRemux,
            _diskWarningThresholdGb,
            _diskCriticalThresholdMb);
            _activeDiskWarningThresholdBytes = config.DiskWarningThresholdBytes;
            var checkedConfiguration = await CheckBeforeRecordingAsync(config, false);
            if (checkedConfiguration is null) return;
            config = checkedConfiguration;
            _holdMic = _holdSystem = SessionMute.Off;
            await ApplyPreflightAudioSelectionAsync(config);

            // macOS native audio may need two FFmpeg startup attempts (hardware
            // encoder then CPU fallback). Keep the UI request alive for both.
            var startTimeoutMs = OperatingSystem.IsMacOS() &&
                config.AudioSource != AudioSourceType.None ? 40000 : 8000;
            startSent = true;
            var response = await RecordingStartCoordinator.StartAsync(
                _ipcClient,
                config,
                startTimeoutMs,
                () => _recorderProcess?.HasExited != false,
                reportState: ReportRecordingPreparation);

            if (response.Success)
            {
                MonitorAlert = null;
                IsRecording = true;
                IsPaused = false;
                StatusMessage = Strings["StatusRecordingActive"];
                _telemetryTimer.Start();
                StartAudioMeterPolling();

                if (MinimizeOnRecord)
                {
                    RequestMinimizeWindow?.Invoke(this, EventArgs.Empty);
                }
            }
            else if (response.StatusUnconfirmed)
            {
                EnterUnconfirmedStartup();
            }
            else
            {
                StatusMessage = Strings.GetFormatted("StatusFailed", response.ErrorMessage ?? string.Empty);
            }
        }
        catch (Exception ex)
        {
            if (startSent) EnterUnconfirmedStartup();
            else
            {
                if (_recordingPreparationActive) ReportRecordingPreparation(RecordingPreparationState.Failed);
                StatusMessage = Strings.GetFormatted("StatusFailed", ex.Message);
            }
        }
        finally
        {
            IsPreparing = false;
        }
    }

    internal void EnterUnconfirmedStartup()
    {
        ReportRecordingPreparation(RecordingPreparationState.Unconfirmed);
        _startupStatusUnconfirmed = true;
        MonitorAlert = Strings["MonitorBarChecking"];
        _unconfirmedStopFailed = false;
        IsPreparing = false;
        IsRecording = true;
        IsPaused = false;
        OnPropertyChanged(nameof(CanPauseOrResume));
        OnPropertyChanged(nameof(CanForceQuitUnconfirmed));
        StatusMessage = Strings["StatusStartUnconfirmed"];
        _telemetryTimer.Start();
    }

    [RelayCommand]
    public async Task TogglePauseResumeAsync()
    {
        if (_content is not null)
        {
            if (!CanPauseOrResume) return;
            if (IsPaused) await CaptureContentAsync(false);
            else await _content.PauseAsync();
            return;
        }
        if (!CanPauseOrResume) return;

        if (IsPaused)
        {
            IsPreparing = true;
            var resumeSent = false;
            try
            {
                StatusMessage = Strings["StatusResuming"];
                var checkedConfiguration = await CheckBeforeRecordingAsync(BuildProjectConfiguration(), true);
                if (checkedConfiguration is null) return;
                await ApplyPreflightAudioSelectionAsync(checkedConfiguration);
                ApplySessionMute(checkedConfiguration);

                // Send one authoritative snapshot immediately before resume.
                // This avoids racing fire-and-forget updates when the user
                // changes several paused settings in quick succession.
                var updateResponse = await _ipcClient.SendCommandAsync(
                    "UpdatePausedConfiguration",
                    checkedConfiguration,
                    timeoutMs: 8000);
                if (!updateResponse.Success)
                {
                    StatusMessage = Strings.GetFormatted(
                        "StatusFailed",
                        updateResponse.ErrorMessage ?? string.Empty);
                    return;
                }

                resumeSent = true;
                var response = await RecordingStartCoordinator.StartAsync(_ipcClient, checkedConfiguration,
                    8000, () => _recorderProcess?.HasExited != false,
                    reportState: ReportRecordingPreparation, command: "ResumeRecording");
                if (response.Success)
                {
                    IsRecording = true;
                    IsPaused = false;
                    StatusMessage = Strings["StatusRecordingActive"];
                }
                else if (response.StatusUnconfirmed) EnterUnconfirmedStartup();
                else
                {
                    StatusMessage = Strings.GetFormatted(
                        "StatusFailed",
                        response.ErrorMessage ?? string.Empty);
                }
            }
            catch (Exception ex)
            {
                if (resumeSent) EnterUnconfirmedStartup();
                else StatusMessage = Strings.GetFormatted("StatusFailed", ex.Message);
            }
            finally
            {
                if (_recordingPreparationActive && !_startupStatusUnconfirmed)
                    ReportRecordingPreparation(RecordingPreparationState.Failed);
                IsPreparing = false;
            }
        }
        else if (IsRecording)
        {
            StatusMessage = Strings["StatusPausedMsg"];
            var response = await _ipcClient.SendCommandAsync("PauseRecording", new { }, timeoutMs: 8000);
            if (response.Success)
            {
                IsPaused = true;
                IsRecording = false;
                StatusMessage = Strings["StatusPausedMsg"];
                SetMeterStatesForPausedSelection();
            }
            else
            {
                StatusMessage = Strings.GetFormatted("StatusFailed", response.ErrorMessage ?? string.Empty);
            }
        }
    }

    [RelayCommand]
    public async Task StopRecordingAsync()
    {
        if (_content is not null && !_startupStatusUnconfirmed) { if (CanStopRecording) await _content.StopAsync(); return; }
        if (IsProjectWorkspaceOpen) return;
        if ((!IsRecording && !IsPaused) || IsPreparing) return;

        var wasRecording = IsRecording;
        var wasPaused = IsPaused;
        IsPreparing = true;
        _telemetryTimer.Stop();
        StopAudioMeterPolling();
        StatusMessage = Strings["StatusStopping"];

        try
        {
            var response = await _ipcClient.SendCommandAsync(
                "StopRecording",
                new StopRecordingCommand(),
                timeoutMs: 15000);
            var nextState = ResolveStateAfterStopResponse(
                response.Success,
                wasRecording,
                wasPaused);
            IsRecording = nextState.IsRecording;
            IsPaused = nextState.IsPaused;

            if (response.Success)
            {
                if (_recordingPreparationActive) ReportRecordingPreparation(RecordingPreparationState.Failed);
                ClearUnconfirmedStartup();
                LastOutputFilePath = response.SessionId;
                SetActualEncoder(null);
                SetActualCapture(null);
                StatusMessage = Strings["StatusSuccess"];

                if (MinimizeOnRecord)
                {
                    RequestRestoreWindow?.Invoke(this, EventArgs.Empty);
                }

                if (_openFolderOnFinished && !string.IsNullOrEmpty(LastOutputFilePath))
                {
                    OpenCompletedOutputFolder();
                }
            }
            else
            {
                MarkUnconfirmedStopFailure();
                StatusMessage = Strings.GetFormatted("StatusStopFailed", response.ErrorMessage ?? string.Empty);
                _telemetryTimer.Start();
                if (!_startupStatusUnconfirmed) StartAudioMeterPolling();
            }
        }
        finally
        {
            IsPreparing = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRecoverSessions))]
    public Task RecoverSessionsAsync() => RecoverFromLocationAsync(null);

    public async Task RecoverFromLocationAsync(string? selection)
    {
        if (!CanRecoverSessions)
        {
            return;
        }

        IsRecovering = true;
        StatusMessage = Strings["StatusRecovering"];
        try
        {
            var location = selection is null ? new RecoveryLocation(OutputDirectory) : RecoveryLocation.FromSelection(selection);
            var candidates = await _recoveryService.ScanForRecoverableSessionsAsync(location.Root);
            var sessions = candidates.Where(s => location.Includes(s.Session.WorkingDirectory)).ToList();
            if (sessions.Count == 0)
            {
                StatusMessage = Strings["StatusNoRecoverable"];
                if (selection is null) RecoverableSessionCount = 0;
                return;
            }

            int recoveredCount = 0;
            int partialCount = 0;
            int failedCount = 0;
            foreach (var session in sessions)
            {
                var (success, isPartial, error, mp4) = await _recoveryService.RecoverSessionAsync(
                    session.Session.WorkingDirectory);
                if (success)
                {
                    if (isPartial)
                    {
                        partialCount++;
                    }
                    else
                    {
                        recoveredCount++;
                    }
                    LastOutputFilePath = mp4;
                }
                else
                {
                    failedCount++;
                    Log.Warning(
                        "救援工作階段失敗: {SessionId}, {Error}",
                        session.Session.SessionId,
                        error ?? "未知錯誤");
                }
            }

            if (location.Root == OutputDirectory)
                RecoverableSessionCount = (await _recoveryService.ScanForRecoverableSessionsAsync(OutputDirectory)).Count;
            StatusMessage = ResolveRecoveryOutcome(recoveredCount, partialCount, failedCount) switch
            {
                RecoveryOutcome.Success => Strings.GetFormatted(
                    "StatusRecoverSuccess",
                    recoveredCount),
                RecoveryOutcome.PartialSuccess => Strings.GetFormatted(
                    "StatusRecoverPartial",
                    recoveredCount,
                    partialCount,
                    failedCount),
                RecoveryOutcome.Failed => Strings.GetFormatted(
                    "StatusRecoverFailed",
                    failedCount),
                _ => Strings["StatusNoRecoverable"]
            };
            if (selection is not null && recoveredCount + partialCount > 0)
                StatusMessage += " " + Strings.GetFormatted("RecoveryDestination", location.Root);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "掃描或執行 Crash Recovery 時發生錯誤");
            StatusMessage = Strings.GetFormatted("StatusRecoverFailed", 1);
            try
            {
                var remaining = await _recoveryService.ScanForRecoverableSessionsAsync(OutputDirectory);
                RecoverableSessionCount = remaining.Count;
            }
            catch (Exception scanException)
            {
                Log.Warning(scanException, "救援失敗後重新掃描工作階段亦失敗");
            }
        }
        finally
        {
            IsRecovering = false;
        }
    }

    [RelayCommand]
    public void OpenOutputFolder() => OpenOutputLocation(false);

    private void OpenCompletedOutputFolder() => OpenOutputLocation(true);

    private void OpenOutputLocation(bool revealLastOutput)
    {
        var (success, error) = PlatformFolderOpener.TryOpen(
            LastOutputFilePath,
            OutputDirectory, revealLastOutput);
        if (!success)
        {
            StatusMessage = Strings.GetFormatted(
                "StatusOpenFolderFailed",
                error ?? string.Empty);
        }
    }

    public void UpdateCustomRegion(int x, int y, int width, int height)
    {
        // 防呆：長寬確保至少 160x120 且為偶數 (H.264 要求偶數像素)
        width = Math.Max(160, width);
        height = Math.Max(120, height);
        if (width % 2 != 0) width--;
        if (height % 2 != 0) height--;

        var region = new CaptureRegion(x, y, width, height);
        MonitorDisplayOption? regionMonitor = null;
        if (OperatingSystem.IsMacOS())
        {
            var centerX = region.X + region.Width / 2;
            var centerY = region.Y + region.Height / 2;
            var monitors = _displayService.GetMonitors();
            var monitor = monitors.FirstOrDefault(candidate =>
                              centerX >= candidate.Bounds.X &&
                              centerX < candidate.Bounds.X + candidate.Bounds.Width &&
                              centerY >= candidate.Bounds.Y &&
                              centerY < candidate.Bounds.Y + candidate.Bounds.Height) ??
                          monitors.FirstOrDefault(candidate =>
                              candidate.Index == SelectedMonitor?.Index) ??
                          monitors.FirstOrDefault(candidate => candidate.IsPrimary) ??
                          monitors.FirstOrDefault();

            if (monitor is not null)
            {
                region = RegionSelectionGeometry.ClampToBounds(region, monitor.Bounds);
                regionMonitor = AvailableMonitors.FirstOrDefault(candidate =>
                                      candidate.Index == monitor.Index) ??
                                  SelectedMonitor;
            }
        }

        // Coordinate setters normally persist preferences. Publish this selection as
        // one snapshot so an older/intermediate rectangle cannot win a background write.
        _updatingCapturePreferences = true;
        try
        {
            if (regionMonitor is not null) SelectedMonitor = regionMonitor;
            if (OperatingSystem.IsWindows())
            {
                var containing = _displayService.GetMonitors().Where(m =>
                    region.X >= m.Bounds.X && region.Y >= m.Bounds.Y &&
                    (long)region.X + region.Width <= (long)m.Bounds.X + m.Bounds.Width &&
                    (long)region.Y + region.Height <= (long)m.Bounds.Y + m.Bounds.Height).ToArray();
                if (containing.Length == 1)
                    SelectedMonitor = AvailableMonitors.FirstOrDefault(m => m.Index == containing[0].Index) ?? SelectedMonitor;
            }
            RegionX = region.X;
            RegionY = region.Y;
            RegionWidth = region.Width;
            RegionHeight = region.Height;
            IsCustomRegion = true;
            IsMonitorSelected = false;
        }
        finally { _updatingCapturePreferences = false; }
        PersistUserSettings();
    }

    public void SetOutputDirectory(string newPath)
    {
        if (string.IsNullOrWhiteSpace(newPath)) return;
        try
        {
            if (!Directory.Exists(newPath))
            {
                Directory.CreateDirectory(newPath);
            }
            OutputDirectory = newPath;
            UpdateDiskSpaceRemaining(newPath);
            StatusMessage = Strings.GetFormatted("StatusLocationUpdated", newPath);
            PersistUserSettings();
            _ = CheckRecoverableSessionsAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = Strings.GetFormatted("StatusSetLocationFailed", ex.Message);
        }
    }

    public void UpdateDiskSpaceRemaining(string? path = null)
    {
        try
        {
            var target = string.IsNullOrWhiteSpace(path) ? OutputDirectory : path;
            if (!string.IsNullOrWhiteSpace(target))
            {
                var full = Path.GetFullPath(target);
                var root = Path.GetPathRoot(full);
                if (!string.IsNullOrEmpty(root))
                {
                    var driveInfo = new DriveInfo(root);
                    if (driveInfo.IsReady)
                    {
                        double gb = driveInfo.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                        DiskRemainingText = $"{gb:F1} GB ({driveInfo.Name.TrimEnd('\\')})";
                        return;
                    }
                }
            }
        }
        catch { }

        DiskRemainingText = "-- GB";
    }


    private int _telemetryFailures = 0;

    private void StartAudioMeterPolling()
    {
        ResetMicrophoneSilenceReminder();
        Interlocked.Increment(ref _audioMeterGeneration);
        _systemWaveform.Clear();
        _microphoneWaveform.Clear();
        _audioMeterTimer.Start();
        _ = QueryAudioLevelsAsync();
    }

    private void StopAudioMeterPolling()
    {
        ResetMicrophoneSilenceReminder();
        Interlocked.Increment(ref _audioMeterGeneration);
        _audioMeterTimer.Stop();
        _micIndicator.Update(false, false, default);
        _systemIndicator.Update(false, false, default);
        _systemMeterState = AudioMeterState.Off;
        _microphoneMeterState = AudioMeterState.Off;
        NotifyMonitorMeters();
        _systemWaveform.Clear();
        _microphoneWaveform.Clear();
        NotifyAudioMeterChanged();
    }

    private void NotifyAudioMeterChanged()
    {
        OnPropertyChanged(nameof(SystemWaveformBars));
        OnPropertyChanged(nameof(MicrophoneWaveformBars));
        OnPropertyChanged(nameof(SystemAudioMeterStateText));
        OnPropertyChanged(nameof(MicrophoneMeterStateText));
    }

    private void SetMeterStatesForPausedSelection()
    {
        ApplyAudioLevels(new AudioLevelsSnapshot(
            new AudioSourceLevel(RecordSystemAudio && SupportsSystemAudio
                ? AudioMeterState.Paused : AudioMeterState.Off, 0, 0),
            new AudioSourceLevel(RecordMicrophone
                ? AudioMeterState.Paused : AudioMeterState.Off, 0, 0)));
    }

    internal void SetDocumentationRecordingAudioActivity()
    {
        if (!_forScreenshot)
        {
            return;
        }

        RecordSystemAudio = true;
        RecordMicrophone = true;
        double[] systemLevels =
        [
            0.18, 0.27, 0.42, 0.31, 0.56, 0.72, 0.48, 0.36,
            0.64, 0.82, 0.59, 0.41, 0.29, 0.52, 0.76, 0.61,
            0.38, 0.24, 0.46, 0.69, 0.54, 0.33, 0.21, 0.44
        ];
        double[] microphoneLevels =
        [
            0.12, 0.21, 0.35, 0.58, 0.43, 0.28, 0.17, 0.39,
            0.66, 0.51, 0.32, 0.23, 0.47, 0.73, 0.62, 0.37,
            0.19, 0.31, 0.55, 0.78, 0.57, 0.34, 0.25, 0.49
        ];

        for (var i = 0; i < systemLevels.Length; i++)
        {
            ApplyAudioLevels(new AudioLevelsSnapshot(
                new AudioSourceLevel(AudioMeterState.Live, systemLevels[i], systemLevels[i]),
                new AudioSourceLevel(AudioMeterState.Live, microphoneLevels[i], microphoneLevels[i])));
        }
    }

    private void ApplyAudioLevels(AudioLevelsSnapshot snapshot)
    {
        ApplyAudioLevels(snapshot, System.Diagnostics.Stopwatch.GetElapsedTime(0));
    }

    private async void OnAudioMeterTimerTick(object? sender, EventArgs e) =>
        await QueryAudioLevelsAsync();

    private async Task QueryAudioLevelsAsync()
    {
        if (IsPreparing || !IsRecording && !IsPaused || Interlocked.Exchange(ref _audioMeterPollInFlight, 1) == 1)
        {
            return;
        }

        var generation = Volatile.Read(ref _audioMeterGeneration);
        try
        {
            var response = await _ipcClient.SendCommandAsync("GetAudioLevels", new { }, timeoutMs: 500);
            if (generation != Volatile.Read(ref _audioMeterGeneration) || !IsRecording && !IsPaused) return;
            if (response.Success && AudioLevelsResponseParser.TryParse(response.ErrorMessage, out var levels))
            {
                if (IsPaused)
                {
                    SetMeterStatesForPausedSelection();
                }
                else
                {
                    ApplyAudioLevels(levels);
                }
                return;
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _audioMeterPollInFlight, 0);
        }

        if (generation == Volatile.Read(ref _audioMeterGeneration) && (IsRecording || IsPaused))
        {
            if (IsPaused)
            {
                SetMeterStatesForPausedSelection();
            }
            else
            {
                ApplyAudioLevels(new AudioLevelsSnapshot(
                    new AudioSourceLevel(RecordSystemAudio && SupportsSystemAudio
                        ? AudioMeterState.Unavailable : AudioMeterState.Off, 0, 0),
                    new AudioSourceLevel(RecordMicrophone
                        ? AudioMeterState.Unavailable : AudioMeterState.Off, 0, 0)));
            }
        }
    }

    private async void OnTelemetryTimerTick(object? sender, EventArgs e)
    {
        if (IsRecording && !IsPreparing && Environment.TickCount64 - _lastLive >= 3000) AcceptLiveAudio(null);
        if (Interlocked.Exchange(ref _telemetryPollInFlight, 1) == 1)
        {
            return;
        }

        try
        {
            await QueryTelemetryAsync();
        }
        catch (Exception ex)
        {
            if (_content is not null)
            {
                _content.Workspace.Error = ex.Message;
                _content.Workspace.StatusUnconfirmed = true;
                NoteContentConnectionFailure();
            }
            else Log.Warning(ex, "Recorder telemetry failed");
        }
        finally
        {
            Interlocked.Exchange(ref _telemetryPollInFlight, 0);
        }
    }

    internal async Task QueryTelemetryAsync()
    {
        var epoch = _liveEpoch;
        if (_content is not null)
        {
            // Lifecycle owns the command channel during start/pause/stop. Avoid
            // requesting stale snapshots while its state is being committed.
            if (_openingContent || _content.IsBusy || _content.Workspace.IsBusy) return;
            await _content.Workspace.PollRecordingAsync();
            if (_content.Workspace.StatusUnconfirmed && !_content.IsBusy) await _content.RefreshAsync();
            if (_content.Workspace.StatusUnconfirmed) { NoteContentConnectionFailure(); return; }
            _telemetryFailures = 0;
            if (!IsRecording && !IsPaused) { UpdateDiskSpaceRemaining(); return; }
            // Capture telemetry supplies meters and health, never overwrites project ownership.
            var projectResponse = await _ipcClient.SendCommandAsync("GetTelemetry", new { }, timeoutMs: 1500);
            if (epoch != _liveEpoch) return;
            if (projectResponse.Success && !string.IsNullOrEmpty(projectResponse.ErrorMessage))
            {
                var value = JsonSerializer.Deserialize<RecorderTelemetry>(projectResponse.ErrorMessage);
                if (value is not null)
                {
                    AcceptLiveAudio(value.State == RecordingState.Recording ? value.LiveAudio : null);
                    ApplyEncoderTelemetry(value);
                    // Both clocks were sampled together in the project snapshot above.
                    if (!string.IsNullOrEmpty(value.SessionId))
                        FileSizeText = $"{value.CurrentFileSizeBytes / (1024.0 * 1024.0):F1} MB";
                    UpdateDiskSpaceRemaining();
                    StatusMessage = ResolveRecorderHealthStatus(value, LiveAudioWarning ?? StatusMessage);
                }
            }
            return;
        }
        if (!IsRecording && !IsPaused) return;

        try
        {
            var response = await _ipcClient.SendCommandAsync("GetTelemetry", new { }, timeoutMs: 1500);
            if (response.Success && !string.IsNullOrEmpty(response.ErrorMessage))
            {
                var telemetry = JsonSerializer.Deserialize<RecorderTelemetry>(response.ErrorMessage);
                if (telemetry != null)
                {
                    if (epoch != _liveEpoch) return;
                    AcceptLiveAudio(telemetry.State == RecordingState.Recording ? telemetry.LiveAudio : null);
                    ApplyEncoderTelemetry(telemetry);
                    _telemetryFailures = 0;
                    if (_startupStatusUnconfirmed)
                    {
                        if (telemetry.State is RecordingState.Preparing or RecordingState.Pausing)
                        {
                            return;
                        }

                        if (_recordingPreparationActive)
                            ReportRecordingPreparation(telemetry.State is RecordingState.Recording or RecordingState.Paused
                                ? RecordingPreparationState.Started : RecordingPreparationState.Failed);
                        ClearUnconfirmedStartup();
                        if (telemetry.State is RecordingState.Recording or RecordingState.Paused)
                        {
                            StatusMessage = telemetry.State == RecordingState.Paused
                                ? Strings["StatusPausedMsg"]
                                : Strings["StatusRecordingActive"];
                            StartAudioMeterPolling();
                        }
                        else
                        {
                            StatusMessage = Strings.GetFormatted(
                                "StatusFailed", telemetry.LastError ?? string.Empty);
                        }
                    }
                    if (telemetry.State == RecordingState.Paused)
                    {
                        IsPaused = true;
                        IsRecording = false;
                    }
                    else if (telemetry.State == RecordingState.Recording)
                    {
                        IsRecording = true;
                        IsPaused = false;
                    }
                    else
                    {
                        if (telemetry.State is RecordingState.Failed or RecordingState.Interrupted)
                            MonitorAlert = Strings["MonitorInterrupted"];
                        // 核心進程已完成或已結束，同步 UI 狀態
                        StatusMessage = ResolveTerminalTelemetryStatus(
                            telemetry,
                            StatusMessage);
                        IsPaused = false;
                        IsRecording = false;
                        _isDiskSpaceWarningActive = false;
                        _telemetryTimer.Stop();
                        StopAudioMeterPolling();
                        return;
                    }

                    ElapsedTimeText = telemetry.ElapsedTime.ToString(@"hh\:mm\:ss");
                    FileSizeText = $"{telemetry.CurrentFileSizeBytes / (1024.0 * 1024.0):F1} MB";
                    DiskRemainingText = $"{telemetry.AvailableDiskSpaceBytes / (1024.0 * 1024.0 * 1024.0):F1} GB";

                    if (IsDiskSpaceWarning(
                            telemetry.State,
                            telemetry.AvailableDiskSpaceBytes,
                            _activeDiskWarningThresholdBytes))
                    {
                        _isDiskSpaceWarningActive = true;
                        StatusMessage = Strings.GetFormatted(
                            "StatusDiskSpaceWarning",
                            telemetry.AvailableDiskSpaceBytes / (1024.0 * 1024.0 * 1024.0));
                    }
                    else
                    {
                        if (_isDiskSpaceWarningActive)
                        {
                            _isDiskSpaceWarningActive = false;
                            StatusMessage = telemetry.State == RecordingState.Paused
                                ? Strings["StatusPausedMsg"]
                                : Strings["StatusRecordingActive"];
                        }

                        StatusMessage = ResolveRecorderHealthStatus(
                            telemetry,
                            StatusMessage);
                    }
                    return;
                }
            }

            _telemetryFailures++;
        }
        catch
        {
            _telemetryFailures++;
        }

        // 當連續 6 次輪詢逾時或中斷，判定錄影核心異常中止。
        // 實際經過時間會受 IPC timeout 與排程影響，不宣稱固定秒數。
        if (_telemetryFailures >= 6)
        {
            if (_startupStatusUnconfirmed && _recorderProcess?.HasExited == false)
            {
                _telemetryFailures = 0;
                return;
            }

            if (_recordingPreparationActive) ReportRecordingPreparation(RecordingPreparationState.Failed);
            ClearUnconfirmedStartup();
            _telemetryTimer.Stop();
            StopAudioMeterPolling();
            _telemetryFailures = 0;
            IsRecording = false;
            IsPaused = false;
            MonitorAlert = Strings["MonitorBarChecking"];
            StatusMessage = Strings["StatusUnexpectedDisconnect"];
            await CheckRecoverableSessionsAsync();
            _ = RecheckRecoverableSessionsAfterHeartbeatTimeoutAsync();
        }
    }

    private async Task RecheckRecoverableSessionsAfterHeartbeatTimeoutAsync()
    {
        await Task.Delay(
            RecordingRecoveryService.ActiveHeartbeatTimeout + TimeSpan.FromSeconds(1));

        if (!IsRecording && !IsPaused && !IsPreparing)
        {
            await CheckRecoverableSessionsAsync();
        }
    }

    private string _currentPipeName = NamedPipeConstants.PipeBaseName;

    private async Task EnsureRecorderProcessAsync()
    {
        // Never attach to a global/stale Recorder process from another app
        // version. Only reuse the child started by this UI instance.
        if (_recorderProcess is { HasExited: false })
        {
            var ping = await _ipcClient.SendCommandAsync("Ping", new { }, timeoutMs: 1000);
            if (ping.Success) return;
        }

        // Create a unique pipe name for this session to avoid zombie conflicts
        InvalidateLinuxPortalSource();
        _currentPipeName = SessionPipeNameFactory.Create(OperatingSystem.IsWindows());
        var ipcKey = AuthenticatedIpc.CreateKey();

        var recorderExe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(recorderExe) || !File.Exists(recorderExe))
        {
            throw new Exception(Strings["RecorderPathUnavailable"]);
        }

        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = recorderExe,
            Arguments = $"--daemon --pipe {_currentPipeName} --parent-pid {Environment.ProcessId}",
            UseShellExecute = false,
            RedirectStandardInput = true,
            CreateNoWindow = true
        };
        _recorderProcess = System.Diagnostics.Process.Start(psi);
        if (_recorderProcess == null) throw new IOException("Unable to start recorder.");
        await _ipcClient.DisposeAsync();
        _ipcClient = new NamedPipeIpcClient(_currentPipeName, ipcKey, _recorderProcess.Id);
        try
        {
            using var bootstrapTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _recorderProcess.StandardInput.BaseStream.WriteAsync(ipcKey, bootstrapTimeout.Token);
            await _recorderProcess.StandardInput.BaseStream.FlushAsync(bootstrapTimeout.Token);
            _recorderProcess.StandardInput.Close();
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(ipcKey);
        }
        
        // Poll to wait for extraction and startup (up to 10 seconds)
        for (int i = 0; i < 20; i++)
        {
            await Task.Delay(500);
            var retryPing = await _ipcClient.SendCommandAsync("Ping", new { }, timeoutMs: 500);
            if (retryPing.Success) return;
        }

        try { _recorderProcess?.Kill(true); } catch { }
        throw new Exception(Strings["RecorderEngineTimeout"]);
    }

    public void Cleanup()
    {
        Strings.PropertyChanged -= OnLanguageChanged;
        linuxSourceCancellation?.Cancel();
        _telemetryTimer.Stop();
        _telemetryTimer.Tick -= OnTelemetryTimerTick;
        StopAudioMeterPolling();
        _audioMeterTimer.Tick -= OnAudioMeterTimerTick;

        try
        {
            _globalHotkeyService?.Dispose();
        }
        catch (Exception ex) { Log.Warning(ex, "Global shortcut cleanup failed"); }

        try
        {
            if (ShouldSendGlobalShutdownOnCleanup)
            {
                // 發送 Shutdown 通知 Recorder 正常結束常駐
                _ = _ipcClient.SendCommandAsync("Shutdown", new { }, timeoutMs: 800);
            }
        }
        catch { }

        try
        {
            if (_recorderProcess != null && !_recorderProcess.HasExited)
            {
                if (!_recorderProcess.WaitForExit(1000))
                {
                    _recorderProcess.Kill(true);
                }
            }
        }
        catch { }
    }

    internal bool ShouldSendGlobalShutdownOnCleanup => !_forScreenshot && _ipcClient != null;
}
