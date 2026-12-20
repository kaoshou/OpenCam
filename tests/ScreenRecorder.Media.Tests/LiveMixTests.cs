// SPDX-License-Identifier: AGPL-3.0-or-later
using ScreenRecorder.Core.Models;
using ScreenRecorder.Core.Enums;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using ScreenRecorder.Core.Interfaces;
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Recorder.Services;
using ScreenRecorder.Infrastructure.Projects;
using ScreenRecorder.Infrastructure.IPC;
using ScreenRecorder.UI.Recording;
using ScreenRecorder.UI.Projects;
using ScreenRecorder.UI.ViewModels;
using Avalonia.Headless.XUnit;
using ScreenRecorder.Media.Capture;
namespace ScreenRecorder.Media.Tests;

public class LiveMixTests
{
    [Fact]
    public void RejectStaleRequestsAndOutOfRangeVolumes()
    {
        var id = Guid.NewGuid();
        var v = new LiveMix(id, 1, 75, 32, false, true);
        Assert.True(v.ValidFor(id, 0));
        Assert.False(v.ValidFor(Guid.NewGuid(), 0));
        Assert.False(v.ValidFor(id, 1));
        Assert.False((v with { Mic = -1 }).ValidFor(id, 0));
        Assert.False((v with { System = 101 }).ValidFor(id, 0));
        Assert.Equal("MIX 1 75 32 0 1", v.Command());
    }

    [Fact]
    public void AudioOrVideoStallAndMissingWritesInvalidateHealthEvenWithFreshHeartbeats()
    {
        var health = new OutputHeartbeat();
        Assert.False(health.Sample(0, 0, 0, 0, true));
        Assert.True(health.Sample(250, 4, 11, 1000, true));
        Assert.False(health.Sample(3500, 56, 11, 3000, true));
        Assert.True(health.Sample(4000, 60, 165, 4000, true));
        Assert.False(health.Sample(7500, 60, 210, 6000, true));
        Assert.False(health.Sample(11000, 150, 320, 6000, true));
        Assert.True(health.Sample(11500, 158, 345, 9000, true));
        Assert.False(health.Fresh(16000));
        var silent = new OutputHeartbeat();
        Assert.False(silent.Sample(0, 1, 0, 100, false));
        Assert.False(silent.Sample(500, 10, 0, 100, false));
        Assert.True(silent.Sample(1000, 20, 0, 5000, false));
    }

    [AvaloniaFact]
    public void DoNotPresentStalledOrUnconfirmedAudioAsHealthy()
    {
        var vm = new MainViewModel(forScreenshot: true) { RecordSystemAudio = false, RecordMicrophone = true, IsRecording = true };
        try
        {
            var mix = new LiveMix(Guid.NewGuid(), 0, 85, 0, false, false);
            var live = new LiveMixStatus(mix, true, false, true, true, false, 50, 120, 53000);
            vm.AcceptLiveAudio(live);
            Assert.True(vm.CanMixMic);
            Assert.False(vm.CanMixSystem);
            Assert.Null(vm.LiveAudioWarning);
            vm.AcceptLiveAudio(live with { HasMic=false });
            Assert.NotNull(vm.LiveAudioWarning);
            vm.AcceptLiveAudio(live);
            Assert.Null(vm.LiveAudioWarning);
            vm.AcceptLiveAudio(live with { Writing = false });
            Assert.NotEqual(vm.Strings["StatusRecording"], vm.StatusBadgeText);
            Assert.NotNull(vm.LiveAudioWarning);
            vm.AcceptLiveAudio(live with { MicFresh = false });
            Assert.NotNull(vm.LiveAudioWarning);
            vm.AcceptLiveAudio(live with { Mix = mix with { Revision = 1, MicMuted = true } });
            Assert.True(vm.LiveMicMuted);
            Assert.Equal(vm.Strings["LiveMuted"], vm.MicrophoneMonitorText);
            vm.AcceptLiveAudio(live); // delayed response must not undo mute
            Assert.True(vm.LiveMicMuted);
            vm.AcceptLiveAudio(null);
            Assert.False(vm.CanMixMic);
            Assert.NotNull(vm.LiveAudioWarning);
            vm.AcceptLiveAudio(live with { Mix = mix with { Segment = Guid.NewGuid() },
                HasMic = false, RecoverySilence = true });
            Assert.Equal(vm.Strings["LiveRecovery"], vm.LiveAudioWarning);
            Assert.False(vm.CanMixMic);
        }
        finally { vm.Cleanup(); }
    }

