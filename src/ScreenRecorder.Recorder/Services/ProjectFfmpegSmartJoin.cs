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
    // Part 2i copies clip i. Part 2i+1 bridges clips i and i+1. Alternate
    // bridge pairs so two concurrent jobs never seek on the same input.
    internal static IEnumerable<int[]> AacBatches(int copies, int workers)
    {
        if (copies == 0) yield break;
        if (workers == 1)
        {
            for (var part = 0; part < 2 * copies - 1; part++) yield return [part];
            yield break;
        }
        foreach (var batch in Enumerable.Range(0, copies).Select(i => 2 * i).Chunk(workers))
            yield return batch;
        for (var parity = 0; parity < 2; parity++)
            foreach (var batch in Enumerable.Range(0, copies - 1).Where(i => i % 2 == parity)
                .Select(i => 2 * i + 1).Chunk(workers))
                yield return batch;
    }

    private async Task<bool> TrySmartJoinAsync(IProjectHandle owner, ProjectRenderPlan plan, ProjectSmartJoin join,
        BoundDirectory directory, string temporary, Func<string, FileStream> create, HashSet<string> owned,
        IProgress<double> progress, IProjectStreamingMediaProcess streaming, List<FileStream> sources,
        List<ProjectSourceEvidence> evidence, CancellationToken ct, List<FileStream>? videoSources = null,
        ProjectSourceVerification? verification = null)
    {
        // Video may have extra bridge files. Audio still uses the original edit
        // list, with a single continuous sample grid across each video splice.
        videoSources ??= sources;
        var total = videoSources.Sum(s => s.Length);
        var limit = checked(2 * total + plan.AudioSampleCount + 32L * 1024 * 1024);
        if (new DriveInfo(directory.CurrentPath).AvailableFreeSpace < checked(2 * limit)) return false;

        var files = new List<string>();
        // Bind each finished batch immediately, but always mux in timeline order.
        var audioParts = new SortedDictionary<int, FileStream>();
        var finished = false;
        async Task Manifest(string name, string text)
        {
            await using var file = create(name);
            files.Add(name);
            await file.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
            file.Flush(true);
        }
        try
        {
            Log.Information("Smart join candidate: {Clips} clips, {Copied} of {Total} AAC samples on original grid",
                sources.Count, join.CopiedSamples, plan.AudioSampleCount);
            if (join.IsOffsetAac)
                Log.Information("Parallel software AAC for verified 21 ms recording offset; ranges={Count}", join.Chunks.Count);
            if (join.LeadingSamples > 0)
                Log.Information("AAC alignment: {Leading} leading samples, MP4 skip {Skip}",
                    join.LeadingSamples, join.SkipSamples);
            ReportPhase(progress, RecordingExportPhase.Copying);
            var copyEnd = join.HasTail ? .08 : .45;
            var workers = new List<IProjectMediaProcess> { process };
            var limitWorkers = Math.Min(join.Copies, Math.Min(4, Environment.ProcessorCount / 2));
            if (process is IProjectMediaWorkerFactory pool && join.Copies >= 3 &&
                sources.Distinct(ReferenceEqualityComparer.Instance).Count() == sources.Count)
            {
                while (workers.Count < limitWorkers)
                {
                    var next = pool.CreateWorker();
                    if (workers.Contains(next, ReferenceEqualityComparer.Instance)) break;
                    workers.Add(next);
                }
            }
            var fractions = new double[join.Copies];
            string PartName(int part) => $"{temporary}.aac{part}";
            async Task WritePart(int part, IProjectMediaProcess worker, FileStream destination)
            {
                ct.ThrowIfCancellationRequested();
                var i = part / 2;
                var clip = plan.Clips[i];
                if (part % 2 == 0)
                {
                    var packets = join.CopyPackets(plan, i);
                    var report = new ExportFractionProgress(p =>
                    {
                        lock (fractions)
                        {
                            fractions[i] = Math.Clamp(p, fractions[i], 1);
                            progress.Report(copyEnd * (fractions.Sum() / fractions.Length));
                        }
                    });
                    var startMs = Math.Max(0, clip.Clip.InPts - 21 * join.Priming);
                    await worker.RunAsync(ProjectMediaJob.CopyAacPart(packets, sources[i].Length, startMs)
                        .WithProgress(report, totalAudioSamples: packets * 1024), [sources[i]], destination, ct);
                    report.Report(1);
                }
                else
                {
                    await worker.RunAsync(ProjectMediaJob.EncodeAacBridge(
                        checked(clip.Clip.InPts * 48 + (clip.EndAudioSample - clip.StartAudioSample)),
                        checked(plan.Clips[i + 1].Clip.InPts * 48)), [sources[i], sources[i + 1]], destination, ct);
                }
                destination.Flush(true);
            }
            foreach (var batch in AacBatches(join.Copies, workers.Count))
            {
                ct.ThrowIfCancellationRequested();
                var destinations = new List<FileStream>(batch.Length);
                try
                {
                    foreach (var part in batch)
                    {
                        var name = PartName(part);
                        destinations.Add(create(name));
                        files.Add(name);
                    }
                    await ProjectMediaJob.CompleteAllAsync(batch.Select((part, slot) =>
                        WritePart(part, workers[slot], destinations[slot])));
                }
                finally { foreach (var file in destinations) file.Dispose(); }
                foreach (var part in batch)
                    audioParts.Add(part, directory.Read(PartName(part)));
            }
            if (join.HasTail)
            {
                ct.ThrowIfCancellationRequested();
                ReportPhase(progress, RecordingExportPhase.ConvertingAudio);
                var names = join.Chunks.Select((_, i) => $"{temporary}.aac{audioParts.Count + i}").ToArray();
                files.AddRange(names);
                await EncodeChunksAsync(owner, plan, join, sources, names, directory, create,
                    p => progress.Report(copyEnd + (.75 - copyEnd) * p), verification ?? new ProjectSourceVerification(), ct);
                foreach (var name in names) audioParts.Add(audioParts.Count, directory.Read(name));
            }
            ct.ThrowIfCancellationRequested();
            var videoList = temporary + ".vlist";
            var audioList = temporary + ".alist";
            await Manifest(videoList, ProjectMediaJob.CreateConcatManifest(evidence));
            var audio = new StringBuilder("ffconcat version 1.0\n");
            for (var i = 0; i < audioParts.Count; i++)
                audio.Append($"file 'fd:'\noption fd {videoSources.Count + 4 + i}\n");
            await Manifest(audioList, audio.ToString());
            async Task Package(bool retry)
            {
                ct.ThrowIfCancellationRequested();
                ReportPhase(progress, RecordingExportPhase.Packaging);
                await using (var video = directory.Read(videoList))
                await using (var sound = directory.Read(audioList))
                await using (var output = create(temporary))
                {
                    var start = join.HasTail ? .75 : copyEnd;
                    var report = new ExportFractionProgress(p => { if (!retry) progress.Report(start + (.89 - start) * p); });
                    await process.RunAsync(ProjectMediaJob.MuxSmartJoin(plan, join, limit, videoSources.Count)
                        .WithProgress(report, totalFrames: evidence.Sum(s => s.Video.PacketCount)),
                        [video, ..videoSources, sound, ..audioParts.Values], output, ct);
                    ct.ThrowIfCancellationRequested();
                    output.Flush(true);
                }
                progress.Report(.9);
                ct.ThrowIfCancellationRequested();
            }

            async Task Verify()
            {
                ReportPhase(progress, RecordingExportPhase.Verifying);
                await using (var output = directory.Read(temporary))
                {
                    Task VerifyPackets(Func<FileStream>? second = null, IProjectStreamingMediaProcess? audioScan = null) => ProjectRemuxVerifier.VerifyAsync(process, streaming, output, evidence, true, ct,
                        normalizedAudioSamples: plan.AudioSampleCount, join: join, openCheckpointReader: second, audioScan: audioScan);
                    if (Environment.ProcessorCount >= 4 && process is IProjectMediaWorkerFactory factory
                        && factory.CreateWorker() is { } audioWorker && !ReferenceEquals(process, audioWorker))
                    {
                        // Compare splice audio while scanning packets. Neither reader
                        // may change the other's seek position or outlive the output.
                        var openReader = directory.BindReaders(temporary, output);
                        await using var audioOutput = openReader();
                        var distribute = join.IsOffsetAac && join.CopiedSamples > 0 &&
                            verification?.SlowReads != true && CanDistributeChecks(join.TotalSamples);
                        Log.Debug("MP4 checks: distributed={Distributed}, slow source={Slow}", distribute, verification?.SlowReads);
                        var scan = distribute ? factory.CreateWorker() as IProjectStreamingMediaProcess : null;
                        if (ReferenceEquals(scan, process) || ReferenceEquals(scan, audioWorker)) scan = null;
                        async Task DecodeCopies()
                        {
                            if (!join.IsOffsetAac || join.CopiedSamples == 0) return;
                            await using var track = openReader();
                            var decoder = factory.CreateWorker();
                            if (ReferenceEquals(decoder, process) || ReferenceEquals(decoder, audioWorker) ||
                                ReferenceEquals(decoder, scan))
                                throw new ProjectRemuxIncompatibleException("No independent AAC verifier available.");
                            if (distribute && factory.CreateWorker() is { } second &&
                                !ReferenceEquals(second, decoder) && !ReferenceEquals(second, audioWorker) &&
                                !ReferenceEquals(second, process) && !ReferenceEquals(second, scan))
                            {
                                await using var tail = openReader();
                                await ProjectMediaJob.CompleteAllAsync([
                                    ProjectMediaJob.VerifyAacHalfAsync(decoder, track, join, false, ct),
                                    ProjectMediaJob.VerifyAacHalfAsync(second, tail, join, true, ct)]);
                            }
                            else await ProjectMediaJob.VerifyCopiedAacAsync(decoder, track, join, ct);
                        }
                        await ProjectMediaJob.CompleteAllAsync([VerifyPackets(openReader, scan),
                            ProjectSmartJoinCheck.VerifyAsync(audioWorker, plan, join, sources, audioOutput, ct,
                                openReader), DecodeCopies()]);
                    }
                    else
                    {
                        await VerifyPackets();
                        await ProjectMediaJob.VerifyCopiedAacAsync(process, output, join, ct);
                        await ProjectSmartJoinCheck.VerifyAsync(process, plan, join, sources, output, ct);
                    }
                }
                ct.ThrowIfCancellationRequested();
            }

            await Package(false);
            try { await Verify(); }
            catch (InvalidDataException ex) when (join.IsOffsetAac && join.CopiedSamples > 0 &&
                ex.Message.Contains("contradictionary STSC and STCO", StringComparison.Ordinal))
            {
                // An inconsistent MP4 chunk index must never be published. Rebuild
                // only the private container once, using the still-bound inputs.
                // Run every check again. A persistent fault takes the normal path.
                ct.ThrowIfCancellationRequested();
                Log.Warning("MP4 verifier reported conflicting chunk tables. Repackaging and repeating all checks.");
                directory.DeleteOwnedFile(temporary);
                owned.Remove(temporary);
                await Package(true);
                await Verify();
            }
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
            foreach (var stream in audioParts.Values) stream.Dispose();
            if (!finished) files.Add(temporary);
            foreach (var name in files.Where(owned.Contains))
            {
                directory.DeleteOwnedFile(name);
                owned.Remove(name);
            }
        }
    }

    private async Task EncodeChunksAsync(IProjectHandle owner, ProjectRenderPlan plan, ProjectSmartJoin join,
        List<FileStream> sources, string[] names, BoundDirectory directory, Func<string, FileStream> create, Action<double> report,
        ProjectSourceVerification verification, CancellationToken ct)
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
            // Avoid serializing a long packet copy ahead of a full encode range.
            // Give all copies one extra lane on capable systems, never one per clip.
            bool separate = join.IsOffsetAac && join.CopiedSamples >= 60L * 48000 &&
                !verification.SlowReads && CanDistributeChecks(join.TotalSamples) &&
                process is IProjectMediaWorkerFactory;
            int Lane(int i) => separate && join.Chunks[i].CopyFromMs.HasValue ? -1 : join.Chunks[i].Worker;
            // Set up all ownership before starting workers. Duplicating a file
            // descriptor can share its seek offset, so reopen and authenticate overlaps.
            for (int i = 0; i < names.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var chunk = join.Chunks[i];
                var inputs = new List<FileStream>();
                for (var j = chunk.First; j <= chunk.Last; j++)
                {
                    if (handles.TryGetValue((Lane(i), j), out var previous))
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
                        // The same export already verified each original by SHA-256.
                        // Reuse that proof only for an identical handle stamp and
                        // expected hash. Unstamped or changed files require a full read.
                        try { await verification.VerifyAsync(file, source, ct); }
                        catch (InvalidDataException ex)
                        {
                            // A changed source is never a codec fallback.
                            throw new IOException("Original source changed while preparing parallel audio.", ex);
                        }
                        inputs.Add(file);
                    }
                    handles[(Lane(i), j)] = inputs[^1];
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
                    ? ProjectMediaJob.CopyAacPart(chunk.CopyUnits, inputs[0].Length, startMs, exactClock: join.IsOffsetAac)
                    : ProjectMediaJob.EncodeAacChunk(plan, chunk, optimizeLongRanges: join.IsOffsetAac || OperatingSystem.IsWindows(),
                        join: join);
                // Keep the same encoder and delay across every offset-clock range.
                var native = !join.IsOffsetAac && process is IProjectMediaWorkerFactory { CanTryAudioToolbox: true }
                    && ProjectMediaJob.CanEncodeNativeAac(plan, chunk)
                    ? ProjectMediaJob.EncodeAacChunk(plan, chunk, audioToolbox: true) : null;
                long samples = chunk.ReadEnd - chunk.ReadStart;
                jobs.Add((job.WithProgress(update, totalAudioSamples: samples),
                    native?.WithProgress(update, totalAudioSamples: samples), inputs));
            }
            var groups = Enumerable.Range(0, jobs.Count).GroupBy(Lane).ToArray();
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
                                await using var spool = directory.ReadIdleSpool(names[i], outputs[i]);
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
                        if (join.IsOffsetAac)
                        {
                            await using var spool = directory.ReadIdleSpool(names[i], outputs[i]);
                            if (!await ProjectMediaJob.CheckOffsetAacAsync(worker, spool, join.Chunks[i], stop.Token))
                                throw new ProjectRemuxIncompatibleException($"Unexpected AAC duration or delay in range {i}.");
                        }
                    }
                }
                catch { stop.Cancel(); throw; }
            }
            await ProjectMediaJob.CompleteAllAsync(groups.Select(Encode));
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
