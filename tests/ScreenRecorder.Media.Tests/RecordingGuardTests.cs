// SPDX-License-Identifier: AGPL-3.0-or-later
using Avalonia.Headless.XUnit;
using ScreenRecorder.Core.Models;
using ScreenRecorder.Media.Capture;
using ScreenRecorder.UI.ViewModels;

namespace ScreenRecorder.Media.Tests;

public class RecordingGuardTests
{
    private static LiveMixStatus Healthy() => new(new(Guid.NewGuid(),0,80,75,false,false),
        true,true,true,true,true,80,100,9000);

    [AvaloniaFact]
    public void MissingSamplesOrIntentionalMuteImmediatelyResetSilenceAndNeverCountAsLowVolume()
    {
        var vm = new MainViewModel(forScreenshot:true) { RecordMicrophone = true, RecordSystemAudio = true, IsRecording = true };
        try
        {
            var status = Healthy();
            var quiet = new AudioLevelsSnapshot(new(AudioMeterState.Live,1,1),new(AudioMeterState.Silent,0,0));
            vm.AcceptLiveAudio(status);
            for (int i = 0; i <= 30; i++) vm.ApplyAudioLevels(quiet, TimeSpan.FromSeconds(i));
            Assert.True(vm.IsMicrophoneSilenceWarningActive);
            vm.AcceptLiveAudio(status with { MicFresh = false });
            Assert.False(vm.IsMicrophoneSilenceWarningActive);
            vm.ApplyAudioLevels(quiet with { Microphone = new(AudioMeterState.Live,.9,.9) }, TimeSpan.FromSeconds(30.5));
            Assert.Equal(vm.Strings["AudioMeterUnavailable"], vm.MicrophoneMeterStateText);
            Assert.All(vm.MicrophoneWaveformBars, bar => Assert.Equal(0, bar.Height));
            Assert.Equal(vm.Strings["AudioMeterLive"], vm.SystemAudioMeterStateText);
            for (int i = 31; i <= 70; i++) vm.ApplyAudioLevels(quiet, TimeSpan.FromSeconds(i));
            Assert.False(vm.IsMicrophoneSilenceWarningActive);
            vm.AcceptLiveAudio(status);
            for (int i = 71; i <= 101; i++) vm.ApplyAudioLevels(quiet, TimeSpan.FromSeconds(i));
            Assert.True(vm.IsMicrophoneSilenceWarningActive);
            vm.AcceptLiveAudio(status with { Mix = status.Mix with { MicMuted = true, Revision = 1 } });
            Assert.False(vm.IsMicrophoneSilenceWarningActive);
            Assert.True(vm.IsRecording);
        }
        finally { vm.Cleanup(); }
    }

    [Fact]
    public void HeartbeatIdentifiesIndependentStallsWithoutInferringTheirCause()
    {
        var heartbeat = new OutputHeartbeat();
        heartbeat.Sample(0, 1, 1, 500, true);
        Assert.True(heartbeat.Sample(100, 3, 4, 900, true));
        Assert.True(heartbeat.Sample(3099, 3, 10, 1000, true));
        Assert.False(heartbeat.Sample(3100, 3, 15, 2000, true));
        Assert.Equal(OutputIssue.Video, heartbeat.IssueAt(3100));
        Assert.False(heartbeat.Sample(6100, 4, 15, 3000, true));
        Assert.Equal(OutputIssue.Audio, heartbeat.IssueAt(6100));
        Assert.False(heartbeat.Sample(9100, 6, 22, 3000, true));
        Assert.Equal(OutputIssue.File, heartbeat.IssueAt(9100));
        Assert.Equal(OutputIssue.Progress, heartbeat.IssueAt(12100));
        Assert.True(heartbeat.Sample(12200, 8, 28, 5000, true));
        Assert.Equal(OutputIssue.None, heartbeat.IssueAt(12200));
        var videoOnly = new OutputHeartbeat();
        videoOnly.Sample(0, 0, 0, 10, false);
        Assert.True(videoOnly.Sample(3500, 66, 0, 9000, false));
    }

    [AvaloniaTheory]
    [InlineData(OutputIssue.File, "LiveFileStalled")]
    [InlineData(OutputIssue.Video, "LiveVideoStalled")]
    [InlineData(OutputIssue.Audio, "LiveAudioStalled")]
    [InlineData(OutputIssue.Progress, "LiveWriteUnknown")]
    public void SustainedLossEscalatesAndResetsOnlyAfterHealthyOutput(OutputIssue issue, string key)
    {
        var vm = new MainViewModel(forScreenshot:true) { RecordMicrophone = true, RecordSystemAudio = true, IsRecording = true };
        var status = Healthy();
        try
        {
            vm.AcceptLiveAudio(status, 0);
            var fault = status with { Writing = false, Issue = issue };
            vm.AcceptLiveAudio(fault, 3000);
            Assert.Equal(vm.Strings[key], vm.LiveAudioWarning);
            Assert.Equal(vm.Strings["LiveChecking"], vm.StatusBadgeText);
            vm.AcceptLiveAudio(fault, 12999);
            Assert.Equal(vm.Strings[key], vm.LiveAudioWarning);
            vm.AcceptLiveAudio(null, 13000);
            Assert.Equal(vm.Strings["LiveProgressLong"], vm.LiveAudioWarning);
            Assert.True(vm.IsRecording && vm.CanStopRecording);
            vm.AcceptLiveAudio(status with { Frames = 79 }, 14000);
            Assert.NotNull(vm.LiveAudioWarning);
            vm.AcceptLiveAudio(status with { Frames = 81 }, 15000);
            Assert.Null(vm.LiveAudioWarning);
            Assert.Equal(vm.Strings["StatusRecording"], vm.StatusBadgeText);
            vm.AcceptLiveAudio(null, 18000);
            Assert.Equal(vm.Strings["LiveWriteUnknown"], vm.LiveAudioWarning);
            vm.IsRecording = false;
            Assert.Null(vm.LiveAudioWarning);
        }
        finally { vm.Cleanup(); }
    }

    [AvaloniaFact]
    public void QuietReminderEscalatesOnceAndCancelsWhenSoundReturns()
    {
        var vm = new MainViewModel(forScreenshot:true) { RecordMicrophone = true, RecordSystemAudio = true, IsRecording = true };
        var quiet = new AudioLevelsSnapshot(new(AudioMeterState.Live,1,1), new(AudioMeterState.Silent,0,0));
        try
        {
            vm.AcceptLiveAudio(Healthy());
            for (int i = 0; i <= 125; i++)
            {
                vm.ApplyAudioLevels(quiet, TimeSpan.FromSeconds(i));
                Assert.Equal(i >= 30, vm.IsMicrophoneSilenceWarningActive);
                Assert.Equal(i >= 120, vm.IsMicrophoneSilenceProlonged);
            }
            Assert.Equal(vm.Strings["LiveMicQuietLong"], vm.SilenceAlert);
            Assert.Null(vm.LiveAudioWarning);
            vm.ApplyAudioLevels(quiet with { Microphone = new(AudioMeterState.Live,.3,.35) }, TimeSpan.FromSeconds(126));
            Assert.Null(vm.SilenceAlert);
            Assert.False(vm.IsMicrophoneSilenceProlonged);
            Assert.True(vm.IsRecording);
        }
        finally { vm.Cleanup(); }
    }
}
