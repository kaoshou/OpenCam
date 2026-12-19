// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Text;

namespace ScreenRecorder.Media.Projects;

/// <summary>Only copy complete AAC access units. Never shift a subsequent clip
/// to the nearest packet boundary to compensate for an incomplete unit.</summary>
public sealed class ProjectSmartJoin
{
    public const int Unit = 1024;
    public const int Warmup = 24;
    public double VideoOffset { get; private init; }
    public int Copies { get; }
    public long PrefixSamples { get; }
    public int Priming { get; }
    public bool HasTail { get; }
    public long TotalSamples { get; }
    public const int ClipLimit = 24;
    public const int Overlap = Warmup * Unit;
    public readonly record struct Chunk(long Start, long End, long ReadStart, long ReadEnd, int First, int Last,
        int Worker = 0, long? CopyFromMs = null, int LeadingSamples = 0);
    public IReadOnlyList<Chunk> Chunks { get; private init; } = [];
    public int Parts => Math.Max(0, Copies * 2 - 1) + Chunks.Count;
    public long CopiedSamples => PrefixSamples - Math.Max(0, Copies - 1L) * 2 * Warmup * Unit
        + Chunks.Sum(c => c.CopyFromMs.HasValue ? c.End - c.Start : 0);
    // One MP4 start trim for the whole track. The published sample at
    // time zero and all subsequent clip boundaries stay exactly in place.
    public int LeadingSamples { get; private init; }
    public int SkipSamples => Priming * Unit + LeadingSamples;
    public long Packets => (TotalSamples + SkipSamples + Unit - 1) / Unit;

    private ProjectSmartJoin(int copies, long prefix, int priming, bool tail, long total)
        => (Copies, PrefixSamples, Priming, HasTail, TotalSamples) = (copies, prefix, priming, tail, total);