    [AvaloniaFact]
    public void CompactBadgeDistinguishesVideoOnlyFromAudioFailureAndOrdinarySilence()
    {
        var vm = new MainViewModel(forScreenshot:true) { RecordMicrophone = true, RecordSystemAudio = true, IsRecording = true };
        try
        {
            var mix = new LiveMix(Guid.NewGuid(), 0, 100, 65, false, false);
            var first = new LiveMixStatus(mix,true,true,true,true,true,50,65,8000);
            vm.AcceptLiveAudio(first);
            Assert.Equal(vm.Strings["StatusRecording"], vm.StatusBadgeText);
            vm.AcceptLiveAudio(first with { Mix = mix with { Revision = 1, MicMuted = true } });
            Assert.Equal(vm.Strings["StatusRecording"], vm.StatusBadgeText);
            var muted = first with { Mix = mix with { Revision = 2, MicMuted = true, System = 0 } };
            vm.AcceptLiveAudio(muted);
            Assert.Null(vm.LiveAudioWarning);
            Assert.Equal(vm.Strings["LiveVideoOnly"], vm.StatusBadgeText);
            vm.AcceptLiveAudio(muted with { Writing = false });
            Assert.Equal(vm.Strings["LiveChecking"], vm.StatusBadgeText);
            vm.AcceptLiveAudio(first with { Mix = mix with { Revision = 3 } });
            Assert.Equal(vm.Strings["StatusRecording"], vm.StatusBadgeText);
            vm.IsRecording = false;
            vm.RecordSystemAudio = vm.RecordMicrophone = false;
            vm.IsRecording = true;
            vm.AcceptLiveAudio(new(new(Guid.NewGuid(),0,0,0,false,false),false,false,true,false,false,100,0,40000));
            Assert.Equal(vm.Strings["LiveVideoOnly"], vm.StatusBadgeText);
        }
        finally { vm.Cleanup(); }
    }

