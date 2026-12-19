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
    public async Task LongEditorScrubMeasurement()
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

        async Task Settle(long target)
        {
            for (int i=0;i<300;i++) {
                await vm.PollPreviewAsync();
                if (vm.PreviewFrame is {PixelHeight:720} frame && frame.TimelineTicks==target) {
                    Assert.True(frame.Rgba![target/TimeSpan.TicksPerSecond%10<5?2:0]>180);return;
                }
                await Task.Delay(33);
            }
            Assert.Fail("did not settle "+vm.Error);
        }
        var original = coordinator.Current!.Sources.Single();
        var cold=System.Diagnostics.Stopwatch.StartNew();
        await Settle(0);
        Console.WriteLine($"COLD ms={cold.ElapsedMilliseconds}");
        foreach(var mode in new[]{"forward","reverse","near","rewind","repeat"})
        {
            var sw=System.Diagnostics.Stopwatch.StartNew();
            var elapsed = new List<long>(); int displayed=0;long first=-1,previous=-1;
            vm.BeginPreviewScrub();
            int steps=mode=="repeat"?60:100;
            for(int i=0;i<steps;i++) {
                long ms=mode switch {
                    "forward"=>2000+i*36000L, "reverse"=>2000+(99-i)*36000L,
                    "near"=>902000+i*50L, "rewind"=>902000+(99-i)*50L, _=>122000+i%6*12000L
                };
                vm.Seek(ms*TimeSpan.TicksPerMillisecond);
                await vm.PollPreviewAsync();
                if(vm.PreviewFrame is {PixelHeight:360,Rgba:{} pixels} frame && frame.TimelineTicks!=previous) {
                    if(first<0)first=sw.ElapsedMilliseconds;
                    elapsed.Add(sw.ElapsedMilliseconds);
                    previous=frame.TimelineTicks;
                    var sec=previous/TimeSpan.TicksPerSecond;
                    Assert.Equal(vm.Clips[(int)(sec/1800)].Id,frame.ClipId);
                    Assert.True(pixels[sec%10<5?2:0]>180,$"wrong pixels {mode} {previous}");
                    displayed++;
                }
                await Task.Delay(33);
            }
            var held=sw.ElapsedMilliseconds;
            var target=vm.PlayheadTicks;
            await vm.EndPreviewScrubAsync();
            await Settle(target);
            var gaps = elapsed.Zip(elapsed.Skip(1), (x,y)=>y-x).Order().ToArray();
            Assert.True(gaps.Length>0);
            Console.WriteLine($"GAPS {mode} medianMs={gaps[gaps.Length/2]} maxMs={gaps.Last()}");
            Console.WriteLine($"DRAG {mode} steps={steps} heldMs={held} displayed={displayed} firstMs={first} settledMs={sw.ElapsedMilliseconds-held}");
        }
            var sourcePath=Path.Combine(Path.GetDirectoryName(manifest)!,original.RelativePath);
        await using var verify=File.OpenRead(sourcePath);
        Assert.Equal(original.Sha256,Convert.ToHexString(await SHA256.HashDataAsync(verify)));
        Console.WriteLine("SOURCE unchanged");
    }
}
