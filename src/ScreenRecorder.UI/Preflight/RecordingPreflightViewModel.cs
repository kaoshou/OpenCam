// SPDX-License-Identifier: AGPL-3.0-or-later
using CommunityToolkit.Mvvm.ComponentModel;
using ScreenRecorder.Core.Preflight;
using ScreenRecorder.Core.Models;
using ScreenRecorder.Core.Enums;
using ScreenRecorder.UI.ViewModels;
using ScreenRecorder.Infrastructure.IPC;

namespace ScreenRecorder.UI.Preflight;

public sealed class RecordingPreflightViewModel(Guid operation) : ObservableObject
{
    public static string AudioStatusKey(PreflightPhase phase, PreflightSourceState state) => state is PreflightSourceState.Disabled or PreflightSourceState.Unavailable
        ? "PreflightSource" + state : phase switch
        {
            PreflightPhase.TrialStarting => "PreflightTrialStarting",
            PreflightPhase.TrialFinalizing => "PreflightTrialFinalizing",
            PreflightPhase.TrialRecording when state == PreflightSourceState.Waiting => "PreflightAudioTrialWaiting",
            PreflightPhase.Reviewing => "PreflightAudioReview",
            _ => "PreflightSource" + state
        };
    public PreflightStatus Status { get; private set; } = PreflightStatus.Empty with { OperationId = operation, Phase = PreflightPhase.Preparing };
    private Guid? _server;
    private long _sequence;
    private bool _busy, _connectionFailed;
    private bool _audioBalancePending;
    public bool AudioBalancePending { get => _audioBalancePending; set { if (SetProperty(ref _audioBalancePending, value)) Changed(); } }
    public bool ConnectionFailed { get => _connectionFailed; set { if (SetProperty(ref _connectionFailed, value)) Changed(); } }
    public bool Busy { get => _busy; set { if (SetProperty(ref _busy, value)) Changed(); } }
    private readonly QuietAudioIndicator _micIndicator = new(), _systemIndicator = new();
    public string? SilenceNoticeKey => Status.Phase != PreflightPhase.Checking ? null :
        (_micIndicator.ShowQuiet, _systemIndicator.ShowQuiet) switch
        {
            (true, true) => "PreflightBothSilent",
            (true, false) => "PreflightMicrophoneSilent",
            (false, true) => "PreflightSystemSilent",
            _ => null
        };
    public bool ShowSilenceNotice => SilenceNoticeKey is not null;
    // One stable notice next to Start. Never use live meter data as trial playback evidence.
    internal (string? Key, bool? Microphone) Guidance(RecordingConfiguration configuration)
    {
        if (ConnectionFailed) return ("PreflightConnectionError", null);
        if (Status.ErrorCode is not null || Status.Phase == PreflightPhase.Failed) return ("PreflightFailed", null);
        if (Status.Phase is not (PreflightPhase.Checking or PreflightPhase.Reviewing)) return default;
        var mic = configuration.AudioSource is AudioSourceType.MicrophoneOnly or AudioSourceType.SystemAndMicrophone;
        var system = configuration.AudioSource is AudioSourceType.SystemOnly or AudioSourceType.SystemAndMicrophone;
        bool mutedMic = mic && configuration.MicrophoneVolumePercent == 0;
        bool mutedSystem = system && configuration.SystemAudioVolumePercent == 0;
        if (mutedMic || mutedSystem)
            return (mutedMic && mutedSystem ? "PreflightBothMuted" : mutedMic ? "PreflightMicMuted" : "PreflightSystemMuted", mutedMic);
        if (AudioBalancePending || Status.Phase != PreflightPhase.Checking) return default;
        bool missingMic = mic && Status.Microphone.State == PreflightSourceState.Unavailable;
        bool missingSystem = system && Status.SystemAudio.State == PreflightSourceState.Unavailable;
        if (missingMic || missingSystem)
            return (missingMic && missingSystem ? "PreflightBothUnknown" : missingMic ? "PreflightMicUnknown" : "PreflightSystemUnknown", missingMic);
        return (SilenceNoticeKey, _micIndicator.ShowQuiet);
    }

    // Audio checking is advisory. Ownership must still be known and shutdown
    // confirmed by EndPreflight before the real recording is started.
    public bool CanStart => !Busy && !AudioBalancePending && !ConnectionFailed &&
        Status.Phase is PreflightPhase.Checking or PreflightPhase.Reviewing or PreflightPhase.Failed;
    public bool CanTrial => !Busy && !AudioBalancePending && !ConnectionFailed && Status.ErrorCode is null && !Status.Playing &&
        (Status.Microphone.State != PreflightSourceState.Disabled || Status.SystemAudio.State != PreflightSourceState.Disabled) &&
        (Status.Phase == PreflightPhase.Checking && Status.AudioReady || Status.Phase == PreflightPhase.Reviewing && Status.HasTrial);
    public bool CanReplay => !Busy && !AudioBalancePending && Status.Phase == PreflightPhase.Reviewing && Status.HasTrial && !Status.Playing && Status.ErrorCode is null;
    public bool Apply(PreflightReply reply)
    {
        if (reply.Sequence < _sequence || reply.Status.OperationId != operation || _server is { } server && server != reply.ServerInstanceId ||
            reply.Status.ConfigurationRevision < Status.ConfigurationRevision && reply.Status.Phase != PreflightPhase.Closed) return false;
        _server ??= reply.ServerInstanceId;
        _sequence = reply.Sequence;
        ConnectionFailed = false;
        Status = reply.Status;
        var now = System.Diagnostics.Stopwatch.GetElapsedTime(0);
        var checking = Status.Phase == PreflightPhase.Checking;
        _micIndicator.Update(checking && Status.Microphone.State == PreflightSourceState.Live,
            checking && Status.Microphone.State == PreflightSourceState.Silent, now);
        _systemIndicator.Update(checking && Status.SystemAudio.State == PreflightSourceState.Live,
            checking && Status.SystemAudio.State == PreflightSourceState.Silent, now);
        OnPropertyChanged(nameof(Status)); Changed(); return true;
    }
    private void Changed()
    {
        OnPropertyChanged(nameof(CanStart)); OnPropertyChanged(nameof(CanTrial)); OnPropertyChanged(nameof(CanReplay));
        OnPropertyChanged(nameof(ShowSilenceNotice));
    }
}