    [ObsNativeFact]
    public async Task MixerAcknowledgesOnlyCurrentSegmentWhileVideoAndAudioAdvance()
    {
        var helper = Environment.GetEnvironmentVariable("OPENCAM_OBS_HELPER")!;
        var runtime = Environment.GetEnvironmentVariable("OPENCAM_OBS_RUNTIME")!;
        var folder = Directory.CreateTempSubdirectory("OpenCam-mix-");
        var display = new MonitorInfo(0, "synthetic", new(0, 0, 320, 240), true, 1);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = deadline.Token;
            await using var file = File.Create(Path.Combine(folder.FullName, "audio.mkv"));
            await using var engine = new ObsScreenRecorderEngine(helper, runtime, (_,_,_) => display)
                { UseSyntheticCaptureSource = true, OutputStream = file };
            await engine.StartRecordingAsync("unused", new() { Fps = 20,
                AudioSource = AudioSourceType.SystemAndMicrophone }, display.Bounds, ct);
            while (engine.MixStatus is not { Writing:true, WrittenBytes: > 4096 }) await Task.Delay(50, ct);
            var initial = engine.MixStatus!;
            var mute = initial.Mix with { Revision = 1, MicMuted = true, SystemMuted = true };
            Assert.Null(await engine.SetMixAsync(mute with { Segment = Guid.NewGuid() }, ct));
            Assert.Equal(mute, (await engine.SetMixAsync(mute, ct))?.Mix);
            Assert.Null(await engine.SetMixAsync(mute, ct));
            await Task.Delay(1300, ct);
            var restore = mute with { Revision = 2, Mic = 55, MicMuted = false, SystemMuted = false };
            var observed = await engine.SetMixAsync(restore, ct);
            Assert.Equal(restore, observed?.Mix);
            Assert.True(observed!.Writing && observed.AudioPackets > initial.AudioPackets &&
                observed.Frames > initial.Frames && observed.WrittenBytes > initial.WrittenBytes);
            // The fixture emits 100 ms pulses once per second, not a continuous tone.
            // A 55% mic gain must also be reflected by the monitor after the transition.
            var deadlineAt = DateTimeOffset.UtcNow.AddSeconds(4);
            double micPeak = 0, systemPeak = 0;
            while (DateTimeOffset.UtcNow < deadlineAt && (micPeak < 0.10 || systemPeak < 0.19))
            {
                var levels = engine.ReadInputLevels(DateTimeOffset.UtcNow);
                micPeak = Math.Max(micPeak, levels.Microphone?.Peak ?? 0);
                systemPeak = Math.Max(systemPeak, levels.SystemAudio?.Peak ?? 0);
                await Task.Delay(40, ct);
            }
            Assert.InRange(micPeak, .10, .112);
            Assert.InRange(systemPeak, .19, .201);
            await engine.StopRecordingAsync(ct);
            Assert.Null(engine.MixStatus);
        }
        finally { folder.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResumedVolumeChangePreservesExplicitMuteButRestoresAnOrdinaryZeroGain(bool explicitMute)
    {
        var key = AuthenticatedIpc.CreateKey();
        var name = SessionPipeNameFactory.Create(OperatingSystem.IsWindows());
        var status = new LiveMixStatus(new(Guid.NewGuid(), 0, 0, 80, false, false), true,true,true,true,true,20,32,21000);
        var sent = new TaskCompletionSource<LiveMix>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new NamedPipeIpcServer(name, key, message =>
        {
            var mix = JsonSerializer.Deserialize<LiveMix>(message.PayloadJson)!;
            sent.TrySetResult(mix);
            return Task.FromResult(new IpcResponse { Success = true,
                DataJson = JsonSerializer.Serialize(status with { Mix = mix }) });
        });
        server.Start();
        await using var client = new NamedPipeIpcClient(name, key);
        var vm = new MainViewModel(forScreenshot:true) { RecordMicrophone = true, RecordSystemAudio = true, IsRecording = true };
        vm.SetIpcClientForTesting(client);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try
        {
            vm.AcceptLiveAudio(status with { Mix = new(Guid.NewGuid(), 1, explicitMute ? 83 : 0, 80, explicitMute, false) });
            vm.IsRecording = false;
            vm.IsRecording = true;
            vm.AcceptLiveAudio(status);
            vm.LiveMicVolume = 42;
            var request = await sent.Task.WaitAsync(limit.Token);
            while (!vm.CanPauseOrResume) await Task.Delay(10, limit.Token);
            Assert.Equal(explicitMute, request.MicMuted);
            Assert.Equal(42, request.Mic);
            Assert.Equal(explicitMute, vm.LiveMicMuted);
            Assert.Equal(80, request.System);
            if (explicitMute)
            {
                vm.ToggleLiveMicCommand.Execute(null);
                while (!vm.CanPauseOrResume) await Task.Delay(10, limit.Token);
                Assert.False(vm.LiveMicMuted);
            }
        }
        finally { vm.Cleanup(); }
    }

    [AvaloniaFact]
    public async Task MonitorChangesRequireReadbackAndRefuseLateOrFailedWrites()
    {
        var key = AuthenticatedIpc.CreateKey();
        var name = SessionPipeNameFactory.Create(OperatingSystem.IsWindows());
        var id = Guid.NewGuid();
        var initial = new LiveMixStatus(new(id, 0, 85, 50, false, false), true,true,true,true,true,10,22,11000);
        var sent = new TaskCompletionSource<LiveMix>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new NamedPipeIpcServer(name, key, async message =>
        {
            if (message.MessageType != "SetLiveMix") return new IpcResponse { Success = false };
            var mix = JsonSerializer.Deserialize<LiveMix>(message.PayloadJson)!;
            sent.TrySetResult(mix);
            await allow.Task;
            return new IpcResponse { Success = mix.Revision == 1,
                DataJson = JsonSerializer.Serialize(initial with { Mix = mix }) };
        });
        server.Start();
        await using var client = new NamedPipeIpcClient(name, key);
        var vm = new MainViewModel(forScreenshot:true) { RecordMicrophone=true, RecordSystemAudio=true, IsRecording=true };
        vm.SetIpcClientForTesting(client);
        var main = new Window();
        var bar = new RecordingMonitorBar(vm, main, () => {}, () => {});
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        try
        {
            vm.AcceptLiveAudio(initial);
            bar.Present(null);
            bar.FindControl<ToggleButton>("MixButton")!.IsChecked = true;
            bar.UpdateLayout();
            var panel = bar.FindControl<LiveAudioPanel>("Mixer")!;
            Assert.True(panel.IsVisible);
            var button = panel.FindControl<Button>("MicToggle")!;
            Assert.True(button.IsEffectivelyEnabled);
            button.Command!.Execute(null);
            var mix = await sent.Task.WaitAsync(limit.Token);
            Assert.Equal(initial.Mix with { Revision=1, MicMuted=true }, mix);
            Assert.False(vm.LiveMicMuted);
            Assert.False(vm.CanPauseOrResume);
            Assert.False(button.IsEffectivelyEnabled);
            Assert.True(panel.FindControl<Button>("SystemToggle")!.IsEffectivelyEnabled);
            allow.SetResult();
            while (!vm.LiveMicMuted || !vm.CanPauseOrResume) await Task.Delay(10, limit.Token);
            Assert.Equal(vm.Strings["LiveRestore"], button.Content);
            Assert.True(vm.CanMixSystem);
            vm.ToggleLiveSystemCommand.Execute(null);
            while (vm.CanMixSystem) await Task.Delay(10, limit.Token);
            Assert.False(vm.LiveSystemMuted);
            Assert.Equal(vm.Strings["LiveFailed"], vm.LiveNotice);
            Assert.NotNull(vm.LiveAudioWarning);
            vm.AcceptLiveAudio(initial with { Mix = mix });
            Assert.False(vm.LiveSystemMuted);
            Assert.Equal(vm.Strings["LiveFailed"], vm.LiveNotice);
            vm.AcceptLiveAudio(initial with { Mix = mix with { Revision = 2, SystemMuted = true } });
            Assert.True(vm.LiveSystemMuted);
            Assert.Null(vm.LiveNotice);
            vm.IsRecording = false;
            bar.Present(null);
            Assert.False(panel.IsVisible);
        }
        finally { allow.TrySetResult(); bar.Close(); main.Close(); vm.Cleanup(); }
    }
}

public partial class RecordingEncoderLifecycleTests
{
    [AvaloniaFact]
    public async Task LiveMixSwitchSavesSegmentBeforeDisablingSources()
    {
        await using var scope = new RecordingScope();
        await using var coordinator = new ProjectRecordingCoordinator(scope.Recorder, new JsonProjectStore(), new ProjectProbeStub());
        var dispatcher = new ProjectIpcDispatcher(coordinator);
        var main = CreatePreflightApprovedMain();
        main.ConfigureRecordingContent(new ProjectClient((command, request, ct) => dispatcher.DispatchAsync(new()
            { MessageType = command, PayloadJson = JsonSerializer.Serialize(request) })), () => true, () => Task.CompletedTask);
        main.OutputDirectory = scope.Configuration.OutputDirectory;
        main.RequestRecordingProjectName = name => Task.FromResult<string?>(name);
        main.RecordMicrophone = true;
        main.RecordSystemAudio = false;
        try
        {
            await main.StartRecordingAsync();
            Assert.True(main.IsRecording, main.StatusMessage);
            var session = scope.Recorder.CurrentSession!;
            main.AcceptLiveAudio(new(new(Guid.NewGuid(),0,100,0,false,false),true,false,true,true,false,100,200,4000));
            Assert.False(main.CanSwitchSources);
            await main.ApplyLiveSourcesCommand.ExecuteAsync(null);
            Assert.Single(scope.Factory.Paths);
            main.DraftMic = main.DraftSystem = false;
            Assert.True(main.CanSwitchSources);
            await main.ApplyLiveSourcesCommand.ExecuteAsync(null);
            Assert.True(main.IsRecording, main.StatusMessage);
            Assert.Same(session, scope.Recorder.CurrentSession);
            Assert.Equal(2, scope.Factory.Paths.Count);
            Assert.NotEqual(scope.Factory.Paths[0], scope.Factory.Paths[1]);
            Assert.True(new FileInfo(scope.Factory.Paths[0]).Length > 0);
            Assert.Equal(AudioSourceType.None, session.Configuration.AudioSource);
            Assert.False(main.RecordMicrophone || main.RecordSystemAudio);
            Assert.False(main.CanMixMic);
            await main.TogglePauseResumeAsync();
            Assert.Equal(ProjectMode.Paused, coordinator.Mode);
        }
        finally { main.Cleanup(); }
    }

