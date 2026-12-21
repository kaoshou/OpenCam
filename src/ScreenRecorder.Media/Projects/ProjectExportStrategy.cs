// SPDX-License-Identifier: AGPL-3.0-or-later
using ScreenRecorder.Core.Projects;

namespace ScreenRecorder.Media.Projects;

public enum ProjectExportStrategy { CopySingle, ConvertAudioOnly, ConcatCopy, ConcatConvertAudio, Render, SmartRender }
public sealed record ProjectExportDecision(ProjectExportStrategy Strategy, string Reason);
public sealed record ProjectStreamEvidence(string Codec, string InitializationHash, int Width, int Height,
    string PixelFormat, ProjectRational TimeBase, string FrameRate, int SampleRate, string ChannelLayout,
    long PacketCount, long FirstPts, long EndPts, long MaximumDuration, bool StartsWithKeyframe, bool MonotonicDts)
{
    public bool ContinuousVideo { get; init; }
    public bool FloorTimestampAac { get; init; }
    public string OffsetHeadHash { get; init; } = "";
    public string OffsetBodyHash { get; init; } = "";
    public bool RegularAac { get; init; }
    public int InitialSkipSamples { get; init; }
    public string PacketHash { get; init; } = "";
    public string PresentationTimingHash { get; init; } = "";
    public double StartSeconds => (double)FirstPts * TimeBase.Numerator / TimeBase.Denominator;
    public double EndSeconds => (double)EndPts * TimeBase.Numerator / TimeBase.Denominator;
    public double TickSeconds => (double)TimeBase.Numerator / TimeBase.Denominator;
    public bool CompatibleWith(ProjectStreamEvidence other) =>
        Codec == other.Codec && InitializationHash.Length > 0 && InitializationHash == other.InitializationHash &&
        Width == other.Width && Height == other.Height && PixelFormat == other.PixelFormat &&
        TimeBase == other.TimeBase && FrameRate == other.FrameRate && SampleRate == other.SampleRate &&
        ChannelLayout == other.ChannelLayout;
}
// A cut between reference frames needs a new independent beginning. The
// first following keyframe starts a separate, independently hashed copy range.
public sealed record ProjectVideoLead(long EndPts, long Frames, string TimingHash, ProjectStreamEvidence? Tail,
    int RepeatMs = 0)
{
    // At a sub-frame cut the first remaining frame can occupy two output
    // slots. If that frame is itself an IDR, only encode its extra slot.
    public long ReadEnd(long start) => Math.Max(EndPts, start + RepeatMs);
    public bool CloneFirst => RepeatMs > 0 && Frames > 1;
}

public sealed record ProjectSourceEvidence(ProjectStreamEvidence Video, ProjectStreamEvidence? Audio)
{
    public ProjectVideoLead? Lead { get; init; }
    public bool IsRange { get; init; }
    public double FormatStartSeconds { get; init; }
}

