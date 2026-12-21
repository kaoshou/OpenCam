// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using ScreenRecorder.Core.Projects;

namespace ScreenRecorder.Media.Projects;

public sealed class ProjectRemuxIncompatibleException(string message) : IOException(message);

public static class ProjectRemuxVerifier
{
    public static async Task VerifyAsync(IProjectMediaProcess process, IProjectStreamingMediaProcess streaming,
        FileStream output, IReadOnlyList<ProjectSourceEvidence> expected, bool audioConverted, CancellationToken ct,
        long? normalizedAudioSamples = null, ProjectSmartJoin? join = null, bool verifyVideo = false,
        Func<FileStream>? openCheckpointReader = null, IProjectStreamingMediaProcess? audioScan = null)
    {
        if (expected.Count is < 1 or > 128) throw new ArgumentException("Expected source count exceeds limit.");
        if (normalizedAudioSamples is <= 0 || (normalizedAudioSamples is not null && !audioConverted))
            throw new ArgumentException("Normalized audio requires conversion and a positive sample count.");
        verifyVideo |= normalizedAudioSamples is not null;
        using var packetHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var verifiedHashes = new List<string>();
        var videoRanges = expected.Select(e => new PacketRange(e.Video.PacketCount)).ToArray();
        var audioRanges = expected.Where(e => e.Audio is not null).Select(e => new PacketRange(e.Audio!.PacketCount)).ToArray();
        var indices = new int[2];
        using var copies = join is { IsOffsetAac: true, CopiedSamples: > 0 }
            ? new OffsetAudioVerifier(join, expected) : null;
        long nextAudio = -(join?.SkipSamples ?? 0);
        double outputTick = 0;
        if (verifyVideo)
        {
            var header = await process.RunAsync(ProjectMediaJob.InspectVideoClock(), [output], null, ct);
            var clock = System.Text.Encoding.ASCII.GetString(header.Output).Trim().Split('/');
            if (clock.Length != 2 || !int.TryParse(clock[0], out var num) || !int.TryParse(clock[1], out var den)
                || num <= 0 || den <= 0)
                throw new ProjectRemuxIncompatibleException("Unknown MP4 video clock.");
            outputTick = (double)num / den;
        }
        using var timingHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var segment = 0;
        long packets = 0, origin = 0;
        void CheckTiming(long pts)
        {
            if (segment >= expected.Count) throw new ProjectRemuxIncompatibleException("Extra video timing packets.");
            var reference = expected[segment].Video;
            if (packets == 0) origin = pts;
            var relative = checked(pts - origin) * outputTick / reference.TickSeconds;
            var tick = checked((long)Math.Round(relative));
            Span<byte> bytes = stackalloc byte[8];
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(bytes, tick);
            timingHash.AppendData(bytes);
            if (++packets != reference.PacketCount) return;
            if (!string.Equals(Convert.ToHexString(timingHash.GetHashAndReset()), reference.PresentationTimingHash,
                StringComparison.OrdinalIgnoreCase))
                throw new ProjectRemuxIncompatibleException("Copied video presentation timing differs from source.");
            segment++;
            packets = 0;
        }
        void Observe(int index, long pts, long duration)
        {
            if (index == 0 && verifyVideo) CheckTiming(pts);
            if (join is not null && index == 1)
            {
                if (pts != nextAudio || duration != Math.Min(ProjectSmartJoin.Unit, join.TotalSamples - nextAudio))
                    throw new ProjectRemuxIncompatibleException("Non-contiguous AAC packets at smart join.");
                nextAudio += duration;
            }
            if (index is < 0 or > 1 || (index == 1 && audioConverted)) return;
            var ranges = index == 0 ? videoRanges : audioRanges;
            if (indices[index] >= ranges.Length) throw new ProjectRemuxIncompatibleException("Unexpected extra packets.");
            var range = ranges[indices[index]];
            range.Add(pts, duration);
            if (range.Count == range.Expected)
            {
                if (index == 0 && verifyVideo)
                    verifiedHashes.Add(Convert.ToHexString(packetHash.GetHashAndReset()));
                indices[index]++;
            }
        }
        void ObserveHash(int index, string hash)
        {
            // The inspector reports the hash before advancing this packet's clock.
            if (index == 1) copies?.Observe(nextAudio, hash);
            if (index != 0 || !verifyVideo) return;
            if (!ProjectPacketInspector.AppendHash(packetHash, hash))
                throw new ProjectRemuxIncompatibleException("Missing video packet hash.");
        }
        ProjectSourceEvidence actual;
        if (audioScan != null && openCheckpointReader != null && audioConverted && join is { IsOffsetAac: true } &&
            !ReferenceEquals(audioScan, streaming))
        {
            await using var other = openCheckpointReader();
            actual = await ProjectPacketInspector.InspectTracksAsync(streaming, output, audioScan,
                other, ct, Observe, ObserveHash);
        }
        else actual = await ProjectPacketInspector.InspectAsync(streaming, output, ct, Observe, ObserveHash, stagedMp4: true);
        copies?.Complete();
        if (copies is not null && actual.Audio?.InitializationHash != expected[0].Audio?.InitializationHash)
            throw new ProjectRemuxIncompatibleException("AAC configuration changed while copying packets.");
        if (verifyVideo && (verifiedHashes.Count != expected.Count ||
            expected.Where((e, i) => !string.Equals(e.Video.PacketHash, verifiedHashes[i], StringComparison.OrdinalIgnoreCase)).Any()))
            throw new ProjectRemuxIncompatibleException("Copied video payload differs from source packets.");
        if (join is { LeadingSamples: > 0 } && actual.Audio?.InitialSkipSamples != join.SkipSamples)
            throw new ProjectRemuxIncompatibleException("MP4 did not preserve the exact initial AAC trim.");
        if (join is not null && (actual.Audio is not { } joined || joined.TimeBase.Numerator != 1 ||
            joined.TimeBase.Denominator != 48000 || joined.PacketCount != join.Packets || nextAudio != join.TotalSamples))
            throw new ProjectRemuxIncompatibleException("Unexpected smart join audio timeline.");
        var source = expected[0];
        var video = source.Video; var result = actual.Video;
        if (verifyVideo &&
            (segment != expected.Count || packets != 0 || result.TickSeconds != outputTick))
            throw new ProjectRemuxIncompatibleException("Incomplete or inconsistent video timing evidence.");
        var tolerance = 2 * (video.TickSeconds + result.TickSeconds);
        if (source.IsRange && result.InitializationHash != video.InitializationHash)
            throw new ProjectRemuxIncompatibleException("Cut video decoder configuration changed during muxing.");
        if (result.Codec != video.Codec || result.Width != video.Width || result.Height != video.Height ||
            result.PixelFormat != video.PixelFormat || result.PacketCount != expected.Sum(s => s.Video.PacketCount) || !result.MonotonicDts ||
            !result.StartsWithKeyframe || Math.Abs(result.StartSeconds) > tolerance ||
            Math.Abs(result.EndSeconds - expected.Sum(s => s.Video.EndSeconds - s.Video.StartSeconds)) > tolerance)
            throw new ProjectRemuxIncompatibleException("Remux video packets or timing do not match the recording.");
        if ((source.Audio is null) != (actual.Audio is null))
            throw new ProjectRemuxIncompatibleException("Remux audio stream is missing or unexpected.");
        if (source.Audio is { } audio && actual.Audio is { } resultAudio)
        {
            var audioTolerance = 2 * (audio.TickSeconds + resultAudio.TickSeconds) +
                1024d / resultAudio.SampleRate;
            var normalized = normalizedAudioSamples is not null;
            var expectedAudioStart = join is { LeadingSamples: > 0 }
                ? -join.SkipSamples / 48000d : normalized ? 0 : audio.StartSeconds - video.StartSeconds;
            var expectedAudioEnd = normalized ? normalizedAudioSamples!.Value / 48000d :
                expected.Take(expected.Count - 1).Sum(s => s.Video.EndSeconds - s.Video.StartSeconds) +
                expected[^1].Audio!.EndSeconds - expected[^1].Video.StartSeconds;
            if (resultAudio.Codec != "aac" || resultAudio.SampleRate != (normalized ? 48000 : audio.SampleRate) ||
                resultAudio.ChannelLayout != (normalized ? "stereo" : audio.ChannelLayout) || !resultAudio.MonotonicDts ||
                (!audioConverted && resultAudio.PacketCount != expected.Sum(s => s.Audio?.PacketCount ?? 0)) ||
                Math.Abs(resultAudio.StartSeconds - expectedAudioStart) > audioTolerance ||
                Math.Abs(resultAudio.EndSeconds - expectedAudioEnd) > audioTolerance)
                throw new ProjectRemuxIncompatibleException(FormattableString.Invariant(
                    $"Remux audio mismatch: expectedSamples={normalizedAudioSamples}; expectedStart={expectedAudioStart:R}; expectedEnd={expectedAudioEnd:R}; startDifference={resultAudio.StartSeconds - expectedAudioStart:R}; endDifference={resultAudio.EndSeconds - expectedAudioEnd:R}; tolerance={audioTolerance:R}; source {audio}; output {resultAudio}; origin {video.StartSeconds}."));
        }
        double offset = 0;
        var checkpoints = new List<long>();
        for (var i = 0; i < expected.Count; i++)
        {
            var e = expected[i];
            CheckRange(videoRanges[i], result, offset, offset + e.Video.EndSeconds - e.Video.StartSeconds,
                2 * (e.Video.TickSeconds + result.TickSeconds));
            checkpoints.Add(videoRanges[i].First);
            checkpoints.Add(videoRanges[i].LastPts);
            if (!audioConverted && e.Audio is { } a && actual.Audio is { } ra)
                CheckRange(audioRanges[i], ra, offset + a.StartSeconds - e.Video.StartSeconds,
                    offset + a.EndSeconds - e.Video.StartSeconds, 2 * (a.TickSeconds + ra.TickSeconds) + 1024d / ra.SampleRate);
            offset += e.Video.EndSeconds - e.Video.StartSeconds;
        }
        // Bounded decode checkpoints at both sides of every join.
        // Limit concurrent decoder memory for large displays.
        await DecodeCheckpointsAsync(process, output, checkpoints.Distinct().ToArray(), result.TimeBase,
            (long)result.Width * result.Height <= 1920 * 1080 ? openCheckpointReader : null, ct);
    }