    [AvaloniaFact]
    public async Task LiveMixMuteSurvivesResumeWithoutChangingNextRecordingPreferences()
    {
        await using var scope = new RecordingScope();
        await using var coordinator = new ProjectRecordingCoordinator(scope.Recorder, new JsonProjectStore(), new ProjectProbeStub());
        var dispatcher = new ProjectIpcDispatcher(coordinator);
        var main = CreatePreflightApprovedMain();
        main.ConfigureRecordingContent(new ProjectClient((command, request, ct) => dispatcher.DispatchAsync(new()
            { MessageType = command, PayloadJson = JsonSerializer.Serialize(request) })), () => true, () => Task.CompletedTask);
        main.OutputDirectory = scope.Configuration.OutputDirectory;
        main.RequestRecordingProjectName = name => Task.FromResult<string?>(name);
        main.RecordMicrophone = true;
        main.RecordSystemAudio = false;
        try
        {
            await main.StartRecordingAsync();
            Assert.True(main.IsRecording, main.StatusMessage);
            main.AcceptLiveAudio(new(new(Guid.NewGuid(),1,100,0,true,false),true,false,true,true,false,100,200,4000));
            Assert.True(main.LiveMicMuted);
            await main.TogglePauseResumeAsync();
            Assert.Equal(ProjectMode.Paused, coordinator.Mode);
            await main.TogglePauseResumeAsync();
            Assert.True(main.IsRecording, main.StatusMessage);
            Assert.Equal(0, scope.Recorder.CurrentSession!.Configuration.MicrophoneVolumePercent);
            Assert.Equal(100, main.BuildProjectConfiguration().MicrophoneVolumePercent);
            await main.TogglePauseResumeAsync();
        }
        finally { main.Cleanup(); }
    }

