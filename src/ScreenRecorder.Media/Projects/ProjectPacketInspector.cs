// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Text;
using System.Security.Cryptography;
using ScreenRecorder.Core.Projects;

namespace ScreenRecorder.Media.Projects;

/// <summary>Constant packet memory. All input is from a closed probe job over an already bound handle.</summary>
public static class ProjectPacketInspector
{
    public static async Task<ProjectSourceEvidence> InspectAsync(IProjectStreamingMediaProcess process, FileStream source,
        CancellationToken ct, Action<int, long, long>? observe = null, Action<int, string>? observeHash = null, ProjectClip? range = null)
    {
        ProjectSourceEvidence? evidence = null;
        await process.RunStreamingAsync(ProjectMediaJob.InspectPackets(source.Length), source,
            async (stream, token) => { evidence = await ParseAsync(stream, token, observe, observeHash, range); }, ct);
        return evidence ?? throw new InvalidDataException("Missing source evidence.");
    }

    public static async Task<ProjectSourceEvidence[]> InspectRangesAsync(IProjectStreamingMediaProcess process,
        FileStream source, IReadOnlyList<ProjectClip> ranges, CancellationToken ct)
    {
        if (ranges.Count is < 1 or > ProjectSmartJoin.ClipLimit) throw new ArgumentOutOfRangeException(nameof(ranges));
        ProjectSourceEvidence[]? evidence = null;
        await process.RunStreamingAsync(ProjectMediaJob.InspectPackets(source.Length), source,
            async (stream, token) => { evidence = await ParseCoreAsync(stream, token, null, null, ranges); }, ct);
        return evidence ?? throw new InvalidDataException("Missing source evidence.");
    }

    public static async Task<ProjectSourceEvidence> ParseAsync(Stream stream, CancellationToken ct, Action<int, long, long>? observe = null,
        Action<int, string>? observeHash = null, ProjectClip? range = null)
        => (await ParseCoreAsync(stream, ct, observe, observeHash, range is null ? [] : [range]))[0];