public static class ProjectExportPlanner
{
    // Whole visual ranges may still carry audio edits; the selected strategy must
    // normalize those rather than copying the original sound unchanged.
    public static bool HasOnlyWholeClips(ProjectRenderPlan plan) => !plan.Clips.IsEmpty && plan.Clips.All(part =>
        part.Clip.InPts == part.Source.Timing.StartPts && part.Clip.OutPts == part.Source.Timing.StartPts + part.Source.Timing.DurationTs &&
        part.Clip.Crop == 0 && part.Clip.Scale == 1 && part.Clip.PositionX == 0 && part.Clip.PositionY == 0);
    public static ProjectExportDecision Select(ProjectRenderPlan plan, IReadOnlyList<ProjectSourceEvidence> sources)
    {
        ProjectExportDecision Render(string reason) => new(ProjectExportStrategy.Render, reason);
        if (plan.Clips.IsEmpty || sources.Count != plan.Clips.Length) return Render("Missing source evidence");
        var audioEdited = plan.Clips.Any(part => part.Clip.Volume != 1 || part.Clip.Muted ||
            part.Clip.FadeInTicks != 0 || part.Clip.FadeOutTicks != 0);
        if (audioEdited && sources.Any(source => source.Audio is null))
            return Render("Audio edits require a verified audio source for normalized export");
        for (var i = 0; i < plan.Clips.Length; i++)
        {
            var part = plan.Clips[i]; var clip = part.Clip; var source = part.Source; var video = sources[i].Video;
            var range = sources[i].IsRange;
            if (range && !ProjectSmartRender.MatchesWindow(plan, part, sources[i]))
                return Render($"Clip {i} needs exact rendering (requested {clip.InPts}..{clip.OutPts}, inspected {video.FirstPts}..{video.EndPts}, frames {video.PacketCount}, repeat {sources[i].Lead?.RepeatMs ?? 0}ms, expected {part.EndFrame - part.StartFrame})");
            if (range != sources[0].IsRange || (!range &&
                (clip.InPts != source.Timing.StartPts || clip.OutPts != source.Timing.StartPts + source.Timing.DurationTs)) ||
                clip.Crop != 0 ||
                clip.Scale != 1 || clip.PositionX != 0 || clip.PositionY != 0)
                return Render("Timeline contains trims or effects");
            if (video.Codec != "h264" || video.Width != plan.Canvas.Width || video.Height != plan.Canvas.Height ||
                (!video.StartsWithKeyframe && (!range || sources[i].Lead is null)) || !video.MonotonicDts || video.PacketCount <= 0 || video.EndPts <= video.FirstPts ||
                video.InitializationHash.Length == 0 || sources[i].Audio is { MonotonicDts: false })
                return Render("Source is not compatible with direct MP4 output");
            var tick = (double)source.Timing.TimeBase.Numerator / source.Timing.TimeBase.Denominator;
            if (!range && (Math.Abs(clip.InPts * tick - video.StartSeconds) > 2 * (tick + video.TickSeconds) ||
                Math.Abs(clip.OutPts * tick - video.EndSeconds) > 2 * (tick + video.TickSeconds)))
                return Render("Saved range differs from actual source timing");
        }
        if (sources.Count == 1 && !sources[0].IsRange)
        {
            if (audioEdited) return new(ProjectExportStrategy.ConcatConvertAudio, "Audio edits; preserve complete encoded video");
            return new(sources[0].Audio is { Codec: not "aac" } ? ProjectExportStrategy.ConvertAudioOnly : ProjectExportStrategy.CopySingle,
                "Whole recording; preserve encoded video");
        }
        if (sources.Count > 128) return Render("Too many simultaneous concat handles");
        var first = sources[0];
        // PCM is rendered independently per clip. Only the video enters the concat muxer.
        bool normalizePcm = first.Audio?.Codec is "pcm_s16le" or "pcm_f32le" &&
            sources.All(s => s.Audio?.Codec == first.Audio.Codec);
        foreach (var source in sources)
            if (!first.Video.CompatibleWith(source.Video) || (first.Audio is null) != (source.Audio is null) ||
                (!first.IsRange && Math.Abs((first.Video.StartSeconds - first.FormatStartSeconds) -
                    (source.Video.StartSeconds - source.FormatStartSeconds)) > .000001) ||
                (!normalizePcm && first.Audio is not null && (first.Audio.Codec != "aac" || !first.Audio.CompatibleWith(source.Audio!))))
                return Render("Segment stream parameters differ");
        if (sources.Any(s => s.Lead is not null))
        {
            if (!first.IsRange || audioEdited || !ProjectSmartRender.CanSplice(plan, sources))
                return Render("Unsafe video splice or no independent frames to copy");
            return new(ProjectExportStrategy.SmartRender, "Encode cut leads and retain independent video packets");
        }
        if (first.IsRange)
            return new(first.Audio is null ? ProjectExportStrategy.ConcatCopy : ProjectExportStrategy.ConcatConvertAudio,
                "Exact independent video ranges");
        if (normalizePcm) return new(ProjectExportStrategy.ConcatConvertAudio, "Preserve compatible video; encode PCM audio once");
        if (audioEdited || first.Audio is not null && sources.Any(s => s.Audio!.StartSeconds != s.Video.StartSeconds ||
            Math.Abs(s.Audio.PacketCount * 1024d / s.Audio.SampleRate - (s.Video.EndSeconds - s.Video.StartSeconds)) > 1d / s.Audio.SampleRate))
            return new(ProjectExportStrategy.ConcatConvertAudio, "Preserve video; normalize AAC priming/padding once");
        return new(ProjectExportStrategy.ConcatCopy, "Compatible complete segments");
    }
}
