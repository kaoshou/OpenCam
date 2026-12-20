// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using ScreenRecorder.Core.Projects;

namespace ScreenRecorder.Media.Projects;

// A bridge is the retained part of one GOP, never the discarded preroll.
// No output with mixed decoder configurations is eligible for publication.
public static class ProjectSmartRender
{
    // The editor stores millisecond positions, not rounded frame numbers.
    // Locate each clip on the cumulative output clock. Never take an image
    // from before InPts, and never use this video window to trim audio.
    public static (ProjectClip Range, int RepeatMs) Window(ProjectRenderPlan plan, ProjectRenderClip part)
    {
        var clip = part.Clip;
        var fps = plan.Canvas.Fps;
        if (part.Source.Timing.TimeBase != new ProjectRational(1, 1000) || part.Source.Timing.StartPts != 0 ||
            fps.Denominator != 1 || fps.Numerator is < 1 or > 60 || 1000 % fps.Numerator != 0 ||
            part.StartAudioSample % 48 != 0 || part.EndFrame <= part.StartFrame) return (clip, 0);
        int step = (int)(1000 / fps.Numerator);
        long phase = checked(part.StartFrame * step - part.StartAudioSample / 48);
        if (phase < 0 || phase >= step || clip.InPts < 0) return (clip, 0);
        var first = checked((clip.InPts + phase) / step * step);
        var repeat = first < clip.InPts ? step : 0;
        var end = checked(first + (part.EndFrame - part.StartFrame) * step);
        if (first + repeat >= clip.OutPts || first + repeat >= end || end - step >= clip.OutPts)
            return (clip, 0);
        return (clip with { InPts = first + repeat, OutPts = end }, repeat);
    }

    public static ProjectSourceEvidence PlaceOnTimeline(ProjectSourceEvidence source, int repeatMs)
    {
        if (repeatMs == 0) return source;
        var lead = source.Lead is { } cut
            ? cut with { Frames = cut.Frames + 1, RepeatMs = repeatMs }
            : new ProjectVideoLead(source.Video.FirstPts, 1, "", source.Video, repeatMs);
        return source with { Lead = lead };
    }

    internal static bool MatchesWindow(ProjectRenderPlan plan, ProjectRenderClip part, ProjectSourceEvidence source)
    {
        var (range, repeat) = Window(plan, part);
        var v = source.Video;
        if (v.FirstPts != range.InPts || v.EndPts != range.OutPts || v.TimeBase != part.Source.Timing.TimeBase ||
            v.PacketCount + (repeat > 0 ? 1 : 0) != part.EndFrame - part.StartFrame ||
            (source.Lead?.RepeatMs ?? 0) != repeat || part.Source.Timing.StartPts != 0) return false;
        if (range.InPts == part.Clip.InPts && range.OutPts == part.Clip.OutPts && repeat == 0) return true;
        // Sub-frame cuts need evidence that every retained interval is exactly
        // one canvas frame. A missing frame cannot be replaced by a longer one.
        var step = 1000 / plan.Canvas.Fps.Numerator;
        return v.ContinuousVideo && v.MaximumDuration == step && v.EndPts - v.FirstPts == v.PacketCount * step;
    }

    internal static bool CanSplice(ProjectRenderPlan plan, IReadOnlyList<ProjectSourceEvidence> sources)
    {
        if (sources.Count > ProjectSmartJoin.ClipLimit || plan.Canvas.Fps.Denominator != 1 ||
            plan.Canvas.Fps.Numerator is < 1 or > 60 || plan.Canvas.Width > 4096 || plan.Canvas.Height > 4096)
            return false;
        long copied = 0;
        foreach (var source in sources)
        {
            var v = source.Video;
            if (v.PixelFormat != "yuv420p" || v.FrameRate != $"{plan.Canvas.Fps.Numerator}/1" ||
                v.PacketHash.Length != 64 || v.PresentationTimingHash.Length != 64) return false;
            if (source.Lead is { } lead)
            {
                var repeat = lead.RepeatMs > 0 ? 1 : 0;
                if ((v.StartsWithKeyframe && repeat == 0) || lead.Frames is < 1 or > 180 ||
                    lead.EndPts + lead.RepeatMs <= v.FirstPts || lead.EndPts + lead.RepeatMs - v.FirstPts > 3000 ||
                    (repeat == 0 && lead.TimingHash.Length != 64) || lead.EndPts != (lead.Tail?.FirstPts ?? v.EndPts) ||
                    lead.Frames + (lead.Tail?.PacketCount ?? 0) != v.PacketCount + repeat ||
                    lead.Tail is { } tail && (!tail.StartsWithKeyframe || tail.EndPts != v.EndPts ||
                        !v.CompatibleWith(tail) || tail.PacketHash.Length != 64 || !tail.MonotonicDts))
                    return false;
                copied += lead.Tail?.PacketCount ?? 0;
            }
            else copied += v.PacketCount;
        }
        return copied > 0;
    }

