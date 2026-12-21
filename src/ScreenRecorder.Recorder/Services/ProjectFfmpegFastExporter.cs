// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Diagnostics;
using System.Text;
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Infrastructure.Projects;
using ScreenRecorder.Infrastructure.Session;
using ScreenRecorder.Infrastructure.Recovery;
using ScreenRecorder.Media.Projects;
using Serilog;

namespace ScreenRecorder.Recorder.Services;

public sealed partial class ProjectFfmpegExporter
{
    internal static bool CanDistributeChecks(int cores, long samples, long available, long load, long threshold) =>
        cores >= 8 && samples is >= 10L * 60 * 48000 and <= 4L * 3600 * 48000 &&
        available >= 4L * 1024 * 1024 * 1024 && (threshold <= 0 || threshold - load >= 768L * 1024 * 1024);

    private static bool CanDistributeChecks(long samples)
    {
        var memory = GC.GetGCMemoryInfo();
        return CanDistributeChecks(Environment.ProcessorCount, samples, memory.TotalAvailableMemoryBytes,
            memory.MemoryLoadBytes, memory.HighMemoryLoadThresholdBytes);
    }

    internal static int AudioWorkerLimit(bool windows, int cores, long samples)
    {
        // The Windows software AAC encoder processes one range per core. Only
        // parallelize further on long timelines. TryPlan also bounds fan-out by
        // the duration that actually needs encoding, excluding copied packets.
        if (samples >= 10L * 60 * 48000 && cores >= (windows ? 4 : 8))
            return Math.Min(cores, 6);
        return Math.Clamp(cores / 2, 1, 4);
    }

