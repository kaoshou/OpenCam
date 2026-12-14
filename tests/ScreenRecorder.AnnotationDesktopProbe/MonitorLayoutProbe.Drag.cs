// SPDX-License-Identifier: AGPL-3.0-or-later
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform;
using ScreenRecorder.UI.ViewModels;
using ScreenRecorder.UI.Views;

namespace ScreenRecorder.AnnotationDesktopProbe;

public sealed partial class MonitorLayoutProbe
{
    // Runs with real WindowServer displays and the normal recording-state UI.
    private static async Task VerifyMonitorDrag()
    {
        var vm = new MainViewModel(forScreenshot: true) { MonitorBarEnabled = true };
        var main = new MainWindow { DataContext = vm };
        try
        {
            main.Show();
            var retina = main.Screens.All.Single(s => s.DisplayName == "OpenCam Retina Test");
            var primary = main.Screens.Primary!;
            var monitor = vm.GetCurrentMonitors().Single(m => !m.IsPrimary);
            vm.SelectedMonitor = vm.AvailableMonitors.Single(item => item.Index == monitor.Index);
            vm.IsCustomRegion = false;
            vm.IsRecording = true;
            Console.WriteLine($"Recording selection={vm.SelectedMonitor?.Index}, device={monitor.Bounds}@{monitor.DpiScaling}, desktop={vm.GetMonitorBarDesktopBounds()}, source={retina.Bounds}");
            await CheckScreen(retina);

            var summary = main.CurrentMonitorBar!.FindControl<Button>("Summary")!;
            var start = summary.PointToScreen(new Point(summary.Bounds.Width / 2, summary.Bounds.Height / 2));
            var end = new PixelPoint(primary.WorkingArea.X + primary.WorkingArea.Width / 2, primary.WorkingArea.Y + 60);
            PostMouse(5, start);
            await Task.Delay(100);
            PostMouse(1, start);
            try
            {
                for (int step = 1; step <= 12; step++)
                {
                    PostMouse(6, new PixelPoint(start.X + (end.X - start.X) * step / 12, start.Y + (end.Y - start.Y) * step / 12));
                    await Task.Delay(40);
                }
            }
            finally { PostMouse(2, end); }

            await CheckScreen(primary);
            if (vm.SelectedMonitor?.Index != monitor.Index) throw new Exception("Moving the bar changed the capture selection.");
            main.CurrentMonitorBar!.RefreshTargetScreen();
            vm.IsPaused = true;
            vm.IsRecording = false;
            await CheckScreen(primary);
            main.CurrentMonitorBar!.FindControl<Button>("HideBar")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            main.RecallMonitorBar();
            await CheckScreen(primary);
            vm.IsPaused = false;
            await Task.Delay(150);
            if (main.CurrentMonitorBar != null) throw new Exception("Monitor remained open after stopping.");
            vm.UpdateCustomRegion(monitor.Bounds.X + 80, monitor.Bounds.Y + 80, 320, 240);
            vm.IsRecording = true;
            await CheckScreen(retina);
            Console.WriteLine("PASS: monitor starts on selected display, native drag crosses screens, pause and recall preserve destination, new region recording resets placement.");

            async Task CheckScreen(Screen expected)
            {
                await Task.Delay(300);
                var bar = main.CurrentMonitorBar ?? throw new Exception("Monitor did not appear.");
                var screen = bar.Screens.ScreenFromWindow(bar);
                if (screen?.Bounds != expected.Bounds || bar.Position.Y != expected.WorkingArea.Y)
                    throw new Exception($"Monitor at {bar.Position} on {screen?.DisplayName}, expected top of {expected.DisplayName} ({expected.WorkingArea}), selection={vm.SelectedMonitor?.Index}, capture desktop={vm.GetMonitorBarDesktopBounds()}.");
            }
        }
        finally { vm.IsRecording = vm.IsPaused = false; main.Close(); }
    }

    private static void PostMouse(uint type, PixelPoint point)
    {
        var mouseEvent = CGEventCreateMouseEvent(0, type, new CGPoint(point.X, point.Y), 0);
        if (mouseEvent == 0) throw new InvalidOperationException("Cannot create native mouse event.");
        CGEventPost(1, mouseEvent);
        CFRelease(mouseEvent);
    }
}
