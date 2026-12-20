// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Infrastructure.Recovery;
using ScreenRecorder.Media.FFmpeg;
using ScreenRecorder.Media.Projects;
using ScreenRecorder.Platform.macOS;
using ScreenRecorder.Recorder.Services;

namespace ScreenRecorder.Media.Tests;

public sealed class ExportSpeedTests
{
    private sealed class InlineProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    [MacOsOnlyTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplacingSourceAfterRenderingBlocksPublication(bool gif)
    {
        var root = Directory.CreateTempSubdirectory("OpenCam-source-change-");
        try
        {
            await using var owner = await RecordingContentExportIntegrationTests.SingleClip(root.FullName, true);
            var path = Path.Combine(owner.ProjectDirectory, owner.Current.Sources.Single().RelativePath);
            var output = root.CreateSubdirectory("out");
            var keep = Path.Combine(output.FullName, "existing.mp4");
            File.WriteAllText(keep, "keep");
            var process = new MacProjectMediaProcess(FFmpegDiscovery.FindFFmpegExecutable()!);
            IRecordingContentExporter exporter = gif ? new ProjectGifExporter(process, new(480, 10))
                : new ProjectFfmpegExporter(process, new(Mp4ExportQuality.Standard));
            var replaced = false;
            var progress = new InlineProgress(value =>
            {
                if (value < .9 || replaced) return;
                File.Move(path, path + ".original");
                File.Copy(path + ".original", path);
                replaced = true;
            });
            await Assert.ThrowsAnyAsync<IOException>(() => exporter.ExportAsync(owner, owner.Current,
                output.FullName, Guid.NewGuid(), progress, default));
            Assert.True(replaced);
            Assert.Equal(keep, Assert.Single(Directory.GetFiles(output.FullName)));
            Assert.Equal("keep", File.ReadAllText(keep));
            Assert.Equal(File.ReadAllBytes(path + ".original"), File.ReadAllBytes(path));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void AacBatchesCoverEveryPartExactlyOnceWithoutConcurrentSeeks()
    {
        for (var count = 0; count <= 24; count++)
        for (var workers = 1; workers <= 4; workers++)
        {
            var expected = Enumerable.Range(0, Math.Max(0, count * 2 - 1)).ToArray();
            var seen = new List<int>();
            foreach (var batch in ProjectFfmpegExporter.AacBatches(count, workers))
            {
                Assert.InRange(batch.Length, 1, workers);
                var handles = new HashSet<int>();
                foreach (var part in batch)
                {
                    Assert.True(handles.Add(part / 2));
                    if (part % 2 != 0) Assert.True(handles.Add(part / 2 + 1));
                    seen.Add(part);
                }
            }
            if (workers == 1) Assert.Equal(expected, seen);
            Assert.Equal(expected, seen.Order());
        }
    }

    [Fact]
    public async Task FingerprintsFollowTimelineOrderAndRejectTamperedCopies()
    {
        var root = Directory.CreateTempSubdirectory("OpenCam-bound-inputs-");
        try
        {
            var project = ProjectExportStrategyTests.Project(3);
            var bytes = new byte[4 * 1024 * 1024];
            var source = project.Sources[0] with { FileSize = bytes.Length,
                Sha256 = Convert.ToHexString(SHA256.HashData(bytes)) };
            var second = source with { Id = Guid.NewGuid(), RelativePath = "sources/b.mkv" };
            var plan = ProjectRenderPlan.Create(project with { Sources = [source, second],
                Clips = [project.Clips[0], project.Clips[1] with { SourceId = second.Id }, project.Clips[2]] });
            var a = Path.Combine(root.FullName, "a");
            var b = Path.Combine(root.FullName, "b");
            File.WriteAllBytes(a, bytes);
            File.WriteAllBytes(b, bytes);
            using var first = File.OpenRead(a);
            using var last = File.OpenRead(a);
            using (var middle = File.OpenRead(b))
            {
                FileStream[] files = [first, middle, last];
                var stamps = await ProjectFfmpegExporter.VerifyTimelineSourcesAsync(plan, files, default);
                Assert.Equal(files.Select(PreviewSourceStamp.Read), stamps);
                Assert.All(files, file => Assert.Equal(0, file.Position));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    ProjectFfmpegExporter.VerifyTimelineSourcesAsync(plan, files, new CancellationToken(true)));
            }
            bytes[^1]++;
            File.WriteAllBytes(b, bytes);
            using var changed = File.OpenRead(b);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                ProjectFfmpegExporter.VerifyTimelineSourcesAsync(plan, [first, changed, last], default));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SpliceChecksUseIndependentReadersAndDrainAllWorkers(bool fail)
    {
        var project = ProjectExportStrategyTests.Project(12);
        project = project with
        {
            Sources = [project.Sources[0] with { Timing = new(new(1, 1000), 0, 6400) }],
            Clips = [..project.Clips.Select(c => c with { OutPts = 6400 })]
        };
        var input = ProjectExportStrategyTests.Evidence();
        input = input with
        {
            Video = input.Video with { PacketCount = 192, EndPts = 6400 },
            Audio = input.Audio! with { PacketCount = 300, EndPts = 6400, RegularAac = true,
                PacketHash = new string('1', 64) }
        };
        var plan = ProjectRenderPlan.Create(project);
        var join = ProjectSmartJoin.TryPlan(plan, Enumerable.Repeat(input, 12).ToArray());
        Assert.NotNull(join);
        Assert.Equal(12, join.Copies);
        var path = Path.GetTempFileName();
        var sources = Enumerable.Range(0, 12).Select(_ => File.OpenRead(path)).ToArray();
        var extra = new List<FileStream>();
        try
        {
            using var output = File.OpenRead(path);
            var busy = new HashSet<FileStream>();
            var calls = 0;
            async Task Read(FileStream file)
            {
                lock (busy) Assert.True(busy.Add(file));
                try
                {
                    Interlocked.Increment(ref calls);
                    await Task.Yield();
                    if (fail && file == sources[1]) throw new IOException("simulated read failure");
                }
                finally { lock (busy) busy.Remove(file); }
            }
            FileStream Open()
            {
                var stream = File.OpenRead(path);
                extra.Add(stream);
                return stream;
            }
            Task Verify() => ProjectSmartJoinCheck.VerifyAsync(new Reader(Read), plan, join, sources, output, default, Open);
            if (fail) await Assert.ThrowsAsync<IOException>(Verify);
            else
            {
                await Verify();
                Assert.Equal(2 * (12 * 2 + 11 * 2), calls);
            }
            Assert.Empty(busy);
            Assert.All(extra, stream => Assert.False(stream.CanRead));
            Assert.True(output.CanRead);
            Assert.All(sources, stream => Assert.True(stream.CanRead));
        }
        finally
        {
            foreach (var stream in sources.Concat(extra)) stream.Dispose();
            File.Delete(path);
        }
    }

    private sealed class Reader(Func<FileStream, Task> read) : IProjectMediaProcess, IProjectMediaWorkerFactory
    {
        private int _active;
        public IProjectMediaProcess CreateWorker() => new Reader(read);
        public async Task<ProjectMediaResult> RunAsync(ProjectMediaJob job, IReadOnlyList<FileStream> inputs,
            FileStream? output, CancellationToken ct)
        {
            Assert.Equal(0, Interlocked.Exchange(ref _active, 1));
            try { await read(Assert.Single(inputs)); }
            finally { Interlocked.Exchange(ref _active, 0); }
            return new(new byte[8], "");
        }
    }

    [Fact]
    public void OnlyStagedMp4ScansReadInFileOrderAndKeepAllChecks()
    {
        var source = ProjectMediaJob.InspectPackets(1024).FileDescriptorArguments();
        Assert.DoesNotContain("-interleaved_read", source);
        Assert.DoesNotContain("-interleaved_read", ProjectMediaJob.InspectGif().FileDescriptorArguments());
        var scan = ProjectMediaJob.InspectPackets(1024, stagedMp4: true).FileDescriptorArguments();
        var count = ProjectMediaJob.InspectEditedMp4().FileDescriptorArguments();
        foreach (var args in new[] { scan, count })
        {
            var option = Array.IndexOf(args, "-interleaved_read");
            Assert.InRange(option, 0, Array.IndexOf(args, "fd:") - 2);
            Assert.Equal("0", args[option + 1]);
        }
        var i = Array.IndexOf(scan, "-interleaved_read");
        Assert.Equal(source, scan.Take(i).Concat(scan.Skip(i + 2)));
        Assert.Contains("-show_packets", scan);
        Assert.Contains("sha256", scan);
        Assert.Contains("-count_frames", count);
    }
}
