// SPDX-License-Identifier: AGPL-3.0-or-later
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Infrastructure.Projects;
using ScreenRecorder.Media.Projects;
using Serilog;

namespace ScreenRecorder.Recorder.Services;

public sealed partial class ProjectFfmpegExporter
{
    private readonly record struct Inspection(string Hash, long Size, long? Start, long? End);
    private readonly Dictionary<Inspection, ProjectSourceEvidence> _inspections = new();
    private CancellationTokenSource? _warming;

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
        ProjectRenderPlan plan, List<FileStream> sources, bool trimmed, CancellationToken ct)
    {
        var ordered = new ProjectSourceEvidence[sources.Count];
        // Equal contents may appear in any order, including repeated windows.
        // Share only the probe, never the seek offsets used for rendering.
        var groups = plan.Clips.Select((clip, i) => (clip, i))
            .GroupBy(p => (p.clip.Source.Sha256, p.clip.Source.FileSize)).ToArray();
        var workers = new List<IProjectStreamingMediaProcess> { streaming };
        int limit = Math.Min(groups.Length, Math.Clamp(Environment.ProcessorCount / 2, 1, 3));
        if (process is IProjectMediaWorkerFactory factory)
            while (workers.Count < limit && factory.CreateWorker() is IProjectStreamingMediaProcess worker
                && !workers.Any(w => ReferenceEquals(w, worker)))
                workers.Add(worker);

        // Only distinct, validated inputs may be inspected concurrently. Drain
        // active reads before the caller closes any handles or switches strategy.
        int next = -1;
        ProjectRemuxIncompatibleException? incompatible = null;
        async Task Inspect(IProjectStreamingMediaProcess reader)
        {
            try
            {
                while (Volatile.Read(ref incompatible) is null)
                {
                    ct.ThrowIfCancellationRequested();
                    int job = Interlocked.Increment(ref next);
                    if (job >= groups.Length) break;
                    var group = groups[job];
                    var first = group.First();
                    var windows = trimmed ? group.Select(p => ProjectSmartRender.Window(plan, p.clip)).ToArray() : [];
                    var results = await InspectSourceAsync(reader, sources[first.i], first.clip.Source,
                        windows.Select(w => w.Range).ToArray(), ct);
                    int index = 0;
                    foreach (var (_, i) in group)
                    {
                        ordered[i] = trimmed ? ProjectSmartRender.PlaceOnTimeline(results[index], windows[index].RepeatMs) : results[0];
                        index++;
                    }
                }
            }
            catch (ProjectRemuxIncompatibleException ex)
            {
                // Concurrent I/O failures must take precedence over fallback.
                Interlocked.CompareExchange(ref incompatible, ex, null);
            }
            catch
            {
                Interlocked.Exchange(ref next, groups.Length);
                throw;
            }
        }
        await Task.WhenAll(workers.Select(Inspect));
        ct.ThrowIfCancellationRequested();
        if (incompatible is not null) throw incompatible;
        return ordered.ToList();
    }

    internal void CancelInspection()
    {
        var pending = Interlocked.Exchange(ref _warming, null);
        if (pending is null) return;
        pending.Cancel();
        pending.Dispose();
    }

    internal Task InspectWhilePausedAsync(IProjectHandle owner, ProjectSource source)
    {
        CancelInspection();
        if (process is not IProjectMediaWorkerFactory factory) return Task.CompletedTask;
        _warming = new CancellationTokenSource();
        var token = _warming.Token;
        return InspectAsync();

        async Task InspectAsync()
        {
            try
            {
                lock (_inspections)
                    if (_inspections.ContainsKey(new(source.Sha256, source.FileSize, null, null))) return;
                // Bind under project ownership. No project access after the first await.
                using var file = ProjectPathPolicy.OpenSource(owner, source.RelativePath);
                await Task.Delay(500, token).ConfigureAwait(false);
                if (factory.CreateWorker() is not IProjectStreamingMediaProcess worker) return;
                await ValidateSource(file, source, token);
                await InspectSourceAsync(worker, file, source, [], token);
                Log.Debug("Paused segment inspection completed");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Log.Debug(ex, "Optional paused segment inspection skipped. Export will inspect the source.");
            }
        }
    }
}