    internal sealed class OffsetAudioVerifier(ProjectSmartJoin join, IReadOnlyList<ProjectSourceEvidence> sources) : IDisposable
    {
        private readonly Queue<ProjectSmartJoin.Chunk> _copies = new(join.Chunks.Where(c => c.CopyFromMs.HasValue));
        private readonly IncrementalHash _digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public void Observe(long pts, string hash)
        {
            if (!_copies.TryPeek(out var span) || pts < span.Start - span.LeadingSamples) return;
            if (pts >= span.End || !ProjectPacketInspector.AppendHash(_digest, hash))
                throw new ProjectRemuxIncompatibleException("Missing copied AAC packet.");
            if (span.LeadingSamples > 0 && pts + span.LeadingSamples == ProjectSmartJoin.Warmup * ProjectSmartJoin.Unit &&
                Convert.ToHexString(_digest.GetHashAndReset()) != sources[span.First].Audio?.OffsetHeadHash)
                throw new ProjectRemuxIncompatibleException("Copied AAC head differs from the recording.");
            if (pts + ProjectSmartJoin.Unit != span.End) return;
            if (Convert.ToHexString(_digest.GetHashAndReset()) != sources[span.First].Audio?.OffsetBodyHash)
                throw new ProjectRemuxIncompatibleException("Copied AAC payload differs from the recording.");
            _copies.Dequeue();
        }
        public void Complete()
        {
            if (_copies.Count != 0) throw new ProjectRemuxIncompatibleException("Incomplete copied AAC ranges.");
        }
        public void Dispose() => _digest.Dispose();
    }

