// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Text;

namespace ScreenRecorder.Media.Projects;

public sealed partial class ProjectMediaJob
{
    public static string CreateConcatManifest(IReadOnlyList<ProjectSourceEvidence> sources)
    {
        if (sources.Count is < 1 or > 128 || (sources.Count == 1 && !sources[0].IsRange)) throw new ArgumentOutOfRangeException(nameof(sources));
        var manifest = new StringBuilder("ffconcat version 1.0\n");
        for (var i = 0; i < sources.Count; i++)
        {
            var video = sources[i].Video;
            var start = (decimal)video.FirstPts * video.TimeBase.Numerator / video.TimeBase.Denominator;

            var duration = ((decimal)video.EndPts - video.FirstPts) * video.TimeBase.Numerator / video.TimeBase.Denominator;
            if (duration <= 0) throw new InvalidDataException("Invalid concat duration.");
            manifest.Append("file 'fd:'\noption fd ").Append((i + 3).ToString(CultureInfo.InvariantCulture));
            if (sources[i].IsRange)
                manifest.Append("\ninpoint ").Append(Number(start)).Append("\noutpoint ").Append(Number(start + duration));
            manifest.Append("\nduration ").Append(Number(duration)).Append('\n');
        }
        return manifest.ToString();
    }

    public static ProjectMediaJob ConcatWholeRecordings(IReadOnlyList<ProjectSourceEvidence> sources, long totalBytes, bool videoOnly = false)
    {
        if (sources.Count is < 1 or > 128 || (sources.Count == 1 && !sources[0].IsRange) || totalBytes <= 0) throw new ArgumentOutOfRangeException(nameof(sources));
        // The concat demuxer preserves every encoded AAC frame. Per-segment priming or
        // padding therefore accumulates in decoded audio even if video durations are exact.
        // Require normalization before copying audio; the verified exporter renders this case.
        if (!videoOnly && sources.Any(source => source.Audio is { } audio &&
            (audio.Codec != "aac" || audio.SampleRate <= 0 || audio.PacketCount <= 0 ||
             audio.StartSeconds != source.Video.StartSeconds ||
             Math.Abs(audio.PacketCount * 1024d / audio.SampleRate -
                 (source.Video.EndSeconds - source.Video.StartSeconds)) > 1d / audio.SampleRate)))
            throw new ProjectRemuxIncompatibleException("Segment audio requires normalization before concatenation.");
        var job = new ProjectMediaJob(0, new(1, 1), 0, 0) { InputCount = sources.Count + 1,
            RequiresOutput = true, IsLongRunning = true, OutputLimit = checked(totalBytes * 2 + 16 * 1024 * 1024) };
        var videoStart = (decimal)sources[0].Video.FirstPts * sources[0].Video.TimeBase.Numerator / sources[0].Video.TimeBase.Denominator;
        var firstStart = (decimal)sources[0].FormatStartSeconds;
        job._exportArguments = ["-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-copyts",
            "-protocol_whitelist", "fd,pipe", "-safe", "0", "-auto_convert", "0", "-f", "concat", "-itsoffset", Number(sources[0].IsRange ? 0m : firstStart - videoStart), "-i", "fd:",
            "-map", "0:v:0", ..(!videoOnly && sources[0].Audio is not null ? new[] { "-map", "0:a:0" } : new[] { "-an" }),
            "-c", "copy", "-avoid_negative_ts", "disabled", "-f", "mp4", "-fd", "1", "fd:"];
        return job;
    }

    // Limit simultaneous demuxers/decoders and command length. Larger projects
    // keep the sequential PCM path, as do edits requiring a synthetic silent track.
    public static bool CanStreamClipAudio(ProjectRenderPlan plan) =>
        plan.Clips.Length is >= 2 and <= 8 && plan.Clips.All(part =>
            !part.Clip.Muted && part.Source.AudioCodec is not null && part.EndAudioSample > part.StartAudioSample);

    public static ProjectMediaJob MuxCopiedVideoWithClipAudio(ProjectRenderPlan plan, long outputLimit)
    {
        if (!CanStreamClipAudio(plan)) throw new ArgumentException("Unsupported streaming audio plan.", nameof(plan));
        var args = new List<string>();
        var graph = new StringBuilder();
        for (var i = 0; i < plan.Clips.Length; i++)
        {
            args.AddRange(["-protocol_whitelist", "fd,pipe", "-vn", "-sn", "-dn",
                "-fd", (i + 3).ToString(CultureInfo.InvariantCulture), "-i", "fd:"]);
            graph.Append(ClipAudioFilter(plan, i, i + 1))
                .Append($",asettb=1/48000,asetpts=N[a{i}];");
        }
        // Use sample counts, not the concat filter's rounded segment timestamps.
        // One continuous encoder avoids adding AAC delay at each resume.
        for (var i = 0; i < plan.Clips.Length; i++) graph.Append($"[a{i}]");
        graph.Append($"concat=n={plan.Clips.Length}:v=0:a=1,asettb=1/48000,asetpts=N[a]");
        args.AddRange(["-filter_complex", graph.ToString()]);
        return MuxAudio(outputLimit, plan.Clips.Length + 1, args, "[a]");
    }

