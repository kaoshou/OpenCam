// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Infrastructure.Projects;
using ScreenRecorder.Media.FFmpeg;
using ScreenRecorder.Media.Projects;
using ScreenRecorder.Platform.macOS;
using ScreenRecorder.Platform.Windows;
using ScreenRecorder.Recorder.Services;

namespace ScreenRecorder.Media.Tests;

public partial class ProjectConcatExportTests
{
    [Theory]
    [InlineData(true, 1, 3900, 1)]
    [InlineData(true, 2, 3900, 1)]
    [InlineData(true, 4, 599, 2)]
    [InlineData(true, 4, 600, 4)]
    [InlineData(true, 4, 3900, 4)]
    [InlineData(true, 6, 3900, 6)]
    [InlineData(true, 32, 3900, 6)]
    [InlineData(false, 4, 3900, 2)]
    [InlineData(false, 8, 3900, 6)]
    public void SmartJoinBoundsAudioWorkersByPlatformLengthAndCpu(bool windows, int cores, int seconds, int expected) =>
        Assert.Equal(expected, ProjectFfmpegExporter.AudioWorkerLimit(windows, cores, seconds * 48000L));

    [NativeMediaTheory]
    [InlineData(4)] // Adjacent pieces of a split
    [InlineData(5)] // Drop a middle range, second piece starts on a keyframe
    [InlineData(6)] // Only re-encode the non-keyframe lead to the next keyframe
    [InlineData(11)] // First clip starts mid-GOP
    [InlineData(12)] // More than one bridge, including a short final piece
    [InlineData(13)] // Decoder configuration differs, keep precise rendering
    [InlineData(14)] // No copied interval, use the existing renderer
    [InlineData(15)] // Millisecond edits on either side of an inter-frame cut
    [InlineData(16)] // First retained frame is an IDR repeated on the canvas grid
    [InlineData(17)] // Cancellation after a temporary lead was created
    [InlineData(18)] // The assembled file fails verification
    [InlineData(19)] // Bridge inspection fails with a real I/O error
    [InlineData(20)] // Grid-aligned deletion, copy AAC on both sides of the gap
    [InlineData(21)] // Out-of-order, overlapping and repeated windows from one input
    [InlineData(22)] // Off-grid end, copy the prefix but protect the cut
    [InlineData(23)] // Aligned outgoing cut, incoming audio is half an AAC packet off
    [InlineData(24)] // Two half-packet offsets cancel; resume copying inside the third clip
    [InlineData(25)] // Same recovery, with a nonzero source offset
    [InlineData(9)] // Volume edit forces rendering at a video seek point
    [InlineData(10)] // Cancel during parallel audio encoding
    [InlineData(8)] // Repeated export cache hit and same-size tampering
    [InlineData(7)] // Many pauses, not aligned to AAC
    [InlineData(0)] // exact AAC boundaries
    [InlineData(1)] // verification mismatch -> normalize audio
    [InlineData(2)] // real I/O failure must propagate
    [InlineData(3)] // cancellation
    public Task SmartJoinChecksDecodedAudioAndProtectsSources(int fault) => RunSmartJoinScenario(fault);

    [MacOsOnlyTheory]
    [InlineData(26)] // Native audio encoder rejected after writing temporary bytes
    [InlineData(27)] // Write errors are never treated as codec incompatibility
    [InlineData(28)] // Completed native job but unexpected priming must be retried in software
    [InlineData(29)] // FFmpeg reports an actual disk error with an encoder name in the prefix
    public Task SmartJoinHandlesAudioToolboxFailures(int fault) => RunSmartJoinScenario(fault);

