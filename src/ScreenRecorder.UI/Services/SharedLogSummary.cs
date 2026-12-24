// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text;
using System.Text.RegularExpressions;

namespace ScreenRecorder.UI.Services;

// Only copy fixed vocabulary and typed counters. New message formats, exception
// details and continuations never fall back to raw text in a shareable archive.
internal static partial class SharedLogSummary
{
    [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{3} [+-][0-9]{2}:[0-9]{2} \[(?:VRB|DBG|INF|WRN|ERR|FTL)\]")]
    private static partial Regex Header();

    [GeneratedRegex(@"^(?:Recording native startup|Recording startup stage|Recording performance|Audio startup stage|Project export (?:phase|step|timing)|FFmpeg startup rejected|Recording helper startup failed)\b")]
    private static partial Regex EventName();

    [GeneratedRegex(@"(?:^|[ ,;{])((?:[eE]lapsedMs|[fF]rames|[bB]ytes|LaggedFrames|ExitCode|RecentOutputFps|OutputFps|DurationMs)=-?[0-9]{1,14}(?:\.[0-9]{1,6})?|(?:[cC]ompleted|Available|SystemSamples|MicrophoneSamples|Trial|Pinned)=(?:True|False|true|false)|(?:code=)?(?:capture_start_timeout|audio_source_stalled|audio_device_identity|display_identity|capture_source|audio_sources|source_wait))(?=[ ,;)}]|$)")]
    private static partial Regex Metric();

    public static string Format(byte[] bytes, CancellationToken ct)
    {
        var result = new StringBuilder();
        using var lines = new StringReader(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'));
        while (lines.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            var header = Header().Match(line);
            if (!header.Success) continue;
            result.Append(header.Value);
            var message = line[header.Length..].TrimStart();
            var name = EventName().Match(message);
            if (name.Success)
            {
                result.Append(' ').Append(name.Value);
                foreach (Match match in Metric().Matches(message))
                    result.Append(' ').Append(match.Groups[1].Value);
            }
            result.Append('\n');
        }
        return result.ToString();
    }
}
