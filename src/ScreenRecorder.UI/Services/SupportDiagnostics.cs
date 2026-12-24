// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using ScreenRecorder.Core;
using ScreenRecorder.Infrastructure.Session;
using ScreenRecorder.Infrastructure.Storage;

namespace ScreenRecorder.UI.Services;

internal static class SupportDiagnostics
{
    internal const int MaximumLogBytes = 2 * 1024 * 1024;
    internal const string ReleasesUrl = "https://github.com/kaoshou/OpenCam/releases/latest";
    internal static string LogDirectory => Path.Combine(UserDataPaths.LocalApplicationData, "ScreenRecorder", "Logs");

    internal static string EnvironmentSummary()
    {
        var session = OperatingSystem.IsLinux() ? Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") : null;
        session = session is "x11" or "wayland" ? session : "not reported";
        return $"OpenCam {ProductInfo.PackageDisplayVersion}\nOS: {RuntimeInformation.OSDescription}\n" +
            $"Architecture: {RuntimeInformation.OSArchitecture} / Process: {RuntimeInformation.ProcessArchitecture}\n" +
            $".NET: {RuntimeInformation.FrameworkDescription}\nCapture core: OBS/libobs\nDesktop session: {session}\n" +
            ScreenRecorder.UI.Projects.EditorRequestMetrics.Shared.Describe();
    }

    internal static async Task<IReadOnlyDictionary<string, string>> ExportAsync(string logDirectory, string destination, string summary, DateTime today,
        CancellationToken ct = default)
    {
        var full = Path.GetFullPath(destination);
        if (!string.Equals(Path.GetExtension(full), ".zip", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a new .zip file.");
        using var parent = BoundDirectory.Open(Path.GetDirectoryName(full)!);
        var name = Path.GetFileName(full);
        var preview = new Dictionary<string, string>();
        var created = false;
        try
        {
            using (var output = parent.CreateNew(name))
            {
                created = true;
                using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
                async Task AddTextAsync(string entryName, string text, CancellationToken token)
                {
                    using var stream = zip.CreateEntry(entryName, CompressionLevel.Fastest).Open();
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(text), token);
                    preview.Add(entryName, text);
                }
                await AddTextAsync("environment.txt", summary, ct);
                var included = 0; var omitted = 0;
                if (Directory.Exists(logDirectory))
                {
                    using var logs = BoundDirectory.Open(logDirectory);
                    // Exactly four dates, direct children only. Never walk a project directory.
                    for (var day = 0; day < 4; day++)
                    {
                        var leaf = "app-" + today.Date.AddDays(-day).ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log";
                        FileStream source;
                        try { source = logs.Read(leaf, shareWrite: true); }
                        catch (InvalidDataException) { omitted++; continue; }
                        catch (IOException) { omitted++; continue; }
                        catch (UnauthorizedAccessException) { omitted++; continue; }
                        using (source)
                        {
                            var length = source.Length;
                            if (length > MaximumLogBytes) { omitted++; continue; }
                            // Limit even an actively growing log to its observed size.
                            var buffer = new byte[(int)length];
                            var count = await source.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken: ct);
                            if (count != length) { omitted++; continue; }
                            var summaryText = SharedLogSummary.Format(buffer, ct);
                            await AddTextAsync("logs/" + leaf, summaryText, ct);
                            included++;
                        }
                    }
                }
                await AddTextAsync("README.txt",
                    "OpenCam diagnostics — review before sharing. No files are uploaded automatically.\n" +
                    "Contains an environment summary and up to four recent app logs (maximum 2 MiB each).\n" +
                    "Recordings, audio, subtitles, projects and settings are not collected.\n" +
                    "Logs only retain timestamps, levels, selected events and metrics. Local logs are unchanged.\n" +
                    $"Included logs: {included}; unavailable/oversized/unsafe logs omitted: {omitted}.\n", ct);
            }
        }
        catch
        {
            if (created)
                try { parent.DeleteOwnedFile(name); }
                catch (Exception cleanup) { Serilog.Log.Warning(cleanup, "Could not remove incomplete diagnostics archive"); }
            throw;
        }
        return preview;
    }
}
