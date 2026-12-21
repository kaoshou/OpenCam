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
        CancellationToken ct, Action<int, long, long>? observe = null, Action<int, string>? observeHash = null, ProjectClip? range = null,
        bool stagedMp4 = false)
    {
        ProjectSourceEvidence? evidence = null;
        await process.RunStreamingAsync(ProjectMediaJob.InspectPackets(source.Length, stagedMp4), source,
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

    // Only for our own two-track MP4. Track callbacks are independent; each
    // stream has exactly one producer and retains its original packet order.
    internal static async Task<ProjectSourceEvidence> InspectTracksAsync(
        IProjectStreamingMediaProcess video, FileStream picture, IProjectStreamingMediaProcess audio,
        FileStream sound, CancellationToken ct, Action<int, long, long> observe, Action<int, string> observeHash)
    {
        async Task<ProjectStreamEvidence> Inspect(IProjectStreamingMediaProcess worker, FileStream file, int index)
        {
            ProjectStreamEvidence? track = null;
            await worker.RunStreamingAsync(ProjectMediaJob.InspectPackets(file.Length, true, index), file,
                async (stream, token) => await ParseCoreAsync(stream, token, observe, observeHash, [],
                    index, value => track = value), ct);
            return track ?? throw new InvalidDataException("Missing staged MP4 stream.");
        }
        var videoTask = Inspect(video, picture, 0);
        var audioTask = Inspect(audio, sound, 1);
        await ProjectMediaJob.CompleteAllAsync([videoTask, audioTask]);
        return new(await videoTask, await audioTask);
    }

    private static async Task<ProjectSourceEvidence[]> ParseCoreAsync(Stream stream, CancellationToken ct,
        Action<int, long, long>? observe, Action<int, string>? observeHash, IReadOnlyList<ProjectClip> ranges,
        int? selected = null, Action<ProjectStreamEvidence>? track = null)
    {
        bool twoStreams = false;
        // Decode probe output once per source. The full stream owns duration
        // inference, while each retained window has independent rolling hashes.
        var packets = new Dictionary<int, PacketSummary>();
        var windows = ranges.Select(_ => new PacketSummary()).ToArray();
        var streams = new Dictionary<int, Dictionary<string, string>>();
        double formatStart = 0;
        var line = new char[512];
        int used = 0;
        using var reader = new StreamReader(stream, Encoding.UTF8, false, 16384, leaveOpen: true);
        var buffer = new char[16384];
        int count;
        try
        {
            while ((count = await reader.ReadAsync(buffer.AsMemory(), ct)) != 0)
            {
                int start = 0;
                while (start < count)
                {
                    int length = buffer.AsSpan(start, count - start).IndexOf('\n');
                    bool complete = length >= 0;
                    if (!complete) length = count - start;
                    if (used + length > 65536) throw new InvalidDataException("Probe line exceeded limit.");
                    if (used == 0 && complete)
                        ReadLine(buffer.AsSpan(start, length).TrimEnd('\r'));
                    else
                    {
                        if (line.Length < used + length) Array.Resize(ref line, Math.Max(used + length, line.Length * 2));
                        buffer.AsSpan(start, length).CopyTo(line.AsSpan(used));
                        used += length;
                        if (complete) { ReadLine(line.AsSpan(0, used).TrimEnd('\r')); used = 0; }
                    }
                    start += length + 1;
                }
            }
            if (used > 0) ReadLine(line.AsSpan(0, used).TrimEnd('\r'));
            if (selected is int id)
            {
                if (!twoStreams || streams.Count != 1 || !streams.TryGetValue(id, out var fields) ||
                    fields.GetValueOrDefault("codec_type") != (id == 0 ? "video" : "audio"))
                    throw new InvalidDataException("Unexpected track layout in staged MP4.");
                track!(Build(new(id, fields)));
                return [];
            }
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

        void ReadLine(ReadOnlySpan<char> text)
        {
            if (text.StartsWith("packet|", StringComparison.Ordinal) || text.SequenceEqual("packet"))
            {
                ReadPacket(text);
                return;
            }
            if (text.IsEmpty) return;
            var parts = text.ToString().Split('|');
            if (parts[0] is not ("stream" or "format")) return;
            var values = new Dictionary<string, string>();
            foreach (var field in parts.Skip(1))
            {
                var pair = field.Split('=', 2);
                if (pair.Length == 2) values[pair[0]] = pair[1];
            }
            if (parts[0] == "format")
            {
                twoStreams = values.GetValueOrDefault("nb_streams") == "2";
                // Valid short/video-only Matroska can report N/A. That cannot certify
                // remux timing; use the fully decoded render path, never guess zero.
                if (values.GetValueOrDefault("start_time") is null or "N/A")
                    throw new ProjectRemuxIncompatibleException("Format start time cannot certify fast export.");
                if (!double.TryParse(values.GetValueOrDefault("start_time"), NumberStyles.Float, CultureInfo.InvariantCulture, out formatStart) ||
                    !double.IsFinite(formatStart)) throw new InvalidDataException("Missing format start time.");
                return;
            }
            var index = checked((int)Integer(values, "index"));
            if (index is < 0 or > 15) throw new InvalidDataException("Unexpected stream index.");
            streams.Add(index, values);
        }

        void ReadPacket(ReadOnlySpan<char> text)
        {
            var packet = Packet.Parse(text, out int index, out long? duration);
            if (selected.HasValue && selected != index)
                throw new InvalidDataException("Unexpected packet in staged MP4 track.");
            if (!packets.TryGetValue(index, out var summary)) packets.Add(index, summary = new());
            var pts = packet.Pts;
            if (summary.ArrivalPts is { } previousPts)
            {
                if (pts <= previousPts) summary.IncreasingPts = false;
                else summary.LastInterval = checked(pts - previousPts);
            }
            summary.ArrivalPts = pts;
            if (summary.Pending is { } pending)
            {
                if (!summary.IncreasingPts) throw MissingDuration();
                Record(index, summary, pending, checked(pts - pending.Pts));
                summary.Pending = null;
            }
            if (duration is null)
            {
                summary.InferredDuration = true;
                if (!summary.IncreasingPts) throw MissingDuration();
                summary.Pending = packet;
                return;
            }
            Record(index, summary, packet, duration.Value);
        }

        void Record(int index, PacketSummary summary, Packet packet, long duration)
        {
            var pts = packet.Pts;
            if (index == 0 && windows.Length > 0)
            {
                // No reordered frames, hidden preroll or partial first/last frame.
                // Hash only the exact retained packets, not deleted material.
                if (!summary.IncreasingPts || !packet.MatchingDts || packet.Corrupt)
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
                    if (window.Count > 0 && !window.Key && window.Tail is null && packet.Key)
                    {
                        window.LeadTiming = Convert.ToHexString(window.TimingHash.GetCurrentHash());
                        window.Tail = new();
                    }
                    if (window.Tail is not null) Accumulate(window.Tail, packet, duration);
                    Accumulate(window, packet, duration);
                }
                if (!retained) return;
            }
            else Accumulate(summary, packet, duration);
            observeHash?.Invoke(index, packet.Hash);
            observe?.Invoke(index, pts, duration);
        }

        static void Accumulate(PacketSummary summary, Packet packet, long duration)
        {
            var pts = packet.Pts;
            summary.Origin ??= pts;
            if (summary.Count == 0) summary.InitialSkipSamples = packet.SkipSamples;
            else if (packet.SkipSamples != 0) summary.InitialSkipSamples = -1;
            Span<byte> timestamp = stackalloc byte[8];
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(timestamp, checked(pts - summary.Origin.Value));
            summary.TimingHash.AppendData(timestamp);
            if (summary.Count == 0) summary.Key = packet.Key;
            if (summary.Count != 0 && summary.End != pts) summary.Continuous = false;
            summary.First = Math.Min(summary.First, pts);
            summary.End = Math.Max(summary.End, checked(pts + duration));
            summary.Duration = Math.Max(summary.Duration, duration);
            // Matroska rounds each 1024-sample AAC packet to milliseconds.
            // Check against the absolute grid so a dropped packet cannot be
            // hidden by an apparently plausible total track duration.
            // Some OBS Matroska recordings start the audio at zero and truncate
            // every timestamp. Certify this separately, never mix rounding rules.
            if (summary.FloorTimestampAac)
                summary.FloorTimestampAac = pts == checked(summary.Count * ProjectSmartJoin.Unit) / 48 &&
                    duration == 21 && packet.MatchingDts && !packet.Corrupt && packet.ValidPadding;
            // On a 21 ms offset clock the first packet straddles the picture
            // origin. Exclude it and both splice guards. Delay the trailing
            // guard in a fixed queue, so even long recordings need one scan.
            if (summary.FloorTimestampAac && summary.HashComplete && summary.Count > ProjectSmartJoin.Warmup)
            {
                summary.Recent.Enqueue(packet.Hash);
                if (summary.Recent.Count > ProjectSmartJoin.Warmup)
                    summary.HashComplete = AppendHash(summary.BodyHash, summary.Recent.Dequeue());
            }
            if (summary.RegularAac)
            {
                var frame = summary.Count - (summary.Origin == -21 ? 1 : 0);
                // ffprobe 7 reports the pre-roll as negative media time only.
                // Newer probes additionally identify the decoder skip samples.
                summary.RegularAac = summary.Origin is -21 or 0 &&
                    pts == (long)Math.Round(frame * 1024m / 48) &&
                    packet.MatchingDts && !packet.Corrupt && packet.ValidPadding;
            }
            summary.Count = checked(summary.Count + 1);
            if (!AppendHash(summary.Hash, packet.Hash)) summary.HashComplete = false;
            if (summary.FloorTimestampAac && summary.HashComplete && summary.Count == ProjectSmartJoin.Warmup + 1)
                summary.HeadHash = Convert.ToHexString(summary.Hash.GetCurrentHash());
            if (packet.Dts is { } dts)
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
            var aacClock = !p.InferredDuration && n == 1 && d == 1000 &&
                fields.GetValueOrDefault("codec_name") == "aac" && fields.GetValueOrDefault("profile") == "LC" &&
                OptionalInt("sample_rate") == 48000 && Layout() == "stereo";
            return new(fields.GetValueOrDefault("codec_name", ""), fields.GetValueOrDefault("extradata_hash", ""),
                OptionalInt("width"), OptionalInt("height"), fields.GetValueOrDefault("pix_fmt", ""), new(n, d),
                fields.GetValueOrDefault("r_frame_rate", ""), OptionalInt("sample_rate"), Layout(),
                p.Count, p.First, p.End, p.Duration, p.Key, p.Monotonic)
                { ContinuousVideo = p.Continuous && p.IncreasingPts && fields.GetValueOrDefault("codec_type") == "video",
                    InitialSkipSamples = p.InitialSkipSamples,
                    RegularAac = p.RegularAac && aacClock,
                    FloorTimestampAac = p.FloorTimestampAac && aacClock,
                    OffsetHeadHash = p.FloorTimestampAac && aacClock && p.HashComplete ? p.HeadHash : "",
                    OffsetBodyHash = p.FloorTimestampAac && aacClock && p.HashComplete && p.Count > 2 * ProjectSmartJoin.Warmup + 1
                        ? Convert.ToHexString(p.BodyHash.GetHashAndReset()) : "",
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
    // A packet can be deferred until its successor supplies the missing
    // duration. Keep only parsed values and an owned hash across buffer reads.
    private readonly record struct Packet(long Pts, long? Dts, bool MatchingDts, bool Key, bool Corrupt,
        bool ValidPadding, string Hash, int SkipSamples)
    {
        public static Packet Parse(ReadOnlySpan<char> line, out int index, out long? duration)
        {
            ReadOnlySpan<char> stream = default, pts = default, dts = default, flags = default, hash = default;
            ReadOnlySpan<char> length = "N/A";
            string? skip = null, sideSkip = null, discard = null, sideDiscard = null;
            var fields = line.Split('|');
            while (fields.MoveNext())
            {
                var field = line[fields.Current];
                var eq = field.IndexOf('=');
                if (eq < 0) continue;
                var value = field[(eq + 1)..];
                switch (field[..eq])
                {
                    case "stream_index": stream = value; break;
                    case "pts": pts = value; break;
                    case "dts": dts = value; break;
                    case "duration": length = value; break;
                    case "flags": flags = value; break;
                    case "data_hash": hash = value; break;
                    case "skip_samples": skip = value.ToString(); break;
                    case "discard_padding": discard = value.ToString(); break;
                    case "side_datum/skip_samples:skip_samples": sideSkip = value.ToString(); break;
                    case "side_datum/skip_samples:discard_padding": sideDiscard = value.ToString(); break;
                }
            }
            if (!int.TryParse(stream, NumberStyles.Integer, CultureInfo.InvariantCulture, out index) || index is < 0 or > 15)
                throw new InvalidDataException("Unexpected stream index.");
            if (!long.TryParse(pts, NumberStyles.Integer, CultureInfo.InvariantCulture, out var start))
                throw new InvalidDataException("Missing packet pts.");
            duration = null;
            if (!length.SequenceEqual("N/A"))
            {
                if (!long.TryParse(length, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n <= 0)
                    throw MissingDuration();
                duration = n;
            }
            var padding = (sideDiscard ?? discard ?? "0") == "0" &&
                ((sideSkip ?? skip) is not { } samples || samples == (start == -21 ? "1024" : "0"));
            long? decode = long.TryParse(dts, NumberStyles.Integer, CultureInfo.InvariantCulture, out var timestamp)
                ? timestamp : null;
            int skipped = 0;
            if ((sideSkip ?? skip) is { } valueText &&
                !int.TryParse(valueText, NumberStyles.None, CultureInfo.InvariantCulture, out skipped))
                skipped = -1;
            // MP4 may explicitly mark the unused tail of its last short
            // access unit. Its duration is also checked against the plan.
            if ((sideDiscard ?? discard) is { } tail && tail != "0" &&
                (!int.TryParse(tail, NumberStyles.None, CultureInfo.InvariantCulture, out var unused) ||
                    duration != ProjectSmartJoin.Unit - unused)) skipped = -1;
            return new(start, decode, pts.SequenceEqual(dts), flags.Contains('K'), flags.Contains('C'), padding, hash.ToString(), skipped);
        }
    }

    private sealed class PacketSummary : IDisposable
    {
        public void Dispose() { Hash.Dispose(); TimingHash.Dispose(); BodyHash.Dispose(); Tail?.Dispose(); }
        public readonly Queue<string> Recent = new();
        public readonly IncrementalHash BodyHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public PacketSummary? Tail;
        public string HeadHash = "";
        public string? LeadTiming;
        public readonly IncrementalHash Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public readonly IncrementalHash TimingHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public long? Origin;
        public int InitialSkipSamples;
        public Packet? Pending;
        public long? ArrivalPts;
        public long LastInterval;
        public bool InferredDuration, IncreasingPts = true;
        public bool FloorTimestampAac = true;
        public bool RegularAac = true, Continuous = true;
        public bool HashComplete = true;
        public long Count, Duration;
        public long First = long.MaxValue, End = long.MinValue;
        public long? Dts;
        public bool Key, Monotonic = true;
    }
}
