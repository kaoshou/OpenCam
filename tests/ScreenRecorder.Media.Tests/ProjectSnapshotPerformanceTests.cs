// SPDX-License-Identifier: AGPL-3.0-or-later
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Media.Projects;
using ScreenRecorder.Core.Models;
using ScreenRecorder.Infrastructure.Projects;
using ScreenRecorder.Recorder.Services;
using ScreenRecorder.UI.Projects;
using System.Text.Json;
using System.Security.Cryptography;

namespace ScreenRecorder.Media.Tests;

public partial class RecordingEncoderLifecycleTests
{
    [Fact]
    public async Task StageThreePublishesValidatedPagesTogether()
    {
        await using var scope = new RecordingScope();
        var store = new JsonProjectStore();
        string manifest;
        await using (var owner = await store.CreateAsync(scope.Configuration.OutputDirectory, "Large"))
        {
            manifest = Path.Combine(owner.ProjectDirectory, "project.opencam");
            var data = new byte[4096];
            var source = new ProjectSource
            {
                Id = Guid.NewGuid(), SessionId = "a", RelativePath = "sources/long.mkv",
                FileSize = data.Length, Sha256 = Convert.ToHexString(SHA256.HashData(data)),
                Width = 640, Height = 360, VideoCodec = "h264", AudioCodec = "aac", Timing = new(new(1, 1000), 0, 32000)
            };
            await File.WriteAllBytesAsync(Path.Combine(owner.ProjectDirectory, source.RelativePath), data);
            await owner.SaveAsync(owner.Current with
            {
                Revision = 1, Canvas = new(640, 360, new(20, 1)), Sessions = ["a"], Sources = [source],
                Clips = [.. Enumerable.Range(0, 205).Select(i => new ProjectClip
                {
                    Id = Guid.NewGuid(), Name = $"c{i}", SourceId = source.Id, OutPts = 1600
                })]
            }, 0);
        }
        await using var coordinator = new ProjectRecordingCoordinator(scope.Recorder, store, new ProjectProbeStub());
        var dispatcher = new ProjectIpcDispatcher(coordinator);
        var client = new ProjectClient((cmd, req, ct) => dispatcher.DispatchAsync(new() {
            MessageType = cmd, PayloadJson = JsonSerializer.Serialize(req) }));
        var vm = new ProjectWorkspaceViewModel(client);
        var observed = new List<int>();
        vm.Clips.CollectionChanged += (_, _) => observed.Add(vm.Clips.Count);
        await vm.OpenAsync(manifest);
        Assert.Equal([205], observed);
        Assert.Equal("c204", vm.Clips[^1].Name);
        Assert.Equal(vm.Clips[0], vm.SelectedClip);
    }

    [Fact]
    public async Task StageThreeVerificationRejectsReplacementAndHonoursCancellationOnReuse()
    {
        var path = Path.GetTempFileName();
        try
        {
            var data = new byte[256 * 1024 + 3];
            await File.WriteAllBytesAsync(path, data);
            var source = new ProjectSource { Id = Guid.NewGuid(), FileSize = data.Length,
                Sha256 = Convert.ToHexString(SHA256.HashData(data)) };
            var verifier = new ProjectSourceVerification();
            using (var first = File.OpenRead(path))
            {
                await verifier.VerifyAsync(first, source, default);
                first.Position = 12;
                await verifier.VerifyAsync(first, source, default);
                Assert.Equal(0, first.Position);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    verifier.VerifyAsync(first, source, new CancellationToken(true)));
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    verifier.VerifyAsync(first, source with { Sha256 = new string('0', 64) }, default));
            }
            var write = File.GetLastWriteTimeUtc(path);
            File.Delete(path);
            data[^1] = 9;
            await File.WriteAllBytesAsync(path, data);
            File.SetLastWriteTimeUtc(path, write);
            using var replaced = File.OpenRead(path);
            await Assert.ThrowsAsync<InvalidDataException>(() => verifier.VerifyAsync(replaced, source, default));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void StageThreeOnlySealedBytesAreCachedAndRefreshAcrossResume()
    {
        var estimates = new RecordingTelemetryStorage();
        var session = new RecordingSession { SessionId = "a", SegmentFilePaths = ["a", "b"] };
        var sizes = new Dictionary<string, long> { ["a"] = 21, ["b"] = 7, ["c"] = 1 };
        int reads = 0;
        long Measure(long now) => estimates.Measure(session, session, now, path => { reads++; return sizes[path]; });
        Assert.Equal(28, Measure(0));
        sizes["b"] = 8;
        Assert.Equal(29, Measure(100));
        Assert.Equal(3, reads);
        session.SegmentFilePaths.Add("c");
        Assert.Equal(30, Measure(200));
        sizes["a"] = 0;
        Assert.Equal(9, Measure(5200));
        session.SessionId = "b";
        sizes["a"] = 10;
        Assert.Equal(19, Measure(5201));
        for (var i = 1; i <= 36000; i++)
        {
            sizes["c"]++;
            Assert.Equal(19 + i, Measure(5201 + 100L * i));
        }
        Assert.True(reads < 38000);
    }
}
