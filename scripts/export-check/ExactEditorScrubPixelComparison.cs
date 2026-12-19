// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using System.Security.Cryptography;
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Media.FFmpeg;
using ScreenRecorder.Media.Projects;
using ScreenRecorder.Infrastructure.IPC;
using ScreenRecorder.Infrastructure.Projects;
using ScreenRecorder.Recorder.Services;
using ScreenRecorder.UI.Projects;

namespace ScreenRecorder.Media.Tests;

public partial class RecordingEncoderLifecycleTests
{
    [Fact]
    public async Task ExactEditorScrubPixelComparison()
    {
        await using var scope = new RecordingScope();
        var ffmpeg = FFmpegDiscovery.FindFFmpegExecutable()!;
        IProjectMediaProcess media = OperatingSystem.IsWindows()
            ? new ScreenRecorder.Platform.Windows.WindowsProjectMediaProcess(ffmpeg)
            : new ScreenRecorder.Platform.macOS.MacProjectMediaProcess(ffmpeg);
        var store = new JsonProjectStore();
        string manifest;
        await using (var owner = await store.CreateAsync(scope.Configuration.OutputDirectory, "Seek"))
        {
            manifest = Path.Combine(owner.ProjectDirectory, "project.opencam");
            const string relative = "sources/colors.mkv";
            var path = Path.Combine(owner.ProjectDirectory, relative);
            File.Copy(Environment.GetEnvironmentVariable("OC_LONG_SOURCE")!,path);
            await using var file=File.OpenRead(path);
            var source = new ProjectSource { Id = Guid.NewGuid(), SessionId = "seek", RelativePath = relative,
                Width = 1280, Height = 720, VideoCodec = "h264", FileSize = new FileInfo(path).Length,
                Sha256 = Convert.ToHexString(await SHA256.HashDataAsync(file)),
                Timing = new(new(1, 1000), 0, 1800000) };
            await owner.SaveAsync(owner.Current with { Revision = 1, Canvas = new(1280, 720, new(20, 1)),
                Sessions = ["seek"], Sources = [source], Clips = [..Enumerable.Range(1, 2).Select(i =>
                    new ProjectClip { Id = Guid.NewGuid(), Name = $"Clip {i}", SourceId = source.Id, OutPts = 1800000 })] }, 0);
        }
        await using var coordinator = new ProjectRecordingCoordinator(scope.Recorder, store, new ProjectProbeStub());
        await using var frames = new ProjectFrameService(coordinator, media);
        var dispatcher = new ProjectIpcDispatcher(coordinator, frames: frames);
        var pipeName = SessionPipeNameFactory.Create(OperatingSystem.IsWindows());
        var secret = AuthenticatedIpc.CreateKey();
        await using var control = new NamedPipeIpcServer(pipeName,secret,dispatcher.DispatchAsync);
        await using var mediaPipe = new NamedPipeIpcServer(pipeName+"-frames",secret,dispatcher.DispatchMediaAsync);
        control.Start();
        mediaPipe.Start();
        await using var client = new NamedPipeIpcClient(pipeName,secret);
        var vm = new ProjectWorkspaceViewModel(new ProjectClient((command, request, ct) =>
            client.SendCommandAsync(command, request, cancellationToken:ct),client.SendProjectFrameAsync));
        await vm.OpenAsync(manifest);
        Assert.Equal(3600 * TimeSpan.TicksPerSecond, vm.DurationTicks);


        var project = coordinator.Current!;
        var original = project.Sources.Single();
        foreach (int first in new[]{18096, 35995, 36000, 71999}) {
            await frames.SuspendAsync();
            foreach (var offset in Enumerable.Range(0, 12)) {
                long ticks = (first + (first==71999 ? -offset : offset))*500000L;
                var (plan,index,frame) = ProjectStillSelection.Create(project,ticks);
                await using var bound=File.OpenRead(Path.Combine(Path.GetDirectoryName(manifest)!,original.RelativePath));
                var still = await media.RunAsync(ProjectMediaJob.PreviewStill(plan,index,frame,640,360),[bound],null,default);
                var expected=Convert.ToHexString(SHA256.HashData(still.Output));
                for(int n=0;;n++) {
                    Assert.True(n<200);
                    var reply=await frames.QueryAsync(project.ProjectId,project.Revision,ticks,quality:ProjectPreviewQuality.P360,scrubbing:true);
                    Assert.Null(reply.Error);
                    if(reply.HasValidPixels) {
                        Assert.Equal(expected,Convert.ToHexString(SHA256.HashData(reply.Rgba!)));
                        break;
                    }
                    await Task.Delay(10);
                }
            }
            Console.WriteLine($"CHECK {first} matched 12 RGBA frames");
        }
            var sourcePath=Path.Combine(Path.GetDirectoryName(manifest)!,original.RelativePath);
        await using var verify=File.OpenRead(sourcePath);
        Assert.Equal(original.Sha256,Convert.ToHexString(await SHA256.HashDataAsync(verify)));
        Console.WriteLine("SOURCE unchanged");
    }
}
