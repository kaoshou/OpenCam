// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using ScreenRecorder.Core.Enums;
using ScreenRecorder.Core.Interfaces;
using ScreenRecorder.Core.Models;
using ScreenRecorder.Media.Capture;
using ScreenRecorder.Media.Remux;
using ScreenRecorder.Platform.Linux;
using ScreenRecorder.Platform.Windows.Display;
using ScreenRecorder.UI.Views;
using ScreenRecorder.UI.ViewModels;

namespace ScreenRecorder.AnnotationDesktopProbe;

// Run only on the disposable, single-display CI desktop.
public sealed class MonitorProbe : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        base.OnFrameworkInitializationCompleted();
        var desktop = (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!;
        Dispatcher.UIThread.Post(async () =>
        {
            try { await Verify(desktop.Args![1]); desktop.Shutdown(0); }
            catch (Exception error) { Console.Error.WriteLine(error); desktop.Shutdown(1); }
        });
    }

    private static async Task Click(Control control)
    {
        var point = control.PointToScreen(new Point(control.Bounds.Width/2, control.Bounds.Height/2));
        if (OperatingSystem.IsWindows())
            await ProbeApp.Native.Click(point);
        else
        {
            var top = (Window)TopLevel.GetTopLevel(control)!;
            Console.WriteLine($"Click {control.Name} point={point}, control={control.Bounds}, window={top.Position} {top.Bounds}, target={top.TryGetPlatformHandle()?.Handle}");
            using var click = Process.Start("xdotool", $"mousemove {point.X} {point.Y} sleep 0.3 getmouselocation mousedown 1 sleep 0.1 mouseup 1")!;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await click.WaitForExitAsync(deadline.Token);
            if (click.ExitCode != 0) throw new IOException("Desktop input failed.");
        }
        await Task.Delay(350);
    }

    private static async Task Verify(string output)
    {
        var vm = new MainViewModel(forScreenshot: true);
        var main = new MainWindow { DataContext = vm };
        main.Show();
        var screen = main.Screens.All.Single();
        var bounds = screen.Bounds;
        var work = screen.WorkingArea;
        vm.IsCustomRegion = true;
        vm.RegionX = bounds.X;
        vm.RegionY = bounds.Y;
        vm.RegionWidth = bounds.Width;
        vm.RegionHeight = bounds.Height;
        var fixture = new Window { Title = "OpenCam monitor test", SystemDecorations = SystemDecorations.None,
            Background = Brushes.White, Position = work.Position, Width = work.Width/screen.Scaling - 16,
            Height = work.Height/screen.Scaling - 16, WindowStartupLocation = WindowStartupLocation.Manual };
        main.WindowState = WindowState.Minimized;
        fixture.Show();
        await Task.Delay(500);
        vm.IsRecording = true;
        await Task.Delay(500);
        var bar = main.CurrentMonitorBar ?? throw new Exception("Monitor did not appear.");
        if (main.WindowState != WindowState.Minimized || !bar.IsVisible) throw new Exception("Minimize failed.");
        var pin = bar.FindControl<ToggleButton>("Pin")!;
        var controls = bar.FindControl<WrapPanel>("Controls")!;
        await Click(pin);
        if (vm.MonitorBarPinned || controls.IsVisible) throw new Exception("Unpin did not collapse the bar.");
        await Click(bar.FindControl<Button>("Summary")!);
        if (!controls.IsVisible) throw new Exception("Timer did not expand the bar.");
        await Click(pin);
        if (!vm.MonitorBarPinned || !controls.IsVisible) throw new Exception("Pin did not keep the controls expanded.");
        var more = bar.FindControl<ToggleButton>("More")!;
        await Click(more);
        if (more.IsChecked != true) throw new Exception("More did not receive baseline click.");
        await Click(bar.FindControl<Button>("Annotations")!);
        await Task.Delay(400);
        var windows = ((IClassicDesktopStyleApplicationLifetime)Current!.ApplicationLifetime!).Windows;
        if (!windows.Any(w => w.Title == "OpenCam Annotations" && w.IsVisible)) throw new Exception("Annotation surface missing.");
        // The window can collapse when focus moves. Check the actual state change.
        windows.Single(w => w.GetType().Name == "AnnotationToolbar").Position = new(work.X + 20, work.Y + 320);
        var previous = more.IsChecked;
        await Click(more);
        if (more.IsChecked == previous) throw new Exception("Drawing intercepted the monitor click.");
        if (more.IsChecked != true) await Click(more);
        await Click(bar.FindControl<Button>("HideBar")!);
        if (main.CurrentMonitorBar != null) throw new Exception("Monitor did not hide.");
        main.RecallMonitorBar();
        await Task.Delay(450);
        bar = main.CurrentMonitorBar ?? throw new Exception("Monitor was not recalled.");
        more = bar.FindControl<ToggleButton>("More")!;
        await Click(more);
        if (more.IsChecked != true) throw new Exception("Recalled monitor did not receive click.");
        Console.WriteLine("PASS: minimized main window, native monitor and annotation click routing, hide and recall.");

        string runtimeRoot = Path.Combine(AppContext.BaseDirectory, "obs-runtime");
        var runtime = ObsRuntime.TryLoad(runtimeRoot) ?? throw new IOException("Packaged runtime missing.");
        IDisplayService displays = OperatingSystem.IsWindows() ? new WindowsDisplayService() : new LinuxDesktopCatalog();
        var monitor = displays.GetMonitors().Single();
        var id = ((IRecordingDisplayIdentityService)displays).GetRecordingDisplayIdentity(monitor)
            ?? throw new IOException("Cannot resolve capture display.");
        await using var engine = new ObsScreenRecorderEngine(runtime.HelperPath, runtime.Root,
            (_, _, _) => monitor with { DeviceName = id }, allowCompatibilityFallback: false);
        var region = new CaptureRegion(work.X + (work.Width-800)/2, work.Y, 800, 220);
        Directory.CreateDirectory(output);
        var center = more.PointToScreen(new Point(more.Bounds.Width/2, more.Bounds.Height/2));
        File.WriteAllText(Path.Combine(output, "button-position.txt"), $"{center.X-region.X} {center.Y-region.Y}");
        var mkv = Path.Combine(output, "monitor.mkv");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        await engine.StartRecordingAsync(mkv, new RecordingConfiguration { AudioSource = AudioSourceType.None, Fps = 20 }, region, timeout.Token);
        Console.WriteLine($"Native capture: {engine.ActiveCapture?.Backend}");
        try
        {
            // A white baseline and a green final frame distinguish a hidden bar from a blank capture.
            await Task.Delay(1600);
            fixture.Background = Brushes.Lime;
            await Task.Delay(1600);
        }
        finally { await engine.StopRecordingAsync(); }
        var ffmpeg = OperatingSystem.IsWindows() ? Path.Combine(AppContext.BaseDirectory,"ffmpeg.exe") : "/usr/bin/ffmpeg";
        if (!await new StreamCopyRemuxer(ffmpeg).RemuxToMp4Async(mkv, Path.Combine(output, "monitor.mp4")))
            throw new IOException("MP4 remux failed.");
        vm.IsRecording = false;
        main.Close();
        fixture.Close();
    }
}
