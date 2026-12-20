// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Diagnostics;
using ScreenRecorder.Core.Localization;

namespace ScreenRecorder.UI.Services;

internal static class PlatformFolderOpener
{
    internal static ProcessStartInfo? BuildStartInfo(
        bool isWindows,
        bool isMacOS,
        string? lastOutputFilePath,
        string outputDirectory,
        bool revealLastOutput = false,
        bool isLinux = false)
    {
        var hasFile = revealLastOutput &&
            !string.IsNullOrWhiteSpace(lastOutputFilePath) &&
            File.Exists(lastOutputFilePath);
        var target = hasFile ? lastOutputFilePath! : outputDirectory;
        if (!hasFile && !Directory.Exists(target))
        {
            return null;
        }

        var info = new ProcessStartInfo { UseShellExecute = false };
        if (isMacOS)
        {
            info.FileName = "/usr/bin/open";
            if (hasFile)
            {
                info.ArgumentList.Add("-R");
            }

            info.ArgumentList.Add(target);
            return info;
        }

        if (isWindows)
        {
            info.FileName = "explorer.exe";
            info.ArgumentList.Add(hasFile ? "/select," + target : target);
            return info;
        }

        if (isLinux)
        {
            // xdg-open opens media files in their player, not their containing folder.
            // Absolute paths also prevent a leading dash from becoming an option.
            info.FileName = "xdg-open";
            info.ArgumentList.Add(hasFile
                ? Path.GetDirectoryName(Path.GetFullPath(target))!
                : Path.GetFullPath(target));
            return info;
        }

        return null;
    }

    internal static (bool Success, string? Error) TryOpen(
        string? lastOutputFilePath,
        string outputDirectory,
        bool revealLastOutput = false)
    {
        try
        {
            var startInfo = BuildStartInfo(
                OperatingSystem.IsWindows(),
                OperatingSystem.IsMacOS(),
                lastOutputFilePath,
                outputDirectory, revealLastOutput, isLinux: OperatingSystem.IsLinux());
            if (startInfo is null)
            {
                return (false, LocalizationService.Instance["OutputFolderUnavailable"]);
            }

            using var process = Process.Start(startInfo);
            return process is null
                ? (false, LocalizationService.Instance["FileManagerUnavailable"])
                : (true, null);
        }
        catch (Exception ex)
        {
            Trace.TraceError("Unable to open output location: {0}", ex);
            return (false, ex.Message);
        }
    }
}
