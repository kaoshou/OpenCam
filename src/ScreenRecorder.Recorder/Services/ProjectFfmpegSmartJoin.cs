// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text;
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Infrastructure.Session;
using ScreenRecorder.Infrastructure.Projects;
using ScreenRecorder.Media.Projects;
using Serilog;

namespace ScreenRecorder.Recorder.Services;

public sealed partial class ProjectFfmpegExporter
{
    private async Task<bool> TrySmartJoinAsync(IProjectHandle owner, ProjectRenderPlan plan, ProjectSmartJoin join,
        BoundDirectory directory, string temporary, Func<string, FileStream> create, HashSet<string> owned,
        IProgress<double> progress, IProjectStreamingMediaProcess streaming, List<FileStream> sources,
        List<ProjectSourceEvidence> evidence, CancellationToken ct, List<FileStream>? videoSources = null)
    {
        // Video may have extra bridge files. Audio still uses the original edit
        // list, with a single continuous sample grid across each video splice.
        videoSources ??= sources;
        var total = videoSources.Sum(s => s.Length);
        var limit = checked(2 * total + plan.AudioSampleCount + 32L * 1024 * 1024);
        if (new DriveInfo(directory.CurrentPath).AvailableFreeSpace < checked(2 * limit)) return false;

        var files = new List<string>();
        var audioParts = new List<FileStream>();
        var finished = false;
        async Task Manifest(string name, string text)
        {
            await using var file = create(name);
            files.Add(name);
            await file.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
            file.Flush(true);
        }
        async Task Part(ProjectMediaJob job, List<FileStream> inputs)
        {
            var name = $"{temporary}.aac{audioParts.Count}";
            await using (var part = create(name))
            {
                files.Add(name);
                await process.RunAsync(job, inputs, part, ct);
                part.Flush(true);
            }
            audioParts.Add(directory.Read(name));
        }

        try
        {
            Log.Information("Smart join candidate: {Clips} clips, {Copied} of {Total} AAC samples on original grid",
                sources.Count, join.CopiedSamples, plan.AudioSampleCount);
            ReportPhase(progress, RecordingExportPhase.Copying);
            var copyEnd = join.HasTail ? .08 : .45;
            for (var i = 0; i < join.Copies; i++)
            {
                ct.ThrowIfCancellationRequested();
                var index = i;
                var packets = join.CopyPackets(plan, i);
                var report = new ExportFractionProgress(p => progress.Report(copyEnd * (index + p) / join.Copies));
                var clip = plan.Clips[i];
                var startMs = Math.Max(0, clip.Clip.InPts - 21 * join.Priming);
                await Part(ProjectMediaJob.CopyAacPart(packets, sources[i].Length, startMs)
                    .WithProgress(report, totalAudioSamples: packets * 1024), [sources[i]]);
                report.Report(1);
                if (i + 1 < join.Copies)
                {
                    ct.ThrowIfCancellationRequested();
                    await Part(ProjectMediaJob.EncodeAacBridge(checked(clip.Clip.InPts * 48 + (clip.EndAudioSample - clip.StartAudioSample)),
                            checked(plan.Clips[i + 1].Clip.InPts * 48)),
                        [sources[i], sources[i + 1]]);
                }
            }
            if (join.HasTail)
            {
                ct.ThrowIfCancellationRequested();
                ReportPhase(progress, RecordingExportPhase.ConvertingAudio);
                var names = join.Chunks.Select((_, i) => $"{temporary}.aac{audioParts.Count + i}").ToArray();
                files.AddRange(names);
                await EncodeChunksAsync(owner, plan, join, sources, names, directory, create,
                    p => progress.Report(copyEnd + (.75 - copyEnd) * p), ct);
                foreach (var name in names) audioParts.Add(directory.Read(name));
            }
            ct.ThrowIfCancellationRequested();
            var videoList = temporary + ".vlist";
            var audioList = temporary + ".alist";
            await Manifest(videoList, ProjectMediaJob.CreateConcatManifest(evidence));
            var audio = new StringBuilder("ffconcat version 1.0\n");
            for (var i = 0; i < audioParts.Count; i++)
                audio.Append($"file 'fd:'\noption fd {videoSources.Count + 4 + i}\n");
            await Manifest(audioList, audio.ToString());
            ReportPhase(progress, RecordingExportPhase.Packaging);
            await using (var video = directory.Read(videoList))
            await using (var sound = directory.Read(audioList))
            await using (var output = create(temporary))
            {
                var start = join.HasTail ? .75 : copyEnd;
                var report = new ExportFractionProgress(p => progress.Report(start + (.89 - start) * p));
                await process.RunAsync(ProjectMediaJob.MuxSmartJoin(plan, join, limit, videoSources.Count)
                    .WithProgress(report, totalFrames: evidence.Sum(s => s.Video.PacketCount)),
                    [video, ..videoSources, sound, ..audioParts], output, ct);
                ct.ThrowIfCancellationRequested();
                output.Flush(true);
            }
            progress.Report(.9);
            ct.ThrowIfCancellationRequested();
            ReportPhase(progress, RecordingExportPhase.Verifying);
            await using (var output = directory.Read(temporary))
            {
                Task VerifyPackets() => ProjectRemuxVerifier.VerifyAsync(process, streaming, output, evidence, true, ct,
                    normalizedAudioSamples: plan.AudioSampleCount, join: join);
                if (Environment.ProcessorCount >= 4 && process is IProjectMediaWorkerFactory factory
                    && factory.CreateWorker() is { } audioWorker && !ReferenceEquals(process, audioWorker))
                {
                    // Compare splice audio while scanning packets. Neither reader
                    // may change the other's seek position or outlive the output.
                    await using var audioOutput = directory.ReadSame(temporary, output);
                    await CompleteMediaJobsAsync([VerifyPackets(),
                        ProjectSmartJoinCheck.VerifyAsync(audioWorker, plan, join, sources, audioOutput, ct)]);
                }
                else
                {
                    await VerifyPackets();
                    await ProjectSmartJoinCheck.VerifyAsync(process, plan, join, sources, output, ct);
                }
            }
            ct.ThrowIfCancellationRequested();
            Log.Information("Smart join verified: {Prefix}/{Total} samples copied", join.CopiedSamples, plan.AudioSampleCount);
            finished = true;
            return true;
        }
        catch (Exception ex) when (ex is ProjectRemuxIncompatibleException or InvalidDataException)
        {
            ct.ThrowIfCancellationRequested();
            Log.Information("Smart join unavailable, normalizing audio: {Reason}", ex.Message);
            return false;
        }
        finally
        {
            foreach (var stream in audioParts) stream.Dispose();
            if (!finished) files.Add(temporary);
            foreach (var name in files.Where(owned.Contains))
            {
                directory.DeleteOwnedFile(name);
                owned.Remove(name);
            }
        }
    }

