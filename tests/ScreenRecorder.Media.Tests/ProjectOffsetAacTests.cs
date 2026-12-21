// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using System.Text;
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Infrastructure.Projects;
using ScreenRecorder.Media.FFmpeg;
using ScreenRecorder.Platform.macOS;
using ScreenRecorder.Platform.Windows;
using ScreenRecorder.Recorder.Services;
using ScreenRecorder.Media.Projects;

namespace ScreenRecorder.Media.Tests;

public class ProjectOffsetAacTests
{
    [Fact]
    public void FirstUncutOffsetRangeKeepsItsOriginalHeadWithExactSkipAndDigest()
    {
        var (plan, evidence) = Recording();
        evidence[0] = evidence[0] with { Audio = evidence[0].Audio! with { OffsetHeadHash = new string('a', 64) } };
        var join = Assert.IsType<ProjectSmartJoin>(ProjectSmartJoin.TryPlan(plan, evidence, 6));
        var first = join.Chunks[0];
        Assert.Equal(0, first.Start);
        Assert.Equal(0, first.CopyFromMs);
        Assert.Equal(99463, first.CopyUnits);
        Assert.Equal(1008, join.SkipSamples);
        Assert.Equal(0, join.Priming);
        Assert.Equal(first.CopyUnits * 1024 - 1008, first.End);
        Assert.Equal(first.End, join.CopiedSamples);
        Assert.Equal(first.End, join.Chunks[1].Start);
        Assert.Equal(first.End - ProjectSmartJoin.Overlap, join.Chunks[1].ReadStart);
        using var verifier = new ProjectRemuxVerifier.OffsetAudioVerifier(join, evidence);
        Assert.Throws<ProjectRemuxIncompatibleException>(() =>
            verifier.Observe(24 * 1024 - 1008, "SHA256:" + new string('0', 64)));
    }

    [Fact]
    public void DistributedDecodeRequiresExactStartOverlapAndFinalPacket()
    {
        var (plan, evidence) = Recording();
        var join = Assert.IsType<ProjectSmartJoin>(ProjectSmartJoin.TryPlan(plan, evidence, 6));
        const long split = 102400;
        void Check(string text, bool tail) =>
            ProjectMediaJob.CheckDecodedRange(Encoding.ASCII.GetBytes(text), join, split, tail);
        var head = "0\r\n" + string.Join("\n", Enumerable.Range(0, 100).Select(i => 16 + i * 1024));
        Check(head, false);
        Assert.Throws<ProjectRemuxIncompatibleException>(() => Check(head[3..], false));
        Assert.Throws<ProjectRemuxIncompatibleException>(() => Check(head.Replace("\n1040\n", "\n"), false));
        Assert.Throws<ProjectRemuxIncompatibleException>(() => Check(head + "\n102416", false));
        var tail = string.Join("\n", Enumerable.Range(0, 234107 - 44).Select(i => 16L + (43 + i) * 1024));
        Check(tail, true);
        Assert.Throws<ProjectRemuxIncompatibleException>(() => Check(tail[..tail.LastIndexOf('\n')], true));
        Assert.Throws<ProjectRemuxIncompatibleException>(() => Check(tail[tail.IndexOf("61456\n", StringComparison.Ordinal)..], true));
        Assert.Throws<ProjectRemuxIncompatibleException>(() => Check("16\n16\n", true));
        Assert.Throws<ProjectRemuxIncompatibleException>(() => Check("", true));
    }

    [Fact]
    public void ResourceLimitsAvoidExtraReadersUnderPressure()
    {
        const long gb = 1024L * 1024 * 1024;
        const long samples = 48000L * 3600;
        Assert.True(ProjectFfmpegExporter.CanDistributeChecks(8, samples, 8 * gb, 4 * gb, 7 * gb));
        Assert.False(ProjectFfmpegExporter.CanDistributeChecks(4, samples, 8 * gb, 4 * gb, 7 * gb));
        Assert.False(ProjectFfmpegExporter.CanDistributeChecks(8, samples, 3 * gb, 0, 0));
        Assert.False(ProjectFfmpegExporter.CanDistributeChecks(8, samples, 8 * gb, 7 * gb, 7 * gb));
        Assert.False(ProjectFfmpegExporter.CanDistributeChecks(8, samples / 10, 8 * gb, 0, 0));
        Assert.False(ProjectFfmpegExporter.CanDistributeChecks(8, samples * 5, 8 * gb, 0, 0));
        Assert.True(ProjectSourceVerification.IsSlow(64 * 1024 * 1024, TimeSpan.FromSeconds(2)));
        Assert.False(ProjectSourceVerification.IsSlow(64 * 1024 * 1024, TimeSpan.FromMilliseconds(100)));
    }

