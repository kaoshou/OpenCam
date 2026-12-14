// SPDX-License-Identifier: AGPL-3.0-or-later
using CommunityToolkit.Mvvm.ComponentModel;

namespace ScreenRecorder.UI.ViewModels;

public partial class MainViewModel
{
    [ObservableProperty] private bool _monitorBarEnabled = true;
    [ObservableProperty] private string? _monitorAlert;
    public bool MonitorBarPinned { get; private set; } = true;
    public double MonitorBarOffset { get; private set; } = .5;

    public void SaveMonitorPlacement(bool pinned, double offset)
    {
        MonitorBarPinned = pinned;
        MonitorBarOffset = Math.Clamp(offset, 0, 1);
        PersistUserSettings();
    }
}