    // Wait for every handle lease, even on cancellation. An incompatible
    // codec must never conceal another worker's read or write failure.
    private static async Task CompleteMediaJobsAsync(IEnumerable<Task> jobs)
    {
        var all = Task.WhenAll(jobs);
        try { await all; }
        catch (Exception ex) when (ex is ProjectRemuxIncompatibleException or InvalidDataException)
        {
            if (all.Exception!.InnerExceptions.Any(e =>
                e is not (ProjectRemuxIncompatibleException or InvalidDataException)))
                throw new IOException("A parallel export operation failed.", all.Exception);
            throw;
        }
    }

    private async Task EncodeChunksAsync(IProjectHandle owner, ProjectRenderPlan plan, ProjectSmartJoin join,
        List<FileStream> sources, string[] names, BoundDirectory directory, Func<string, FileStream> create, Action<double> report,
        CancellationToken ct)
    {
        var outputs = new List<FileStream>();
        var extra = new List<FileStream>();
        var used = new HashSet<int>();
        var handles = new Dictionary<(int Worker, int Clip), FileStream>();
        var jobs = new List<(ProjectMediaJob Job, ProjectMediaJob? Native, List<FileStream> Inputs)>();
        var progress = new double[names.Length];
        var total = (double)(plan.AudioSampleCount - join.PrefixSamples);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            // Set up all ownership before starting workers. Duplicating a file
            // descriptor can share its seek offset, so reopen and authenticate overlaps.
            for (int i = 0; i < names.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var chunk = join.Chunks[i];
                var inputs = new List<FileStream>();
                for (var j = chunk.First; j <= chunk.Last; j++)
                {
                    if (handles.TryGetValue((chunk.Worker, j), out var previous))
                    {
                        inputs.Add(previous);
                        continue;
                    }
                    if (used.Add(j)) inputs.Add(sources[j]);
                    else
                    {
                        var source = plan.Clips[j].Source;
                        var file = ProjectPathPolicy.OpenSource(owner, source.RelativePath);
                        extra.Add(file);
                        try { await ValidateSource(file, source, ct); }
                        catch (InvalidDataException ex)
                        {
                            // A changed source is never a codec fallback.
                            throw new IOException("Original source changed while preparing parallel audio.", ex);
                        }
                        inputs.Add(file);
                    }
                    handles[(chunk.Worker, j)] = inputs[^1];
                }
                var index = i;
                var update = new ExportFractionProgress(value =>
                {
                    lock (progress)
                    {
                        progress[index] = Math.Max(progress[index], Math.Clamp(value, 0, 1) * (chunk.End - chunk.Start));
                        report(progress.Sum() / total);
                    }
                });
                outputs.Add(create(names[i]));
                var job = chunk.CopyFromMs is long startMs
                    ? ProjectMediaJob.CopyAacPart((chunk.End - chunk.Start) / ProjectSmartJoin.Unit, inputs[0].Length, startMs)
                    : ProjectMediaJob.EncodeAacChunk(plan, chunk, optimizeLongRanges: OperatingSystem.IsWindows());
                var native = process is IProjectMediaWorkerFactory { CanTryAudioToolbox: true }
                    && ProjectMediaJob.CanEncodeNativeAac(plan, chunk)
                    ? ProjectMediaJob.EncodeAacChunk(plan, chunk, audioToolbox: true) : null;
                long samples = chunk.ReadEnd - chunk.ReadStart;
                jobs.Add((job.WithProgress(update, totalAudioSamples: samples),
                    native?.WithProgress(update, totalAudioSamples: samples), inputs));
            }
            var groups = Enumerable.Range(0, jobs.Count).GroupBy(i => join.Chunks[i].Worker).ToArray();
            Log.Information("Preparing {Ranges} AAC ranges on {Workers} workers, {Resumed} resumed copies",
                jobs.Count, groups.Length, join.Chunks.Count(c => c.CopyFromMs.HasValue));
            async Task Encode(IGrouping<int, int> group)
            {
                try
                {
                    var worker = group.Key == 0 ? process : ((IProjectMediaWorkerFactory)process).CreateWorker();
                    foreach (var i in group)
                    {
                        stop.Token.ThrowIfCancellationRequested();
                        if (jobs[i].Native is { } native)
                        {
                            var accepted = false;
                            try
                            {
                                await worker.RunAsync(native, jobs[i].Inputs, outputs[i], stop.Token);
                                outputs[i].Flush(true);
                                await using var spool = directory.ReadSame(names[i], outputs[i]);
                                accepted = await ProjectMediaJob.CheckNativeAacAsync(worker, spool, join.Chunks[i], stop.Token);
                            }
                            catch (InvalidDataException ex) when (
                                ex.Message.Contains("Unknown encoder 'aac_at'", StringComparison.OrdinalIgnoreCase)
                                || ex.Message.Contains("AudioToolbox init error", StringComparison.OrdinalIgnoreCase)
                                || ex.Message.Contains("Error while opening encoder", StringComparison.OrdinalIgnoreCase))
                            {
                                Log.Debug(ex, "AudioToolbox unavailable for range {Range}", i);
                            }
                            catch (InvalidDataException ex)
                            {
                                // FFmpeg also prefixes real disk failures with
                                // the encoder name. Only retry known init errors.
                                throw new IOException("Native AAC export or verification failed.", ex);
                            }
                            if (accepted)
                            {
                                Log.Information("AudioToolbox AAC timing, packets and full decode verified for range {Range}", i);
                                continue;
                            }
                            stop.Token.ThrowIfCancellationRequested();
                            Log.Information("Retrying range {Range} with software AAC", i);
                            // Only reset this job's private output, never a source.
                            outputs[i].SetLength(0);
                            outputs[i].Position = 0;
                        }
                        await worker.RunAsync(jobs[i].Job, jobs[i].Inputs, outputs[i], stop.Token);
                        outputs[i].Flush(true);
                    }
                }
                catch { stop.Cancel(); throw; }
            }
            await CompleteMediaJobsAsync(groups.Select(Encode));
            ct.ThrowIfCancellationRequested();
            report(1);
        }
        finally
        {
            foreach (var file in extra) file.Dispose();
            foreach (var file in outputs) file.Dispose();
        }
    }

    private sealed class ResumeProgress(IProgress<double> target, double start) : IRecordingExportProgress
    {
        public void ReportPhase(RecordingExportPhase phase) => ProjectFfmpegExporter.ReportPhase(target, phase);
        public void Report(double value) => target.Report(start + (1 - start) * value);
    }
}
