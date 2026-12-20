// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Infrastructure.Projects;
using ScreenRecorder.Media.Projects;
using ScreenRecorder.Recorder.Services;

namespace ScreenRecorder.Media.Tests;

public partial class RecordingEncoderLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScrubSessionRejectsSameLengthTamperingEvenOnCompletedFrame(bool replace)
    {
        await using var scope = new RecordingScope();
        var (store, manifest, path, bytes) = await ScrubFixture(scope);
        await using var coordinator = new ProjectRecordingCoordinator(scope.Recorder, store, new ProjectProbeStub());
        Assert.True((await coordinator.OpenAsync(manifest)).Success);
        var project = coordinator.Current!;
        var fake = new ScrubStillStub();
        await using var frames = new ProjectFrameService(coordinator, fake);
        async Task<bool> Picture(long at)
        {
            for (int i=0; i<100; i++)
            {
                var reply = await frames.QueryAsync(project.ProjectId, project.Revision, at, quality: ProjectPreviewQuality.P360, scrubbing: true);
                if (reply.Error != null) return false;
                if (reply.HasValidPixels) return true;
                await Task.Delay(10);
            }
            throw new TimeoutException();
        }
        Assert.True(await Picture(0));
        Assert.True(await Picture(500000));
        Assert.True(await Picture(0));
        var mtime = File.GetLastWriteTimeUtc(path);
        await Task.Delay(25);
        bytes[^1] = 7;
        if (replace)
        {
            await File.WriteAllBytesAsync(path+".tmp", bytes);
            File.Move(path+".tmp", path, true);
        }
        else await File.WriteAllBytesAsync(path, bytes);
        File.SetLastWriteTimeUtc(path, mtime);
        Assert.False(await Picture(0));
        Assert.False(await Picture(500000));
        Assert.Equal(2, fake.Runs);
    }

    private static async Task<(JsonProjectStore, string, string, byte[])> ScrubFixture(RecordingScope scope)
    {
        var store = new JsonProjectStore();
        string manifest, path;
        var bytes = new byte[2048];
        await using (var owner = await store.CreateAsync(scope.Configuration.OutputDirectory, "Integrity"))
        {
            manifest = Path.Combine(owner.ProjectDirectory, "project.opencam");
            const string relative = "sources/fixture.mkv";
            path = Path.Combine(owner.ProjectDirectory, relative);
            await File.WriteAllBytesAsync(path, bytes);
            var source = new ProjectSource { Id = Guid.NewGuid(), SessionId = "a", RelativePath = relative,
                Width = 320, Height = 240, VideoCodec = "h264", FileSize = bytes.Length,
                Sha256 = Convert.ToHexString(SHA256.HashData(bytes)), Timing = new(new(1, 1000), 0, 1000) };
            await owner.SaveAsync(owner.Current with { Revision = 1, Canvas = new(320,240,new(20,1)),
                Sessions = ["a"], Sources = [source], Clips = [new ProjectClip { Id = Guid.NewGuid(),
                    SourceId = source.Id, Name = "a", OutPts = 1000 }] }, 0);
        }
        return (store, manifest, path, bytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScrubSessionBatchesOnlyCompleteWindowsAndDrainsOnSuspend(bool truncate)
    {
        await using var scope = new RecordingScope();
        var (store, manifest, _, _) = await ScrubFixture(scope);
        await using var coordinator = new ProjectRecordingCoordinator(scope.Recorder, store, new ProjectProbeStub());
        Assert.True((await coordinator.OpenAsync(manifest)).Success);
        var project = coordinator.Current!;
        var fake = new ScrubWindowStub(truncate);
        await using var frames = new ProjectFrameService(coordinator, fake);
        async Task<byte> Pixel(int frame)
        {
            for (int i = 0; i < 200; ++i)
            {
                var reply = await frames.QueryAsync(project.ProjectId, project.Revision, frame * 500000L,
                    quality: ProjectPreviewQuality.P360, scrubbing: true);
                Assert.Null(reply.Error);
                if (reply.HasValidPixels) return reply.Rgba![0];
                await Task.Delay(5);
            }
            throw new TimeoutException();
        }
        Assert.Equal(0, await Pixel(0));
        Assert.Equal(truncate ? 0 : 1, await Pixel(1));
        Assert.Equal(truncate ? 0 : 2, await Pixel(2));
        Assert.Equal(truncate ? 3 : 1, fake.Runs);
        Assert.Equal(truncate ? 2 : 1, fake.Windows);
        await frames.SuspendAsync();
        Assert.Equal(0, await Pixel(2));
        fake.Hold = true;
        await frames.QueryAsync(project.ProjectId, project.Revision, 1500000,
            quality: ProjectPreviewQuality.P360, scrubbing: true);
        await fake.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await frames.SuspendAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(fake.Stopped);
        Assert.Equal(0, await Pixel(3));
    }

    private sealed class ScrubWindowStub(bool truncate) : ScrubStillStub, IProjectStreamingMediaProcess
    {
        public int Windows;
        public bool Hold, Stopped;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task RunStreamingAsync(ProjectMediaJob job, FileStream input,
            Func<Stream, CancellationToken, Task> consume, CancellationToken ct)
        {
            ++Windows;
            if (Hold)
            {
                Started.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                finally { Stopped = true; }
            }
            var payload = new byte[job.OutputLimit];
            for (int i = 0; i < 10; ++i) payload[i * payload.Length / 10] = (byte)(i + 1);
            using var stream = new MemoryStream(payload, 0, payload.Length - (truncate ? 1 : 0));
            await consume(stream, ct);
        }
    }

    private class ScrubStillStub : IProjectMediaProcess
    {
        public int Runs;
        public Task<ProjectMediaResult> RunAsync(ProjectMediaJob job, IReadOnlyList<FileStream> inputs,
            FileStream? output, CancellationToken ct)
        {
            Runs++;
            return Task.FromResult(new ProjectMediaResult(new byte[job.OutputLimit],""));
        }
    }
}