    public static ProjectSmartJoin? TryPlan(ProjectRenderPlan plan, IReadOnlyList<ProjectSourceEvidence> evidence,
        int workers = 1)
    {
        if (plan.Clips.Length is < 1 or > ClipLimit ||
            ProjectExportPlanner.Select(plan, evidence).Strategy is not (ProjectExportStrategy.ConcatConvertAudio or ProjectExportStrategy.ConcatCopy or ProjectExportStrategy.SmartRender))
            return null;
        var trimmed = evidence[0].IsRange;
        var priming = evidence[0].Audio?.FirstPts == -21 ? 1 : 0;
        for (var i = 0; i < evidence.Count; i++)
        {
            var part = plan.Clips[i];
            var samples = trimmed ? checked(part.Source.Timing.DurationTs * 48) : part.EndAudioSample - part.StartAudioSample;
            if (part.Clip is not { Volume: 1, Muted: false, FadeInTicks: 0, FadeOutTicks: 0 } ||
                (!trimmed && part.Clip.InPts != 0) || part.EndAudioSample - part.StartAudioSample < (trimmed ? 8192 : 3 * 48000) ||
                evidence[i] is not { Audio: { RegularAac: true } a } ||
                (!trimmed && evidence[i].Video.FirstPts != 0) ||
                (evidence[i].FormatStartSeconds != 0 && evidence[i].FormatStartSeconds != a.StartSeconds) ||
                a.FirstPts != -21 * priming || a.PacketCount != priming + (samples + Unit - 1) / Unit ||
                a.PacketHash.Length == 0 || Math.Abs(a.EndSeconds * 48000 - samples) > Unit)
                return null;
        }
        ProjectSmartJoin EncodeFrom(int copies, long prefix, int leading = 0)
        {
            // A fractional join does not imply a fractional offset forever.
            // Resume at any later clip where source and output AAC packets
            // coincide exactly. Keep both splice overlaps in the encoder.
            var spans = new List<Chunk>();
            for (var i = copies; i < plan.Clips.Length; i++)
            {
                var part = plan.Clips[i];
                var shift = checked(part.Clip.InPts * 48 - part.StartAudioSample);
                if ((shift - leading) % Unit != 0 || part.EndAudioSample - part.StartAudioSample < 3 * 48000) continue;
                long begin = (part.StartAudioSample + leading + Unit - 1) / Unit * Unit - leading + Overlap;
                long finish = (part.EndAudioSample + leading) / Unit * Unit - leading - Overlap;
                // Seek on the proven millisecond grid, never relative to
                // FFmpeg's preroll-adjusted format start.
                spans.Add(new(begin, finish, begin, finish, i, i,
                    CopyFromMs: checked(begin + shift + 24) / 48));
            }
            var length = plan.AudioSampleCount + leading - prefix - spans.Sum(s => s.End - s.Start);
            int count = (int)Math.Min(Math.Clamp(workers, 1, 6), Math.Max(1, length / (30 * 48000)));
            var chunks = new List<Chunk>();
            long start = prefix, encoded = leading;
            int worker = 0;
            // Balance only the samples requiring encoding, not the duration
            // of copied spans. No more than 'count' workers run at once.
            void EncodeTo(long limit)
            {
                while (start < limit)
                {
                    long split = worker + 1 == count ? length : length / Unit * (worker + 1) / count * Unit;
                    long end = Math.Min(limit, start + (split - encoded));
                    long readStart = start == 0 ? 0 : start - Overlap;
                    long readEnd = end == plan.AudioSampleCount ? end : end + Overlap;
                    int first = 0, last = plan.Clips.Length - 1;
                    while (plan.Clips[first].EndAudioSample <= readStart) first++;
                    while (plan.Clips[last].StartAudioSample >= readEnd) last--;
                    chunks.Add(new(start, end, readStart, readEnd, first, last, worker,
                        LeadingSamples: start == 0 ? leading : 0));
                    encoded += end - start;
                    start = end;
                    if (encoded == split && worker + 1 < count) worker++;
                }
            }
            foreach (var span in spans)
            {
                EncodeTo(span.Start);
                chunks.Add(span with { Worker = worker });
                start = span.End;
            }
            EncodeTo(plan.AudioSampleCount);
            return new(copies, prefix, copies == 0 ? 1 : priming, true, plan.AudioSampleCount)
                { VideoOffset = trimmed ? 0 : evidence[0].FormatStartSeconds, Chunks = chunks, LeadingSamples = leading };
        }
        ProjectSmartJoin BestAlignment(ProjectSmartJoin usual)
        {
            // A short introduction can displace every following clip by
            // the same fraction of a packet. Compare the *total* whole
            // packets retained on each possible grid, after splice guards.
            // Never round a join, insert silence between clips or change edits.
            if (trimmed || priming != 1 || plan.AudioSampleCount - usual.CopiedSamples < 30L * 48000)
                return usual;
            var best = usual;
            foreach (int pad in plan.Clips.Select(part =>
                (int)((Unit - part.StartAudioSample % Unit) % Unit)).Distinct())
            {
                if (pad == 0) continue;
                var candidate = EncodeFrom(0, 0, pad);
                if (candidate.CopiedSamples > best.CopiedSamples) best = candidate;
            }
            // Prefer the ordinary encoder delay for ties and small gains.
            return best.CopiedSamples - usual.CopiedSamples >= 30L * 48000 ? best : usual;
        }
        // Never publish discarded preroll from an edit at the beginning.
        // A later clip can be copied only if its source and output clocks
        // agree exactly. Both sides of its splice are replaced below.
        bool CanCopy(int i)
        {
            var part = plan.Clips[i];
            return part.EndAudioSample - part.StartAudioSample >= 3 * 48000 &&
                (i == 0 ? part.Clip.InPts == 0 : checked(part.Clip.InPts * 48) % Unit == 0);
        }
        if (!CanCopy(0)) return EncodeFrom(0, 0);
        for (var i = 0; i < plan.Clips.Length; i++)
        {
            var part = plan.Clips[i];
            var end = part.EndAudioSample;
            if (i + 1 < plan.Clips.Length)
            {
                if (end % Unit == 0 && CanCopy(i + 1)) continue;
            }
            else if (!trimmed || part.Clip.OutPts == part.Source.Timing.DurationTs)
                break;
            // Stop before the partial packet. Encode through the remaining
            // material on one sample clock, including overlap for AAC's MDCT.
            // Three AAC packets span exactly 64 ms in Matroska.
            var prefix = (end / Unit - Warmup) / 3 * 3 * Unit;
            return BestAlignment(EncodeFrom(i + 1, prefix));
        }
        return new(plan.Clips.Length, plan.AudioSampleCount, priming, false, plan.AudioSampleCount)
            { VideoOffset = trimmed ? 0 : evidence[0].FormatStartSeconds };
    }

    public long CopyPackets(ProjectRenderPlan plan, int index)
    {
        var part = plan.Clips[index];
        var end = Math.Min(PrefixSamples, part.EndAudioSample);
        return Priming + (end - part.StartAudioSample + Unit - 1) / Unit;
    }

