// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Diagnostics;
using System.Text.Json;
using ScreenRecorder.Core.Interfaces;
using ScreenRecorder.Core.Models;

namespace ScreenRecorder.Platform.macOS;

public class MacOsAudioDeviceService : IAudioDeviceService
{
    public IReadOnlyList<AudioDeviceOption> GetRecordingDevices() =>
        ReadInputs(MacOsMicrophoneSupport.HelperPath(AppContext.BaseDirectory));

    internal static IReadOnlyList<AudioDeviceOption> ReadInputs(string helper)
    {
        // Keep the old default token. Only a helper that can select a CoreAudio
        // input by UID also supports --list-inputs.
        var devices = new List<AudioDeviceOption> { new("0", "System default microphone", true, true) };
        if (!OperatingSystem.IsMacOS() || !File.Exists(helper)) return devices;
        try
        {
            using var child = Process.Start(new ProcessStartInfo(helper)
            {
                UseShellExecute = false, RedirectStandardOutput = true, ArgumentList = { "--list-inputs" }
            });
            if (child == null) return devices;
            var output = child.StandardOutput.ReadToEndAsync();
            if (!child.WaitForExit(2000))
            {
                child.Kill();
                return devices;
            }
            if (child.ExitCode != 0) return devices;
            using var doc = JsonDocument.Parse(output.GetAwaiter().GetResult());
            foreach (var entry in doc.RootElement.EnumerateArray())
            {
                var id = entry.GetProperty("id").GetString();
                var name = entry.GetProperty("name").GetString();
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) ||
                    id is "default" or "default_mic" || devices.Any(d => d.Id == id)) continue;
                devices.Add(new(id, name, false, true));
            }
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or
            InvalidOperationException or JsonException or KeyNotFoundException)
        {
            // Do not offer a partly enumerated device list.
            return devices.Take(1).ToArray();
        }
        return devices;
    }

    public IReadOnlyList<AudioDeviceOption> GetPlaybackDevices() => [];
}
