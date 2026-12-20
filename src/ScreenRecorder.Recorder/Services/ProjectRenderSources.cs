// SPDX-License-Identifier: AGPL-3.0-or-later
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Infrastructure.Projects;
using ScreenRecorder.Infrastructure.Recovery;
using ScreenRecorder.Media.Projects;

namespace ScreenRecorder.Recorder.Services;

// Scoped to one render. Only reuse a full fingerprint on an unchanged file identity.
// Retain the first binding even when the bounded fingerprint cache evicts its entry.
internal sealed class ProjectRenderSources(IProjectHandle owner)
{
    private readonly ProjectSourceVerification _verification = new();
    private readonly Dictionary<Guid, (ProjectSource Source, PreviewSourceStamp? Stamp)> _bindings = new();

    public async Task VerifyAsync(FileStream file, ProjectSource source, CancellationToken ct)
    {
        var stamp = await _verification.VerifyAsync(file, source, ct);
        if (!_bindings.TryAdd(source.Id, (source, stamp)) && _bindings[source.Id].Stamp != stamp)
            throw new IOException("Original source changed between clips.");
    }

    public async Task CheckBeforePublishAsync(CancellationToken ct)
    {
        foreach (var (source, stamp) in _bindings.Values)
        {
            ct.ThrowIfCancellationRequested();
            await using var file = ProjectPathPolicy.OpenSource(owner, source.RelativePath);
            if (stamp is null)
                await _verification.VerifyAsync(file, source, ct);
            else if (PreviewSourceStamp.Read(file) != stamp)
                throw new IOException("Original source changed during export.");
        }
        ct.ThrowIfCancellationRequested();
    }
}