    [AvaloniaTheory]
    [InlineData("missing")]
    [InlineData("cancel")]
    [InlineData("save-failure")]
    [InlineData("resume-failure")]
    [InlineData("switch")]
    public async Task LiveMixDeviceSwitchPreservesExistingContent(string scenario)
    {
        await using var scope = new RecordingScope();
        await using var coordinator = new ProjectRecordingCoordinator(scope.Recorder, new JsonProjectStore(), new ProjectProbeStub());
        var dispatcher = new ProjectIpcDispatcher(coordinator);
        var main = CreatePreflightApprovedMain();
        main.ConfigureRecordingContent(new ProjectClient((command, request, ct) => dispatcher.DispatchAsync(new()
            { MessageType = command, PayloadJson = JsonSerializer.Serialize(request) })), () => true, () => Task.CompletedTask);
        main.OutputDirectory = scope.Configuration.OutputDirectory;
        main.RequestRecordingProjectName = name => Task.FromResult<string?>(name);
        main.RecordMicrophone = true;
        main.RecordSystemAudio = false;
        var original = new AudioDeviceOption("first", "Original", true, true);
        var replacement = new AudioDeviceOption("second", "New input", false, true);
        main.AvailableMicrophones.Add(original);
        main.SelectedMicrophone = original;
        try
        {
            await main.StartRecordingAsync();
            Assert.True(main.IsRecording, main.StatusMessage);
            main.AcceptLiveAudio(new(new(Guid.NewGuid(),0,100,0,false,false),true,false,true,true,false,100,200,4000));
            main.DraftDevice = replacement;
            var checks = 0;
            bool checkedAfterSave = false;
            main.RequestRecordingPreflight = (configuration, reuse) =>
            {
                checks++;
                checkedAfterSave = !reuse && coordinator.Mode == ProjectMode.Paused &&
                    configuration.MicrophoneDeviceId == replacement.Id && new FileInfo(scope.Factory.Paths[0]).Length > 0;
                return Task.FromResult<RecordingConfiguration?>(scenario == "cancel" ? null : configuration);
            };
            scope.Factory.FailStopNext = scenario == "save-failure";
            if (scenario == "resume-failure") scope.Factory.StartFailure = new IOException("Device unplugged");
            await main.SwitchSourcesAsync(() => scenario == "missing" ? [original] : [original,replacement]);
            Assert.Equal(scenario is "missing" or "save-failure" ? 0 : 1, checks);
            if (checks > 0) Assert.True(checkedAfterSave);
            Assert.Equal(scenario is "missing" or "switch", main.IsRecording);
            Assert.Equal(scenario == "switch" ? replacement : original, main.SelectedMicrophone);
            if (scenario == "switch")
            {
                Assert.Equal(replacement.Id, scope.Recorder.CurrentSession!.Configuration.MicrophoneDeviceId);
                Assert.Equal(2, scope.Factory.Paths.Count);
            }
            if (scenario is "missing" or "cancel" or "save-failure") Assert.Single(scope.Factory.Paths);
            if (scenario == "cancel") Assert.Equal(ProjectMode.Paused, coordinator.Mode);
            if (main.IsRecording) await main.TogglePauseResumeAsync();
            Assert.True(new FileInfo(scope.Factory.Paths[0]).Length > 0);
        }
        finally { main.Cleanup(); }
    }