    internal string Filter(ProjectRenderPlan plan)
    {
        var drops = new List<string>();
        long offset = 0;
        for (var i = 0; i < Copies; i++)
        {
            // Between two independent AAC encoders, replace both sides of the
            // splice. Keep warm-up and lookahead out of the published stream.
            if (i > 0) drops.Add($"between(n,{offset},{offset + Priming + Warmup - 1})");
            offset += CopyPackets(plan, i);
            if (i + 1 < Copies)
            {
                drops.Add($"between(n,{offset - Warmup},{offset + Warmup})");
                offset += 1 + 4 * Warmup;
                drops.Add($"between(n,{offset - Warmup},{offset - 1})");
            }
        }
        // The AAC encoder emits its own delay packet, then the overlapping
        // warm-up. These samples were already retained from the original.
        foreach (var chunk in Chunks)
        {
            if (chunk.CopyFromMs.HasValue)
            {
                offset += (chunk.End - chunk.Start) / Unit;
                continue;
            }
            if (chunk.Start != 0) drops.Add($"between(n,{offset},{offset + Warmup})");
            offset += 1 + (chunk.ReadEnd - chunk.ReadStart + chunk.LeadingSamples + Unit - 1) / Unit;
            if (chunk.End != TotalSamples) drops.Add($"between(n,{offset - Warmup},{offset - 1})");
        }
        var drop = drops.Count > 0 ? $"noise=drop='{string.Join("+", drops)}'," : "";
        var stamp = LeadingSamples == 0 ? $"(N-{Priming})*1024" : $"(N*1024-{SkipSamples})";
        return drop + $"setts=ts={stamp}:duration='min(1024,{TotalSamples}-{stamp})':time_base=1/48000";
    }
}

public sealed partial class ProjectMediaJob
{
    // A 21 ms Matroska timestamp represents 1024 samples, not 1008.
    // Use the proven packet grid before trimming, including negative preroll.
    private static string JoinTrim(long start, long end) =>
        $"asettb=1/48000,asetpts=round(PTS/1024)*1024,atrim=start_pts={start}:end_pts={end}";

    public static ProjectMediaJob CopyAacPart(long packets, long bytes, long startMs = 0)
    {
        if (packets <= 0 || bytes <= 0 || startMs < 0) throw new ArgumentOutOfRangeException(nameof(packets));
        var job = new ProjectMediaJob(Math.Max(0, startMs - 1000), new(1, 1000), 0, 0) { RequiresOutput = true, IsLongRunning = true,
            OutputLimit = checked(bytes * 2 + 1024 * 1024) };
        // This private packet spool has no edit list. Round UP to whole input
        // ticks so MP4 does not mark valid samples in the last packet as padding.
        // MuxSmartJoin replaces every timestamp with the exact 48 kHz grid.
        // Input seek is coarse. Output seek selects the exact first AAC packet
        // by its verified Matroska timestamp, including any discarded priming.
        job._exportArguments = ["-xerror", "-y", ..job.InputArguments(seek: startMs > 1000),
            ..(startMs == 0 ? Array.Empty<string>() : new[] { "-ss", Number(startMs / 1000m) }), "-map", "0:a:0",
            "-c:a", "copy", "-frames:a", packets.ToString(CultureInfo.InvariantCulture),
            "-bsf:a", "setts=ts=N*ceil(1024/(48000*TB)):duration=ceil(1024/(48000*TB))",
            "-use_editlist", "0", "-movie_timescale", "48000", "-f", "mp4", "-fd", "1", "fd:"];
        return job;
    }

    public static ProjectMediaJob EncodeAacBridge(long leftSamples, long rightStart = 0)
    {
        const int half = ProjectSmartJoin.Warmup * ProjectSmartJoin.Unit * 2;
        var start = leftSamples - half;
        if (start < 48000 || start % 1024 != 0 || rightStart < 0 || rightStart % 1024 != 0)
            throw new ArgumentOutOfRangeException(nameof(leftSamples));
        var job = new ProjectMediaJob(start - 48000, new(1, 48000), 0, 0)
            { InputCount = 2, RequiresOutput = true, IsLongRunning = true, OutputLimit = 4 * 1024 * 1024 };
        var graph = $"[0:a:0]{JoinTrim(start, leftSamples)},asetpts=N[l];" +
            $"[1:a:0]{JoinTrim(rightStart, checked(rightStart + half))},asetpts=N[r];" +
            "[l][r]concat=n=2:v=0:a=1,asettb=1/48000,asetpts=N[a]";
        job._exportArguments = ["-xerror", "-y", ..job.InputArguments(),
            "-protocol_whitelist", "fd,pipe",
            ..(rightStart > 48000 ? new[] { "-noaccurate_seek", "-seek_timestamp", "1", "-ss",
                Number((rightStart - 48000) / 48000m) } : Array.Empty<string>()),
            "-fd", "3", "-i", "fd:", "-filter_complex", graph,
            "-map", "[a]", "-c:a", "aac", "-aac_ms", "0", "-b:a", "256k",
            "-movie_timescale", "48000", "-f", "mp4", "-fd", "1", "fd:"];
        return job;
    }