    [Theory]
    [InlineData(42, 42, "", true)]
    [InlineData(43, 43, "", false)]
    [InlineData(42, 41, "", false)]
    [InlineData(42, 42, "|flags=C", false)]
    [InlineData(42, 42, "|discard_padding=1", false)]
    [InlineData(42, 42, "|skip_samples=1024", false)]
    [InlineData(64, 64, "", false)]
    public async Task RequiresEveryPacketOnFloorClock(int pts, int dts, string extra, bool expected)
    {
        var text = "packet|stream_index=0|pts=21|dts=21|duration=50|flags=K__\n" +
            "packet|stream_index=1|pts=0|dts=0|duration=21\n" +
            "packet|stream_index=1|pts=21|dts=21|duration=21\n" +
            $"packet|stream_index=1|pts={pts}|dts={dts}|duration=21{extra}\n" +
            "stream|index=0|codec_type=video|codec_name=h264|time_base=1/1000\n" +
            "stream|index=1|codec_type=audio|codec_name=aac|profile=LC|sample_rate=48000|channels=2|time_base=1/1000";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        var evidence = await ProjectPacketInspector.ParseAsync(stream, default);
        Assert.Equal(expected, evidence.Audio!.FloorTimestampAac);
    }

    private sealed class RangeProbe(string fields) : IProjectMediaProcess
    {
        public Task<ProjectMediaResult> RunAsync(ProjectMediaJob job, IReadOnlyList<FileStream> boundInputs,
            FileStream? boundOutput, CancellationToken ct) =>
            Task.FromResult(new ProjectMediaResult(Encoding.UTF8.GetBytes(fields), ""));
    }

    [Theory]
    [InlineData(50000, 50, -1024, true)]
    [InlineData(49999, 50, -1024, false)] // Same number of packets, one missing sample.
    [InlineData(50000, 49, -1024, false)]
    [InlineData(50000, 50, -2112, false)]
    public async Task ChecksPrivateAudioRangeBeforeRewritingTimestamps(int samples, int count, int delay, bool valid)
    {
        var probe = new RangeProbe($"packet|pts={delay}\nstream|codec_name=aac|profile=LC|channels=2|" +
            $"time_base=1/48000|nb_frames={count}|duration_ts={samples}\n");
        var chunk = new ProjectSmartJoin.Chunk(0, 50000, 0, 50000, 0, 0);
        using var spool = new FileStream(Path.GetTempFileName(), FileMode.Open, FileAccess.Read,
            FileShare.None, 4096, FileOptions.DeleteOnClose);
        Assert.Equal(valid, await ProjectMediaJob.CheckOffsetAacAsync(probe, spool, chunk, default));
    }

