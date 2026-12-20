// SPDX-License-Identifier: AGPL-3.0-or-later
using ScreenRecorder.Core.Projects;

namespace ScreenRecorder.UI.Projects;

// Sample the already-polled status on the UI clock. Never count time from another
// job, a previous phase, or a long pause without progress.
internal sealed class ExportTimeEstimate
{
    private (Guid Id, RecordingExportPhase Phase)? _key;
    private TimeSpan _start, _lastAdvance;
    private double _initial, _last;
    private TimeSpan? _estimate;

    public TimeSpan? Update(RecordingExportStatus? status, TimeSpan now)
    {
        if (status is not { State: RecordingExportState.Running, Progress: > 0 and < 1,
            Phase: RecordingExportPhase.ConvertingAudio or RecordingExportPhase.Rendering
                or RecordingExportPhase.Copying or RecordingExportPhase.Packaging })
        {
            _key = null;
            return null;
        }

        var key = (status.ExportId, status.Phase);
        var value = status.Progress;
        if (_key != key || value < _last || now - _lastAdvance >= TimeSpan.FromSeconds(5))
        {
            _key = key;
            _start = _lastAdvance = now;
            _initial = _last = value;
            return _estimate = null;
        }
        if (value == _last) return _estimate;
        _lastAdvance = now;
        _last = value;
        var elapsed = (now - _start).TotalSeconds;
        if (elapsed < 3 || value - _initial < .005) return null;
        var seconds = elapsed * (1 - value) / (value - _initial);
        return _estimate = TimeSpan.FromSeconds(Math.Max(1, Math.Round(seconds)));
    }
}
