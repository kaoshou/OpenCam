using ScreenRecorder.Core.Projects;
using ScreenRecorder.Infrastructure.IPC;
using ScreenRecorder.UI.Projects;

namespace ScreenRecorder.Media.Tests;

public class ProjectExportPhaseTests
{
    [Theory]
    [InlineData(ScreenRecorder.Core.Localization.AppLanguage.ZhTw, "校驗 GIF")]
    [InlineData(ScreenRecorder.Core.Localization.AppLanguage.EnUs, "Verifying GIF")]
    public void GifVerificationHasLocalizedLabel(ScreenRecorder.Core.Localization.AppLanguage language, string expected)
    {
        var strings = new ScreenRecorder.Core.Localization.LocalizationService { CurrentLanguage = language };
        Assert.Equal(expected, strings["ProjectExportPhaseVerifyingGif"]);
    }

    [Fact]
    public void RunningStatusDistinguishesCopyAudioConversionAndRender()
    {
        var vm = new ProjectWorkspaceViewModel(new ClosedClient());
        var labels = new HashSet<string>();
        foreach (var phase in Enum.GetValues<RecordingExportPhase>())
        {
            vm.ApplyReply(new ProjectReply(true, null, ProjectSnapshot.Closed with {
                Export = new(Guid.NewGuid(), 0, RecordingExportState.Running, .5) { Phase = phase } }));
            labels.Add(vm.ExportStatusText);
            Assert.Contains("50%", vm.ExportStatusText);
        }
        Assert.Equal(7, labels.Count);
        Assert.Contains(labels, label => label.Contains("GIF"));
        Assert.Equal(4, (int)RecordingExportPhase.Verifying); // Existing IPC values stay stable.
        Assert.Equal(5, (int)RecordingExportPhase.VerifyingGif);
    }
    [Theory]
    [InlineData(ScreenRecorder.Core.Localization.AppLanguage.ZhTw,"封裝 MP4")]
    [InlineData(ScreenRecorder.Core.Localization.AppLanguage.EnUs,"Packaging MP4")]
    [InlineData(ScreenRecorder.Core.Localization.AppLanguage.JaJp,"MP4 を作成中")]
    [InlineData(ScreenRecorder.Core.Localization.AppLanguage.ZhCn,"封装 MP4")]
    public void PackagingPhaseHasLocalizedLabel(ScreenRecorder.Core.Localization.AppLanguage language,string expected)
    {
        var strings=new ScreenRecorder.Core.Localization.LocalizationService{CurrentLanguage=language};
        Assert.Equal(expected,strings["ProjectExportPhasePackaging"]);
    }
    [Fact]
    public void TimeEstimateNeedsSustainedProgressAndResetsOnStallPhaseOrNewJob()
    {
        var estimate = new ExportTimeEstimate();
        var job = new RecordingExportStatus(Guid.NewGuid(), 1, RecordingExportState.Running, .1)
            { Phase = RecordingExportPhase.ConvertingAudio };
        TimeSpan? At(double seconds, double fraction) =>
            estimate.Update(job with { Progress = fraction }, TimeSpan.FromSeconds(seconds));
        Assert.Null(At(0, .1));
        Assert.Null(At(1, .15));
        Assert.Equal(TimeSpan.FromSeconds(14), At(4, .3));
        Assert.Null(At(10, .3));
        Assert.Null(At(11, .4));
        Assert.NotNull(At(15, .6));
        job = job with { ExportId = Guid.NewGuid() };
        Assert.Null(At(19, .7));
        job = job with { Phase = RecordingExportPhase.Verifying };
        Assert.Null(At(23, .9));
        Assert.Null(At(27, 1));
    }

    [Theory]
    [InlineData(ScreenRecorder.Core.Localization.AppLanguage.ZhTw, "預估剩餘 01:23")]
    [InlineData(ScreenRecorder.Core.Localization.AppLanguage.EnUs, "About 01:23 left")]
    [InlineData(ScreenRecorder.Core.Localization.AppLanguage.JaJp, "残り約 01:23")]
    [InlineData(ScreenRecorder.Core.Localization.AppLanguage.ZhCn, "预估剩余 01:23")]
    public void RemainingTimeIsLocalized(ScreenRecorder.Core.Localization.AppLanguage language, string expected)
    {
        var strings = new ScreenRecorder.Core.Localization.LocalizationService { CurrentLanguage = language };
        Assert.Equal(expected, strings.GetFormatted("ProjectExportRemaining", "01:23"));
    }

    private sealed class ClosedClient : IProjectClient
    {
        public Task<ProjectReply> SendAsync(string command, ProjectRequest request, CancellationToken ct = default)
            => Task.FromResult(new ProjectReply(true, null, ProjectSnapshot.Closed));
    }
}
