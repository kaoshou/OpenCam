// SPDX-License-Identifier: AGPL-3.0-or-later
using ScreenRecorder.Media.Projects;
using ScreenRecorder.Infrastructure.Recovery;
using Serilog;

namespace ScreenRecorder.Recorder.Services;

/// <summary>One project revision, drag-only RGBA frames. Access serialized by ProjectFrameService.</summary>
internal sealed class ProjectScrubFrames
{
    private const int Budget = 24 * 1024 * 1024;
    private const int Window = 10;
    private readonly record struct Key(PreviewSourceStamp Stamp, Guid Clip, long Frame);
    private readonly LinkedList<(Key Key, byte[] Bytes)> _frames = new();
    private int _bytes;
    private Key? _last;

    public void Clear()
    {
        _frames.Clear();
        _last = null;
        _bytes = 0;
    }

    private void Store(Key key, byte[] bytes)
    {
        var node = _frames.First;
        while (node != null && node.Value.Key != key) node = node.Next;
        if (node != null) return;
        _frames.AddFirst((key, bytes));
        _bytes += bytes.Length;
        while (_bytes > Budget || _frames.Count > 48)
        {
            _bytes -= _frames.Last!.Value.Bytes.Length;
            _frames.RemoveLast();
        }
    }

    public byte[]? Find(PreviewSourceStamp stamp, Guid clip, long frame)
    {
        var key = new Key(stamp, clip, frame);
        for (var node = _frames.First; node != null; node = node.Next)
        {
            if (node.Value.Key != key) continue;
            _frames.Remove(node);
            _frames.AddFirst(node);
            _last = key;
            return node.Value.Bytes;
        }
        return null;
    }

    public async Task<byte[]> DecodeAsync(IProjectMediaProcess process, FileStream input, PreviewSourceStamp stamp,
        ProjectStillSelection selection, int width, int height, CancellationToken token)
    {
        var (plan, index, frame) = selection;
        var clip = plan.Clips[index];
        var key = new Key(stamp, clip.Clip.Id, frame);
        int size = checked(width * height * 4);
        // Only decode neighbours when the last request predicts a short, directional move.
        // A bounded window keeps no decoder or file handle alive between requests.
        if (process is IProjectStreamingMediaProcess streaming && _last is { } last &&
            last.Clip == key.Clip && last.Stamp == stamp && Math.Abs(frame - last.Frame) is > 0 and <= 5)
        {
            var first = frame < last.Frame ? Math.Max(0, frame - Window + 1) : frame;
            var count = (int)Math.Min(Window, clip.EndFrame - clip.StartFrame - first);
            if (frame < last.Frame) count = (int)(frame - first + 1);
            if (count > 1)
            {
                var batch = new byte[count][];
                try
                {
                    var job = ProjectMediaJob.PreviewVideo(plan, index, first, width, height, count);
                    await streaming.RunStreamingAsync(job, input, async (stream, ct) =>
                    {
                        for (int i = 0; i < count; ++i)
                        {
                            batch[i] = new byte[size];
                            await stream.ReadExactlyAsync(batch[i], ct);
                        }
                    }, token);
                    token.ThrowIfCancellationRequested();
                    if (batch[^1] == null) throw new EndOfStreamException();
                    for (int i = 0; i < count; ++i) Store(key with { Frame = first + i }, batch[i]);
                    _last = key;
                    return batch[frame - first];
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
                {
                    token.ThrowIfCancellationRequested();
                    Log.Debug(ex, "Scrub window unavailable, retrying only the requested frame");
                    input.Position = 0;
                }
            }
        }
        var still = ProjectMediaJob.PreviewStill(plan, index, frame, width, height);
        var result = await process.RunAsync(still, [input], null, token);
        if (result.Output.Length != size) throw new InvalidDataException("Invalid frame size.");
        token.ThrowIfCancellationRequested();
        Store(key, result.Output);
        _last = key;
        return result.Output;
    }
}
