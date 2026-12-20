// SPDX-License-Identifier: AGPL-3.0-or-later
using Avalonia.Controls;

namespace ScreenRecorder.UI.Recording;

public partial class LiveAudioPanel : UserControl
{
    public LiveAudioPanel() => InitializeComponent();

    internal void InspectInput()
    {
        if (RetryMic.IsEffectivelyEnabled && RetryMic.IsEffectivelyVisible) RetryMic.Focus();
        else
        {
            Sources.IsChecked = true;
            Sources.Focus();
        }
    }
}
