// SPDX-License-Identifier: AGPL-3.0-or-later
namespace ScreenRecorder.UI.ViewModels;

/// <summary>Keep the waveform during brief speech gaps. Never smooth faults or change recording state.</summary>
internal sealed class QuietAudioIndicator
{
    private TimeSpan? _lastSound;
    public bool ShowQuiet { get; private set; }

    public void Update(bool live, bool quiet, TimeSpan now)
    {
        if (live) _lastSound = now;
        else if (!quiet || now < _lastSound) _lastSound = null;
        ShowQuiet = quiet && (_lastSound is not { } last || now - last >= TimeSpan.FromMilliseconds(1200));
    }
}
