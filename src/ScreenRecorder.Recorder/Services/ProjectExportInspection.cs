// SPDX-License-Identifier: AGPL-3.0-or-later
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Infrastructure.Recovery;
using ScreenRecorder.Media.Projects;

namespace ScreenRecorder.Recorder.Services;

public sealed partial class ProjectFfmpegExporter
{
    private readonly record struct Inspection(string Hash, long Size, long? Start, long? End);
    private readonly Dictionary<Inspection, ProjectSourceEvidence> _inspections = new();

    // Called only after validating a bound handle against the durable SHA-256.
    // Cache only packet summaries for this exporter, never paths or open files.
    private async Task<ProjectSourceEvidence[]> InspectSourceAsync(IProjectStreamingMediaProcess streaming,
        FileStream file, ProjectSource source, IReadOnlyList<ProjectClip> ranges, CancellationToken ct)
    {
        Inspection Key(ProjectClip? range) => new(source.Sha256, source.FileSize, range?.InPts, range?.OutPts);
        Inspection[] keys = ranges.Count == 0 ? [Key(null)] : ranges.Select(Key).ToArray();
        var known = new Dictionary<Inspection, ProjectSourceEvidence>();
        lock (_inspections)
            foreach (var key in keys)
                if (_inspections.TryGetValue(key, out var hit)) known[key] = hit;

        var missing = ranges.Where(r => !known.ContainsKey(Key(r))).DistinctBy(Key).ToArray();
        if (missing.Length > 0 || known.Count == 0)
        {
            ProjectSourceEvidence[] results = missing.Length == 0
                ? [await ProjectPacketInspector.InspectAsync(streaming, file, ct)]
                : await ProjectPacketInspector.InspectRangesAsync(streaming, file, missing, ct);
            ct.ThrowIfCancellationRequested();
            lock (_inspections)
            {
                for (var i = 0; i < results.Length; i++)
                {
                    var key = Key(missing.Length == 0 ? null : missing[i]);
                    if (_inspections.Count >= 128) _inspections.Remove(_inspections.Keys.First());
                    _inspections[key] = known[key] = results[i];
                }
            }
        }
        return keys.Select(key => known[key]).ToArray();
    }

    internal async Task<List<ProjectSourceEvidence>> InspectTimelineAsync(IProjectStreamingMediaProcess streaming,
        ProjectRenderPlan plan, List<FileStream> sources, bool trimmed, CancellationToken ct,
        ProjectSourceVerification? verification = null, PreviewSourceStamp?[]? stamps = null)
    {
        if (verification != null && (stamps?.Length != sources.Count || trimmed))
            throw new ArgumentException("Pipelined inspection requires a stamp slot per uncut source.");
        var ordered = new ProjectSourceEvidence[sources.Count];
        // Equal contents may appear in any order, including repeated windows.
        // Share only the probe, never the seek offsets used for rendering.
        var groups = plan.Clips.Select((clip, i) => (clip, i))
            .GroupBy(p => (p.clip.Source.Sha256, p.clip.Source.FileSize))
            .OrderByDescending(g => g.Key.FileSize).ToArray();
        var workers = new List<IProjectStreamingMediaProcess> { streaming };
        int limit = Math.Min(groups.Length, Environment.ProcessorCount >= 4 ? 3 : 1);
        if (process is IProjectMediaWorkerFactory factory)
            while (workers.Count < limit && factory.CreateWorker() is IProjectStreamingMediaProcess worker
                && !workers.Any(w => ReferenceEquals(w, worker)))
                workers.Add(worker);

        // Validate each distinct file before handing that reader to FFprobe.
        // Pipelining the two passes keeps the source warm without duplicating
        // handles or probing an unverified file. Always check repeated inputs.
        using var io = new SemaphoreSlim(2);
        // Only distinct, validated inputs may be inspected concurrently. Drain
        // active reads before the caller closes any handles or switches strategy.
        int next = -1;
        ProjectRemuxIncompatibleException? incompatible = null;
        async Task Inspect(IProjectStreamingMediaProcess reader)
        {
            try
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int job = Interlocked.Increment(ref next);
                    if (job >= groups.Length) break;
                    var group = groups[job];
                    if (verification is not null)
                    {
                        await io.WaitAsync(ct);
                        try
                        {
                            foreach (var (part, i) in group)
                                stamps![i] = await verification.VerifyAsync(sources[i], part.Source, ct);
                        }
                        finally { io.Release(); }
                    }
                    if (Volatile.Read(ref incompatible) != null) continue;
                    var first = group.First();
                    var windows = trimmed ? group.Select(p => ProjectSmartRender.Window(plan, p.clip)).ToArray() : [];
                    ProjectSourceEvidence[] results;
                    try
                    {
                        results = await InspectSourceAsync(reader, sources[first.i], first.clip.Source,
                            windows.Select(w => w.Range).ToArray(), ct);
                    }
                    catch (ProjectRemuxIncompatibleException ex)
                    {
                        // Keep validating unvisited inputs. An I/O failure or
                        // changed fingerprint must take priority over rendering.
                        Interlocked.CompareExchange(ref incompatible, ex, null);
                        continue;
                    }
                    int index = 0;
                    foreach (var (_, i) in group)
                    {
                        ordered[i] = trimmed ? ProjectSmartRender.PlaceOnTimeline(results[index], windows[index].RepeatMs) : results[0];
                        index++;
                    }
                }
            }
            catch
            {
                Interlocked.Exchange(ref next, groups.Length);
                throw;
            }
        }
        await ProjectMediaJob.CompleteAllAsync(workers.Select(Inspect));
        ct.ThrowIfCancellationRequested();
        if (incompatible is not null) throw incompatible;
        return ordered.ToList();
    }
}
