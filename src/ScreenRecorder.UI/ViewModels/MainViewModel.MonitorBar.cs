// SPDX-License-Identifier: AGPL-3.0-or-later
using Avalonia;
using ScreenRecorder.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ScreenRecorder.UI.ViewModels;

public partial class MainViewModel
{
    [ObservableProperty] private bool _monitorBarEnabled = true;
    [ObservableProperty] private string? _monitorAlert;
    public bool MonitorBarPinned { get; private set; } = true;
    public double MonitorBarOffset { get; private set; } = .5;

    internal CaptureRegion? MonitorCaptureBounds => _actualCapture?.OutputBounds;

    internal PixelRect? GetMonitorBarDesktopBounds()
    {
        var monitors = GetCurrentMonitors();
        var selected = monitors.FirstOrDefault(m => m.Index == SelectedMonitor?.Index);
        var region = MonitorCaptureBounds ?? (IsCustomRegion
            ? new CaptureRegion(RegionX, RegionY, RegionWidth, RegionHeight) : selected?.Bounds);
        if (region is not { IsValid: true }) return null;
        var rect = new PixelRect(region.X, region.Y, region.Width, region.Height);
        if (!OperatingSystem.IsMacOS()) return rect;

        // CoreGraphics capture bounds use each display's physical pixels.
        // Avalonia's macOS desktop bounds (including negative origins) are in points.
        var owner = monitors.FirstOrDefault(m => m.Bounds == region) ??
            monitors.FirstOrDefault(m => new PixelRect(m.Bounds.X, m.Bounds.Y, m.Bounds.Width, m.Bounds.Height).Contains(rect));
        if (owner == null || owner.DpiScaling <= 0) return rect;
        var bounds = owner.Bounds;
        return new PixelRect((int)Math.Round(bounds.X / owner.DpiScaling), (int)Math.Round(bounds.Y / owner.DpiScaling),
            (int)Math.Round(bounds.Width / owner.DpiScaling), (int)Math.Round(bounds.Height / owner.DpiScaling));
    }

    public void SaveMonitorPlacement(bool pinned, double offset)
    {
        MonitorBarPinned = pinned;
        MonitorBarOffset = Math.Clamp(offset, 0, 1);
        PersistUserSettings();
    }
}