    [AvaloniaTheory]
    [InlineData("same")]
    [InlineData("duplicate")]
    [InlineData("missing")]
    [InlineData("recovered")]
    [InlineData("cancel")]
    [InlineData("save-failure")]
    [InlineData("default_mic")]
    [InlineData("stopped")]
    public async Task LiveMixRetryNeverSubstitutesOrSplitsWhenOriginalIsUnverified(string scenario)
    {
        await using var scope = new RecordingScope();
        await using var coordinator = new ProjectRecordingCoordinator(scope.Recorder, new JsonProjectStore(), new ProjectProbeStub());
        var dispatcher = new ProjectIpcDispatcher(coordinator);
        var main = CreatePreflightApprovedMain();
        main.ConfigureRecordingContent(new ProjectClient((command, request, ct) => dispatcher.DispatchAsync(new()
            { MessageType = command, PayloadJson = JsonSerializer.Serialize(request) })), () => true, () => Task.CompletedTask);
        main.OutputDirectory = scope.Configuration.OutputDirectory;
        main.RequestRecordingProjectName = name => Task.FromResult<string?>(name);
        main.RecordMicrophone = true;
        main.RecordSystemAudio = false;
        var original = new AudioDeviceOption(scenario == "default_mic" ? scenario : "stable-id", "Microphone", false, true);
        var other = new AudioDeviceOption("different", "Microphone", true, true);
        main.AvailableMicrophones.Add(original);
        main.SelectedMicrophone = original;
        try
        {
            await main.StartRecordingAsync();
            Assert.True(main.IsRecording, main.StatusMessage);
            var live = new LiveMixStatus(new(Guid.NewGuid(),0,100,0,false,false),true,false,true,true,false,100,200,4000);
            main.AcceptLiveAudio(live);
            Assert.False(main.CanRetryMicrophone);
            main.AcceptLiveAudio(live with { MicFresh = false });
            Assert.Equal(scenario != "default_mic", main.CanRetryMicrophone);
            main.DraftDevice = other;
            int checks = 0;
            bool approved = false;
            main.RequestRecordingPreflight = (configuration, reuse) =>
            {
                checks++;
                approved = !reuse && coordinator.Mode == ProjectMode.Paused && configuration.MicrophoneDeviceId == original.Id &&
                    new FileInfo(scope.Factory.Paths[0]).Length > 0;
                return Task.FromResult<RecordingConfiguration?>(scenario == "cancel" ? null : configuration);
            };
            scope.Factory.FailStopNext = scenario == "save-failure";
            using var scan = new ManualResetEventSlim();
            var retry = main.RetryOriginalMicAsync(() =>
            {
                if (!scan.Wait(TimeSpan.FromSeconds(4))) throw new TimeoutException();
                return scenario switch { "missing" => [other], "duplicate" => [original,original], _ => [other,original] };
            });
            if (scenario == "recovered") main.AcceptLiveAudio(live with { Frames = 115 });
            if (scenario == "stopped") await main.TogglePauseResumeAsync();
            scan.Set();
            await retry;
            Assert.Equal(scenario is "same" or "cancel" ? 1 : 0, checks);
            if (checks > 0) Assert.True(approved);
            Assert.Equal(scenario == "same" ? 2 : 1, scope.Factory.Paths.Count);
            Assert.Equal(original.Id, main.SelectedMicrophone?.Id);
            if (scenario is "duplicate" or "missing") Assert.Equal(main.Strings["LiveRetryMissing"], main.LiveNotice);
            if (scenario == "same") Assert.Equal(original.Id, scope.Recorder.CurrentSession!.Configuration.MicrophoneDeviceId);
            Assert.Equal(scenario is not ("cancel" or "save-failure" or "stopped"), main.IsRecording);
            if (main.IsRecording) await main.TogglePauseResumeAsync();
            Assert.True(new FileInfo(scope.Factory.Paths[0]).Length > 0);
        }
        finally { main.Cleanup(); }
    }
}