    private static async Task<ProjectSourceEvidence[]> ParseCoreAsync(Stream stream, CancellationToken ct,
        Action<int, long, long>? observe, Action<int, string>? observeHash, IReadOnlyList<ProjectClip> ranges)
    {
        // Decode probe output once per source. The full stream owns duration
        // inference, while each retained window has independent rolling hashes.
        var packets = new Dictionary<int, PacketSummary>();
        var windows = ranges.Select(_ => new PacketSummary()).ToArray();
        var streams = new Dictionary<int, Dictionary<string, string>>();
        double formatStart = 0;
        var line = new StringBuilder();
        using var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
        var buffer = new char[4096];
        int count;
        try
        {
            while ((count = await reader.ReadAsync(buffer.AsMemory(), ct)) != 0)
                for (var i = 0; i < count; i++)
                {
                    var character = buffer[i];
                    if (character == '\n') { ReadLine(line.ToString()); line.Clear(); }
                    else if (character != '\r')
                    {
                        if (line.Length >= 65536) throw new InvalidDataException("Probe line exceeded limit.");
                        line.Append(character);
                    }
                }
            if (line.Length > 0) ReadLine(line.ToString());
            var videos = streams.Where(p => p.Value.GetValueOrDefault("codec_type") == "video").ToArray();
            var audios = streams.Where(p => p.Value.GetValueOrDefault("codec_type") == "audio").ToArray();
            if (videos.Length != 1 || audios.Length > 1 || streams.Count != videos.Length + audios.Length)
                throw new InvalidDataException("Expected one video and at most one audio stream.");
            if (windows.Length > 0 && videos[0].Key != 0)
                throw new ProjectRemuxIncompatibleException("Unexpected video stream order.");
            var audio = audios.Length == 0 ? null : Build(audios[0]);
            if (windows.Length == 0) return [new(Build(videos[0]), audio) { FormatStartSeconds = formatStart }];
            var results = new ProjectSourceEvidence[windows.Length];
            for (int i = 0; i < windows.Length; i++)
            {
                var video = Build(videos[0], i);
                ProjectVideoLead? lead = null;
                if (!video.StartsWithKeyframe)
                {
                    var tail = windows[i].Tail is { } t ? video with
                    {
                        FirstPts = t.First, EndPts = t.End, PacketCount = t.Count,
                        StartsWithKeyframe = t.Key, MaximumDuration = t.Duration,
                        PacketHash = t.HashComplete ? Convert.ToHexString(t.Hash.GetHashAndReset()) : "",
                        PresentationTimingHash = Convert.ToHexString(t.TimingHash.GetHashAndReset())
                    } : null;
                    lead = new(tail?.FirstPts ?? video.EndPts, video.PacketCount - (tail?.PacketCount ?? 0),
                        windows[i].LeadTiming ?? video.PresentationTimingHash, tail);
                }
                results[i] = new(video, audio) { FormatStartSeconds = formatStart, IsRange = true, Lead = lead };
            }
            return results;
        }
        catch (OverflowException ex) { throw new InvalidDataException("Probe timestamp overflow.", ex); }
        finally
        {
            foreach (var p in packets.Values) p.Dispose();
            foreach (var window in windows) window.Dispose();
        }

        void ReadLine(string text)
        {
            if (text.Length == 0) return;
            var parts = text.Split('|');
            if (parts[0] is not ("packet" or "stream" or "format")) return;
            var values = new Dictionary<string, string>();
            foreach (var field in parts.Skip(1))
            {
                var pair = field.Split('=', 2);
                if (pair.Length == 2) values[pair[0]] = pair[1];
            }
            if (parts[0] == "format")
            {
                // Valid short/video-only Matroska can report N/A. That cannot certify
                // remux timing; use the fully decoded render path, never guess zero.
                if (values.GetValueOrDefault("start_time") is null or "N/A")
                    throw new ProjectRemuxIncompatibleException("Format start time cannot certify fast export.");
                if (!double.TryParse(values.GetValueOrDefault("start_time"), NumberStyles.Float, CultureInfo.InvariantCulture, out formatStart) ||
                    !double.IsFinite(formatStart)) throw new InvalidDataException("Missing format start time.");
                return;
            }
            var index = checked((int)Integer(values, parts[0] == "stream" ? "index" : "stream_index"));
            if (index is < 0 or > 15) throw new InvalidDataException("Unexpected stream index.");
            if (parts[0] == "stream") { streams.Add(index, values); return; }
            if (!packets.TryGetValue(index, out var summary)) packets.Add(index, summary = new());
            var pts = Integer(values, "pts");
            if (summary.ArrivalPts is { } previousPts)
            {
                if (pts <= previousPts) summary.IncreasingPts = false;
                else summary.LastInterval = checked(pts - previousPts);
            }
            summary.ArrivalPts = pts;
            if (summary.Pending is { } pending)
            {
                if (!summary.IncreasingPts) throw MissingDuration();
                Record(index, summary, pending, checked(pts - Integer(pending, "pts")));
                summary.Pending = null;
            }
            if (!values.TryGetValue("duration", out var durationText) || durationText == "N/A")
            {
                summary.InferredDuration = true;
                if (!summary.IncreasingPts) throw MissingDuration();
                summary.Pending = values;
                return;
            }
            if (!long.TryParse(durationText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var duration) || duration <= 0)
                throw MissingDuration();
            Record(index, summary, values, duration);
        }

        void Record(int index, PacketSummary summary, Dictionary<string, string> values, long duration)
        {
            var pts = Integer(values, "pts");
            if (index == 0 && windows.Length > 0)
            {
                // No reordered frames, hidden preroll or partial first/last frame.
                // Hash only the exact retained packets, not deleted material.
                if (!summary.IncreasingPts || values.GetValueOrDefault("dts") != values["pts"] ||
                    values.GetValueOrDefault("flags", "").Contains('C'))
                    throw new ProjectRemuxIncompatibleException("Trim requires decoding.");
                var retained = false;
                for (var i = 0; i < windows.Length; i++)
                {
                    var range = ranges[i];
                    if (pts < range.InPts || pts >= range.OutPts) continue;
                    retained = true;
                    var window = windows[i];
                    if (window.Count == 0 && pts != range.InPts)
                        throw new ProjectRemuxIncompatibleException("Cut does not start on a frame.");
                    if (window.Count > 0 && !window.Key && window.Tail is null && values.GetValueOrDefault("flags", "").Contains('K'))
                    {
                        window.LeadTiming = Convert.ToHexString(window.TimingHash.GetCurrentHash());
                        window.Tail = new();
                    }
                    if (window.Tail is not null) Accumulate(window.Tail, values, pts, duration);
                    Accumulate(window, values, pts, duration);
                }
                if (!retained) return;
            }
            else Accumulate(summary, values, pts, duration);
            observeHash?.Invoke(index, values.GetValueOrDefault("data_hash", ""));
            observe?.Invoke(index, pts, duration);
        }

        static void Accumulate(PacketSummary summary, Dictionary<string, string> values, long pts, long duration)
        {
            summary.Origin ??= pts;
            Span<byte> timestamp = stackalloc byte[8];
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(timestamp, checked(pts - summary.Origin.Value));
            summary.TimingHash.AppendData(timestamp);
            if (summary.Count == 0) summary.Key = values.GetValueOrDefault("flags", "").Contains('K');
            if (summary.Count != 0 && summary.End != pts) summary.Continuous = false;
            summary.First = Math.Min(summary.First, pts);
            summary.End = Math.Max(summary.End, checked(pts + duration));
            summary.Duration = Math.Max(summary.Duration, duration);
            // Matroska rounds each 1024-sample AAC packet to milliseconds.
            // Check against the absolute grid so a dropped packet cannot be
            // hidden by an apparently plausible total track duration.
            if (summary.RegularAac)
            {
                var frame = summary.Count - (summary.Origin == -21 ? 1 : 0);
                var skip = values.GetValueOrDefault("side_datum/skip_samples:skip_samples") ??
                    values.GetValueOrDefault("skip_samples");
                // ffprobe 7 reports the pre-roll as negative media time only.
                // Newer probes additionally identify the decoder skip samples.
                summary.RegularAac = summary.Origin is -21 or 0 &&
                    pts == (long)Math.Round(frame * 1024m / 48) &&
                    values.GetValueOrDefault("dts") == values["pts"] &&
                    !values.GetValueOrDefault("flags", "").Contains('C') &&
                    values.GetValueOrDefault("side_datum/skip_samples:discard_padding", values.GetValueOrDefault("discard_padding", "0")) == "0" &&
                    (skip is null || skip == (pts == -21 ? "1024" : "0"));
            }
            summary.Count = checked(summary.Count + 1);
            if (!AppendHash(summary.Hash, values.GetValueOrDefault("data_hash", ""))) summary.HashComplete = false;
            if (long.TryParse(values.GetValueOrDefault("dts"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var dts))
            {
                if (summary.Dts is { } previous && dts <= previous) summary.Monotonic = false;
                summary.Dts = dts;
            }
        }

        ProjectStreamEvidence Build(KeyValuePair<int, Dictionary<string, string>> entry, int window = -1)
        {
            var fields = entry.Value;
            if (!packets.TryGetValue(entry.Key, out var p)) throw new InvalidDataException("Empty media stream.");
            var time = fields.GetValueOrDefault("time_base", "").Split('/');
            if (time.Length != 2 || !long.TryParse(time[0], out var n) || !long.TryParse(time[1], out var d) ||
                n <= 0 || d <= 0 || n > int.MaxValue || d > int.MaxValue) throw new InvalidDataException("Invalid time base.");
            // Some MKV recordings omit DefaultDuration. Infer only ordered H.264
            // presentation intervals; audio and reordered/ambiguous video still render.
            if (p.InferredDuration && (fields.GetValueOrDefault("codec_type") != "video" ||
                fields.GetValueOrDefault("codec_name") != "h264" || !p.IncreasingPts)) throw MissingDuration();
            if (p.Pending is { } tail)
            {
                var rate = fields.GetValueOrDefault("r_frame_rate", "").Split('/');
                if (p.LastInterval <= 0 || rate.Length != 2 ||
                    !int.TryParse(rate[0], out var rateN) || !int.TryParse(rate[1], out var rateD) || rateN <= 0 || rateD <= 0)
                    throw MissingDuration();
                var nominal = (decimal)rateD * d / ((decimal)rateN * n);
                if (Math.Abs(p.LastInterval - nominal) > 1) throw MissingDuration();
                Record(entry.Key, p, tail, p.LastInterval);
                p.Pending = null;
            }
            if (window >= 0)
            {
                p = windows[window];
                var range = ranges[window];
                if (p.Count == 0 || p.First != range.InPts || p.End != range.OutPts || n != 1 || d != 1000)
                    throw new ProjectRemuxIncompatibleException("Cut is not on the exact source grid.");
            }
            if (p.Count == 0) throw new InvalidDataException("Empty media stream.");
            return new(fields.GetValueOrDefault("codec_name", ""), fields.GetValueOrDefault("extradata_hash", ""),
                OptionalInt("width"), OptionalInt("height"), fields.GetValueOrDefault("pix_fmt", ""), new(n, d),
                fields.GetValueOrDefault("r_frame_rate", ""), OptionalInt("sample_rate"), Layout(),
                p.Count, p.First, p.End, p.Duration, p.Key, p.Monotonic)
                { ContinuousVideo = p.Continuous && p.IncreasingPts && fields.GetValueOrDefault("codec_type") == "video",
                    RegularAac = p.RegularAac && !p.InferredDuration && n == 1 && d == 1000 &&
                        fields.GetValueOrDefault("codec_name") == "aac" && fields.GetValueOrDefault("profile") == "LC" &&
                        OptionalInt("sample_rate") == 48000 && Layout() == "stereo",
                    PacketHash = p.HashComplete ? Convert.ToHexString(p.Hash.GetHashAndReset()) : "",
                    PresentationTimingHash = Convert.ToHexString(p.TimingHash.GetHashAndReset()) };
            int OptionalInt(string name) => fields.TryGetValue(name, out var value) && int.TryParse(value, out var parsed) ? parsed : 0;
            string Layout() => fields.GetValueOrDefault("channel_layout", "") is "" or "unknown"
                ? OptionalInt("channels") switch { 1 => "mono", 2 => "stereo", _ => "unknown" }
                : fields["channel_layout"];
        }
    }

    internal static bool AppendHash(IncrementalHash target, string hash)
    {
        Span<byte> bytes = stackalloc byte[32];
        if (hash.Length != 71 || !hash.StartsWith("SHA256:", StringComparison.Ordinal) ||
            Convert.FromHexString(hash.AsSpan(7), bytes, out _, out int written) != System.Buffers.OperationStatus.Done ||
            written != bytes.Length) return false;
        target.AppendData(bytes);
        return true;
    }

    private static ProjectRemuxIncompatibleException MissingDuration()
        => new("Packet duration is unavailable or ambiguous; verified rendering is required.");

    private static long Integer(Dictionary<string, string> fields, string name)
        => fields.TryGetValue(name, out var text) && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
            ? result : throw new InvalidDataException($"Missing packet {name}.");
    private sealed class PacketSummary : IDisposable
    {
        public void Dispose() { Hash.Dispose(); TimingHash.Dispose(); Tail?.Dispose(); }
        public PacketSummary? Tail;
        public string? LeadTiming;
        public readonly IncrementalHash Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public readonly IncrementalHash TimingHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public long? Origin;
        public Dictionary<string, string>? Pending;
        public long? ArrivalPts;
        public long LastInterval;
        public bool InferredDuration, IncreasingPts = true;
        public bool RegularAac = true, Continuous = true;
        public bool HashComplete = true;
        public long Count, Duration;
        public long First = long.MaxValue, End = long.MinValue;
        public long? Dts;
        public bool Key, Monotonic = true;
    }
}