    private static async Task RunSmartJoinScenario(int fault)
    {
        var root = Directory.CreateTempSubdirectory("OpenCam-smart-");
        try
        {
            var ffmpeg = FFmpegDiscovery.FindFFmpegExecutable()!;
            IProjectMediaProcess process = OperatingSystem.IsWindows()
                ? new WindowsProjectMediaProcess(ffmpeg) : new MacProjectMediaProcess(ffmpeg);
            await using var owner = await new JsonProjectStore().CreateAsync(root.FullName, "smart");
            const string relative = "sources/tone.mkv";
            var path = Path.Combine(owner.ProjectDirectory, relative);
            await RecordingContentExportIntegrationTests.Run(ffmpeg, ["-f", "lavfi", "-i",
                "testsrc2=size=128x72:rate=20:duration=8", "-f", "lavfi", "-i",
                $"sine=frequency={(fault >= 20 ? 733 : 750)}:sample_rate=48000:duration=8", "-c:v", "libx264", "-bf", "0", "-g", "40",
                "-preset", "veryfast", "-crf", fault == 13 ? "21" : "23",
                "-ac", "2", "-c:a", "aac", "-b:a", "192k", "-live", "1", "-cluster_time_limit", "1000", path]);
            var hash = SHA256.HashData(await File.ReadAllBytesAsync(path));
            ProjectSourceEvidence evidence;
            await using (var input = File.OpenRead(path))
                evidence = await ProjectPacketInspector.InspectAsync((IProjectStreamingMediaProcess)process, input, default);
            var source = new ProjectSource { Id = Guid.NewGuid(), SessionId = "fixture", RelativePath = relative,
                Width = 128, Height = 72, VideoCodec = "h264", AudioCodec = "aac", FileSize = new FileInfo(path).Length,
                Sha256 = Convert.ToHexString(hash), Timing = new(evidence.Video.TimeBase, 0, evidence.Video.EndPts) };
            var project = owner.Current with { Revision = 1, Canvas = new(128, 72, new(20, 1)),
                Sessions = ["fixture"], Sources = [source],
                Clips = [..Enumerable.Range(0, 3).Select(i => new ProjectClip {
                    Id = Guid.NewGuid(), Name = $"clip {i}", SourceId = source.Id, InPts = 0, OutPts = evidence.Video.EndPts })] };
            await owner.SaveAsync(project, 0);
            var plan = ProjectRenderPlan.Create(project);
            var joined = ProjectSmartJoin.TryPlan(plan, [evidence, evidence, evidence]);
            Assert.NotNull(joined);
            Assert.False(joined.HasTail);
            Assert.Null(ProjectSmartJoin.TryPlan(plan, [evidence,
                evidence with { Audio = evidence.Audio! with { RegularAac = false } }, evidence]));
            if (fault is >= 4 and <= 7 or >= 9)
            {
                ProjectClip Piece(long from, long to) => project.Clips[0] with { Id = Guid.NewGuid(), InPts = from, OutPts = to };
                var pieces = fault switch
                {
                    4 => new[] { Piece(0, 3150), Piece(3150, 8000) },
                    5 => [Piece(0, 3150), Piece(4000, 8000)],
                    9 => [Piece(0, 3150), Piece(4000, 8000) with { Volume = .8 }],
                    6 or 13 or 17 or 18 or 19 => [Piece(0, 3150), Piece(4150, 8000)],
                    11 => [Piece(150, 7000)],
                    12 => [Piece(0, 2100), Piece(2450, 4500), Piece(5050, 5850)],
                    14 => [Piece(150, 950)],
                    15 => [Piece(0, 3141), Piece(4173, 7583)],
                    16 => [Piece(0, 3150), Piece(3973, 7583)],
                    20 => [Piece(0, 3200), Piece(4800, 8000)],
                    21 => [Piece(4000, 7400), Piece(0, 5500), Piece(4000, 7400)],
                    22 => [Piece(0, 3150)],
                    23 => [Piece(0, 3200), Piece(4000, 8000)],
                    24 or 25 => [Piece(0, 4000), Piece(0, 4000),
                        fault == 24 ? Piece(0, 4000) : Piece(1600, 5600)],
                    _ => Enumerable.Range(0, 12).Select(_ => Piece(0, 5750)).ToArray()
                };
                project = project with { Revision = 2, Clips = [..pieces] };
                await owner.SaveAsync(project, 1);
            }
            var destination = Directory.CreateDirectory(Path.Combine(root.FullName, "out")).FullName;
            using var cancellation = new CancellationTokenSource();
            var progress = new PhaseProgress(value => { if (((fault is 3 or 10) && value > .2) || (fault == 17 && value >= .1)) cancellation.Cancel(); });
            // All three repeated clips share one validated source probe.
            var exporter = new ProjectFfmpegExporter(fault switch
            {
                1 or 2 => new FailingFinalProbe(process, fault, 1, once: true),
                18 => new FailingFinalProbe(process, 1, 2, once: true),
                19 => new FailingFinalProbe(process, 2, 1, once: true),
                _ => process
            });
            Task<RecordingExportResult> Run() => exporter.ExportAsync(owner, project, destination,
                Guid.NewGuid(), progress, cancellation.Token);
            var probes = new CountingProbe(process, fault);
            if (fault is 21 or >= 26 and <= 29) exporter = new ProjectFfmpegExporter(probes);
            if (fault == 8)
            {
                var counting = new CountingProbe(process);
                exporter = new ProjectFfmpegExporter(counting);
                Assert.Equal(0, counting.Probes);
                var first = await Run();
                Assert.True(first.Success, first.Error);
                Assert.Equal(2, counting.Probes); // source and first output
                var second = await Run();
                Assert.True(second.Success, second.Error);
                Assert.Equal(3, counting.Probes); // only the second output is new
                await using (var mutate = File.OpenWrite(path))
                    mutate.WriteByte(0);
                await Assert.ThrowsAsync<InvalidDataException>(Run);
                Assert.Equal(3, counting.Probes);
                Assert.Equal(2, Directory.GetFiles(destination).Length);
                return;
            }
            if (fault is 2 or 3 or 10 or 17 or 19 or 27 or 29)
            {
                if (fault is 3 or 10 or 17) await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
                else await Assert.ThrowsAsync<IOException>(Run);
                if (fault is 27 or 29) Assert.True(probes.AttemptedNative);
                Assert.Empty(Directory.GetFiles(destination));
            }
            else
            {
                var result = await Run();
                Assert.True(result.Success, result.Error);
                Assert.Single(Directory.GetFiles(destination));
                if (fault >= 4)
                {
                    if (fault is 26 or 28) Assert.True(probes.AttemptedNative);
                    if (fault == 28) Assert.True(probes.CheckedNative);
                    Assert.Equal(fault is 9 or 13 or 14 or 18, progress.Phases.Contains(RecordingExportPhase.Rendering));
                    if (fault == 21)
                    {
                        Assert.Equal(2, probes.Probes); // one input, one verified MP4
                        var original = await VideoPacketHashes(path);
                        Assert.Equal(original[80..148].Concat(original[..110]).Concat(original[80..148]),
                            await VideoPacketHashes(result.FinalPath!));
                    }
                    if (fault is 20 or 22 or 23 or 24 or 25)
                    {
                        async Task<string[]> AudioHashes(string file)
                        {
                            var data = await RecordingContentExportIntegrationTests.Run(ffmpeg,
                                ["-i", file, "-map", "0:a:0", "-c:a", "copy", "-f", "framehash", "-hash", "sha256", "pipe:1"]);
                            return System.Text.Encoding.UTF8.GetString(data).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                                .Where(line => !line.StartsWith('#')).Select(line => line.Split(',')[^1].Trim()).ToArray();
                        }
                        var original = await AudioHashes(path);
                        var saved = await AudioHashes(result.FinalPath!);
                        Assert.Equal(original[..120], saved[..120]);
                        if (fault is 24 or 25)
                        {
                            // 8s = 375 AAC packets. The second clip cannot be
                            // copied, but both grids coincide again in clip 3.
                            Assert.NotEqual(original[65], saved[253]);
                            int start = fault == 24 ? 41 : 116;
                            Assert.Equal(original[start..(start + 109)], saved[416..525]);
                            Assert.NotEqual(original[0], saved[376]);
                        }
                        else if (fault == 20)
                        {
                            // 1.6 seconds deleted = exactly 75 AAC packets.
                            Assert.Equal(original[255..335], saved[180..260]);
                            Assert.NotEqual(original[150], saved[150]);
                        }
                        else Assert.NotEqual(original[145], saved[145]);
                        if (fault == 23)
                        {
                            Assert.Contains(RecordingExportPhase.ConvertingAudio, progress.Phases);
                            Assert.NotEqual(original[217], saved[180]);
                            Assert.NotEqual(original[218], saved[180]);
                        }
                    }
                    if (fault is 15 or 16)
                    {
                        var original = await VideoPacketHashes(path);
                        var packets = await VideoPacketHashes(result.FinalPath!);
                        Assert.Equal(original[..63], packets[..63]);
                        // At 3.15s the output must still be on the original global frame grid.
                        // Both audio cuts keep the millisecond precision of the saved project.
                        Assert.Equal(fault == 15 ? 132 : 136, packets.Length);
                        Assert.Equal(original[(fault == 15 ? 120 : 80)..152], packets[(fault == 15 ? 100 : 64)..]);
                    }
                    if (fault is 6 or 11 or 12)
                    {
                        // The original tail and every independently decodable portion must
                        // be byte-identical. This also catches accidental full rendering.
                        var original = await VideoPacketHashes(path);
                        var packets = await VideoPacketHashes(result.FinalPath!);
                        var offset = 0;
                        foreach (var clip in project.Clips)
                        {
                            var start = (int)(clip.InPts / 50);
                            var end = (int)(clip.OutPts / 50);
                            var key = Math.Min(end, (start + 39) / 40 * 40);
                            Assert.Equal(original[key..end], packets[(offset + key - start)..(offset + end - start)]);
                            offset += end - start;
                        }
                        Assert.Equal(offset, packets.Length);
                        await RecordingContentExportIntegrationTests.Run(ffmpeg, ["-xerror", "-i", result.FinalPath!, "-f", "null", "-"]);
                    }
                    if (fault == 7) Assert.Contains(RecordingExportPhase.Packaging, progress.Phases);
                    var length = ProjectRenderPlan.Create(project).AudioSampleCount;
                    var decoded = await RecordingContentExportIntegrationTests.Run(ffmpeg, ["-xerror", "-i", result.FinalPath!,
                        "-vn", "-ar", "48000", "-ac", "2", "-f", "f32le", "pipe:1"]);
                    Assert.InRange(decoded.Length / 8L, length, length + 1023);
                    var exportPlan = ProjectRenderPlan.Create(project);
                    foreach (var piece in exportPlan.Clips.Skip(1))
                    {
                        int boundary = checked((int)piece.StartAudioSample);
                        for (int block = boundary - 1024; block < boundary + 1024; block += 256)
                        for (int channel = 0; channel < 2; channel++)
                            Assert.True(Enumerable.Range(block, 256).Max(n =>
                                Math.Abs(BitConverter.ToSingle(decoded, n * 8 + 4 * channel))) > .03);
                    }
                    Assert.Equal(hash, SHA256.HashData(await File.ReadAllBytesAsync(path)));
                    return;
                }
                Assert.Contains(RecordingExportPhase.Packaging, progress.Phases);
                Assert.Equal(fault == 1, progress.Phases.Contains(RecordingExportPhase.ConvertingAudio));
                Assert.DoesNotContain(RecordingExportPhase.Rendering, progress.Phases);
                Assert.True(progress.Values.Zip(progress.Values.Skip(1)).All(p => p.First <= p.Second));
                var pcm = await RecordingContentExportIntegrationTests.Run(ffmpeg, ["-i", result.FinalPath!,
                    "-vn", "-ar", "48000", "-ac", "2", "-f", "f32le", "pipe:1"]);
                Assert.Equal(24 * 48000 * 8, pcm.Length);
                foreach (var second in new[] { 8, 16 })
                    for (var i = -2048; i < 2048; i += 256)
                        Assert.True(Enumerable.Range(0, 256).Max(n =>
                            Math.Abs(BitConverter.ToSingle(pcm, (second * 48000 + i + n) * 8))) > .04);
            }
            Assert.Contains(RecordingExportPhase.Copying, progress.Phases);
            Assert.Equal(hash, SHA256.HashData(await File.ReadAllBytesAsync(path)));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(479, "", true)]
    [InlineData(478, "", false)]
    [InlineData(479, "[aac] Reserved bit set.", false)]
    public async Task NativeAacValidationChecksBeyondTheFirstPacket(int frames, string diagnostic, bool expected)
    {
        await using var file = File.OpenRead(typeof(ProjectSmartJoin).Assembly.Location);
        var probe = new NativeRangeProbe(frames, diagnostic);
        var chunk = new ProjectSmartJoin.Chunk(24 * 1024, 456 * 1024, 0, 480 * 1024, 0, 0);
        Assert.Equal(expected, await ProjectMediaJob.CheckNativeAacAsync(probe, file, chunk, default));
        Assert.True(probe.Decoded);
    }

    private sealed class NativeRangeProbe(int frames, string diagnostic) : IProjectMediaProcess
    {
        public bool Decoded { get; private set; }
        public Task<ProjectMediaResult> RunAsync(ProjectMediaJob job, IReadOnlyList<FileStream> inputs,
            FileStream? output, CancellationToken ct)
        {
            if (job.FileDescriptorArguments().Contains("-count_frames"))
            {
                Decoded = true;
                return Task.FromResult(new ProjectMediaResult(
                    System.Text.Encoding.UTF8.GetBytes($"stream|nb_read_frames={frames}"), diagnostic));
            }
            return Task.FromResult(new ProjectMediaResult(
                "packet|pts=-2112|duration=1024\nstream|codec_name=aac|profile=LC|channels=2|time_base=1/48000|nb_frames=481"u8.ToArray(), ""));
        }
    }

    private sealed class CountingProbe(IProjectMediaProcess inner, int fault = 0) :
        IProjectMediaProcess, IProjectStreamingMediaProcess, IProjectMediaWorkerFactory
    {
        public int Probes { get; private set; }
        public bool CanTryAudioToolbox => fault is >= 26 and <= 29;
        public bool CheckedNative { get; private set; }
        public bool AttemptedNative { get; private set; }
        public IProjectMediaProcess CreateWorker() => this;
        public Task<ProjectMediaResult> RunAsync(ProjectMediaJob job, IReadOnlyList<FileStream> inputs,
            FileStream? output, CancellationToken ct)
        {
            if (CanTryAudioToolbox && job.FileDescriptorArguments().Contains("aac_at"))
            {
                AttemptedNative = true;
                output!.WriteByte(1);
                if (fault == 27) throw new IOException("Write failed.");
                if (fault == 28) return Task.FromResult(new ProjectMediaResult([], ""));
                if (fault == 29) throw new InvalidDataException(
                    "Media decoder status 256: [aost#0:0/aac_at] Error writing packet: No space left on device");
                throw new InvalidDataException("Unknown encoder 'aac_at'");
            }
            if (fault == 28 && job.FileDescriptorArguments().Contains("%+#1"))
            {
                CheckedNative = true;
                return Task.FromResult(new ProjectMediaResult("packet|pts=-1024|duration=1024"u8.ToArray(), ""));
            }
            return inner.RunAsync(job, inputs, output, ct);
        }
        public Task RunStreamingAsync(ProjectMediaJob job, FileStream input,
            Func<Stream, CancellationToken, Task> consume, CancellationToken ct)
        {
            Probes++;
            return ((IProjectStreamingMediaProcess)inner).RunStreamingAsync(job, input, consume, ct);
        }
    }

    [Theory]
    [InlineData(true, false, 30, true)]
    [InlineData(true, false, 29, false)]
    [InlineData(false, false, 30, false)]
    [InlineData(true, true, 30, false)]
    public void SmartJoinTnsOnlyChangesOnLongSoftwareRanges(bool optimize, bool native, int seconds, bool changed)
    {
        var project = ProjectExportStrategyTests.Project();
        project = project with
        {
            Sources = [project.Sources[0] with { Timing = new(new(1, 1000), 0, 60000) }],
            Clips = [project.Clips[0] with { OutPts = 60000 }]
        };
        var plan = ProjectRenderPlan.Create(project);
        const int start = ProjectSmartJoin.Overlap;
        int end = start + seconds * 48000;
        var chunk = new ProjectSmartJoin.Chunk(start, end, 0, end + start, 0, 0);
        var current = ProjectMediaJob.EncodeAacChunk(plan, chunk, native, optimize).FileDescriptorArguments();
        var original = ProjectMediaJob.EncodeAacChunk(plan, chunk, native).FileDescriptorArguments();
        Assert.Contains("256k", current);
        Assert.Contains("-xerror", current);
        if (changed)
        {
            var index = Array.IndexOf(current, "-aac_tns");
            Assert.True(index >= 0);
            Assert.Equal("0", current[index + 1]);
            current = [..current[..index], ..current[(index + 2)..]];
        }
        Assert.DoesNotContain("-aac_tns", current);
        Assert.Equal(original, current);
    }

    [Fact]
    public void SmartJoinUsesOnePrimingOffsetToPreserveTheLargestCompatibleGroup()
    {
        int[] durations = [45, 320, 402, 358, 296, 443, 245, 384, 488, 320, 360, 239];
        var template = ProjectExportStrategyTests.Project(durations.Length);
        var sources = durations.Select((seconds, i) => template.Sources[0] with
        {
            Id = Guid.NewGuid(), RelativePath = $"sources/{i}.mkv",
            Timing = new(new(1, 1000), 0, seconds * 1000)
        }).ToArray();
        var plan = ProjectRenderPlan.Create(template with
        {
            Sources = [..sources],
            Clips = [..template.Clips.Select((clip, i) => clip with
                { SourceId = sources[i].Id, OutPts = durations[i] * 1000 })]
        });
        var input = ProjectExportStrategyTests.Evidence();
        var evidence = durations.Select(seconds => input with
        {
            Video = input.Video with { PacketCount = seconds * 30, EndPts = seconds * 1000 },
            Audio = input.Audio! with { PacketCount = 1 + (seconds * 48000 + 1023) / 1024, FirstPts = -21,
                EndPts = seconds * 1000, RegularAac = true, PacketHash = new string('1', 64) },
            FormatStartSeconds = -.021
        }).ToArray();
        foreach (int workers in new[] { 1, 2, 4, 6 })
        {
            var join = ProjectSmartJoin.TryPlan(plan, evidence, workers);
            Assert.NotNull(join);
            Assert.True(join.CopiedSamples > plan.AudioSampleCount * .80);
            Assert.Equal(640, join.LeadingSamples);
            Assert.Equal(1664, join.SkipSamples);
            Assert.Equal(640, join.Chunks[0].LeadingSamples);
            Assert.All(join.Chunks.Skip(1), c => Assert.Equal(0, c.LeadingSamples));
            Assert.Equal(0, join.Chunks[0].Start);
            Assert.Equal(plan.AudioSampleCount, join.Chunks[^1].End);
            foreach (var (left, right) in join.Chunks.Zip(join.Chunks.Skip(1)))
                Assert.Equal(left.End, right.Start);
            foreach (var chunk in join.Chunks.Where(c => c.CopyFromMs.HasValue))
            {
                Assert.Equal(0, (chunk.Start - plan.Clips[chunk.First].StartAudioSample) % 1024);
                Assert.Equal(0, (chunk.End - chunk.Start) % 1024);
                Assert.Equal(chunk.First, chunk.Last);
            }
        }
    }

    [Fact]
    public void SmartJoinResumesCopyingOnTheNinthRecordingWithoutRoundingEarlierCuts()
    {
        var project = ProjectExportStrategyTests.Project(12);
        project = project with
        {
            Sources = [project.Sources[0] with { Timing = new(new(1, 1000), 0, 325000) }],
            Clips = [..project.Clips.Select(c => c with { OutPts = 325000 })]
        };
        var input = ProjectExportStrategyTests.Evidence();
        input = input with
        {
            Video = input.Video with { PacketCount = 9750, EndPts = 325000 },
            Audio = input.Audio! with { PacketCount = 15236, FirstPts = -21, EndPts = 325013,
                RegularAac = true, PacketHash = new string('1', 64) },
            FormatStartSeconds = -.021
        };
        var plan = ProjectRenderPlan.Create(project);
        foreach (int workers in new[] { 1, 2, 4, 6, 32 })
        {
            var join = ProjectSmartJoin.TryPlan(plan, Enumerable.Repeat(input, 12).ToArray(), workers);
            Assert.NotNull(join);
            Assert.Equal(Math.Min(6, workers), join.Chunks.Select(c => c.Worker).Distinct().Count());
            Assert.Equal(join.PrefixSamples, join.Chunks[0].Start);
            Assert.Equal(join.TotalSamples, join.Chunks[^1].End);
            foreach (var (left, right) in join.Chunks.Zip(join.Chunks.Skip(1)))
                Assert.Equal(left.End, right.Start);
            Assert.Equal(187200000, join.TotalSamples);
            Assert.Equal(0, join.LeadingSamples);
            Assert.InRange(join.CopiedSamples, 647 * 48000L, 650 * 48000L);
            Assert.Equal(182814, join.Packets);
        }
    }

    [NativeMediaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SmartJoinKeepsStereoPulsesOnTheSampleClockAcrossAnOffGridCut(bool optimize)
    {
        // 17 seconds ends inside an AAC packet. Put a 1 ms pulse at a
        // distinct position per channel and clip in every second.
        const int seconds = 17, rate = 48000;
        var root = Directory.CreateTempSubdirectory("OpenCam-aac-pulses-");
        try
        {
            var ffmpeg = FFmpegDiscovery.FindFFmpegExecutable()!;
            IProjectMediaProcess process = OperatingSystem.IsWindows()
                ? new WindowsProjectMediaProcess(ffmpeg) : new MacProjectMediaProcess(ffmpeg);
            var paths = new[] { Path.Combine(root.FullName, "left.mkv"), Path.Combine(root.FullName, "right.mkv") };
            static int Marker(int clip, int channel) => channel == 0 ? 6000 + clip * 240 : 30000 + clip * 130;
            for (var i = 0; i < paths.Length; i++)
            {
                string Pulse(int ch) => $"0.72*max(0\\,1-abs(mod(n\\,48000)-{Marker(i, ch)})/24)";
                var stereo = $"0.04*sin(2*PI*{487 + i * 20}*t)+{Pulse(0)}|0.04*sin(2*PI*{823 + i * 24}*t)-{Pulse(1)}";
                await RecordingContentExportIntegrationTests.Run(ffmpeg,
                    ["-f", "lavfi", "-i", $"aevalsrc={stereo}:s={rate}:d={seconds}",
                     "-c:a", "aac", "-b:a", "192k", "-live", "1", paths[i]]);
            }
            var project = ProjectExportStrategyTests.Project(2);
            var plan = ProjectRenderPlan.Create(project with
            {
                Sources = [project.Sources[0] with { Timing = new(new(1, 1000), 0, seconds * 1000) }],
                Clips = [..project.Clips.Select(c => c with { OutPts = seconds * 1000 })]
            });
            var count = plan.AudioSampleCount;
            var job = ProjectMediaJob.EncodeAacChunk(plan, new(0, count, 0, count, 0, 1), optimizeLongRanges: optimize);
            var path = Path.Combine(root.FullName, "pulses.m4a");
            await using var first = File.OpenRead(paths[0]);
            await using var second = File.OpenRead(paths[1]);
            await using (var output = File.Create(path))
                await process.RunAsync(job, [first, second], output, default);
            var pcm = await RecordingContentExportIntegrationTests.Run(ffmpeg,
                ["-xerror", "-i", path, "-f", "f32le", "pipe:1"]);
            Assert.InRange(pcm.Length / 8L, count, count + 1023);
            for (var s = 0; s < seconds * 2; s++)
            for (var ch = 0; ch < 2; ch++)
            {
                var peak = 0f;
                int position = -1;
                for (var n = 0; n < rate; n++)
                {
                    var sample = BitConverter.ToSingle(pcm, ((s * rate + n) * 2 + ch) * 4);
                    Assert.True(float.IsFinite(sample));
                    if (Math.Abs(sample) <= Math.Abs(peak)) continue;
                    peak = sample;
                    position = n;
                }
                Assert.True((ch == 0 ? peak : -peak) > .5f);
                Assert.InRange(Math.Abs(position - Marker(s / seconds, ch)), 0, 2);
            }
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task ExportRangeInspectionSharesOnlyTheSourceClockAndRejectsAnInvalidCut()
    {
        var clip = ProjectExportStrategyTests.Project().Clips[0];
        var windows = new[] { clip with { InPts = 50, OutPts = 200 }, clip with { OutPts = 150 } };
        var text = string.Concat(new[] { 0, 50, 100, 150 }.Select(t =>
            $"packet|stream_index=0|pts={t}|dts={t}|flags={(t % 100 == 0 ? "K" : "_")}|data_hash=SHA256:{t:x64}\n")) +
            "stream|index=0|codec_name=h264|codec_type=video|time_base=1/1000|r_frame_rate=20/1\n";
        var source = new ProbeText(text);
        await using var file = File.OpenRead(typeof(ProjectSmartJoin).Assembly.Location);
        var result = await ProjectPacketInspector.InspectRangesAsync(source, file, windows, default);
        Assert.Equal(1, source.Probes);
        Assert.Equal(2, result.Length);
        Assert.Equal(200, result[0].Video.EndPts);
        Assert.Equal(150, result[1].Video.EndPts);
        Assert.Equal(2, result[0].Lead!.Tail!.PacketCount);
        Assert.Null(result[1].Lead);
        Assert.NotEmpty(result[0].Video.PacketHash);
        Assert.NotEqual(result[0].Video.PacketHash, result[1].Video.PacketHash);
        await Assert.ThrowsAsync<ProjectRemuxIncompatibleException>(() =>
            ProjectPacketInspector.InspectRangesAsync(source, file, [windows[0], clip with { OutPts = 149 }], default));
    }

    [Fact]
    public async Task ConcurrentInspectionNeverDiscardsIOFailureForCodecFallback()
    {
        if (Environment.ProcessorCount < 4) return;
        var project = ProjectExportStrategyTests.Project(2);
        var other = project.Sources[0] with
        {
            Id = Guid.NewGuid(), Sha256 = new string('b', 64), RelativePath = "sources/b.mkv"
        };
        project = project with
        {
            Sources = [project.Sources[0], other],
            Clips = project.Clips.SetItem(1, project.Clips[1] with { SourceId = other.Id })
        };
        await using var first = File.OpenRead(typeof(ProjectSmartJoin).Assembly.Location);
        await using var second = File.OpenRead(typeof(ProjectSmartJoin).Assembly.Location);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var media = new InspectWorker(async (file, ct) =>
        {
            if (file == first)
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
                throw new IOException("Source read failed.");
            }
            started.SetResult();
            throw new ProjectRemuxIncompatibleException("Codec mismatch.");
        });
        var error = await Assert.ThrowsAsync<IOException>(() =>
            new ProjectFfmpegExporter(media).InspectTimelineAsync(media, ProjectRenderPlan.Create(project),
                [first, second], false, default));
        Assert.Equal("Source read failed.", error.Message);
    }

    [Fact]
    public async Task ConcurrentInspectionRetainsTimelineOrderAndScansEachDistinctSourceOnce()
    {
        var project = ProjectExportStrategyTests.Project(3);
        var second = project.Sources[0] with
        {
            Id = Guid.NewGuid(), Sha256 = new string('b', 64), RelativePath = "sources/b.mkv"
        };
        project = project with
        {
            Sources = [project.Sources[0], second],
            Clips = project.Clips.SetItem(1, project.Clips[1] with { SourceId = second.Id })
        };
        var plan = ProjectRenderPlan.Create(project);
        await using var first = File.OpenRead(typeof(ProjectSmartJoin).Assembly.Location);
        await using var other = File.OpenRead(typeof(ProjectSmartJoin).Assembly.Location);
        await using var repeated = File.OpenRead(typeof(ProjectSmartJoin).Assembly.Location);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        async Task<string> Probe(FileStream input, CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            Assert.NotSame(repeated, input);
            if (input == other) started.SetResult();
            else if (Environment.ProcessorCount >= 4)
                await started.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            int width = input == other ? 128 : 64;
            return "packet|stream_index=0|pts=0|dts=0|duration=1000|flags=K\n" +
                $"stream|index=0|codec_name=h264|codec_type=video|time_base=1/1000|width={width}|r_frame_rate=20/1\n";
        }
        var media = new InspectWorker(Probe);
        var result = await new ProjectFfmpegExporter(media).InspectTimelineAsync(media, plan,
            [first, other, repeated], false, default);
        Assert.Equal(2, calls);
        Assert.Equal(new[] { 64, 128, 64 }, result.Select(e => e.Video.Width));
    }

    private sealed class InspectWorker(Func<FileStream, CancellationToken, Task<string>> probe)
        : IProjectMediaProcess, IProjectStreamingMediaProcess, IProjectMediaWorkerFactory
    {
        public IProjectMediaProcess CreateWorker() => new InspectWorker(probe);
        public Task<ProjectMediaResult> RunAsync(ProjectMediaJob job, IReadOnlyList<FileStream> inputs,
            FileStream? output, CancellationToken ct) => throw new NotSupportedException();
        public async Task RunStreamingAsync(ProjectMediaJob job, FileStream input,
            Func<Stream, CancellationToken, Task> consume, CancellationToken ct) =>
            await new ProbeText(await probe(input, ct)).RunStreamingAsync(job, input, consume, ct);
    }

    private sealed class ProbeText(string text) : IProjectStreamingMediaProcess
    {
        public int Probes { get; private set; }
        public async Task RunStreamingAsync(ProjectMediaJob job, FileStream input,
            Func<Stream, CancellationToken, Task> consume, CancellationToken ct)
        {
            Probes++;
            using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
            await consume(stream, ct);
        }
    }

    [Fact]
    public void VideoLeadVerificationRejectsOneBadFrameEvenAmongMany()
    {
        var original = new byte[120 * ProjectSmartRender.FrameBytes];
        var decoded = original.ToArray();
        Assert.True(ProjectSmartRender.Matches(original, decoded));
        decoded.AsSpan(ProjectSmartRender.FrameBytes, ProjectSmartRender.FrameBytes).Fill(24);
        Assert.False(ProjectSmartRender.Matches(original, decoded));
        Assert.False(ProjectSmartRender.Matches(original, []));
    }

    [Fact]
    public void JoinCheckRejectsDroppedChannelOrMissingAttack()
    {
        var source = new byte[4096 * 8];
        for (var i = 0; i < 256; i++)
            BitConverter.TryWriteBytes(source.AsSpan(i * 8 + 4), .1f);
        Assert.True(ProjectSmartJoinCheck.Matches(source, source));
        Assert.False(ProjectSmartJoinCheck.Matches(source, new byte[source.Length]));
    }
}