    internal static async Task<PreviewSourceStamp?[]> VerifyTimelineSourcesAsync(ProjectRenderPlan plan,
        IReadOnlyList<FileStream> sources, CancellationToken ct, ProjectSourceVerification? verification = null)
    {
        ct.ThrowIfCancellationRequested();
        verification ??= new ProjectSourceVerification();
        var stamps = new PreviewSourceStamp?[sources.Count];
        // Limit disk concurrency to two readers. Keep all cuts of a source on
        // one worker so only the first encounters a cold fingerprint cache.
        var groups = Enumerable.Range(0, sources.Count).GroupBy(i => plan.Clips[i].Source.Id).ToArray();
        if (Environment.ProcessorCount >= 6 && groups.Count(g => sources[g.First()].Length >= 4 * 1024 * 1024) >= 2)
        {
            await Parallel.ForEachAsync(groups, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct },
                async (group, token) =>
                {
                    foreach (var i in group)
                        stamps[i] = await verification.VerifyAsync(sources[i], plan.Clips[i].Source, token);
                });
        }
        else
        {
            for (var i = 0; i < sources.Count; i++)
                stamps[i] = await verification.VerifyAsync(sources[i], plan.Clips[i].Source, ct);
        }
        return stamps;
    }

    private async Task<RecordingExportResult?> TryFastExportAsync(IProjectHandle owner, RecordingProject snapshot,
        ProjectRenderPlan plan, BoundDirectory directory, string temporary, Guid exportId, Func<string, FileStream> create,
        HashSet<string> owned, IProgress<double> progress, CancellationToken ct)
    {
        if (process is not IProjectStreamingMediaProcess streaming || plan.Clips.Length > 128) return null;
        var trimmed = !ProjectExportPlanner.HasOnlyWholeClips(plan);
        if (trimmed && (plan.Clips.Length > ProjectSmartJoin.ClipLimit ||
            plan.Clips.Any(p => p.Clip is not { Scale: 1, Crop: 0, PositionX: 0, PositionY: 0,
                Volume: 1, Muted: false, FadeInTicks: 0, FadeOutTicks: 0 } ||
                p.Source.Timing.TimeBase != new ProjectRational(1, 1000)))) return null;
        var sources = new List<FileStream>();
        PreviewSourceStamp?[] fingerprints;
        void CheckBindings()
        {
            for (var i = 0; i < sources.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                // Unstamped handles were individually hashed and never shared a verification.
                if (fingerprints[i] is not { } original) continue;
                using var current = ProjectPathPolicy.OpenSource(owner, plan.Clips[i].Source.RelativePath);
                if (PreviewSourceStamp.Read(sources[i]) != original || PreviewSourceStamp.Read(current) != original)
                    throw new IOException("Original source changed during export.");
            }
            ct.ThrowIfCancellationRequested();
        }
        var watch = Stopwatch.StartNew();
        try
        {
            // Validate outside the fallback catch. Tampering/permission/cancellation must not start a render.
            foreach (var clip in plan.Clips)
            {
                ct.ThrowIfCancellationRequested();
                var source = ProjectPathPolicy.OpenSource(owner, clip.Source.RelativePath);
                sources.Add(source);
            }
            var verification = new ProjectSourceVerification();
            bool pipeline = !trimmed && Environment.ProcessorCount >= 6 && sources.Count >= 2 &&
                process is IProjectMediaWorkerFactory && plan.AudioSampleCount >= 60L * 48000;
            fingerprints = pipeline ? new PreviewSourceStamp?[sources.Count] :
                await VerifyTimelineSourcesAsync(plan, sources, ct, verification);
            List<ProjectSourceEvidence> evidence;
            try
            {
                evidence = await InspectTimelineAsync(streaming, plan, sources, trimmed, ct,
                    pipeline ? verification : null, fingerprints);
            }
            catch (ProjectRemuxIncompatibleException ex)
            {
                ct.ThrowIfCancellationRequested();
                Log.Information("Project source cannot certify fast export; using rendering: {Reason}", ex.Message);
                return null;
            }
            var decision = ProjectExportPlanner.Select(plan, evidence);
            Log.Information("Project export strategy {Strategy}; reason {Reason}; clips {Count}; inspect {ElapsedMs}ms",
                decision.Strategy, decision.Reason, evidence.Count, watch.ElapsedMilliseconds);
            if (decision.Strategy == ProjectExportStrategy.Render) return null;
            var directAudio = decision.Strategy == ProjectExportStrategy.ConcatCopy && evidence[0].Audio is not null;
            var workers = process is IProjectMediaWorkerFactory
                ? AudioWorkerLimit(OperatingSystem.IsWindows(), Environment.ProcessorCount, plan.AudioSampleCount) : 1;
            if (verification.SlowReads) workers = Math.Min(workers, 2);
            var smart = ProjectSmartJoin.TryPlan(plan, evidence, workers);
            if (decision.Strategy == ProjectExportStrategy.SmartRender)
            {
                if (evidence[0].Audio is not null && smart is null) return null;
                if (!await TryRenderCutsAsync(owner, plan, smart, directory, temporary, create, owned,
                    progress, streaming, sources, evidence, ct)) return null;
                ct.ThrowIfCancellationRequested();
                CheckBindings();
                var path = directory.PublishVerified(temporary,
                    $"OpenCam_{ProjectNaming.FileStem(snapshot.Name)}_{DateTime.Now:yyyyMMdd_HHmmss}_{exportId:N}.mp4");
                owned.Remove(temporary);
                progress.Report(1);
                return new(true, path, null);
            }
            if (decision.Strategy == ProjectExportStrategy.ConcatConvertAudio || (directAudio && smart is null))
            {
                if (smart is { } join)
                {
                    if (await TrySmartJoinAsync(owner, plan, join, directory, temporary, create, owned, progress,
                        streaming, sources, evidence, ct, verification: verification))
                    {
                        ct.ThrowIfCancellationRequested();
                        CheckBindings();
                        var path = directory.PublishVerified(temporary,
                            $"OpenCam_{ProjectNaming.FileStem(snapshot.Name)}_{DateTime.Now:yyyyMMdd_HHmmss}_{exportId:N}.mp4");
                        owned.Remove(temporary);
                        progress.Report(1);
                        return new(true, path, null);
                    }
                    if (progress is ProjectExportTimingProgress timing)
                        progress = new ResumeProgress(progress, timing.LastProgress);
                }
                if (trimmed) return null; // Never remux an entire source after a cut failed.
                return await TryNormalizedAudioExportAsync(snapshot, plan, directory, temporary, exportId,
                    create, owned, progress, streaming, sources, evidence, CheckBindings, ct);
            }
            ReportPhase(progress, decision.Strategy == ProjectExportStrategy.ConvertAudioOnly
                ? RecordingExportPhase.ConvertingAudio : RecordingExportPhase.Copying);
            var totalBytes = sources.Sum(s => s.Length);
            var estimatedBytes = checked(totalBytes * 2 + (decision.Strategy == ProjectExportStrategy.ConvertAudioOnly ? plan.AudioSampleCount * 8 : 0) + 16 * 1024 * 1024);
            if (new DriveInfo(directory.CurrentPath).AvailableFreeSpace < estimatedBytes)
                throw new IOException("Insufficient space for MP4; originals remain saved.");
            progress.Report(.1);
            ct.ThrowIfCancellationRequested();
            var manifestName = temporary + ".concat";
            try
            {
                watch.Restart();
                await using (var output = create(temporary))
                {
                    var copy = new ExportFractionProgress(p => progress.Report(.1 + .79 * p));
                    var frames = evidence.Sum(e => e.Video.PacketCount);
                    if (decision.Strategy == ProjectExportStrategy.ConcatCopy)
                    {
                        await using (var manifest = create(manifestName))
                        {
                            await manifest.WriteAsync(Encoding.UTF8.GetBytes(ProjectMediaJob.CreateConcatManifest(evidence)), ct);
                            manifest.Flush(true);
                        }
                        await using (var manifest = directory.Read(manifestName))
                            await process.RunAsync(ProjectMediaJob.ConcatWholeRecordings(evidence, totalBytes)
                                .WithProgress(copy, totalFrames: frames), [manifest, ..sources], output, ct);
                        directory.DeleteOwnedFile(manifestName);
                        owned.Remove(manifestName);
                    }
                    else await process.RunAsync(ProjectMediaJob.RemuxWholeRecording(plan,
                        decision.Strategy == ProjectExportStrategy.ConvertAudioOnly, evidence[0].Audio is not null)
                        .WithProgress(copy, totalFrames: frames), sources, output, ct);
                    ct.ThrowIfCancellationRequested();
                    output.Flush(true);
                }
                Log.Information("Project {Strategy} completed in {ElapsedMs}ms", decision.Strategy, watch.ElapsedMilliseconds);
                progress.Report(.9);
                ReportPhase(progress, RecordingExportPhase.Verifying);
                watch.Restart();
                await using (var output = directory.Read(temporary))
                {
                    await ProjectRemuxVerifier.VerifyAsync(process, streaming, output, evidence,
                        directAudio || decision.Strategy == ProjectExportStrategy.ConvertAudioOnly, ct,
                        normalizedAudioSamples: smart?.TotalSamples, join: smart, verifyVideo: trimmed);
                    if (smart is not null)
                        await ProjectSmartJoinCheck.VerifyAsync(process, plan, smart, sources, output, ct);
                }
                Log.Information("Project remux verification completed in {ElapsedMs}ms", watch.ElapsedMilliseconds);
                ct.ThrowIfCancellationRequested();
                CheckBindings();
                var path = directory.PublishVerified(temporary, $"OpenCam_{ProjectNaming.FileStem(snapshot.Name)}_{DateTime.Now:yyyyMMdd_HHmmss}_{exportId:N}.mp4");
                owned.Remove(temporary);
                progress.Report(1);
                return new(true, path, null);
            }
            catch (Exception ex) when (ex is ProjectRemuxIncompatibleException || (directAudio && ex is InvalidDataException))
            {
                ct.ThrowIfCancellationRequested();
                Log.Information("Project remux verification failed: {Reason}", ex.Message);
                if (owned.Contains(temporary)) { directory.DeleteOwnedFile(temporary); owned.Remove(temporary); }
                if (directAudio)
                {
                    if (owned.Contains(manifestName)) { directory.DeleteOwnedFile(manifestName); owned.Remove(manifestName); }
                    if (progress is ProjectExportTimingProgress timing)
                        progress = new ResumeProgress(progress, timing.LastProgress);
                    return await TryNormalizedAudioExportAsync(snapshot, plan, directory, temporary, exportId,
                        create, owned, progress, streaming, sources, evidence, CheckBindings, ct);
                }
                return null;
            }
        }
        finally { foreach (var source in sources) await source.DisposeAsync(); }
    }
}
