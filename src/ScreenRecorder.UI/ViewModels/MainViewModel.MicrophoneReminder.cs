// SPDX-License-Identifier: AGPL-3.0-or-later
using CommunityToolkit.Mvvm.ComponentModel;
using ScreenRecorder.Core.Audio;
using ScreenRecorder.Core.Models;

namespace ScreenRecorder.UI.ViewModels;

public partial class MainViewModel
{
    private readonly MicrophoneSilenceReminder _microphoneSilenceReminder = new();
    [ObservableProperty] private bool _microphoneSilenceReminderEnabled = true;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMicrophoneSilenceInAppWarningVisible))]
    private bool _isMicrophoneSilenceWarningActive;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMicrophoneSilenceInAppWarningVisible))]
    private bool _microphoneWarningOverlayVisible;
    public bool IsMicrophoneSilenceInAppWarningVisible => IsMicrophoneSilenceWarningActive && !MicrophoneWarningOverlayVisible;

    [ObservableProperty] private bool _isMicrophoneSilenceProlonged;
    public string? SilenceAlert => !IsMicrophoneSilenceWarningActive ? null :
        Strings[IsMicrophoneSilenceProlonged ? "LiveMicQuietLong" : "MicrophoneSilenceReminderTitle"];

    private bool MayMonitorSilence => IsRecording && !IsPaused && RecordMicrophone && !LiveMicMuted &&
        ((_live == null && LiveAudioWarning == null) ||
            _confirmed && _live is { HasMic:true, MicFresh:true, Writing:true, RecoverySilence:false });

    partial void OnMicrophoneSilenceReminderEnabledChanged(bool value)
    {
        ResetMicrophoneSilenceReminder();
    }

    private void ResetMicrophoneSilenceReminder()
    {
        _microphoneSilenceReminder.Reset();
        IsMicrophoneSilenceWarningActive = false;
        IsMicrophoneSilenceProlonged = false;
    }

    // The level poll and the recorder heartbeat use separate IPC calls. A late
    // meter sample must not bring back a waveform after a source disappeared.
    private bool UnverifiedInput(bool mic) => IsRecording && (!_confirmed
        ? LiveAudioWarning != null
        : _live is { } live && (mic ? !live.HasMic || !live.MicFresh : !live.HasSystem || !live.SystemFresh));

    private void ClearUnverifiedLevels()
    {
        if (RecordMicrophone && (LiveMicMuted || UnverifiedInput(true)))
        {
            _microphoneWaveform.Clear();
            _microphoneMeterState = LiveMicMuted ? AudioMeterState.Silent : AudioMeterState.Unavailable;
        }
        if (RecordSystemAudio && (LiveSystemMuted || UnverifiedInput(false)))
        {
            _systemWaveform.Clear();
            _systemMeterState = LiveSystemMuted ? AudioMeterState.Silent : AudioMeterState.Unavailable;
        }
    }

    internal void ApplyAudioLevels(AudioLevelsSnapshot snapshot, TimeSpan elapsed)
    {
        if (LiveMicMuted) snapshot = snapshot with { Microphone = new(AudioMeterState.Silent, 0, 0) };
        else if (RecordMicrophone && UnverifiedInput(true)) snapshot = snapshot with { Microphone = new(AudioMeterState.Unavailable, 0, 0) };
        if (LiveSystemMuted) snapshot = snapshot with { SystemAudio = new(AudioMeterState.Silent, 0, 0) };
        else if (RecordSystemAudio && UnverifiedInput(false)) snapshot = snapshot with { SystemAudio = new(AudioMeterState.Unavailable, 0, 0) };
        var priorMic = MicrophoneMonitorText;
        var priorSystem = SystemMonitorText;
        _systemMeterState = snapshot.SystemAudio.State;
        _microphoneMeterState = snapshot.Microphone.State;
        _systemWaveform.Push(snapshot.SystemAudio);
        _microphoneWaveform.Push(snapshot.Microphone);
        IsMicrophoneSilenceWarningActive = _microphoneSilenceReminder.Update(
            MicrophoneSilenceReminderEnabled && MayMonitorSilence,
            snapshot.Microphone.State, elapsed);
        IsMicrophoneSilenceProlonged = _microphoneSilenceReminder.Prolonged;
        _micIndicator.Update(_microphoneMeterState == AudioMeterState.Live, _microphoneMeterState == AudioMeterState.Silent, elapsed);
        _systemIndicator.Update(_systemMeterState == AudioMeterState.Live, _systemMeterState == AudioMeterState.Silent, elapsed);
        if (priorMic != MicrophoneMonitorText || priorSystem != SystemMonitorText) NotifyMonitorMeters();
        NotifyAudioMeterChanged();
    }
}