    // The default two-loop search can introduce single-channel transients
    // when a frequency change falls inside an AAC unit. Use the fast search
    // at the same bitrate and keep the independent decoded waveform checks.
    public static ProjectMediaJob EncodeAacChunk(ProjectRenderPlan plan, ProjectSmartJoin.Chunk chunk,
        bool audioToolbox = false, bool optimizeLongRanges = false)
    {
        // Match the software encoder's packet grid by consuming 1088 fewer
        // *discarded* warm-up samples. Never shorten retained audio.
        const int extraDelay = 2112 - ProjectSmartJoin.Unit;
        if (audioToolbox && chunk.Start - chunk.ReadStart < extraDelay + ProjectSmartJoin.Unit)
            throw new ArgumentException("Insufficient AAC preroll.", nameof(chunk));
        long from = chunk.ReadStart + (audioToolbox ? extraDelay : 0);
        var inputs = new List<string>();
        var graph = new StringBuilder();
        var count = chunk.Last - chunk.First + 1;
        if (from >= plan.Clips[chunk.First].EndAudioSample)
            throw new ArgumentException("AAC preroll crosses an input.", nameof(chunk));
        for (var i = 0; i < count; i++)
        {
            inputs.AddRange(["-protocol_whitelist", "fd,pipe", "-vn", "-sn", "-dn"]);
            var part = plan.Clips[chunk.First + i];
            var origin = checked(part.Clip.InPts * 48);
            var skip = origin + Math.Max(0, from - part.StartAudioSample);
            var end = origin + Math.Min(chunk.ReadEnd, part.EndAudioSample) - part.StartAudioSample;
            if (skip > 48000)
                inputs.AddRange(["-noaccurate_seek", "-seek_timestamp", "1", "-ss", Number((skip - 48000) / 48000m)]);
            if (i > 0) inputs.AddRange(["-fd", (i + 2).ToString(CultureInfo.InvariantCulture)]);
            inputs.AddRange(["-i", "fd:"]);
            var trim = JoinTrim(skip, end);
            graph.Append($"[{i}:a:0]{trim},asetpts=N[a{i}];");
        }
        for (var i = 0; i < count; i++) graph.Append($"[a{i}]");
        graph.Append($"concat=n={count}:v=0:a=1,asettb=1/48000,asetpts=N");
        if (chunk.LeadingSamples != 0)
        {
            if (chunk.Start != 0 || chunk.LeadingSamples is < 0 or >= ProjectSmartJoin.Unit || audioToolbox)
                throw new ArgumentException("Invalid initial AAC padding.", nameof(chunk));
            graph.Append($",adelay={chunk.LeadingSamples}S:all=1");
        }
        graph.Append("[a]");
        var job = new ProjectMediaJob(0, new(1, 1), 0, 0) { InputCount = count, RequiresOutput = true,
            IsLongRunning = true, OutputLimit = checked(chunk.ReadEnd - chunk.ReadStart + 16 * 1024 * 1024) };
        // AudioToolbox can output a final padding packet. Cap the private
        // spool, then verify its actual priming, clock and packet count.
        string[] encoder = audioToolbox
            ? ["-c:a", "aac_at", "-bsf:a", $"noise=drop='gte(n,{ChunkPackets(chunk)})'"]
            : ["-c:a", "aac", "-aac_coder", "fast", "-aac_ms", "0"];
        // Skip the encoder's temporal noise shaping search on long Windows
        // software jobs. Keep the 256k rate, stereo, priming and overlap.
        // Small ranges at edits and the native encoder keep their defaults.
        if (optimizeLongRanges && !audioToolbox && chunk.End - chunk.Start >= 30L * 48000)
            encoder = [..encoder, "-aac_tns", "0"];
        job._exportArguments = ["-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-xerror", "-copyts",
            ..inputs, "-filter_complex", graph.ToString(), "-map", "[a]", ..encoder,
            "-b:a", "256k", "-movie_timescale", "48000", "-f", "mp4", "-fd", "1", "fd:"];
        return job;
    }