    // Actual millisecond durations and packet counts of a three-part 20 fps recording.
    static (ProjectRenderPlan Plan, ProjectSourceEvidence[] Evidence) Recording()
    {
        int[] ms = [2122400, 1065650, 1806200];
        int[] counts = [99487, 49951, 84665];
        var project = ProjectExportStrategyTests.Project(3);
        var sources = ms.Select((duration, i) => project.Sources[0] with
        {
            Id = Guid.NewGuid(), RelativePath = $"sources/{i}.mkv",
            Timing = new(new(1, 1000), 21, duration)
        }).ToArray();
        var plan = ProjectRenderPlan.Create(project with
        {
            Canvas = new(64, 36, new(20, 1)), Sources = [.. sources],
            Clips = [.. project.Clips.Select((clip, i) => clip with
                { SourceId = sources[i].Id, InPts = 21, OutPts = ms[i] + 21 })]
        });
        var input = ProjectExportStrategyTests.Evidence();
        var evidence = ms.Select((duration, i) => input with
        {
            Video = input.Video with { FirstPts = 21, EndPts = duration + 21, FrameRate = "20/1",
                PacketCount = duration / 50, MaximumDuration = 50 },
            Audio = input.Audio! with { PacketCount = counts[i], FloorTimestampAac = true,
                EndPts = (counts[i] - 1L) * 1024 / 48 + 21, MaximumDuration = 21, PacketHash = new string('a', 64),
                OffsetBodyHash = new string('b', 64) }
        }).ToArray();
        return (plan, evidence);
    }

    [Fact]
    public void ParallelRangesPreserveMeasuredTailAndExactClock()
    {
        var (plan, evidence) = Recording();
        var join = Assert.IsType<ProjectSmartJoin>(ProjectSmartJoin.TryPlan(plan, evidence, 6));
        Assert.True(join.IsOffsetAac);
        Assert.Equal(-.021, join.VideoOffset, 8);
        var copy = Assert.Single(join.Chunks, c => c.CopyFromMs.HasValue);
        Assert.Equal(0, copy.First);
        Assert.Equal(533, copy.CopyFromMs);
        Assert.Equal(1008, join.LeadingSamples);
        Assert.Equal((99487L - 25 - 24) * 1024, join.CopiedSamples);
        Assert.Equal(2032, join.SkipSamples);
        Assert.Equal(239724000, join.TotalSamples);
        Assert.Equal(0, join.Chunks[0].Start);
        Assert.Equal(join.TotalSamples, join.Chunks[^1].End);
        foreach (var (left, right) in join.Chunks.Zip(join.Chunks.Skip(1)))
        {
            Assert.Equal(left.End, right.Start);
            Assert.Equal(0, (left.End + join.LeadingSamples) % 1024);
            var sides = left.CopyFromMs.HasValue || right.CopyFromMs.HasValue ? 1 : 2;
            Assert.Equal(sides * ProjectSmartJoin.Overlap, left.ReadEnd - right.ReadStart);
        }
        int[] gaps = [1520, 2384, 1648];
        for (int i = 0; i < gaps.Length; i++)
        {
            long end = plan.Clips[i].EndAudioSample;
            Assert.Equal(gaps[i], join.PaddingFor(i, end - 4096, end));
            Assert.Equal(0, join.PaddingFor(i, end - 4096, end - gaps[i]));
            Assert.Equal(17, join.PaddingFor(i, end - 17, end));
        }
    }

    [Fact]
    public void AlignsLaterClipWithoutRoundingAndRejectsIncompleteOrCorruptCopies()
    {
        var (plan, evidence) = Recording();
        evidence[0] = evidence[0] with { Audio = evidence[0].Audio! with { OffsetBodyHash = "" } };
        var join = Assert.IsType<ProjectSmartJoin>(ProjectSmartJoin.TryPlan(plan, evidence, 6));
        var copy = Assert.Single(join.Chunks, c => c.CopyFromMs.HasValue);
        Assert.Equal(2, copy.First);
        Assert.Equal(144, join.LeadingSamples);
        Assert.Equal(25 * 1024 - 1008, copy.Start - plan.Clips[2].StartAudioSample);
        Assert.Equal((84665L - 49) * 1024, join.CopiedSamples);
        using var verifier = new ProjectRemuxVerifier.OffsetAudioVerifier(join, evidence);
        Assert.Throws<ProjectRemuxIncompatibleException>(verifier.Complete);
        Assert.Throws<ProjectRemuxIncompatibleException>(() => verifier.Observe(copy.Start, ""));
        Assert.Throws<ProjectRemuxIncompatibleException>(() =>
            verifier.Observe(copy.End - 1024, "SHA256:" + new string('0', 64)));
        for (int i = 1; i < evidence.Length; i++)
            evidence[i] = evidence[i] with { Audio = evidence[i].Audio! with { OffsetBodyHash = "" } };
        var safe = Assert.IsType<ProjectSmartJoin>(ProjectSmartJoin.TryPlan(plan, evidence, 6));
        Assert.Equal(0, safe.CopiedSamples);
        Assert.Equal(0, safe.LeadingSamples);
    }