    internal static async Task DecodeCheckpointsAsync(IProjectMediaProcess process, FileStream output, long[] points,
        ProjectRational timeBase, Func<FileStream>? openCheckpointReader, CancellationToken ct)
    {
        async Task ReadFrames(IProjectMediaProcess decoder, FileStream source, int from, int end)
        {
            for (int i = from; i < end; i++)
            {
                ct.ThrowIfCancellationRequested();
                await decoder.RunAsync(ProjectMediaJob.ExtractFrame(points[i], timeBase, 64, 36), [source], null, ct);
            }
        }

        ct.ThrowIfCancellationRequested();
        if (openCheckpointReader is null || points.Length < 4 || process is not IProjectMediaWorkerFactory factory ||
            factory.CreateWorker() is not { } other || ReferenceEquals(process, other))
        {
            await ReadFrames(process, output, 0, points.Length);
            return;
        }
        // The packet scan has finished. Each decoder gets an independent
        // seek position on the same verified file, with one contiguous range.
        await using var extra = openCheckpointReader();
        var middle = points.Length / 2;
        await ProjectMediaJob.CompleteAllAsync([ReadFrames(process, output, 0, middle),
            ReadFrames(other, extra, middle, points.Length)]);
    }

    private static void CheckRange(PacketRange range, ProjectStreamEvidence stream, double start, double end, double tolerance)
    {
        if (range.Count != range.Expected || Math.Abs(range.First * stream.TickSeconds - start) > tolerance ||
            Math.Abs(range.End * stream.TickSeconds - end) > tolerance)
            throw new ProjectRemuxIncompatibleException("Segment boundary differs from recorded timing.");
    }

    private sealed class PacketRange(long expected)
    {
        public long Expected = expected, Count, First = long.MaxValue, End = long.MinValue, LastPts = long.MinValue;
        public void Add(long pts, long duration)
        { Count++; First = Math.Min(First, pts); LastPts = Math.Max(LastPts, pts); End = Math.Max(End, checked(pts + duration)); }
    }
}
