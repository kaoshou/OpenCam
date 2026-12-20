// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers;
using System.Security.Cryptography;
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Infrastructure.Recovery;

namespace ScreenRecorder.Media.Projects;

/// <summary>One playback or export attempt only. Every distinct source must pass a full fingerprint.</summary>
public sealed class ProjectSourceVerification
{
    private readonly Dictionary<Guid, (PreviewSourceStamp Stamp, string Hash)> _verified = new();

    public async Task<PreviewSourceStamp?> VerifyAsync(FileStream file, ProjectSource source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var before = PreviewSourceStamp.Read(file);
        if (file.Length != source.FileSize || (before.HasValue && before.Value.Size != source.FileSize))
            throw new InvalidDataException("Original source size changed.");
        file.Position = 0;
        if (before is { } identity)
        {
            lock (_verified)
            {
                if (_verified.TryGetValue(source.Id, out var prior) && prior.Stamp == identity &&
                    string.Equals(prior.Hash, source.Sha256, StringComparison.OrdinalIgnoreCase))
                    return identity;
            }
        }

        // Keep the lock out of disk I/O. Concurrent cold misses can safely verify independently.
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int count;
            while ((count = await file.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) != 0)
                hash.AppendData(buffer, 0, count);
            ct.ThrowIfCancellationRequested();
            if (file.Position != source.FileSize || PreviewSourceStamp.Read(file) != before ||
                !Convert.ToHexString(hash.GetHashAndReset()).Equals(source.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Original source fingerprint changed.");
            file.Position = 0;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        if (before is { } verified)
        {
            lock (_verified)
            {
                if (_verified.Count >= 128) _verified.Clear();
                _verified[source.Id] = (verified, source.Sha256);
            }
        }
        return before;
    }
}