    public static ProjectMediaJob MuxCopiedVideoAndAudio(long outputLimit) =>
        MuxAudio(outputLimit, 2, ["-protocol_whitelist", "fd,pipe", "-f", "f32le",
            "-ar", "48000", "-ac", "2", "-fd", "3", "-i", "fd:"], "1:a:0");

    private static ProjectMediaJob MuxAudio(long outputLimit, int inputs, List<string> args, string audio)
    {
        if (outputLimit <= 0) throw new ArgumentOutOfRangeException(nameof(outputLimit));
        var job = new ProjectMediaJob(0, new(1, 1), 0, 0) { InputCount = inputs, RequiresOutput = true,
            IsLongRunning = true, OutputLimit = outputLimit };
        // Keep the 192 kb/s stereo target and code L/R independently instead
        // of running the AAC mid/side search for each stereo band.
        job._exportArguments = ["-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-xerror", "-copyts",
            "-protocol_whitelist", "fd,pipe", "-i", "fd:", ..args,
            "-map", "0:v:0", "-map", audio, "-c:v", "copy", "-c:a", "aac", "-aac_ms", "0",
            "-b:a", "192k", "-avoid_negative_ts", "disabled", "-f", "mp4", "-fd", "1", "fd:"];
        return job;
    }

    public static ProjectMediaJob RemuxWholeRecording(ProjectRenderPlan plan, bool convertAudio, bool hasAudio)
    {
        if (plan.Clips.Length != 1) throw new ArgumentException("Single source required.");
        var part = plan.Clips[0];
        ValidateTimestamp(part.Clip.InPts, part.Source.Timing.TimeBase);
        var job = new ProjectMediaJob(0, new(1, 1), 0, 0) { RequiresOutput = true, IsLongRunning = true,
            OutputLimit = checked(part.Source.FileSize * 2 + plan.AudioSampleCount * 8 + 16 * 1024 * 1024) };
        job._exportArguments = ["-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-copyts",
            "-protocol_whitelist", "fd,pipe", "-itsoffset", Seconds(-part.Clip.InPts, part.Source.Timing.TimeBase), "-i", "fd:",
            "-map", "0:v:0", ..(hasAudio ? new[] { "-map", "0:a:0", "-c:a", convertAudio ? "aac" : "copy" } : new[] { "-an" }),
            "-c:v", "copy", "-avoid_negative_ts", "disabled", "-f", "mp4", "-fd", "1", "fd:"];
        return job;
    }

    // Query just the MP4 header. The compact packet listing only returns the
    // stream clock at EOF, too late to validate each frame during that scan.
    internal static ProjectMediaJob InspectVideoClock() => new(0, new(1, 1), 0, 0)
    {
        IsProbe = true, OutputLimit = 1024,
        _exportArguments = ["-v", "error", "-protocol_whitelist", "fd,pipe", "-i", "fd:",
            "-select_streams", "v:0", "-show_entries", "stream=time_base", "-of", "csv=p=0"]
    };

    // Full scans of our own MP4 files validate each track independently.
    // Follow physical packet order to avoid expensive cross-track seeks on
    // long files. Do not apply this MOV demuxer option to source media.
    private static readonly string[] Mp4ScanOptions = ["-interleaved_read", "0"];

    public static ProjectMediaJob InspectPackets(long sourceLength, bool stagedMp4 = false)
        => InspectPackets(sourceLength, stagedMp4, null);

    internal static ProjectMediaJob InspectPackets(long sourceLength, bool stagedMp4, int? track)
    {
        if (track.HasValue && (!stagedMp4 || track is not (0 or 1)))
            throw new ArgumentOutOfRangeException(nameof(track));
        if (sourceLength <= 0) throw new ArgumentOutOfRangeException(nameof(sourceLength));
        var job = new ProjectMediaJob(0, new(1, 1), 0, 0) { IsProbe = true, IsLongRunning = true,
            OutputLimit = checked(sourceLength * 32 + 1024 * 1024) };
        job._exportArguments = ["-v", "error", "-protocol_whitelist", "fd,pipe",
            ..(stagedMp4 ? Mp4ScanOptions : Array.Empty<string>()), "-i", "fd:",
            ..(track.HasValue ? new[] { "-select_streams", track == 0 ? "0" : "1" } : Array.Empty<string>()),
            "-show_packets", "-show_streams", "-show_format", "-show_data_hash", "sha256", "-show_entries",
            "packet=stream_index,pts,dts,duration,flags,data_hash:stream=index,codec_name,profile,codec_type,width,height,pix_fmt,time_base,r_frame_rate,sample_rate,channels,channel_layout,extradata_hash:format=start_time,nb_streams",
            "-of", "compact=p=1:nk=0"];
        return job;
    }
}
