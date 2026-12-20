// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Diagnostics;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ScreenRecorder.Core.Localization;
using ScreenRecorder.UI.Recording;
using ScreenRecorder.UI.ViewModels;

namespace ScreenRecorder.AnnotationDesktopProbe;

public sealed partial class MonitorLayoutProbe : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        base.OnFrameworkInitializationCompleted();
        var desktop = (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!;
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                foreach (var language in Enum.GetValues<AppLanguage>())
                    await VerifyLanguage(language, desktop.Args![1]);
                if (OperatingSystem.IsMacOS() && desktop.Args![1] == "2")
                    await VerifyMonitorDrag();
                desktop.Shutdown(0);
            }
            catch (Exception error) { Console.Error.WriteLine(error); desktop.Shutdown(1); }
        });
    }

    private static async Task VerifyLanguage(AppLanguage language, string expectedScale)
    {
        var vm = new MainViewModel(forScreenshot: true);
        vm.Strings.CurrentLanguage = language;
        // Exercise the registered-key layout without installing a desktop shortcut.
        typeof(MainViewModel).GetProperty(nameof(vm.IsRecordingHotkeyRegistered))!.SetValue(vm, true);
        vm.IsRecording = true;
        vm.ScreenAnnotationsEnabled = true;
        vm.ElapsedTimeText = "12:34:56";
        vm.SetDocumentationRecordingAudioActivity();
        var main = new Window { Width = 100, Height = 100 };
        var bar = new RecordingMonitorBar(vm, main, () => { }, () => { });
        try
        {
            main.Show();
            if (expectedScale != "native")
            {
                double requested = double.Parse(expectedScale, CultureInfo.InvariantCulture);
                // macOS exposes desktop coordinates in points even on a Retina screen.
                // Select the WindowServer fixture by name and verify window backing scale after Show.
                var target = main.Screens.All.FirstOrDefault(s => OperatingSystem.IsMacOS()
                    ? s.DisplayName == "OpenCam Retina Test" : s.Scaling == requested)
                    ?? throw new InvalidOperationException($"No screen at {requested}x: {string.Join(", ", main.Screens.All.Select(s => $"{s.DisplayName}:{s.Bounds}@{s.Scaling}"))}");
                vm.IsCustomRegion = true;
                vm.RegionX = target.Bounds.X;
                vm.RegionY = target.Bounds.Y;
                vm.RegionWidth = target.Bounds.Width;
                vm.RegionHeight = target.Bounds.Height;
            }
            bar.Present(null);
            await Task.Delay(160);
            var area = bar.Screens.ScreenFromWindow(bar)!.WorkingArea;
            double scale = bar.RenderScaling;
            Console.WriteLine($"Checking {language}, {area}, render scale {scale}");
            if (expectedScale != "native" && scale != double.Parse(expectedScale, CultureInfo.InvariantCulture))
                throw new InvalidOperationException($"Expected scale {expectedScale}, got {scale}.");

            var more = bar.FindControl<ToggleButton>("More")!;
            more.IsChecked = true;
            more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var pin = bar.FindControl<ToggleButton>("Pin")!;
            int popupCount = 0;
            foreach (bool paused in new[] { false, true })
            {
                vm.IsRecording = !paused;
                vm.IsPaused = paused;
                pin.IsChecked = !paused;
                var alert = paused ? vm.Strings.GetFormatted("StatusDiskSpaceWarning", 1.5) : null;
                bar.Present(alert);
                await Task.Delay(160);
                bar.UpdateLayout();
                var expected = new List<string> { vm.PauseResumeButtonText, vm.PauseResumeHotkeyText, vm.Strings["AnnotationsPen"],
                    vm.Strings["StopRecording"], vm.Strings["MonitorBarHide"], vm.StatusBadgeText,
                    vm.ElapsedTimeText, vm.Strings["AudioMeterMicrophone"], vm.Strings["AudioMeterSystem"] };
                if (alert != null) expected.Add(alert);
                CheckText(bar, area, expected);
                var targets = bar.GetVisualDescendants().OfType<Control>()
                    .Where(c => c.IsEffectivelyVisible && ToolTip.GetTip(c) is string).ToList();
                if (targets.Count != 7 || !Equals(ToolTip.GetTip(pin),
                    vm.Strings[paused ? "MonitorBarPinAction" : "MonitorBarUnpinAction"]))
                    throw new InvalidOperationException($"Missing localized tooltips ({targets.Count}).");
                foreach (var target in targets)
                {
                    if (OperatingSystem.IsMacOS())
                    {
                        // Pointer-placed popups use the last mouse move received by the window.
                        var point = target.PointToScreen(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2));
                        PostMouse(5, point);
                        await Task.Delay(150);
                    }
                    ToolTip.SetIsOpen(target, true);
                    try
                    {
                        // A native popup may attach on a later dispatcher cycle.
                        var deadline = System.Diagnostics.Stopwatch.StartNew();
                        ToolTip? tip;
                        TopLevel? popup;
                        do
                        {
                            await Task.Delay(30);
                            tip = target.GetValue(ToolTipDiagnostics.ToolTipProperty) as ToolTip;
                            popup = tip is null ? null : TopLevel.GetTopLevel(tip);
                        } while ((popup is null || tip!.Bounds.Height <= 0) && deadline.ElapsedMilliseconds < 1000);
                        if (tip is null || popup is null || tip.Bounds.Height <= 0)
                            throw new InvalidOperationException($"Tooltip '{ToolTip.GetTip(target)}' did not appear for {language}, paused={paused}.");
                        if (popup.RenderScaling != scale)
                            throw new InvalidOperationException($"Tooltip '{ToolTip.GetTip(target)}' scale {popup.RenderScaling} at {tip.PointToScreen(default)}, monitor scale {scale} at {target.PointToScreen(default)}.");
                        popup.UpdateLayout();
                        CheckText(tip, area, [(string)ToolTip.GetTip(target)!]);
                        popupCount++;
                    }
                    finally { ToolTip.SetIsOpen(target, false); }
                }
            }
            Console.WriteLine($"PASS {language}, {area.Width}x{area.Height}, scale {scale}, {popupCount} opened tooltips.");
        }
        finally { bar.Close(); main.Close(); vm.Cleanup(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct CGPoint(double X, double Y);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern nint CGEventCreateMouseEvent(nint source, uint type, CGPoint location, uint button);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern void CGEventPost(uint tap, nint mouseEvent);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(nint value);

    private static void CheckText(Control root, PixelRect work, List<string> expected)
    {
        var labels = root.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)).ToList();
        foreach (var text in expected)
            if (!labels.Any(t => t.Text == text))
                throw new InvalidOperationException($"Visible text missing: '{text}' in {string.Join(" / ", labels.Select(t => t.Text))}");
        foreach (var label in labels)
        {
            var layout = label.TextLayout;
            var scale = TopLevel.GetTopLevel(label)!.RenderScaling;
            // A wrap can leave a trailing space past the line edge without clipping a glyph.
            var layoutSize = new Size(layout.Width, layout.Height);
            // Permit half a physical pixel for layout rounding.
            double epsilon = .51 / scale;
            if (layout.TextLines.Any(l => l.HasCollapsed) || layout.TextLines.Sum(l => l.Length) < label.Text!.Length ||
                layoutSize.Width > label.Bounds.Width + epsilon || layoutSize.Height > label.Bounds.Height + epsilon)
                throw new InvalidOperationException($"Text clipped: '{label.Text}' layout={layoutSize} bounds={label.Bounds}, characters={layout.TextLines.Sum(l => l.Length)}/{label.Text!.Length}, collapsed={layout.TextLines.Any(l => l.HasCollapsed)}.");
            foreach (var clip in label.GetVisualAncestors().Where(a => a.ClipToBounds || a is TopLevel))
            {
                var origin = label.TranslatePoint(default, clip)!.Value;
                if (origin.X < -epsilon || origin.Y < -epsilon ||
                    origin.X + layoutSize.Width > clip.Bounds.Width + epsilon ||
                    origin.Y + layoutSize.Height > clip.Bounds.Height + epsilon)
                    throw new InvalidOperationException($"Ancestor clips '{label.Text}': {clip.GetType().Name} {clip.Bounds}, origin={origin}, text={layoutSize}.");
            }
            var start = label.PointToScreen(default);
            var end = label.PointToScreen(new Point(layoutSize.Width, layoutSize.Height));
            if (start.X < work.X || start.Y < work.Y || end.X > work.Right || end.Y > work.Bottom)
                throw new InvalidOperationException($"Off screen: '{label.Text}' {start}..{end}, work={work}.");
        }
    }
}