    // Limit the per-frame error as well as the duration. Comparing a single
    // frame or averaging across the entire lead can miss a bad frame at a cut.
    internal const int FrameBytes = 64 * 36 * 3;
    public static bool Matches(byte[] original, byte[] encoded)
    {
        if (original.Length == 0 || original.Length % FrameBytes != 0 || encoded.Length != original.Length) return false;
        for (int frame = 0; frame < original.Length; frame += FrameBytes)
        {
            long error = 0;
            for (int i = frame; i < frame + FrameBytes; i++)
            {
                int difference = original[i] - encoded[i];
                error += difference * difference;
            }
            if (error > FrameBytes * 36) return false;
        }
        return true;
    }
}

public sealed partial class ProjectMediaJob
{
    public static ProjectMediaJob EncodeCutLead(ProjectSourceEvidence source, int fps, int crf, bool lowLatency)
    {
        var lead = source.Lead ?? throw new ArgumentException("Missing video lead.");
        if (fps is < 1 or > 60 || crf is not (18 or 23 or 28) || lead.Frames is < 1 or > 180)
            throw new ArgumentOutOfRangeException(nameof(fps));
        var video = source.Video;
        var job = new ProjectMediaJob(video.FirstPts, video.TimeBase, 0, 0)
        {
            RequiresOutput = true, IsLongRunning = true,
            OutputLimit = checked(lead.Frames * (video.Width * (long)video.Height * 4 + 65536))
        };
        // CRF affects the x264 picture parameter set. Bound the quantizer even
        // for compact sources. Never pass encoder arguments supplied by media.
        var clone = lead.CloneFirst ? ",tpad=start_mode=clone:start=1" : "";
        job._exportArguments = ["-xerror", "-y", ..job.InputArguments(), "-map", "0:v:0", "-an", "-sn", "-dn",
            "-vf", FormattableString.Invariant($"trim=start_pts={video.FirstPts}:end_pts={lead.ReadEnd(video.FirstPts)},setpts=PTS-STARTPTS{clone}"),
            // On FFmpeg 7 the filter time base may otherwise be mistaken for
            // the frame rate. The resulting packet grid is checked before use.
            "-fps_mode", "cfr", "-r", fps.ToString(CultureInfo.InvariantCulture),
            "-c:v", "libx264", "-preset", "veryfast", ..(lowLatency ? new[] { "-tune", "zerolatency" } : []),
            "-bf", "0", "-crf", crf.ToString(CultureInfo.InvariantCulture), "-qmax", "18",
            "-pix_fmt", "yuv420p", "-g", (fps * 2).ToString(CultureInfo.InvariantCulture),
            // A one-frame Matroska spool can have an indeterminate start.
            // A private MP4 with an explicit millisecond clock remains verifiable.
            ..(lead.Frames == 1 ? new[] { "-video_track_timescale", "1000", "-f", "mp4" }
                : new[] { "-f", "matroska" }), "-fd", "1", "fd:"];
        return job;
    }

    public static ProjectMediaJob DecodeCutLead(long start, long end, int frames, bool repeat = false)
    {
        if (start < 0 || end <= start || end - start > 3000 || frames is < 1 or > 180)
            throw new ArgumentOutOfRangeException(nameof(frames));
        long limit = ProjectSmartRender.FrameBytes * frames;
        // Seek earlier than the encoder, then trim by the absolute MKV clock.
        var job = new ProjectMediaJob(Math.Max(0, start - 1000), new(1, 1000), 0, 0)
            { OutputLimit = limit, ExactLength = limit };
        var clone = repeat ? ",tpad=start_mode=clone:start=1" : "";
        job._exportArguments = ["-xerror", ..job.InputArguments(start > 1000), "-map", "0:v:0", "-an", "-dn", "-sn",
            "-vf", FormattableString.Invariant($"trim=start_pts={start}:end_pts={end},scale=64:36{clone}"),
            "-fps_mode", "passthrough", "-c:v", "rawvideo", "-pix_fmt", "rgb24", "-threads", "1",
            "-f", "rawvideo", "pipe:1"];
        return job;
    }
}