    [Theory]
    [InlineData(1024, 3072, true)]
    [InlineData(1056, 3168, false)]
    [InlineData(1023, 3072, false)]
    [InlineData(1024, 3071, false)]
    public async Task CopySpoolRequiresCompleteUnits(int firstDuration, int total, bool accept)
    {
        var chunk = new ProjectSmartJoin.Chunk(0, 3072, 0, 3072, 0, 0, CopyFromMs: 533);
        using var file = File.OpenRead(typeof(ProjectSmartJoin).Assembly.Location);
        var probe = new RangeProbe($"packet|pts=0|duration={firstDuration}\nstream|codec_name=aac|profile=LC|" +
            $"channels=2|time_base=1/48000|nb_frames=3|duration_ts={total}");
        Assert.Equal(accept, await ProjectMediaJob.CheckOffsetAacAsync(probe, file, chunk, default));
    }

    [Fact]
    public async Task ShortDecodeCannotPassAsComplete()
    {
        var (plan, evidence) = Recording();
        var join = Assert.IsType<ProjectSmartJoin>(ProjectSmartJoin.TryPlan(plan, evidence, 6));
        using var file = File.OpenRead(typeof(ProjectSmartJoin).Assembly.Location);
        await ProjectMediaJob.VerifyCopiedAacAsync(new RangeProbe("stream|nb_read_frames=234107"), file, join, default);
        await Assert.ThrowsAsync<ProjectRemuxIncompatibleException>(() =>
            ProjectMediaJob.VerifyCopiedAacAsync(new RangeProbe("stream|nb_read_frames=234106"), file, join, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProjectMediaJob.VerifyCopiedAacAsync(new RangeProbe(""), file, join, new CancellationToken(true)));
    }

    [Fact]
    public void SmartJoinEncodesBridgesAndRangesAtRecordingRate()
    {
        var (plan, evidence) = Recording();
        var join = Assert.IsType<ProjectSmartJoin>(ProjectSmartJoin.TryPlan(plan, evidence, 6));
        Assert.Contains("192k", ProjectMediaJob.EncodeAacBridge(480 * 1024).FileDescriptorArguments());
        Assert.Contains("192k", ProjectMediaJob.EncodeAacChunk(plan, join.Chunks[0], join: join).FileDescriptorArguments());
    }

    [Fact]
    public void UnverifiedOrInconsistentTimelinesKeepOriginalPath()
    {
        var (plan, evidence) = Recording();
        Assert.Null(ProjectSmartJoin.TryPlan(plan, evidence, 1));
        var second = evidence[1];
        var audio = second.Audio!;
        foreach (var item in new[] {
            second with { Audio = audio with { FloorTimestampAac = false } },
            second with { Audio = audio with { PacketCount = audio.PacketCount - 4 } },
            second with { Audio = audio with { PacketCount = audio.PacketCount + 4 } },
            second with { Audio = audio with { InitialSkipSamples = 1024 } },
            second with { Audio = audio with { PacketHash = "" } },
            second with { Video = second.Video with { FirstPts = 22 } },
            second with { FormatStartSeconds = .001 }
        })
        {
            evidence[1] = item;
            Assert.Null(ProjectSmartJoin.TryPlan(plan, evidence, 6));
        }
    }
}

public partial class ProjectConcatExportTests
{
    [Theory]
    [InlineData(2, 1, true)]
    [InlineData(3, 1, false)]
    [InlineData(2, 0, false)]
    public async Task SplitTrackScansVerifyCountAndPacketOwnership(int streams, int audioIndex, bool valid)
    {
        var format = $"format|start_time=0|nb_streams={streams}\r\n";
        var video = new ProbeText("packet|stream_index=0|pts=0|dts=0|duration=800|flags=K\r\n" +
            "stream|index=0|codec_type=video|codec_name=h264|time_base=1/16000\r\n" + format);
        var audio = new ProbeText($"packet|stream_index={audioIndex}|pts=0|dts=0|duration=1024\n" +
            "stream|index=1|codec_type=audio|codec_name=aac|time_base=1/48000\n" + format);
        using var first = File.OpenRead(typeof(ProjectSmartJoin).Assembly.Location);
        using var second = File.OpenRead(typeof(ProjectSmartJoin).Assembly.Location);
        Task<ProjectSourceEvidence> Run() => ProjectPacketInspector.InspectTracksAsync(video, first,
            audio, second, default, (_, _, _) => { }, (_, _) => { });
        if (!valid) { await Assert.ThrowsAsync<InvalidDataException>(Run); return; }
        var actual = await Run();
        Assert.Equal("h264", actual.Video.Codec);
        Assert.Equal("aac", actual.Audio!.Codec);
        Assert.Equal(1, video.Probes);
        Assert.Equal(1, audio.Probes);
    }

