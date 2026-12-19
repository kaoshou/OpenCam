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
    public async Task LargeMediaTransferSurvivesSlowReaderWithinBoundedBudget()
    {
        var name = SessionPipeNameFactory.Create(OperatingSystem.IsWindows());
        var key = AuthenticatedIpc.CreateKey();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pixels = new byte[3840 * 2160 * 4];
        Random.Shared.NextBytes(pixels);
        await using var server = new NamedPipeIpcServer(name, key, _ => {
            entered.TrySetResult();
            return Task.FromResult(new ProjectReply(true, null, ProjectSnapshot.Closed) {
                Frame = new(0, 0, Guid.NewGuid(), pixels) { PixelWidth = 3840, PixelHeight = 2160 } });
        });
        server.Start();
        using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", name, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await pipe.ConnectAsync(timeout.Token);
        var nonce = await AuthenticatedIpc.ReadChallengeAsync(pipe, key, timeout.Token);
        await AuthenticatedIpc.WriteAsync(pipe, key, nonce, false, new IpcMessage { MessageType = "GetProjectFrame", PayloadJson = "{}" }, timeout.Token);
        await entered.Task.WaitAsync(timeout.Token);
        // Reproduce a reader delayed beyond the control channel's two-second budget.
        await Task.Delay(TimeSpan.FromSeconds(3), timeout.Token);
        var reply = await AuthenticatedMediaIpc.ReadAsync(pipe, key, nonce, timeout.Token);
        Assert.True(reply.Success);
        Assert.Equal(pixels, reply.Frame!.Rgba);
    }

    [Fact]
    public async Task StalledMediaTransferReportsItsStageWithoutLoggingPixels()
    {
        var previous = Serilog.Log.Logger;
        var sink = new MediaDiagnosticSink();
        using var logger = new Serilog.LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        Serilog.Log.Logger = logger;
        try
        {
            var name = SessionPipeNameFactory.Create(OperatingSystem.IsWindows());
            var key = AuthenticatedIpc.CreateKey();
            await using var server = new NamedPipeIpcServer(name, key, _ => Task.FromResult(
                new ProjectReply(true, null, ProjectSnapshot.Closed) { Frame = new(0, 0, Guid.NewGuid(), new byte[3840 * 2160 * 4])
                    { PixelWidth = 3840, PixelHeight = 2160 } }));
            server.Start();
            using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", name, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await pipe.ConnectAsync(timeout.Token);
            var nonce = await AuthenticatedIpc.ReadChallengeAsync(pipe, key, timeout.Token);
            await AuthenticatedIpc.WriteAsync(pipe, key, nonce, false, new IpcMessage { MessageType = "GetProjectFrame", PayloadJson = "{}" }, timeout.Token);
            var entry = await sink.Timeout.Task.WaitAsync(timeout.Token);
            Assert.Equal("\"media-response\"", entry.Properties["Stage"].ToString());
            Assert.DoesNotContain("Rgba", entry.RenderMessage());
        }
        finally { Serilog.Log.Logger = previous; }
    }

    private sealed class MediaDiagnosticSink : Serilog.Core.ILogEventSink
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Events { get; } = new();
        public TaskCompletionSource<Serilog.Events.LogEvent> Timeout { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Emit(Serilog.Events.LogEvent entry)
        {
            Events.Enqueue($"{entry.Timestamp:O} {entry.RenderMessage()} {entry.Exception}");
            while (Events.Count > 16) Events.TryDequeue(out _);
            if (entry.Properties.ContainsKey("Stage")) Timeout.TrySetResult(entry);
        }
    }

    private sealed class MediaDiagnosticCapture : IDisposable
    {
        private readonly Serilog.ILogger _previous = Serilog.Log.Logger;
        private readonly Serilog.Core.Logger _logger;
        public MediaDiagnosticSink Sink { get; } = new();
        public MediaDiagnosticCapture()
        {
            _logger = new Serilog.LoggerConfiguration().MinimumLevel.Warning().WriteTo.Sink(Sink).CreateLogger();
            Serilog.Log.Logger = _logger;
        }
        public void Dispose() { Serilog.Log.Logger = _previous; _logger.Dispose(); }
    }

    [Fact]
    public async Task SlowMediaReaderDoesNotBlockStopAndTransfersAreSerialized()
    {
        using var diagnostics = new MediaDiagnosticCapture();
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var name = SessionPipeNameFactory.Create(OperatingSystem.IsWindows());
        var key = AuthenticatedIpc.CreateKey();
        var calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pixels = new byte[3840 * 2160 * 4];
        await using var media = new NamedPipeIpcServer(name + "-frames", key, _ => {
            Interlocked.Increment(ref calls); started.TrySetResult();
            return Task.FromResult(new ProjectReply(true, null, ProjectSnapshot.Closed) {
                Frame = new(0, 0, Guid.NewGuid(), pixels) { PixelWidth = 3840, PixelHeight = 2160 } });
        });
        await using var control = new NamedPipeIpcServer(name, key, _ => Task.FromResult(new IpcResponse { Success = true }));
        media.Start(); control.Start();
        using var slow = new System.IO.Pipes.NamedPipeClientStream(".", name + "-frames", System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await slow.ConnectAsync(timeout.Token);
        var nonce = await AuthenticatedIpc.ReadChallengeAsync(slow, key, timeout.Token);
        await AuthenticatedIpc.WriteAsync(slow, key, nonce, false,
            new IpcMessage { MessageType = "GetProjectFrame", PayloadJson = "{}" }, timeout.Token);
        await started.Task.WaitAsync(timeout.Token);
        await using var client = new NamedPipeIpcClient(name, key);
        var next = client.SendProjectFrameAsync(new(), timeout.Token);
        var stop = await client.SendCommandAsync("StopProjectPreview", new ProjectRequest(), timeoutMs: 500);
        Assert.True(stop.Success, stop.ErrorMessage);
        Assert.Equal(1, Volatile.Read(ref calls));
        var abandonedAt = elapsed.ElapsedMilliseconds;
        slow.Dispose(); // Abandoning the transfer releases its sole slot.
        var reply = await next;
        Assert.True(reply.Success, $"Next frame failed: {reply.Error}; elapsedMs={elapsed.ElapsedMilliseconds}, " +
            $"abandonedAtMs={abandonedAt}, calls={Volatile.Read(ref calls)}; server: {string.Join(" | ", diagnostics.Sink.Events)}");
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task HdPreviewTraversesMediaPipeWithoutRelaxingControlPipe(int pattern)
    {
        using var diagnostics = new MediaDiagnosticCapture();
        var name = SessionPipeNameFactory.Create(OperatingSystem.IsWindows());
        var key = AuthenticatedIpc.CreateKey();
        var width = pattern == 4 ? 3840 : pattern == 3 ? 1920 : 1280;
        var height = pattern == 4 ? 2160 : pattern == 3 ? 1080 : 720;
        var rgba = new byte[width * height * 4];
        Random.Shared.NextBytes(rgba);
        if (pattern == 1)
            for (var i = 0; i < rgba.Length; i += 4)
            { rgba[i] = rgba[i + 1] = rgba[i + 2] = 250; rgba[i + 3] = 255; }
        if (pattern == 2) // Worst-case base64: every character is '+'.
            for (var i = 0; i < rgba.Length; i += 3)
            { rgba[i] = 251; rgba[i + 1] = 239; rgba[i + 2] = 190; }
        var response = new ProjectReply(true, null, ProjectSnapshot.Closed)
            { Frame = new(0, 0, Guid.NewGuid(), rgba) { PixelWidth = width, PixelHeight = height } };
        await using var server = new NamedPipeIpcServer(name + "-frames", key, _ => Task.FromResult(response));
        server.Start();
        await using var client = new NamedPipeIpcClient(name, key);
        var result = await client.SendProjectFrameAsync(new());
        Assert.True(result.Success, $"{result.Error}; {width}x{height}; server: {string.Join(" | ", diagnostics.Sink.Events)}");
        var decoded = result.Frame!;
        Assert.True(decoded.HasValidPixels);
        Assert.Equal(rgba, decoded.Rgba);
        Assert.False((decoded with { PixelWidth = int.MaxValue }).HasValidPixels);
        Assert.False((decoded with { Rgba = new byte[512 * 288 * 4] }).HasValidPixels);
        await using var controlClient = new NamedPipeIpcClient(name + "-frames", key);
        Assert.False((await controlClient.SendCommandAsync("GetProjectFrame", new ProjectRequest())).Success);
    }

    [NativeMediaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProjectFrame_DecodesLiveScrubPixelsAcrossClipsAndSettlesAtFullQuality(bool reverse)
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
            await RecordingContentExportIntegrationTests.Run(ffmpeg, ["-f", "lavfi", "-i",
                "color=c=blue:s=1280x720:r=20:d=5", "-f", "lavfi", "-i", "color=c=red:s=1280x720:r=20:d=5",
                "-filter_complex", "[0:v][1:v]concat=n=2:v=1:a=0[out]", "-map", "[out]", "-c:v", "libx264",
                "-g", "40", "-preset", "ultrafast", path]);
            var source = new ProjectSource { Id = Guid.NewGuid(), SessionId = "seek", RelativePath = relative,
                Width = 1280, Height = 720, VideoCodec = "h264", FileSize = new FileInfo(path).Length,
                Sha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path))),
                Timing = new(new(1, 1000), 0, 10000) };
            await owner.SaveAsync(owner.Current with { Revision = 1, Canvas = new(1280, 720, new(20, 1)),
                Sessions = ["seek"], Sources = [source], Clips = [..Enumerable.Range(1, 2).Select(i =>
                    new ProjectClip { Id = Guid.NewGuid(), Name = $"Clip {i}", SourceId = source.Id, OutPts = 10000 })] }, 0);
        }
        await using var coordinator = new ProjectRecordingCoordinator(scope.Recorder, store, new ProjectProbeStub());
        await using var frames = new ProjectFrameService(coordinator, media);
        var dispatcher = new ProjectIpcDispatcher(coordinator, frames: frames);
        var vm = new ProjectWorkspaceViewModel(new ProjectClient((command, request, ct) =>
            dispatcher.DispatchAsync(new() { MessageType = command, PayloadJson = JsonSerializer.Serialize(request) }),
            (request, ct) => dispatcher.DispatchMediaAsync(new() {
                MessageType = "GetProjectFrame", PayloadJson = JsonSerializer.Serialize(request) })));
        await vm.OpenAsync(manifest);
        Assert.Equal(20 * TimeSpan.TicksPerSecond, vm.DurationTicks);
        async Task Check(int seconds, bool dragging)
        {
            var target = seconds * TimeSpan.TicksPerSecond;
            for (int i = 0; i < 200; i++)
            {
                // Move between every poll, even while the native decoder is busy.
                if (dragging) vm.Seek(target + (reverse ? -1 : 1) * i * 40_000L);
                await vm.PollPreviewAsync();
                if (vm.PreviewFrame is { Rgba: { } pixels } frame &&
                    Math.Abs(frame.TimelineTicks - target) < TimeSpan.TicksPerSecond)
                {
                    Assert.Equal(dragging, vm.IsScrubbingPreview);
                    Assert.Equal(dragging ? 360 : 720, frame.PixelHeight);
                    Assert.Equal(vm.Clips[seconds / 10].Id, frame.ClipId);
                    Assert.True(pixels[seconds % 10 < 5 ? 2 : 0] > 225);
                    if (!dragging) Assert.Equal(target, frame.TimelineTicks);
                    return;
                }
                await Task.Delay(20);
            }
            Assert.Fail($"No preview at {seconds}s, {vm.Error} {vm.PreviewStatus}");
        }
        int[] positions = reverse ? [17, 12, 7, 2] : [2, 7, 12, 17];
        vm.BeginPreviewScrub();
        foreach (int seconds in positions.Take(3)) await Check(seconds, true);
        vm.Seek(positions[^1] * TimeSpan.TicksPerSecond);
        await vm.EndPreviewScrubAsync();
        await Check(positions[^1], false);
    }

    [Fact]
    public async Task ProjectFrame_ContinuousScrubCollectsPendingFramesBeforeRelease()
    {
        await using var scope = new RecordingScope();
        await using var coordinator = new ProjectRecordingCoordinator(scope.Recorder, new JsonProjectStore(), new ProjectProbeStub());
        var decoder = new HeldPcmProcess();
        await using var frames = new ProjectFrameService(coordinator, decoder);
        var dispatcher = new ProjectIpcDispatcher(coordinator, frames: frames);
        var requested = new List<long>();
        var vm = new ProjectWorkspaceViewModel(new ProjectClient((command, request, ct) =>
            dispatcher.DispatchAsync(new() { MessageType = command, PayloadJson = JsonSerializer.Serialize(request) }),
            (request, ct) =>
            {
                requested.Add(request.TimelineTicks);
                return dispatcher.DispatchMediaAsync(new() { MessageType = "GetProjectFrame", PayloadJson = JsonSerializer.Serialize(request) });
            }));
        await vm.CreateAsync(scope.Configuration.OutputDirectory, "Continuous scrub");
        await vm.StartAsync(scope.Configuration);
        await vm.PauseAsync();
        vm.BeginPreviewScrub();
        vm.Seek(1_000_000);
        await vm.DrainPreviewRequestsAsync();
        await decoder.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        // The real service returns an empty frame until polled again
        // with the same key. Moving must not continually cancel that work.
        vm.Seek(2_000_000); vm.Seek(3_000_000);
        await vm.PollPreviewAsync();
        Assert.Equal(new long[] { 1_000_000, 1_000_000 }, requested);
        Assert.False(decoder.Canceled.Task.IsCompleted);
        decoder.Release.SetResult();
        var displayed = new HashSet<long>();
        for (var i = 0; i < 200 && displayed.Count < 3; i++)
        {
            vm.Seek(4_000_000 + i * 20_000);
            await vm.PollPreviewAsync();
            if (vm.PreviewFrame is { HasValidPixels: true } frame) displayed.Add(frame.TimelineTicks);
            await Task.Delay(10);
        }
        Assert.True(vm.IsScrubbingPreview);
        Assert.Contains(1_000_000, displayed);
        Assert.Equal(3, displayed.Count);
        Assert.DoesNotContain(2_000_000, requested);
        vm.Seek(9_000_000);
        await vm.EndPreviewScrubAsync();
        for (var i = 0; i < 200 && vm.PreviewFrame?.TimelineTicks != 9_000_000; i++)
        {
            await vm.PollPreviewAsync();
            await Task.Delay(10);
        }
        Assert.Equal(9_000_000, vm.PreviewFrame?.TimelineTicks);
        await vm.FinishAsync();
    }

    [Fact]
    public async Task ProjectFrame_SeparateChannelAndResumeCancelsPendingDecode()
    {
        await using var scope = new RecordingScope();
        await using var coordinator = new ProjectRecordingCoordinator(scope.Recorder, new JsonProjectStore(), new ProjectProbeStub());
        var decoder = new HeldPcmProcess();
        await using var frames = new ProjectFrameService(coordinator, decoder);
        var dispatcher = new ProjectIpcDispatcher(coordinator, frames: frames);
        var vm = new ProjectWorkspaceViewModel(new ProjectClient((command, request, ct) =>
            dispatcher.DispatchAsync(new() { MessageType = command, PayloadJson = JsonSerializer.Serialize(request) })));
        await vm.CreateAsync(scope.Configuration.OutputDirectory, "Frame preview");
        await vm.StartAsync(scope.Configuration);
        await vm.PauseAsync();
        var request = new ProjectRequest { ProjectId = vm.State.ProjectId, ExpectedRevision = vm.State.Revision,
            ServerInstanceId = vm.State.ServerInstanceId, TimelineTicks = 0 };
        var message = new IpcMessage { MessageType = "GetProjectFrame", PayloadJson = JsonSerializer.Serialize(request) };
        Assert.False((await dispatcher.DispatchAsync(message)).Success); // Never pixels on control IPC.
        Assert.True((await dispatcher.DispatchMediaAsync(message)).Success);
        await decoder.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await vm.StartAsync(scope.Configuration).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(decoder.Canceled.Task.IsCompleted);
        Assert.False((await dispatcher.DispatchMediaAsync(message)).Success);
        await vm.FinishAsync();
    }

    [Fact]
    public async Task ProjectFrame_SnapshotAndBoundsAreCheckedBeforeDecoding()
    {
        await using var scope = new RecordingScope();
        await using var coordinator = new ProjectRecordingCoordinator(scope.Recorder, new JsonProjectStore(), new ProjectProbeStub());
        var decoder = new HeldPcmProcess();
        await using var frames = new ProjectFrameService(coordinator, decoder);
        var dispatcher = new ProjectIpcDispatcher(coordinator, frames: frames);
        var vm = new ProjectWorkspaceViewModel(new ProjectClient((command, request, ct) =>
            dispatcher.DispatchAsync(new() { MessageType = command, PayloadJson = JsonSerializer.Serialize(request) })));
        await vm.CreateAsync(scope.Configuration.OutputDirectory, "Frame bounds");
        await vm.StartAsync(scope.Configuration);
        await vm.PauseAsync();
        var valid = new ProjectRequest { ProjectId = vm.State.ProjectId, ExpectedRevision = vm.State.Revision,
            ServerInstanceId = vm.State.ServerInstanceId };
        foreach (var request in new[] { valid with { ExpectedRevision = -1 }, valid with { TimelineTicks = -1 },
                     valid with { ServerInstanceId = Guid.NewGuid() }, valid with { TimelineTicks = long.MaxValue } })
            Assert.False((await dispatcher.DispatchMediaAsync(new() { MessageType = "GetProjectFrame",
                PayloadJson = JsonSerializer.Serialize(request) })).Success);
        Assert.False(decoder.Started.Task.IsCompleted);
        await vm.FinishAsync();
    }
}