    private static long ChunkPackets(ProjectSmartJoin.Chunk chunk) =>
        1 + (chunk.ReadEnd - chunk.ReadStart + chunk.LeadingSamples + ProjectSmartJoin.Unit - 1) / ProjectSmartJoin.Unit;

    public static bool CanEncodeNativeAac(ProjectRenderPlan plan, ProjectSmartJoin.Chunk chunk) =>
        !chunk.CopyFromMs.HasValue && chunk.Start > 0 && chunk.End - chunk.Start >= 30 * 48000 &&
        plan.Clips[chunk.First].EndAudioSample - chunk.ReadStart > 2112 - ProjectSmartJoin.Unit;

    public static async Task<bool> CheckNativeAacAsync(IProjectMediaProcess worker,
        FileStream spool, ProjectSmartJoin.Chunk chunk, CancellationToken ct)
    {
        var probe = new ProjectMediaJob(0, new(1, 1), 0, 0)
        {
            IsProbe = true, OutputLimit = 4096,
            _exportArguments = ["-v", "error", "-protocol_whitelist", "fd,pipe", "-i", "fd:",
                "-select_streams", "a:0", "-read_intervals", "%+#1", "-show_entries",
                "stream=codec_name,profile,channels,time_base,nb_frames:packet=pts,duration", "-of", "compact=p=1"]
        };
        var result = await worker.RunAsync(probe, [spool], null, ct);
        var fields = Encoding.UTF8.GetString(result.Output).Split(['|', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        long count = ChunkPackets(chunk);
        if (!fields.Contains("pts=-2112") || !fields.Contains("duration=1024") ||
            !fields.Contains("codec_name=aac") || !fields.Contains("profile=LC") || !fields.Contains("channels=2") ||
            !fields.Contains("time_base=1/48000") || !fields.Contains($"nb_frames={count}")) return false;

        // A valid header does not guarantee every AAC packet decodes. Check the
        // whole private range while it can still be retried independently.
        // Of 2112 priming samples, two frames are fully discarded. The next
        // frame has 64 skipped samples but still counts as a decoded frame.
        var decode = new ProjectMediaJob(0, new(1, 1), 0, 0)
        {
            IsProbe = true, IsLongRunning = true, OutputLimit = 4096,
            _exportArguments = ["-v", "error", "-err_detect", "explode", "-protocol_whitelist", "fd,pipe",
                "-i", "fd:", "-select_streams", "a:0", "-count_frames", "-show_entries",
                "stream=nb_read_frames", "-of", "compact=p=1"]
        };
        var frames = await worker.RunAsync(decode, [spool], null, ct);
        if (!string.IsNullOrWhiteSpace(frames.Diagnostic))
        {
            if (!frames.Diagnostic.Contains("[aac", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Failed to read staged AAC for verification.");
            return false;
        }
        return Encoding.UTF8.GetString(frames.Output).Trim() == $"stream|nb_read_frames={count - 2}";
    }

    public static ProjectMediaJob MuxSmartJoin(ProjectRenderPlan plan, ProjectSmartJoin join, long limit, int? videoParts = null)
    {
        var count = videoParts ?? plan.Clips.Length;
        if (count is < 1 or > 2 * ProjectSmartJoin.ClipLimit) throw new ArgumentOutOfRangeException(nameof(videoParts));
        var audioFd = count + 3;
        var job = new ProjectMediaJob(0, new(1, 1), 0, 0) { RequiresOutput = true, IsLongRunning = true,
            InputCount = 2 + count + join.Parts, OutputLimit = limit };
        job._exportArguments = ["-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-xerror", "-copyts",
            "-protocol_whitelist", "fd,pipe", "-safe", "0", "-auto_convert", "0", "-f", "concat",
            "-itsoffset", Number(join.VideoOffset), "-i", "fd:",
            "-protocol_whitelist", "fd,pipe", "-safe", "0", "-f", "concat", "-fd", audioFd.ToString(CultureInfo.InvariantCulture),
            "-i", "fd:", "-map", "0:v:0", "-map", "1:a:0", "-c", "copy", "-bsf:a", join.Filter(plan),
            "-avoid_negative_ts", "disabled", "-movie_timescale", "48000", "-f", "mp4", "-fd", "1", "fd:"];
        return job;
    }
}