    [Fact]
    public async Task PipelineChecksRepeatedFilesBeforeProbingEitherOne()
    {
        var project = ProjectExportStrategyTests.Project(2);
        var file = typeof(ProjectSmartJoin).Assembly.Location;
        var bytes = await File.ReadAllBytesAsync(file);
        var source = project.Sources[0] with { FileSize = bytes.Length, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)) };
        var plan = ProjectRenderPlan.Create(project with { Sources = [source] });
        var calls = 0;
        var media = new InspectWorker((_, _) => { calls++; throw new InvalidOperationException(); });
        using var first = File.OpenRead(file);
        using var changed = new FileStream(Path.GetTempFileName(), FileMode.Open, FileAccess.ReadWrite,
            FileShare.None, 4096, FileOptions.DeleteOnClose);
        bytes[0] ^= 1;
        await changed.WriteAsync(bytes);
        await changed.FlushAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => new ProjectFfmpegExporter(media)
            .InspectTimelineAsync(media, plan, [first, changed], false, default, new ProjectSourceVerification(),
                new ScreenRecorder.Infrastructure.Recovery.PreviewSourceStamp?[2]));
        Assert.Equal(0, calls);
    }

    private sealed class BadIndexOnce(IProjectMediaProcess inner) :
        IProjectMediaProcess, IProjectStreamingMediaProcess, IProjectMediaWorkerFactory
    {
        public int Muxes, Checks;
        public IProjectMediaProcess CreateWorker() => ((IProjectMediaWorkerFactory)inner).CreateWorker();
        public Task<ProjectMediaResult> RunAsync(ProjectMediaJob job, IReadOnlyList<FileStream> inputs,
            FileStream? output, CancellationToken ct)
        {
            if (job.FileDescriptorArguments().Contains("-bsf:a") &&
                job.FileDescriptorArguments().Contains("concat")) Muxes++;
            return inner.RunAsync(job, inputs, output, ct);
        }
        public Task RunStreamingAsync(ProjectMediaJob job, FileStream file, Func<Stream, CancellationToken, Task> read, CancellationToken ct)
        {
            // Only a smart mux can exercise the smart-join retry. Low-core
            // hosts intentionally take the normalized-audio path instead.
            if (Muxes > 0 && job.FileDescriptorArguments().Contains("-interleaved_read") && ++Checks == 1)
                throw new InvalidDataException("stream 1, contradictionary STSC and STCO");
            return ((IProjectStreamingMediaProcess)inner).RunStreamingAsync(job, file, read, ct);
        }
    }

    [NativeMediaTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task OffsetAacExportKeepsVideoAndHonorsCancellation(bool cancel, bool badIndex)
    {
        var root = Directory.CreateTempSubdirectory("OpenCam-offset-");
        try
        {
            await using var owner = await new JsonProjectStore().CreateAsync(root.FullName, "Offset AAC");
            var ffmpeg = FFmpegDiscovery.FindFFmpegExecutable()!;
            IProjectMediaProcess process = OperatingSystem.IsWindows()
                ? new WindowsProjectMediaProcess(ffmpeg) : new MacProjectMediaProcess(ffmpeg);
            var fault = new BadIndexOnce(process);
            if (badIndex) process = fault;
            var sources = new List<ProjectSource>();
            var expected = new List<string>();
            foreach (var frequency in new[] { 440, 880 })
            {
                var relative = $"sources/{frequency}.mkv";
                var path = Path.Combine(owner.ProjectDirectory, relative);
                var encoded = Path.Combine(root.FullName, $"{frequency}-encoded.mkv");
                // Match live AAC packets without the encoder skip metadata that
                // some FFmpeg versions add to a freshly encoded Matroska track.
                var audio = Path.Combine(root.FullName, $"{frequency}.aac");
                await RecordingContentExportIntegrationTests.Run(ffmpeg, [
                    "-f", "lavfi", "-i", $"sine=f={frequency}:r=48000:d=31.94", "-ac", "2",
                    "-c:a", "aac", "-f", "adts", audio]);
                await RecordingContentExportIntegrationTests.Run(ffmpeg, [
                    "-f", "lavfi", "-i", "color=blue:s=64x36:r=20:d=32", "-i", audio,
                    "-c:v", "libx264", "-bf", "0", "-c:a", "copy", encoded]);
                // Apply setts to Matroska's millisecond clock. Encoder time bases
                // differ between FFmpeg builds and cannot be assumed to be ms.
                await RecordingContentExportIntegrationTests.Run(ffmpeg, [
                    "-i", encoded, "-c", "copy",
                    "-bsf:a", "setts=ts=trunc(N*1024/48):duration=21",
                    "-bsf:v", "setts=ts=21+N*50:duration=50",
                    "-avoid_negative_ts", "disabled", path]);
                expected.AddRange(await VideoPacketHashes(path));
                var bytes = await File.ReadAllBytesAsync(path);
                sources.Add(new ProjectSource
                {
                    Id = Guid.NewGuid(), SessionId = "fixture", RelativePath = relative,
                    Width = 64, Height = 36, VideoCodec = "h264", AudioCodec = "aac",
                    FileSize = bytes.Length, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)),
                    Timing = new(new(1, 1000), 21, 32000)
                });
            }
            var snapshot = owner.Current with
            {
                Revision = 1, Canvas = new(64, 36, new(20, 1)), Sessions = ["fixture"], Sources = [..sources],
                Clips = [..sources.Select(s => new ProjectClip
                    { Id = Guid.NewGuid(), Name = "test", SourceId = s.Id, InPts = 21, OutPts = 32021 })]
            };
            await owner.SaveAsync(snapshot, 0);
            var destination = Directory.CreateDirectory(Path.Combine(root.FullName, "out")).FullName;
            using var cancellation = new CancellationTokenSource();
            var progress = new PhaseProgress(value => { if (cancel && value > .1) cancellation.Cancel(); });
            using var log = new ExportDiagnostics();
            Task<RecordingExportResult> Run() => new ProjectFfmpegExporter(process).ExportAsync(
                owner, snapshot, destination, Guid.NewGuid(), progress, cancellation.Token);
            if (cancel)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
                Assert.Empty(Directory.GetFiles(destination));
            }
            else
            {
                var result = await Run();
                Assert.True(result.Success, result.Error);
                if (Environment.ProcessorCount >= 4)
                    Assert.True(log.ToString().Contains("Smart join verified"), log.ToString());
                if (badIndex && Environment.ProcessorCount < 4)
                {
                    Assert.Equal(0, fault.Muxes);
                    Assert.Equal(0, fault.Checks);
                }
                if (badIndex && Environment.ProcessorCount >= 4)
                {
                    Assert.Equal(2, fault.Muxes);
                    Assert.Equal(2, fault.Checks);
                }
                Assert.Single(Directory.GetFiles(destination));
                Assert.Equal(expected, await VideoPacketHashes(result.FinalPath!));
            }
            foreach (var source in sources)
                Assert.Equal(source.Sha256, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(
                    Path.Combine(owner.ProjectDirectory, source.RelativePath)))));
        }
        finally { root.Delete(true); }
    }
}
