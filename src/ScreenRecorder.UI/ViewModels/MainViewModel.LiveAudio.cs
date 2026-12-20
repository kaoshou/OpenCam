// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScreenRecorder.Core.Models;
using ScreenRecorder.Core.Projects;

namespace ScreenRecorder.UI.ViewModels;

public partial class MainViewModel
{
    private LiveMixStatus? _live;
    private LiveMix? _desired, _awaitingReadback;
    private int _liveEpoch, _revision;
    private long _lastLive;
    private bool _writingSeen, _scanning;
    private long _startedAt;
    private long? _writeUnknownSince;
    private string? _recordingMicId;
    private bool _confirmed, _sending, _reflecting;
    private enum SessionMute { Off, ZeroGain, Explicit }
    private SessionMute _holdMic, _holdSystem;

    private static SessionMute MuteState(bool muted, int gain) =>
        muted ? SessionMute.Explicit : gain == 0 ? SessionMute.ZeroGain : SessionMute.Off;
    [ObservableProperty] private string? _liveAudioWarning;
    [ObservableProperty] private string? _liveNotice;
    [ObservableProperty] private double _liveMicVolume, _liveSystemVolume;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DraftNoAudio), nameof(CanSwitchSources))]
    private bool _draftMic, _draftSystem;
    public bool NoSelectedAudio => !RecordMicrophone && !RecordSystemAudio;
    public bool DraftNoAudio => !DraftMic && !DraftSystem;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanSwitchSources))] private AudioDeviceOption? _draftDevice;
    [ObservableProperty] private IReadOnlyList<AudioDeviceOption> _draftDevices = [];

    private bool LiveNeedsCheck => IsRecording && (LiveAudioWarning != null || (!_forScreenshot && (!_confirmed || !_writingSeen)));
    private bool LiveVideoOnly => IsRecording && _confirmed && _live is { } status &&
        (!status.HasMic || LiveMicMuted) && (!status.HasSystem || LiveSystemMuted);
    private bool CanMix => IsRecording && !IsPreparing && _confirmed;
    public bool CanMixMic => CanMix && _live?.HasMic == true;
    public bool CanMixSystem => CanMix && _live?.HasSystem == true;
    // Keep the other channel usable while a mute change is being acknowledged.
    public bool CanToggleMic => CanMixMic && (_desired == null || (_desired.MicMuted || _desired.Mic == 0) == LiveMicMuted);
    public bool CanToggleSystem => CanMixSystem && (_desired == null || (_desired.SystemMuted || _desired.System == 0) == LiveSystemMuted);
    internal bool AudioNeedsAttention => _confirmed && _live is { } status &&
        (status.Issue == OutputIssue.Audio || status.Writing && (status.RecoverySilence ||
            RecordMicrophone && (!status.HasMic || !status.MicFresh && !LiveMicMuted) ||
            RecordSystemAudio && (!status.HasSystem || !status.SystemFresh && !LiveSystemMuted)));
    private bool CanSplit => CanMix && !_scanning && !_sending && _desired == null && _content?.CanPause == true;
    public bool ShowMicRetry => IsRecording && _confirmed && RecordMicrophone && !LiveMicMuted &&
        _live is { HasMic:true, MicFresh:false, RecoverySilence:false } &&
        (_live.Writing || _live.Issue == OutputIssue.Audio) &&
        SelectedMicrophone is { IsInput:true } input && input.Id == _recordingMicId && !string.IsNullOrWhiteSpace(input.Id) &&
        input.Id is not ("default" or "default_mic" or "0") &&
        (!OperatingSystem.IsWindows() || input.Id != input.Name);
    public bool CanRetryMicrophone => ShowMicRetry && CanSplit && _holdMic == SessionMute.Off;
    public bool CanSwitchSources => CanSplit &&
        (!DraftMic || DraftDevice != null) && (_live?.RecoverySilence == true || DraftMic != RecordMicrophone ||
        DraftSystem != RecordSystemAudio || (DraftMic && DraftDevice?.Id != SelectedMicrophone?.Id));
    public bool LiveMicMuted => _confirmed && _live is { HasMic:true } s && (s.Mix.MicMuted || s.Mix.Mic == 0);
    public bool LiveSystemMuted => _confirmed && _live is { HasSystem:true } s && (s.Mix.SystemMuted || s.Mix.System == 0);
    public string MicToggleText => Strings[LiveMicMuted ? "LiveRestore" : "LiveMute"];
    public string SystemToggleText => Strings[LiveSystemMuted ? "LiveRestore" : "LiveMute"];

    private void ResetLiveAudio()
    {
        ++_liveEpoch;
        _live = null;
        _desired = _awaitingReadback = null;
        _confirmed = _sending = false;
        _revision = 0;
        _writingSeen = false;
        _writeUnknownSince = null;
        _startedAt = _lastLive = Environment.TickCount64;
        LiveAudioWarning = LiveNotice = null;
        ResetAudioDraft();
        NotifyLiveAudio();
    }

    private void ResetAudioDraft()
    {
        DraftMic = RecordMicrophone;
        DraftSystem = RecordSystemAudio;
        DraftDevices = AvailableMicrophones.ToArray();
        DraftDevice = SelectedMicrophone;
    }

    private void NotifyLiveAudio()
    {
        foreach (var name in new[] { nameof(CanMixMic), nameof(CanMixSystem), nameof(CanToggleMic), nameof(CanToggleSystem), nameof(CanSwitchSources),
            nameof(ShowMicRetry), nameof(CanRetryMicrophone),
            nameof(LiveMicMuted), nameof(LiveSystemMuted), nameof(MicToggleText), nameof(SystemToggleText),
            nameof(CanPauseOrResume), nameof(StatusBadgeText), nameof(StatusBadgeTextColor),
            nameof(StatusBadgeBoxShadow), nameof(StatusBadgeColor) })
            OnPropertyChanged(name);
        NotifyMonitorMeters();
        NotifyAudioMeterChanged();
    }

    internal void AcceptLiveAudio(LiveMixStatus? value) => AcceptLiveAudio(value, Environment.TickCount64);

    internal void AcceptLiveAudio(LiveMixStatus? value, long now)
    {
        if (!IsRecording) return;
        if (value?.RecoverySilence == true && value.Mix.Segment != _live?.Mix.Segment) ResetLiveAudio();
        if (value != null && _live != null && (value.Mix.Segment != _live.Mix.Segment ||
            value.Mix.Revision < _live.Mix.Revision || value.Frames < _live.Frames)) return;
        var prior = (_confirmed, _writingSeen, LiveAudioWarning, _live?.Mix, ShowMicRetry, _live?.MicFresh, _live?.SystemFresh);
        _writingSeen |= value?.Writing == true;
        _confirmed = value != null;
        if (value != null)
        {
            _lastLive = now;
            _live = value;
            // A late readback is authoritative even when its IPC response timed out.
            if (value.Mix.Revision > 0 && value.Mix.Revision >= _revision)
            {
                if (value.HasMic) _holdMic = MuteState(value.Mix.MicMuted, value.Mix.Mic);
                if (value.HasSystem) _holdSystem = MuteState(value.Mix.SystemMuted, value.Mix.System);
            }
            _revision = Math.Max(value.Mix.Revision, _revision);
            if (_desired == null)
            {
                ReflectMix(value.Mix);
                if (_awaitingReadback == value.Mix)
                {
                    // The command response was lost, but a later telemetry sample
                    // confirmed the same segment, revision and both gains/mutes.
                    _awaitingReadback = null;
                    RememberMix(value);
                    if (LiveNotice == Strings["LiveFailed"]) LiveNotice = null;
                }
            }
        }
        bool missingMic = value != null && (RecordMicrophone != value.HasMic ||
            (value.HasMic && !value.MicFresh && !LiveMicMuted));
        bool missingSystem = value != null && (RecordSystemAudio != value.HasSystem ||
            (value.HasSystem && !value.SystemFresh && !LiveSystemMuted));
        var previous = LiveAudioWarning;
        var uncertain = value == null || (!value.Writing && (_writingSeen || now - _startedAt >= 3000));
        if (uncertain) _writeUnknownSince ??= now;
        else _writeUnknownSince = null;
        // Escalate once even when the bar was dismissed. Never stop or restart
        // capture on the basis of a missing progress report.
        LiveAudioWarning = uncertain ? Strings[now - _writeUnknownSince >= 10000 ? "LiveProgressLong" : value?.Issue switch
        {
            OutputIssue.File => "LiveFileStalled",
            OutputIssue.Video => "LiveVideoStalled",
            OutputIssue.Audio => "LiveAudioStalled",
            _ => "LiveWriteUnknown"
        }] : value!.RecoverySilence ? Strings["LiveRecovery"] :
            missingMic && missingSystem ? Strings["MonitorAudioMissing"] :
            missingMic ? Strings["MonitorMicrophoneMissing"] : missingSystem ? Strings["MonitorSystemMissing"] : null;
        ClearUnverifiedLevels();
        if (!MayMonitorSilence) ResetMicrophoneSilenceReminder();
        if (value is { MicFresh:true, HasMic:true } && LiveNotice == Strings["LiveRetryMissing"])
            LiveNotice = null;
        if (previous != LiveAudioWarning)
            Serilog.Log.Information("Recording monitor changed. Segment={Segment} Issue={Issue} Writing={Writing} MicFresh={MicFresh} SystemFresh={SystemFresh} Prolonged={Prolonged}",
                _live?.Mix.Segment, value?.Issue, value?.Writing, value?.MicFresh, value?.SystemFresh, now - _writeUnknownSince >= 10000);
        if (previous != null && StatusMessage == previous && LiveAudioWarning == null)
            StatusMessage = Strings["StatusRecordingActive"];
        if (LiveAudioWarning != null && MonitorAlert == null) StatusMessage = LiveAudioWarning;
        if (prior != (_confirmed, _writingSeen, LiveAudioWarning, _live?.Mix, ShowMicRetry, _live?.MicFresh, _live?.SystemFresh)) NotifyLiveAudio();
    }

    private void RememberMix(LiveMixStatus status)
    {
        var mic = status.HasMic && status.Mix.Mic > 0 ? status.Mix.Mic : _microphoneVolumePercent;
        var system = status.HasSystem && status.Mix.System > 0 ? status.Mix.System : _systemAudioVolumePercent;
        if (mic == _microphoneVolumePercent && system == _systemAudioVolumePercent) return;
        _microphoneVolumePercent = mic;
        _systemAudioVolumePercent = system;
        PersistUserSettings();
    }

    private void ReflectMix(LiveMix mix)
    {
        _reflecting = true;
        try { LiveMicVolume = mix.Mic; LiveSystemVolume = mix.System; }
        finally { _reflecting = false; }
    }

    partial void OnLiveMicVolumeChanged(double value) => ChangeMix(true, value);
    partial void OnLiveSystemVolumeChanged(double value) => ChangeMix(false, value);
    [RelayCommand] private void ToggleLiveMic() => ChangeMix(true, null);
    [RelayCommand] private void ToggleLiveSystem() => ChangeMix(false, null);

    private void ChangeMix(bool mic, double? volume)
    {
        if (_reflecting || !(mic ? CanMixMic : CanMixSystem) || _live == null) return;
        if (volume == null && !(mic ? CanToggleMic : CanToggleSystem)) return;
        var prior = _desired ?? _live.Mix;
        // Resume starts held sources at zero gain before the first packet. Restore
        // explicit mute in the complete snapshot, even when editing the other input.
        if (_live.HasMic && prior.Mic == 0 && _holdMic == SessionMute.Explicit)
            prior = prior with { MicMuted = true };
        if (_live.HasSystem && prior.System == 0 && _holdSystem == SessionMute.Explicit)
            prior = prior with { SystemMuted = true };
        var gain = mic ? prior.Mic : prior.System;
        var muted = mic ? prior.MicMuted : prior.SystemMuted;
        if (volume is double level) gain = Math.Clamp((int)Math.Round(level), 0, 100);
        else
        {
            muted = !muted && gain > 0;
            if (gain == 0) gain = mic ? _microphoneVolumePercent : _systemAudioVolumePercent;
            if (gain == 0) gain = 100;
        }
        _desired = mic ? prior with { Mic = gain, MicMuted = muted } :
            prior with { System = gain, SystemMuted = muted };
        LiveNotice = Strings["LiveApplying"];
        if (!_sending) _ = SendMixAsync(_liveEpoch, volume != null);
        else OnPropertyChanged(mic ? nameof(CanToggleMic) : nameof(CanToggleSystem));
    }

    // Only one request in flight. Slider movements replace the pending snapshot.
    private async Task SendMixAsync(int epoch, bool debounce)
    {
        _sending = true;
        NotifyLiveAudio();
        try
        {
            if (debounce) await Task.Delay(110);
            while (epoch == _liveEpoch && _desired is { } pending)
            {
                if (!CanMix) throw new InvalidOperationException();
                var request = pending with { Revision = ++_revision };
                _awaitingReadback = request;
                var result = await _ipcClient.SendCommandAsync("SetLiveMix", request, timeoutMs: 2600);
                if (epoch != _liveEpoch) return;
                var actual = result.Success && result.DataJson != null
                    ? JsonSerializer.Deserialize<LiveMixStatus>(result.DataJson) : null;
                if (actual?.Mix != request) throw new InvalidOperationException("Unconfirmed mixer state");
                _awaitingReadback = null;
                AcceptLiveAudio(actual);
                if (_desired == pending)
                {
                    _desired = null;
                    RememberMix(actual);
                    LiveNotice = null;
                }
            }
        }
        catch (Exception ex)
        {
            if (epoch != _liveEpoch) return;
            // Do not reopen a source on resume if a mute request may have reached the helper.
            if (_desired is { } unknown)
            {
                if (_live?.HasMic == true && (unknown.MicMuted || unknown.Mic == 0)) _holdMic = SessionMute.Explicit;
                if (_live?.HasSystem == true && (unknown.SystemMuted || unknown.System == 0)) _holdSystem = SessionMute.Explicit;
            }
            Serilog.Log.Warning(ex, "Live audio update not confirmed");
            LiveNotice = Strings["LiveFailed"];
            AcceptLiveAudio(null);
        }
        finally
        {
            if (epoch == _liveEpoch)
            {
                _desired = null;
                _sending = false;
                if (_live != null) ReflectMix(_live.Mix);
                NotifyLiveAudio();
            }
        }
    }

    private void ApplySessionMute(RecordingConfiguration configuration)
    {
        if (_holdMic != SessionMute.Off) configuration.MicrophoneVolumePercent = 0;
        if (_holdSystem != SessionMute.Off) configuration.SystemAudioVolumePercent = 0;
    }

    private void SetScanning(bool scanning)
    {
        _scanning = scanning;
        OnPropertyChanged(nameof(CanSwitchSources));
        OnPropertyChanged(nameof(CanRetryMicrophone));
    }

    // A stalled stream can resume on its own. Never split on a timer, silently
    // substitute the new default input, or consume the user's unsaved draft.
    [RelayCommand]
    private Task RetryMicrophoneAsync() => RetryOriginalMicAsync(_audioDeviceService.GetRecordingDevices);

    internal async Task RetryOriginalMicAsync(Func<IReadOnlyList<AudioDeviceOption>> enumerate)
    {
        if (!CanRetryMicrophone || SelectedMicrophone is not { } original) return;
        var epoch = _liveEpoch;
        var segment = _live!.Mix.Segment;
        AudioDeviceOption? match = null;
        SetScanning(true);
        try
        {
            var inputs = await Task.Run(() => enumerate().ToArray());
            var matches = inputs.Where(d => d.IsInput && d.Id == original.Id).ToArray();
            if (matches.Length == 1) match = matches[0];
        }
        catch (Exception ex) { Serilog.Log.Warning(ex, "Cannot verify the microphone for retry"); }
        finally { SetScanning(false); }

        if (epoch != _liveEpoch || _live?.Mix.Segment != segment || !CanRetryMicrophone ||
            SelectedMicrophone?.Id != original.Id || Environment.TickCount64 - _lastLive >= 3000) return;
        if (match == null)
        {
            LiveNotice = Strings["LiveRetryMissing"];
            return;
        }
        LiveNotice = null;
        await SaveAndRestartAudioAsync(BuildProjectConfiguration(), match);
    }

    [RelayCommand]
    private Task RefreshLiveDevicesAsync() => ScanInputsAsync(_audioDeviceService.GetRecordingDevices);

    private async Task<bool> ScanInputsAsync(Func<IReadOnlyList<AudioDeviceOption>> enumerate)
    {
        if (_scanning || !IsRecording) return false;
        var epoch = _liveEpoch;
        var id = DraftDevice?.Id;
        SetScanning(true);
        try
        {
            // Device discovery may start a child process. Keep Stop and telemetry responsive.
            var devices = await Task.Run(() => enumerate().ToArray());
            if (epoch != _liveEpoch || id != DraftDevice?.Id) return false;
            DraftDevices = devices;
            DraftDevice = devices.FirstOrDefault(d => d.Id == id);
            if (LiveNotice == Strings["LiveDeviceMissing"]) LiveNotice = null;
            return true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Audio device enumeration failed");
            if (epoch == _liveEpoch) LiveNotice = Strings["LiveDeviceMissing"];
            return false;
        }
        finally
        {
            SetScanning(false);
        }
    }

    [RelayCommand]
    private Task ApplyLiveSourcesAsync() => SwitchSourcesAsync(_audioDeviceService.GetRecordingDevices);

    internal async Task SwitchSourcesAsync(Func<IReadOnlyList<AudioDeviceOption>> enumerate)
    {
        if (!CanSwitchSources || _content == null) return;
        var mic = DraftMic;
        var system = DraftSystem;
        var device = DraftDevice;
        if (mic)
        {
            if (!await ScanInputsAsync(enumerate) || !DraftMic || DraftSystem != system) return;
            if (DraftDevice == null) { LiveNotice = Strings["LiveDeviceMissing"]; return; }
            if (!CanSwitchSources) return;
        }
        var next = BuildProjectConfiguration();
        next.AudioSource = ResolveAudioSource(SupportsSystemAudio, system, mic);
        next.MicrophoneDeviceId = mic ? device?.Id : null;
        await SaveAndRestartAudioAsync(next, device);
    }

    private async Task SaveAndRestartAudioAsync(RecordingConfiguration next, AudioDeviceOption? device)
    {
        if (!CanSplit || _content == null) return;
        try
        {
            await _content.PauseAsync();
            if (_content.Workspace.State.Mode != ProjectMode.Paused || _content.Workspace.StatusUnconfirmed ||
                !_content.CanResume || _content.Workspace.Error != null) return;
            await CaptureContentAsync(false, replacement: next, replacementMic: device);
        }
        catch (Exception ex) { _content.Workspace.Error = ex.Message; }
        finally
        {
            if (!IsRecording)
            {
                if (IsPaused && _content.Workspace.Error == null) StatusMessage = Strings["LivePaused"];
                RequestRestoreWindow?.Invoke(this, EventArgs.Empty);
            }
        }
    }
}
