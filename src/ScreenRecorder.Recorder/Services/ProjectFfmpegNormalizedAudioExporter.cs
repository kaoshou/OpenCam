// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text;
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Infrastructure.Session;
using ScreenRecorder.Media.Projects;
using Serilog;

namespace ScreenRecorder.Recorder.Services;

public sealed partial class ProjectFfmpegExporter
{
    private async Task<RecordingExportResult?> TryNormalizedAudioExportAsync(RecordingProject snapshot,
        ProjectRenderPlan plan, BoundDirectory directory, string temporary, Guid exportId,
        Func<string, FileStream> create, HashSet<string> owned, IProgress<double> progress,
        IProjectStreamingMediaProcess streaming, List<FileStream> sources,
        List<ProjectSourceEvidence> evidence, Action checkBindings, CancellationToken ct)
    {
        var totalBytes = sources.Sum(s => s.Length);
        var pcmBytes = checked(plan.AudioSampleCount * 8);
        var streamAudio = ProjectMediaJob.CanStreamClipAudio(plan);
        // Reserve twice the target AAC rate (192 kbps at 48 kHz), plus one PCM
        // file only when using the sequential path.
        var estimated = checked(totalBytes * 4 + plan.AudioSampleCount +
            (streamAudio ? 0 : pcmBytes) + 64L * 1024 * 1024);
        if (new DriveInfo(directory.CurrentPath).AvailableFreeSpace < estimated)
            throw new IOException("Insufficient space for normalized audio export; originals remain saved.");
        var videoName = temporary + ".video";
        var audioName = temporary + ".pcm";
        var manifestName = temporary + ".concat";
        var names = new[] { manifestName, videoName, audioName, temporary };
        void Remove(string name)
        {
            if (!owned.Contains(name)) return;
            directory.DeleteOwnedFile(name);
            owned.Remove(name);
        }
        try
        {
            ReportPhase(progress, RecordingExportPhase.ConvertingAudio);
            using (new ProjectExportStepTimer(exportId, "CopyVideo"))
            {
                if (sources.Count > 1)
                {
                    await using (var manifest = create(manifestName))
                    {
                        await manifest.WriteAsync(Encoding.UTF8.GetBytes(ProjectMediaJob.CreateConcatManifest(evidence)), ct);
                        manifest.Flush(true);
                    }
                }
                await using (var video = create(videoName))
                {
                    var copy = new ExportFractionProgress(p => progress.Report(.1 * p));
                    var frames = evidence.Sum(e => e.Video.PacketCount);
                    if (sources.Count == 1)
                        await process.RunAsync(ProjectMediaJob.RemuxWholeRecording(plan, convertAudio: false, hasAudio: false)
                            .WithProgress(copy, totalFrames: frames),
                            sources, video, ct);
                    else
                    {
                        await using var manifest = directory.Read(manifestName);
                        await process.RunAsync(ProjectMediaJob.ConcatWholeRecordings(evidence, totalBytes, videoOnly: true)
                            .WithProgress(copy, totalFrames: frames),
                            [manifest, ..sources], video, ct);
                    }
                    video.Flush(true);
                }
                Remove(manifestName);
            }
            progress.Report(.1);
            ct.ThrowIfCancellationRequested();
            if (!streamAudio)
            {
                using var timer = new ProjectExportStepTimer(exportId, "RenderAudio");
                await using var audio = create(audioName);
                for (var i = 0; i < plan.Clips.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var clip = plan.Clips[i];
                    var samples = clip.EndAudioSample - clip.StartAudioSample;
                    var report = new ExportFractionProgress(p => progress.Report(
                        .1 + .15 * (clip.StartAudioSample + p * samples) / plan.AudioSampleCount));
                    var job = ProjectMediaJob.StreamWholeClipAudio(plan, i)
                        .WithProgress(report, totalAudioSamples: samples);
                    await streaming.RunStreamingAsync(job, sources[i],
                        (pcm, token) => pcm.CopyToAsync(audio, token), ct);
                    if (audio.Position != checked(clip.EndAudioSample * 8))
                        throw new InvalidDataException("Unexpected clip sample count.");
                    report.Report(1);
                }
                if (audio.Length != pcmBytes) throw new InvalidDataException("Normalized audio sample count mismatch.");
                audio.Flush(true);
            }
            ct.ThrowIfCancellationRequested();
            using (new ProjectExportStepTimer(exportId, streamAudio ? "StreamAudioAndMux" : "Mux"))
            await using (var video = directory.Read(videoName))
            await using (var output = create(temporary))
            {
                var limit = checked(video.Length + pcmBytes + 64 * 1024 * 1024);
                var start = streamAudio ? .1 : .25;
                var report = new ExportFractionProgress(p => progress.Report(start + (.89 - start) * p));
                await using var audio = streamAudio ? null : directory.Read(audioName);
                var job = streamAudio ? ProjectMediaJob.MuxCopiedVideoWithClipAudio(plan, limit)
                    : ProjectMediaJob.MuxCopiedVideoAndAudio(limit);
                await process.RunAsync(job.WithProgress(report, totalAudioSamples: plan.AudioSampleCount),
                    audio is null ? [video, ..sources] : [video, audio], output, ct);
                // Very short jobs may finish before FFmpeg's first progress interval.
                report.Report(1);
                ct.ThrowIfCancellationRequested();
                output.Flush(true);
            }
            progress.Report(.9);
            ReportPhase(progress, RecordingExportPhase.Verifying);
            await using (var output = directory.Read(temporary))
                await ProjectRemuxVerifier.VerifyAsync(process, streaming, output, evidence, true, ct,
                    normalizedAudioSamples: plan.AudioSampleCount);
            foreach (var name in names.Where(n => n != temporary)) Remove(name);
            ct.ThrowIfCancellationRequested();
            checkBindings();
            var path = directory.PublishVerified(temporary,
                $"OpenCam_{ProjectNaming.FileStem(snapshot.Name)}_{DateTime.Now:yyyyMMdd_HHmmss}_{exportId:N}.mp4");
            owned.Remove(temporary);
            progress.Report(1);
            return new(true, path, null);
        }
        catch (ProjectRemuxIncompatibleException ex)
        {
            ct.ThrowIfCancellationRequested();
            Log.Information("Normalized audio export requires rendering: {Reason}", ex.Message);
            foreach (var name in names) Remove(name);
            return null;
        }
    }
}
