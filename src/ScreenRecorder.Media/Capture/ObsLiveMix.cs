// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using ScreenRecorder.Core.Models;

namespace ScreenRecorder.Media.Capture;

public interface ILiveMixEngine
{
    LiveMixStatus? MixStatus { get; }
    Task<LiveMixStatus?> SetMixAsync(LiveMix mix, CancellationToken ct);
}

// Sampled under the engine's state lock. An advancing video clock alone does
// not prove that an audio packet was muxed or a write reached the destination.
internal sealed class OutputHeartbeat
{
    private long _frames, _audio, _bytes;
    private long _videoAt, _audioAt, _writeAt;
    private bool _needsAudio;
    private long? _baselineBytes;

    public bool Sample(long now, long frames, long audio, long bytes, bool needsAudio)
    {
        // The first flush can be only a Matroska header.
        _baselineBytes ??= bytes;
        if (frames > _frames) _videoAt = now;
        if (audio > _audio) _audioAt = now;
        if (bytes > _bytes) _writeAt = now;
        (_frames, _audio, _bytes, _needsAudio) = (frames, audio, bytes, needsAudio);
        return Fresh(now);
    }

    public bool Fresh(long now) => IssueAt(now) == OutputIssue.None;

    public OutputIssue IssueAt(long now)
    {
        var video = _frames <= 0 || now - _videoAt >= 3000;
        var audio = _needsAudio && (_audio <= 0 || now - _audioAt >= 3000);
        var file = !_baselineBytes.HasValue || _bytes <= _baselineBytes || now - _writeAt >= 3000;
        // Missing progress across multiple counters does not isolate a cause.
        if (video && audio || file && (video || audio)) return OutputIssue.Progress;
        return video ? OutputIssue.Video : audio ? OutputIssue.Audio : file ? OutputIssue.File : OutputIssue.None;
    }
}

public sealed partial class ObsScreenRecorderEngine : ILiveMixEngine
{
    private readonly Guid _mixSegment = Guid.NewGuid();
    private readonly OutputHeartbeat _output = new();
    private LiveMixStatus? _mixStatus;
    private TaskCompletionSource<LiveMixStatus>? _readback;
    private int _issuedRevision;
    private long _progressAt;

    public LiveMixStatus? MixStatus
    {
        get
        {
            lock (_state)
            {
                var now = Environment.TickCount64;
                if (!_running || _mixStatus is null) return null;
                var at = DateTimeOffset.UtcNow;
                var issue = _output.IssueAt(now);
                return _mixStatus with { Writing = issue == OutputIssue.None, Issue = issue,
                    MicFresh = now - _progressAt < 2000 && Fresh(_microphoneLevel, at) != null,
                    SystemFresh = now - _progressAt < 2000 && Fresh(_systemLevel, at) != null };
            }
        }
    }

    private void ObserveMix(JsonElement value, long frames)
    {
        // Never write a control line to an older helper: it treats ANY line as STOP.
        if (!value.TryGetProperty("mixRev", out var revision)) return;
        var mix = new LiveMix(_mixSegment, revision.GetInt32(), value.GetProperty("micGain").GetInt32(),
            value.GetProperty("systemGain").GetInt32(), value.GetProperty("micMuted").GetBoolean(),
            value.GetProperty("systemMuted").GetBoolean());
        long audio = value.GetProperty("audioPackets").GetInt64();
        if (!mix.ValidFor(_mixSegment, -1) || audio < 0 || audio < (_mixStatus?.AudioPackets ?? 0) ||
            mix.Revision < (_mixStatus?.Mix.Revision ?? 0) || mix.Revision > _issuedRevision) throw new JsonException();
        var bytes = Interlocked.Read(ref _writtenBytes);
        var hasMic = _request!.Audio is "both" or "microphone";
        var hasSystem = _request.Audio is "both" or "system";
        _progressAt = Environment.TickCount64;
        _mixStatus = new(mix, hasMic, hasSystem, _output.Sample(_progressAt, frames, audio, bytes, _request.Audio != "none"),
            _microphoneLevel != null, _systemLevel != null, frames, audio, bytes) { Issue = _output.IssueAt(_progressAt) };
        if (mix.Revision == _issuedRevision) _readback?.TrySetResult(_mixStatus);
    }

    public async Task<LiveMixStatus?> SetMixAsync(LiveMix mix, CancellationToken ct)
    {
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var response = new TaskCompletionSource<LiveMixStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_state)
            {
                if (!_running || _stopping || _mixStatus is not { } status ||
                    !mix.ValidFor(_mixSegment, _issuedRevision) || !(status.HasMic || status.HasSystem) ||
                    (!status.HasMic && (mix.Mic != 0 || mix.MicMuted)) ||
                    (!status.HasSystem && (mix.System != 0 || mix.SystemMuted))) return null;
                _issuedRevision = mix.Revision;
                _readback = response;
            }
            // Single small write under the same lease as STOP. Never kill the
            // recording if only a control acknowledgement times out.
            var input = _process!.StandardInput;
            await input.WriteLineAsync(mix.Command()).ConfigureAwait(false);
            await input.FlushAsync().ConfigureAwait(false);
            var actual = await response.Task.WaitAsync(TimeSpan.FromMilliseconds(1600), ct).ConfigureAwait(false);
            return actual.Mix == mix && _running ? actual : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            Serilog.Log.Warning(ex, "Live mix not confirmed");
            return null;
        }
        finally
        {
            lock (_state) _readback = null;
            _lifecycle.Release();
        }
    }
}
