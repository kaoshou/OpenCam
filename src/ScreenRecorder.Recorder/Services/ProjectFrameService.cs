// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Infrastructure.IPC;
using ScreenRecorder.Media.Projects;
using ScreenRecorder.Infrastructure.Projects;
using System.Text.Json;
using Serilog;
using ScreenRecorder.Infrastructure.Recovery;

namespace ScreenRecorder.Recorder.Services;

/// <summary>One still decoder, bounded memory, latest-position wins. Caller serializes queries with capture start.</summary>
public sealed class ProjectFrameService(ProjectRecordingCoordinator coordinator, IProjectMediaProcess process) : IAsyncDisposable
{
    private (Guid Project, long Revision, long Ticks, Guid Thumbnail, ProjectPreviewQuality Quality, bool Scrubbing) _key;
    private readonly ProjectScrubFrames _scrub = new();
    private readonly Dictionary<Guid, PreviewSourceStamp> _verified = new();
    private PreviewSourceStamp? _submittedStamp;
    private Task<ProjectFrameReply>? _running;
    private CancellationTokenSource? _cancel;
    private bool _superseded;
    private ProjectFrameCache? _cache;
    private ProjectStillIndex? _index, _hiddenIndex;
    private bool _resetPending;

    public async Task<ProjectFrameReply> QueryAsync(Guid projectId, long revision, long ticks, Guid thumbnailClipId = default,
        ProjectPreviewQuality quality = ProjectPreviewQuality.P720, bool scrubbing = false)
    {
        if (coordinator.Current?.ProjectId != projectId || coordinator.Current.Revision != revision ||
            coordinator.Mode is not (ProjectMode.Ready or ProjectMode.Paused))
            throw new InvalidOperationException("Preview snapshot is no longer current.");
        var snapshot = coordinator.Current;
        // A different immutable snapshot can reuse a revision after reopening a
        // project. Never carry a plan, completed result or verified source across it.
        if (!ReferenceEquals(snapshot, _index?.Snapshot))
        {
            _index = new ProjectStillIndex(snapshot);
            _hiddenIndex = null;
            _superseded = true;
            _resetPending = true;
            _cancel?.Cancel();
        }
        var selection = _index.Select(ticks, thumbnailClipId);
        var (plan, index, frame) = selection;
        var part = plan.Clips[index];
        var pointerRequired = part.Source.Pointer is not null && plan.PointerSettings.Style != ProjectPointerStyle.Hidden;
        var basePlan = pointerRequired ? (_hiddenIndex ??= new ProjectStillIndex(snapshot with {
            PointerSettings = snapshot.PointerSettings with { Style = ProjectPointerStyle.Hidden }
        })).Select(ticks, thumbnailClipId).Plan : plan;
        var position = new ProjectPosition(_index.LogicalId(part.Clip.Id), part.Source.Id, part.Clip.InPts);
        var drag = scrubbing && thumbnailClipId == Guid.Empty && quality == ProjectPreviewQuality.P360 && !pointerRequired;
        var key = (projectId, revision, ticks, thumbnailClipId, quality, drag);
        var size = ProjectPreviewFormat.Resolve(snapshot.Canvas, quality);
        var width = thumbnailClipId == Guid.Empty ? size.Width : ProjectFrameReply.Width;
        var height = thumbnailClipId == Guid.Empty ? size.Height : ProjectFrameReply.Height;
        var byteCount = width * height * 4;
        ProjectFrameReply Pixels(byte[] rgba, bool unavailable = false) => new(revision, ticks, position.ClipId, rgba)
            { PixelWidth = width, PixelHeight = height, PointerUnavailable = unavailable };
        ProjectFrameReply Unavailable() => new(revision, ticks, position.ClipId, null,
            "Preview could not be decoded. Original media is unchanged.");
        if (_running is { IsCompleted: false })
        {
            if (_key != key) { _superseded = true; _cancel!.Cancel(); }
            return new(revision, ticks, position.ClipId, null);
        }
        // A previous worker can still hold the scrub cache while cancellation
        // drains. Never wait for it on the polling path or clear it underneath it.
        if (_resetPending) ResetDerivedMedia();
        // Open through the project policy even for a RAM hit. A pathname and mtime
        // alone cannot distinguish a file replaced while editing.
        ProjectMediaLease lease;
        try { lease = await coordinator.OpenMediaSourceAsync(projectId, revision, part.Clip.Id, default); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _verified.Remove(part.Source.Id);
            _scrub.Clear();
            _superseded = true;
            return Unavailable();
        }
        var stamp = PreviewSourceStamp.Read(lease.Stream);
        var verifiedSource = stamp.HasValue && _verified.TryGetValue(part.Source.Id, out var previous) && previous == stamp;
        if (!verifiedSource && _verified.Remove(part.Source.Id)) _scrub.Clear();
        if (_running is not null)
        {
            if (_key == key && !_superseded && _submittedStamp == stamp)
            {
                using var validationLease = lease;
                // A completed task is also a cache hit. Never let retained RGBA
                // conceal a pointer sidecar that changed after the previous query.
                var unavailable = false;
                if (pointerRequired)
                {
                    try
                    {
                        using var validationDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                        using var verified = await coordinator.OpenPointerCursorAsync(projectId, revision,
                            part.Source.Id, validationDeadline.Token);
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { unavailable = true; }
                }
                var result = await _running;
                if (result.PointerUnavailable == unavailable || result.Error != null)
                {
                    // With no stable stamp only deliver this result once.
                    if (!stamp.HasValue) _superseded = true;
                    return result;
                }
                _superseded = true;
                return new(revision, ticks, position.ClipId, null);
            }
            await _running;
            _cancel!.Dispose();
            _cancel = null;
            _running = null;
        }
        if (drag && verifiedSource && _scrub.Find(stamp!.Value, part.Clip.Id, frame) is { } hit)
        {
            lease.Dispose();
            return Pixels(hit);
        }
        _submittedStamp = stamp;
        try { if (!drag || stamp is null) _cache ??= await coordinator.OpenFrameCacheAsync(projectId, default); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Log.Debug(ex, "Frame cache unavailable; decoding without cache"); }
        _key = key;
        _superseded = false;
        _cancel = new(TimeSpan.FromSeconds(15));
        var token = _cancel.Token;
        _running = Task.Run(async () =>
        {
            using (lease)
            {
                try
                {
                    if (lease.Stream.Length != lease.Source.FileSize ||
                        (!verifiedSource && !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(lease.Stream, token)),
                            lease.Source.Sha256, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("Original source fingerprint changed.");
                    lease.Stream.Position = 0;
                    if (stamp is { } identity)
                    {
                        if (PreviewSourceStamp.Read(lease.Stream) != identity)
                            throw new InvalidDataException("Source changed during verification.");
                        if (_verified.Count >= 8 && !verifiedSource) _verified.Clear();
                        _verified[part.Source.Id] = identity;
                        if (drag)
                            return Pixels(await _scrub.DecodeAsync(process, lease.Stream, identity,
                                selection, width, height, token));
                    }
                    // Full ownership/fingerprint/seal verification precedes both
                    // decoding and disk cache lookup, including corrupt late records.
                    PointerTrackCursor? cursor = null;
                    var pointerUnavailable = false;
                    try
                    {
                        if (pointerRequired) cursor = await coordinator.OpenPointerCursorAsync(projectId, revision, part.Source.Id, token);
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        pointerUnavailable = true;
                        Log.Warning("Pointer still-preview data unavailable; retaining original video preview.");
                    }
                    using var verifiedPointer = cursor;
                    using var pointer = new ProjectPointerCompositor(plan, (source, _) =>
                        source.Id == part.Source.Id && verifiedPointer is not null
                            ? Task.FromResult(verifiedPointer)
                            : Task.FromException<PointerTrackCursor>(new InvalidDataException("Unexpected pointer source for still frame.")));
                    // No revision/name in key: renaming can reuse identical pixels.
                    // Source fingerprint is rechecked above; cache never bypasses source validation.
                    var cacheKey = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {
                        Algorithm = 5, pointerUnavailable, lease.Source.Sha256, lease.Source.Timing, plan.Canvas, frame,
                        plan.PointerSettings, lease.Source.Pointer,
                        SourceWidth = lease.Source.Width, SourceHeight = lease.Source.Height,
                        part.Clip.InPts, part.Clip.OutPts, part.Clip.Crop, part.Clip.Scale,
                        part.Clip.PositionX, part.Clip.PositionY,
                        StartNumerator = part.ExactStart.Numerator.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        StartDenominator = part.ExactStart.Denominator.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        part.StartFrame,
                        Width = width, Height = height
                    })));
                    if (_cache is not null)
                    {
                        try {
                            var cached = await _cache.ReadAsync(cacheKey, byteCount, token);
                            if (cached is not null) return Pixels(cached, pointerUnavailable);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        { Log.Debug(ex, "Frame cache miss; rebuilding derived image"); }
                    }
                    var job = ProjectMediaJob.PreviewStill(basePlan, index, frame,
                        width, height);
                    var result = await process.RunAsync(job, [lease.Stream], null, token);
                    if (result.Output.Length != byteCount) throw new InvalidDataException("Invalid frame size.");
                    if (!pointerUnavailable)
                        await pointer.ApplyAsync(result.Output, part.StartFrame + frame, width, height, preview: true, ct: token);
                    if (_cache is not null)
                        try { await _cache.PutAsync(cacheKey, result.Output, token); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        { Log.Debug(ex, "Frame cache write skipped; source and preview are retained"); }
                    return Pixels(result.Output, pointerUnavailable);
                }
                catch (Exception) { return Unavailable(); }
            }
        });
        return new(revision, ticks, position.ClipId, null);
    }

    public async Task SuspendAsync()
    {
        _cancel?.Cancel();
        if (_running is not null) await _running;
        _cancel?.Dispose();
        _cancel = null;
        _running = null;
        _index = _hiddenIndex = null;
        ResetDerivedMedia();
    }

    private void ResetDerivedMedia()
    {
        _resetPending = false;
        _cache?.Dispose(); _cache = null;
        _verified.Clear();
        _scrub.Clear();
        _submittedStamp = null;
    }
    public async ValueTask DisposeAsync() => await SuspendAsync();
}
