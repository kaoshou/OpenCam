// SPDX-License-Identifier: AGPL-3.0-or-later
using ScreenRecorder.Infrastructure.IPC;
using ScreenRecorder.Core.Projects;

namespace ScreenRecorder.UI.Projects;

public sealed partial class ProjectWorkspaceViewModel
{
    private int _pollingPreview;
    private bool _previewPointerUnavailable;
    private long? _failedPreviewTicks;
    private long _previewEpoch, _scrubSequence;
    // The frame service starts a decode and returns null pixels. Only a
    // second query with that same key can collect the completed picture.
    // Keep one decode in flight. PlayheadTicks is the latest queued target.
    private long? _scrubDecodeTicks;
    private bool _previewNeedsRefresh;
    private bool _scrubbing, _resumeAfterScrub;
    private Task<bool>? _scrubStop;
    private long _scrubPlaybackIntent;
    private ProjectPreviewQuality? _frameQuality;
    private long _lastPreviewRequest;
    internal bool CanLoadDerivedMedia => !_scrubbing && !IsPlayingPreview && _pollingPreview == 0 &&
        (_failedPreviewTicks == PlayheadTicks || (!_previewNeedsRefresh && PreviewFrame?.TimelineTicks == PlayheadTicks)) &&
        Environment.TickCount64 - _lastPreviewRequest >= 250;
    internal bool IncludeOffscreenMedia => Environment.TickCount64 - _lastPreviewRequest >= 3000;
    public bool IsScrubbingPreview => _scrubbing;

    public void BeginPreviewScrub()
    {
        if (_scrubbing || !CanEditTimeline) return;
        _scrubbing = true;
        _scrubDecodeTicks = null;
        ++_previewEpoch;
        ++_scrubSequence;
        _resumeAfterScrub = IsPlayingPreview;
        _scrubStop = IsPlayingPreview ? StopPreviewAsync() : Task.FromResult(true);
        _scrubPlaybackIntent = _playbackIntent;
    }

    public async Task EndPreviewScrubAsync()
    {
        if (!_scrubbing) return;
        var sequence = _scrubSequence;
        var stopped = await (_scrubStop ?? Task.FromResult(true));
        if (sequence != _scrubSequence || !_scrubbing) return;
        _scrubbing = false;
        _scrubDecodeTicks = null;
        ++_previewEpoch;
        _previewNeedsRefresh = true;
        var resume = stopped && _resumeAfterScrub && _playbackIntent == _scrubPlaybackIntent && CanEditTimeline;
        _resumeAfterScrub = false;
        _scrubStop = null;
        _failedPreviewTicks = null;
        if (PlayheadTicks >= DurationTicks) { ClearPreview(); return; }
        if (resume) await StartPreviewAsync(PlayheadTicks, ++_playbackIntent);
        else RequestPreviewRefresh();
        OnPropertyChanged(nameof(PreviewStatus));
    }
    public ProjectFrameReply? PreviewFrame { get; private set; }
    public string PreviewStatus => _previewPointerUnavailable ? Strings["ProjectPointerPreviewUnavailable"] :
        IsChangingPreviewQuality ? Strings["PreviewChangingQuality"] : IsPlayingPreview ? Strings[_rangePlayback is null?"ProjectPreviewPlaying":"EditorRangePlaying"] : DurationTicks == 0 ? Strings["ProjectFrameEmpty"] : Strings[_failedPreviewTicks == PlayheadTicks
        ? "ProjectFrameUnavailable" : PreviewFrame is null || _previewNeedsRefresh ? "ProjectFrameLoading" : "ProjectStillPreview"];

    private void ClearPreview(bool keepFrame = false)
    {
        ++_previewEpoch;
        ++_scrubSequence;
        _scrubbing = false;
        _scrubDecodeTicks = null;
        _resumeAfterScrub = false;
        _previewNeedsRefresh = keepFrame;
        if (!keepFrame) PreviewFrame = null;
        _previewPointerUnavailable = false;
        _failedPreviewTicks = null;
        if (!keepFrame) OnPropertyChanged(nameof(PreviewFrame));
        OnPropertyChanged(nameof(PreviewResolutionText));
        OnPropertyChanged(nameof(PreviewStatus));
    }

