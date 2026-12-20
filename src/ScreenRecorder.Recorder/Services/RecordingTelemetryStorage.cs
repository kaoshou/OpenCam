// SPDX-License-Identifier: AGPL-3.0-or-later
using ScreenRecorder.Core.Models;
using Serilog;

namespace ScreenRecorder.Recorder.Services;

// Only the UI size estimate is cached. Watchdog, disk alarms and sealing never consult it.
internal sealed class RecordingTelemetryStorage
{
    private sealed record Snapshot(string Session, int Count, string Last, long SealedBytes, long SampledAt);
    private volatile Snapshot? _snapshot;

    public long Measure(RecordingSession session, object segmentGate, long now, Func<string, long> length)
    {
        var previous = _snapshot;
        string[]? refresh = null;
        string last;
        lock (segmentGate)
        {
            var paths = session.SegmentFilePaths;
            last = paths.Count == 0 ? session.WorkingFilePath : paths[^1];
            if (paths.Count <= 1) previous = null;
            else if (previous is null || previous.Session != session.SessionId || previous.Count != paths.Count ||
                     previous.Last != last || now - previous.SampledAt >= 5000)
                refresh = paths.ToArray();
        }

        // No recording lock is held over filesystem calls, even on slow external drives.
        if (refresh is not null)
        {
            long total = 0;
            for (var i = 0; i < refresh.Length - 1; i++) total += length(refresh[i]);
            previous = new(session.SessionId, refresh.Length, last, total, now);
            _snapshot = previous;
        }
        return (previous?.SealedBytes ?? 0) + length(last);
    }

    public static long Length(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? file.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Log.Debug(ex, "讀取錄影分段大小失敗: {SegmentPath}", path);
            return 0;
        }
    }
}
