// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text;
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Infrastructure.Session;
using ScreenRecorder.Media.Projects;
using Serilog;

namespace ScreenRecorder.Recorder.Services;

public sealed partial class ProjectFfmpegExporter
{
    private async Task<bool> TryRenderCutsAsync(IProjectHandle owner, ProjectRenderPlan plan, ProjectSmartJoin? join,
        BoundDirectory directory, string temporary, Func<string, FileStream> create, HashSet<string> owned,
        IProgress<double> progress, IProjectStreamingMediaProcess streaming, List<FileStream> sources,
        List<ProjectSourceEvidence> evidence, CancellationToken ct)
    {
        var files = new List<string>();
        var bridges = new List<FileStream>();
        var inputs = new List<FileStream>();
        var ranges = new List<ProjectSourceEvidence>();
        var frames = evidence.Sum(s => s.Lead?.Frames ?? 0);
        long encoded = 0;
        bool finished = false;
        try
        {
            if (new DriveInfo(directory.CurrentPath).AvailableFreeSpace <
                checked(2 * sources.Sum(s => s.Length) + 64L * 1024 * 1024)) return false;
            var fps = checked((int)plan.Canvas.Fps.Numerator);
            (int Crf, bool LowLatency)? profile = null;
            ReportPhase(progress, RecordingExportPhase.Copying);
            for (int i = 0; i < sources.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var source = evidence[i];
                if (source.Lead is not { } lead)
                {
                    inputs.Add(sources[i]);
                    ranges.Add(source);
                    continue;
                }

                var name = $"{temporary}.cut{i}";
                files.Add(name);
                // Try only closed, known x264 profiles. Reuse a proven match
                // across this project. Never mix SPS/PPS in a single MP4 track.
                (int Crf, bool LowLatency)[] candidates = profile is { } found ? [found] :
                    [(23, false), (23, true), (18, true), (28, true)];
                foreach (var candidate in candidates)
                {
                    ct.ThrowIfCancellationRequested();
                    await using (var output = create(name))
                    {
                        await process.RunAsync(ProjectMediaJob.EncodeCutLead(source, fps, candidate.Crf, candidate.LowLatency),
                            [sources[i]], output, ct);
                        output.Flush(true);
                    }
                    var bridge = directory.Read(name);
                    bridges.Add(bridge);
                    var rendered = await ProjectPacketInspector.InspectAsync(streaming, bridge, ct);
                    var video = rendered.Video;
                    if (!source.Video.CompatibleWith(video))
                    {
                        bridge.Dispose();
                        bridges.RemoveAt(bridges.Count - 1);
                        directory.DeleteOwnedFile(name);
                        owned.Remove(name);
                        continue;
                    }

                    if (rendered.Audio is not null || video.PacketCount != lead.Frames || !video.StartsWithKeyframe ||
                        !video.MonotonicDts || video.FirstPts != 0 || video.EndPts != lead.EndPts + lead.RepeatMs - source.Video.FirstPts ||
                        video.PacketHash.Length != 64 || (lead.RepeatMs == 0
                            ? video.PresentationTimingHash != lead.TimingHash
                            : !video.ContinuousVideo || video.MaximumDuration != lead.RepeatMs ||
                                video.EndPts != lead.Frames * lead.RepeatMs))
                        throw new ProjectRemuxIncompatibleException("Encoded lead differs from selected frame grid.");
                    var original = await process.RunAsync(ProjectMediaJob.DecodeCutLead(source.Video.FirstPts,
                        lead.ReadEnd(source.Video.FirstPts), (int)lead.Frames, lead.CloneFirst), [sources[i]], null, ct);
                    var decoded = await process.RunAsync(ProjectMediaJob.DecodeCutLead(0, video.EndPts,
                        (int)lead.Frames), [bridge], null, ct);
                    if (!ProjectSmartRender.Matches(original.Output, decoded.Output))
                        throw new ProjectRemuxIncompatibleException("Decoded cut differs from the selected frames.");

                    inputs.Add(bridge);
                    ranges.Add(source with { Video = video, Lead = null, FormatStartSeconds = 0 });
                    if (lead.Tail is { } tail)
                    {
                        inputs.Add(sources[i]);
                        ranges.Add(source with { Video = tail, Lead = null });
                    }
                    profile = candidate;
                    encoded += lead.Frames;
                    progress.Report(.1 * encoded / frames);
                    break;
                }
                if (!owned.Contains(name))
                    throw new ProjectRemuxIncompatibleException("No compatible H.264 decoder configuration for cut.");
            }
            ct.ThrowIfCancellationRequested();
            if (join is not null)
            {
                finished = await TrySmartJoinAsync(owner, plan, join, directory, temporary, create, owned,
                    new ResumeProgress(progress, .1), streaming, sources, ranges, ct, inputs);
            }
            else
            {
                var manifest = temporary + ".vlist";
                files.Add(manifest);
                await using (var list = create(manifest))
                {
                    await list.WriteAsync(Encoding.UTF8.GetBytes(ProjectMediaJob.CreateConcatManifest(ranges)), ct);
                    list.Flush(true);
                }
                ReportPhase(progress, RecordingExportPhase.Packaging);
                await using (var list = directory.Read(manifest))
                await using (var output = create(temporary))
                {
                    var copy = new ExportFractionProgress(p => progress.Report(.1 + .79 * p));
                    await process.RunAsync(ProjectMediaJob.ConcatWholeRecordings(ranges, inputs.Sum(s => s.Length), true)
                        .WithProgress(copy, totalFrames: plan.FrameCount), [list, ..inputs], output, ct);
                    output.Flush(true);
                }
                ReportPhase(progress, RecordingExportPhase.Verifying);
                await using (var output = directory.Read(temporary))
                    await ProjectRemuxVerifier.VerifyAsync(process, streaming, output, ranges, false, ct, verifyVideo: true);
                finished = true;
            }
            if (finished)
                Log.Information("Smart render verified: {Encoded} frames encoded, {Copied} copied across {Cuts} cuts",
                    encoded, plan.FrameCount - encoded, bridges.Count);
            return finished;
        }
        catch (Exception ex) when (ex is ProjectRemuxIncompatibleException or InvalidDataException)
        {
            ct.ThrowIfCancellationRequested();
            Log.Information("Smart render unavailable; rendering original edit timeline: {Reason}", ex.Message);
            return false;
        }
        finally
        {
            foreach (var bridge in bridges) bridge.Dispose();
            if (!finished) files.Add(temporary);
            foreach (var name in files.Where(owned.Contains))
            {
                directory.DeleteOwnedFile(name);
                owned.Remove(name);
            }
        }
    }
}