    public async Task PollPreviewAsync()
    {
        if (IsPlayingPreview)
        {
            if (!_scrubbing) await PollPlaybackAsync();
            return;
        }
        if (!CanEdit || State.ProjectId is null || DurationTicks == 0 ||
            (!_previewNeedsRefresh && PreviewFrame?.TimelineTicks == PlayheadTicks &&
             _frameQuality == (_scrubbing ? ProjectPreviewQuality.P360 : PreviewQuality)) || _failedPreviewTicks == PlayheadTicks ||
            Interlocked.CompareExchange(ref _pollingPreview, 1, 0) != 0) return;
        var state = State;
        _lastPreviewRequest = Environment.TickCount64;
        var ticks = _scrubDecodeTicks ?? PlayheadTicks;
        _scrubDecodeTicks = null;
        var qualityRequest = _qualityRequest;
        var epoch = _previewEpoch;
        var intent = _playbackIntent;
        var quality = _scrubbing ? ProjectPreviewQuality.P360 : PreviewQuality;
        try
        {
            // Timeline end has no frame. Do not display a source frame outside the retained interval.
            if (ticks >= DurationTicks) { _failedPreviewTicks = ticks; return; }
            var reply = await client.SendAsync("GetProjectFrame", new() { ProjectId = state.ProjectId,
                ExpectedRevision = state.Revision, TimelineTicks = ticks, PreviewQuality = quality, Scrubbing = _scrubbing });
            if (!CanEdit || State.ProjectId != state.ProjectId || State.Revision != state.Revision ||
                State.ServerInstanceId != state.ServerInstanceId || (PlayheadTicks != ticks && !_scrubbing) ||
                qualityRequest != _qualityRequest || epoch != _previewEpoch || intent != _playbackIntent || IsPlayingPreview) return;
            if (!reply.Success || reply.Unconfirmed)
            {
                _failedPreviewTicks = ticks;
                Error = reply.Error;
                StatusUnconfirmed = reply.Unconfirmed;
                NotifyState();
                return;
            }
            var frame = reply.Frame;
            if (reply.State.ProjectId != state.ProjectId || reply.State.Revision != state.Revision ||
                reply.State.ServerInstanceId != state.ServerInstanceId || frame is null ||
                frame.Revision != state.Revision || frame.TimelineTicks != ticks ||
                !TimelineClips.Any(c => c.ClipId == frame.ClipId && ticks >= c.StartTicks && ticks < c.EndTicks)) return;
            if (frame.Error is not null || (frame.Rgba is not null && !frame.HasValidPixels))
            { _failedPreviewTicks = ticks; return; }
            // Do not present a late picture from the previous clip. Within
            // a clip, publish intermediate pictures even while moving.
            if (_scrubbing && ticks != PlayheadTicks && !TimelineClips.Any(c =>
                c.ClipId == frame.ClipId && PlayheadTicks >= c.StartTicks && PlayheadTicks < c.EndTicks))
                return;
            if (frame.Rgba is null)
            {
                if (_scrubbing) _scrubDecodeTicks = ticks;
                return;
            }
            PreviewFrame = frame;
            _frameQuality = quality;
            _previewNeedsRefresh = false;
            _previewPointerUnavailable = frame.PointerUnavailable;
            OnPropertyChanged(nameof(PreviewFrame));
            OnPropertyChanged(nameof(PreviewResolutionText));
            if (_scrubbing && ticks != PlayheadTicks) RequestPreviewRefresh();
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Editor still preview failed");
            if (State.ProjectId == state.ProjectId && State.Revision == state.Revision &&
                State.ServerInstanceId == state.ServerInstanceId && PlayheadTicks == ticks &&
                epoch == _previewEpoch && intent == _playbackIntent) _failedPreviewTicks = ticks;
        }
        finally
        {
            OnPropertyChanged(nameof(PreviewStatus));
            PreviewSlotReleased();
        }
    }
}
