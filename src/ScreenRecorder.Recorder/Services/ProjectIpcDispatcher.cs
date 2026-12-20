// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Infrastructure.IPC;

namespace ScreenRecorder.Recorder.Services;

/// <summary>Called only after the existing IPC authentication/size gate.</summary>
public sealed class ProjectIpcDispatcher(ProjectRecordingCoordinator coordinator, ProjectWaveformService? waveforms = null,
    ProjectFrameService? frames = null, ProjectPreviewCoordinator? preview = null)
{
    private static readonly JsonSerializerOptions RequestJson = new() { MaxDepth = 16 };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Guid _instanceId = Guid.NewGuid();
    private readonly Dictionary<Guid, (string Fingerprint, bool Success, string? Error)> _operations = new();
    private readonly Dictionary<Guid, ProjectSubtitleTrack> _subtitleImports = new();
    public static bool IsProjectCommand(string command) => command is "CreateProject" or "OpenProject" or "GetProjectStatus"
        or "GetProjectClips" or "GetProjectWaveform" or "PlayProjectPreview" or "StopProjectPreview" or "SetProjectPreviewMuted" or "StartProjectRecording" or "PauseProjectRecording" or "FinishProjectRecording"
        or "SaveProject" or "FindProjectExport" or "DiscardProjectEdits" or "ResolveProjectDraft" or "SetProjectAutoExport" or "RenameProject" or "RenameProjectClip" or "ApplyProjectEdit" or "UndoProject" or "RedoProject" or "CloseProject" or "RestoreProjectBackup"
        or "StartNewRecordingContent" or "StartProjectInsertion" or "FinishRecordingContent" or "RetryRecordingContentExport" or "CancelRecordingContentExport" or "ExportRecordingContent"
        or "ImportProjectVideo" or "CancelProjectVideoImport" or "ImportProjectSubtitle" or "EditProjectSubtitles" or "SetProjectPointerSettings"
        or "AddProjectBookmark" or "AddProjectBookmarkAtPlayhead" or "GetProjectBookmarks" or "RenameProjectBookmark" or "DeleteProjectBookmark";

    // Cache only values derived from the immutable project pair. Save/export
    // decisions still use the coordinator's authoritative IsDirty check.
    private RecordingProject? _working, _saved;
    private bool _dirty, _editablePointer;
    private long? _recordedBytes;

    private ProjectSnapshot Snapshot()
    {
        var working = coordinator.Current;
        var saved = coordinator.SavedSnapshot;
        if (!ReferenceEquals(_working, working) || !ReferenceEquals(_saved, saved))
        {
            var dirty = coordinator.IsDirty;
            var editable = coordinator.HasEditablePointerSources;
            var bytes = working?.Sources.Sum(source => source.FileSize);
            (_working, _saved, _dirty, _editablePointer, _recordedBytes) = (working, saved, dirty, editable, bytes);
        }
        var times = coordinator.RecordingTimes;
        return new(coordinator.Current?.ProjectId, coordinator.Current?.Name ?? "",
        coordinator.ProjectDirectory, coordinator.Current?.Revision ?? 0, coordinator.SavedRevision, coordinator.Mode,
        coordinator.Current?.Clips.Length ?? 0, coordinator.CanUndo, coordinator.CanRedo, coordinator.LastError)
        { NeedsRecoveryConfirmation = coordinator.NeedsRecoveryConfirmation, ServerInstanceId = _instanceId, Export = coordinator.ExportStatus,
            Canvas = coordinator.Current?.Canvas, HasUnsavedEdits = _dirty, VideoImport = coordinator.ImportStatus,
            TotalRecordingTicks = times.Total, SessionRecordingTicks = times.Session,
            RecordedSourceBytes = _recordedBytes,
            HasRecoverableDraft = coordinator.HasRecoverableDraft, DraftError = coordinator.DraftError,
            AutoExportOnStop = coordinator.Current?.AutoExportOnStop ?? true,
            Subtitles = coordinator.Current?.Subtitles ?? ProjectSubtitleSettings.Empty,
            SubtitlesNeedSyncConfirmation = coordinator.SubtitlesNeedSyncConfirmation,
            PointerSettings = coordinator.Current?.PointerSettings ?? new(), HasEditablePointerSources = _editablePointer };
    }

    public async Task<IpcResponse> DispatchAsync(IpcMessage message)
    {
        await _gate.WaitAsync();
        try
        {
            if (!IsProjectCommand(message.MessageType)) throw new InvalidDataException("Unknown project command.");
            if (message.PayloadJson.Length > 65536) throw new InvalidDataException("Project command is too large.");
            var request = JsonSerializer.Deserialize<ProjectRequest>(message.PayloadJson,
                RequestJson) ?? throw new InvalidDataException("Missing project request.");
            var fingerprint = message.MessageType + ":" + JsonSerializer.Serialize(request);
            if (request.ServerInstanceId is Guid instance && instance != _instanceId)
                throw new InvalidOperationException("Recorder restarted; reopen the workspace before continuing. The previous command was not replayed.");
            if (message.MessageType == "GetProjectStatus")
            {
                await coordinator.ReconcileRecorderStatusAsync();
                if (request.OperationId != Guid.Empty && _operations.TryGetValue(request.OperationId, out var known))
                    return Reply(new(known.Success, known.Error, Snapshot()) { ImportedSubtitle = _subtitleImports.GetValueOrDefault(request.OperationId) });
                return Reply(new(true, null, Snapshot(), OperationKnown: request.OperationId == Guid.Empty));
            }
            if (request.OperationId != Guid.Empty && _operations.TryGetValue(request.OperationId, out var old))
            {
                if (old.Fingerprint != fingerprint) throw new InvalidDataException("Operation ID reused with different content.");
                return Reply(new(old.Success, old.Error, Snapshot()) { ImportedSubtitle = _subtitleImports.GetValueOrDefault(request.OperationId) });
            }
            if (message.MessageType is not ("CreateProject" or "OpenProject" or "StartNewRecordingContent") &&
                (request.ProjectId is null || request.ProjectId != coordinator.Current?.ProjectId))
                throw new InvalidDataException("Project identity mismatch.");
            if (message.MessageType == "GetProjectClips")
            {
                if (request.Offset < 0 || request.Limit is < 1 or > 100) throw new InvalidDataException("Invalid clip page.");
                var project = coordinator.Current!;
                var timeline = coordinator.TimelineOf(project);
                return Reply(new(true, null, Snapshot(), project.Clips.Skip(request.Offset).Take(request.Limit).ToArray())
                    { TimelineClips = timeline.Clips.Skip(request.Offset).Take(request.Limit).ToArray() });
            }
            if (message.MessageType == "GetProjectBookmarks")
            {
                if (request.ServerInstanceId != _instanceId) throw new InvalidOperationException("Obsolete bookmark query.");
                var page = await coordinator.ReadBookmarksAsync(request.Offset, request.Limit);
                return Reply(new(true, null, Snapshot()) { Bookmarks = page.Items, BookmarkCount = page.Count, BookmarkRevision = page.Revision });
            }
            if (message.MessageType == "FindProjectExport")
                return Reply(new(true, null, Snapshot()) { ExistingOutputPath = await coordinator.FindExistingExportAsync(
                    request.Path ?? "", request.ExpectedRevision) });
            if (message.MessageType == "GetProjectWaveform")
            {
                if (request.ServerInstanceId != _instanceId || request.ExpectedRevision != coordinator.Current!.Revision)
                    throw new InvalidOperationException("Waveform request belongs to an obsolete snapshot.");
                if (waveforms is null) throw new PlatformNotSupportedException("Waveform decoder is not available on this platform.");
                var waveform = await waveforms.QueryAsync(request.ProjectId!.Value, request.ExpectedRevision, request.ClipId);
                return Reply(new(true, null, Snapshot()) { Waveform = waveform });
            }
            if (request.OperationId == Guid.Empty) throw new InvalidDataException("An operation ID is required.");
            if (coordinator.IsImporting && message.MessageType is not ("CancelProjectVideoImport" or "StopProjectPreview"))
                throw new InvalidOperationException("VideoImportBusy");
            if (message.MessageType == "SetProjectPointerSettings" && request.ServerInstanceId != _instanceId)
                throw new InvalidOperationException("Obsolete pointer command; refresh the project before editing.");
            if (message.MessageType is "AddProjectBookmark" or "AddProjectBookmarkAtPlayhead" or "RenameProjectBookmark" or "DeleteProjectBookmark" && request.ServerInstanceId != _instanceId)
                throw new InvalidOperationException("Obsolete bookmark command.");
            if (message.MessageType == "ImportProjectSubtitle")
            {
                if (request.ServerInstanceId != _instanceId || _operations.Count >= 20000)
                    throw new InvalidOperationException("Subtitle import status is obsolete or the operation limit was reached.");
                var track = await coordinator.ImportSubtitleAsync(request.Path ?? "", request.SubtitleLanguage ?? "zh-TW", request.ExpectedRevision);
                _subtitleImports.Add(request.OperationId, track);
                _operations.Add(request.OperationId, (fingerprint, true, null));
                return Reply(new(true, null, Snapshot()) { ImportedSubtitle = track });
            }
            if (message.MessageType is "PlayProjectPreview" or "StopProjectPreview" or "SetProjectPreviewMuted")
            {
                // No playback backend means no audio can be running. A Stop acknowledgement
                // must still be possible so capture and close do not become dead ends.
                if (preview is null && message.MessageType == "StopProjectPreview")
                    return Reply(new(true, null, Snapshot()));
                if (preview is null) throw new PlatformNotSupportedException("Audible preview is unavailable on this platform.");
                if (request.ServerInstanceId != _instanceId || request.ExpectedRevision != coordinator.Current!.Revision)
                    throw new InvalidOperationException("Preview request belongs to an obsolete snapshot.");
                if (message.MessageType == "StopProjectPreview")
                {
                    await preview.StopAsync();
                    return Reply(new(true, null, Snapshot()) { Playback = preview.State });
                }
                if (message.MessageType == "SetProjectPreviewMuted")
                    return Reply(new(true, null, Snapshot()) { Playback = preview.SetMuted(request.PlaybackGeneration
                        ?? throw new InvalidDataException("Missing preview generation."), request.PreviewMuted) });
                if (frames is not null) await frames.SuspendAsync();
                if (waveforms is not null) await waveforms.SuspendAsync();
                return Reply(new(true, null, Snapshot()) { Playback = await preview.PlayAsync(request.ProjectId!.Value,
                    request.ExpectedRevision, request.TimelineTicks, request.PreviewQuality, request.PreviewMuted,request.PreviewEndTicks) });
            }
            if (_operations.Count >= 20000) throw new InvalidOperationException("Save and restart OpenCam before issuing more project commands.");
            if (waveforms is not null && message.MessageType is
                "ImportProjectVideo" or "StartProjectRecording" or "StartProjectInsertion" or "StartNewRecordingContent" or "CloseProject" or "OpenProject" or "CreateProject" or "ExportRecordingContent" or "RetryRecordingContentExport" or "FinishRecordingContent")
                await waveforms.SuspendAsync();
            if (frames is not null && message.MessageType is
                "ImportProjectVideo" or "StartProjectRecording" or "StartProjectInsertion" or "StartNewRecordingContent" or "CloseProject" or "OpenProject" or "CreateProject" or "ExportRecordingContent" or "RetryRecordingContentExport" or "FinishRecordingContent")
                await frames.SuspendAsync();
            ProjectCommandResult result = message.MessageType switch
            {
                "ImportProjectVideo" => await coordinator.StartVideoImportAsync(request.Path ?? "", request.ExpectedRevision, request.OperationId),
                "CancelProjectVideoImport" => await coordinator.CancelVideoImportAsync(request.ImportId ?? throw new InvalidDataException("Missing import identity.")),
                "AddProjectBookmark" => await coordinator.AddBookmarkAsync(request.OperationId, request.Name ?? ""),
                "AddProjectBookmarkAtPlayhead" => await coordinator.AddEditorBookmarkAsync(request.TimelineTicks, request.Name ?? "",
                    request.ExpectedRevision, request.BookmarkRevision, request.OperationId),
                "RenameProjectBookmark" => await coordinator.ChangeBookmarkAsync(request.BookmarkId, request.Name ?? "", request.BookmarkRevision, request.OperationId),
                "DeleteProjectBookmark" => await coordinator.ChangeBookmarkAsync(request.BookmarkId, null, request.BookmarkRevision, request.OperationId),
                "CreateProject" => await coordinator.CreateAsync(request.Path ?? "", request.Name ?? "", autoExportOnStop: request.AutoExportOnStop),
                "OpenProject" => await coordinator.OpenAsync(request.Path ?? ""),
                "StartNewRecordingContent" => await coordinator.StartNewContentAsync(request.Configuration ?? throw new InvalidDataException("Missing capture configuration."), request.OperationId, autoExportOnStop: request.AutoExportOnStop),
                "FinishRecordingContent" => await coordinator.FinishAndExportAsync(request.OperationId),
                "RetryRecordingContentExport" => await coordinator.RetryExportAsync(request.OperationId),
                "ExportRecordingContent" => await coordinator.ExportAsync(request.Path ?? "", request.ExpectedRevision, request.OperationId,
                    pathIsFile: request.PathIsExportFile, webPlayer: request.ExportWebPlayer,
                    subtitleConfirmed: request.SubtitleExportConfirmed, omitSubtitles: request.ExportWithoutSubtitles,
                    exportOptions: request.ExportOptions, webPlayerLanguages: request.WebPlayerLanguages),
                "CancelRecordingContentExport" => await coordinator.RequestExportCancellationAsync(request.ExportId ?? throw new InvalidDataException("Missing export identity.")),
                "StartProjectRecording" => await coordinator.StartAsync(request.Configuration ?? throw new InvalidDataException("Missing capture configuration."), request.OperationId),
                "StartProjectInsertion" => await coordinator.StartInsertionAsync(request.Configuration ?? throw new InvalidDataException("Missing capture configuration."),
                    request.ExpectedRevision, request.TimelineTicks, request.OperationId),
                "PauseProjectRecording" => await coordinator.PauseAsync(request.OperationId),
                "FinishProjectRecording" => await coordinator.FinishAsync(request.OperationId),
                "SaveProject" => await coordinator.SaveAsync(request.ExpectedRevision),
                "DiscardProjectEdits" => await coordinator.DiscardEditsAsync(request.ExpectedRevision),
                "ResolveProjectDraft" => await coordinator.ResolveDraftAsync(request.RestoreDraft, request.ExpectedRevision),
                "SetProjectAutoExport" => await coordinator.SetAutoExportOnStopAsync(request.AutoExportOnStop, request.ExpectedRevision),
                "RenameProjectClip" => await coordinator.RenameClipAsync(request.ClipId, request.Name ?? "", request.ExpectedRevision),
                "RenameProject" => await coordinator.RenameProjectAsync(request.Name ?? "", request.ExpectedRevision),
                "EditProjectSubtitles" => await coordinator.SetSubtitlesAsync(request.SubtitleSettings
                    ?? throw new InvalidDataException("Missing subtitle settings."), request.ExpectedRevision, confirmSync: request.ConfirmSubtitleSync),
                "SetProjectPointerSettings" => await coordinator.SetPointerSettingsAsync(request.PointerSettings
                    ?? throw new InvalidDataException("Missing pointer settings."), request.ExpectedRevision),
                "ApplyProjectEdit" => await coordinator.ApplyEditAsync(request.Edit ?? throw new InvalidDataException("Missing clip edit."),
                    request.ExpectedRevision, request.OperationId),
                "UndoProject" => await coordinator.UndoAsync(request.ExpectedRevision),
                "RedoProject" => await coordinator.RedoAsync(request.ExpectedRevision),
                "CloseProject" => await coordinator.CloseAsync(),
                "RestoreProjectBackup" => await coordinator.RestoreBackupAsync(),
                _ => throw new InvalidDataException("Unknown command.")
            };
            _operations.Add(request.OperationId, (fingerprint, result.Success, result.ErrorCode));
            return Reply(new(result.Success, result.ErrorCode, Snapshot()));
        }
        catch (Exception ex) { return Reply(new(false, ex.Message, Snapshot())); }
        finally { _gate.Release(); }
    }

    // The companion media pipe has the same authentication and peer PID checks, but never accepts mutations.
    public async Task<ProjectReply> DispatchMediaAsync(IpcMessage message)
    {
        await _gate.WaitAsync();
        try
        {
            if (message.MessageType != "GetProjectFrame" || message.PayloadJson.Length > 65536)
                throw new InvalidDataException("Invalid media request.");
            var request = JsonSerializer.Deserialize<ProjectRequest>(message.PayloadJson,
                RequestJson) ?? throw new InvalidDataException("Missing request.");
            if (request.ServerInstanceId != _instanceId || request.ProjectId is null ||
                request.ProjectId != coordinator.Current?.ProjectId || request.ExpectedRevision != coordinator.Current.Revision)
                throw new InvalidOperationException("Preview request belongs to an obsolete snapshot.");
            if (request.SubtitleTrackId is { } subtitleId)
            {
                if (request.PlaybackGeneration is not null) throw new InvalidDataException("Mixed preview request.");
                return new(true, null, Snapshot()) { SubtitleTrackId = subtitleId,
                    SubtitleData = await coordinator.ReadSubtitleDataAsync(subtitleId, request.ExpectedRevision) };
            }
            if (frames is null) throw new PlatformNotSupportedException("Preview decoder is unavailable.");
            if (request.PlaybackGeneration is { } generation)
            {
                if (preview is null) throw new PlatformNotSupportedException("Audible preview is unavailable.");
                var current = preview.Query(generation);
                return new(true, null, Snapshot()) { Playback = current.State, Frame = current.Frame };
            }
            return new(true, null, Snapshot()) { Frame = await frames.QueryAsync(request.ProjectId.Value,
                request.ExpectedRevision, request.TimelineTicks, request.ClipId, request.PreviewQuality, request.Scrubbing) };
        }
        catch (Exception ex) { return new(false, ex.Message, Snapshot()); }
        finally { _gate.Release(); }
    }

    private static IpcResponse Reply(ProjectReply reply) => new() {
        Success = reply.Success, ErrorMessage = reply.Error, DataJson = JsonSerializer.Serialize(reply) };
}
