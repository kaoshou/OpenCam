// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Reflection;
using Avalonia;
using Avalonia.VisualTree;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Automation;
using Avalonia.Media;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using ScreenRecorder.Core.Models;
using ScreenRecorder.Core.Interfaces;
using ScreenRecorder.UI.Recording;
using ScreenRecorder.UI.Views;
using ScreenRecorder.UI.ViewModels;

namespace ScreenRecorder.Media.Tests;

public class RecordingMonitorBarTests
{
    [Fact]
    public void MonitorStartsEnabledUnlessUserPreviouslyDisabledIt()
    {
        var settings = System.Text.Json.JsonSerializer.Deserialize<UserSettings>("{}")!;
        Assert.True(settings.MonitorBarEnabled);
        Assert.False(System.Text.Json.JsonSerializer.Deserialize<UserSettings>("""{"MonitorBarEnabled":false}""")!.MonitorBarEnabled);
        Assert.True(settings.MonitorBarPinned);
        Assert.Equal(.5, settings.MonitorBarOffset);
    }

    [AvaloniaFact]
    public void ClickingPinImmediatelyChangesTheBarAndRemembersTheChoice()
    {
        var vm = new MainViewModel(forScreenshot: true) { IsRecording = true };
        var main = new Window();
        var bar = new RecordingMonitorBar(vm, main, () => { }, () => { });
        void Click(Button button)
        {
            bar.UpdateLayout();
            var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), bar)!.Value;
            bar.MouseMove(point);
            bar.MouseDown(point, MouseButton.Left);
            bar.MouseUp(point, MouseButton.Left);
        }
        try
        {
            main.Show();
            bar.Present(null);
            var pin = bar.FindControl<ToggleButton>("Pin")!;
            var controls = bar.FindControl<WrapPanel>("Controls")!;
            Click(pin);
            Assert.False(vm.MonitorBarPinned);
            Assert.False(controls.IsVisible);
            Click(bar.FindControl<Button>("Summary")!);
            Assert.True(controls.IsVisible);
            Click(pin);
            Assert.True(vm.MonitorBarPinned);
            Assert.True(controls.IsVisible);
        }
        finally { bar.Close(); main.Close(); vm.Cleanup(); }
    }

    [AvaloniaFact]
    public void ActionButtonsShareVerticalBoundsAndIconsAreCentered()
    {
        var vm = new MainViewModel(forScreenshot: true) { IsRecording = true };
        var main = new Window();
        var bar = new RecordingMonitorBar(vm, main, () => { }, () => { });
        try
        {
            main.Show();
            bar.Present(null);
            var pause = bar.GetVisualDescendants().OfType<Button>()
                .Single(b => ReferenceEquals(b.Command, vm.TogglePauseResumeCommand));
            var pin = bar.FindControl<ToggleButton>("Pin")!;
            var more = bar.FindControl<ToggleButton>("More")!;
            foreach (var pinned in new[] { true, false })
            {
                pin.IsChecked = pinned;
                bar.UpdateLayout();
                foreach (var button in new Button[] { bar.FindControl<Button>("Annotations")!, pin, more })
                {
                    Assert.Equal(pause.Bounds.Height, button.Bounds.Height);
                    Assert.Equal(pause.TranslatePoint(default, bar)!.Value.Y, button.TranslatePoint(default, bar)!.Value.Y);
                }
                foreach (var button in new[] { pin, more })
                {
                    var glyph = Assert.IsAssignableFrom<Control>(button.Content);
                    var center = glyph.TranslatePoint(new Point(glyph.Bounds.Width / 2, glyph.Bounds.Height / 2), button)!.Value;
                    Assert.InRange(Math.Abs(center.X - button.Bounds.Width / 2), 0, .5);
                    Assert.InRange(Math.Abs(center.Y - button.Bounds.Height / 2), 0, .5);
                }
            }
        }
        finally { bar.Close(); main.Close(); vm.Cleanup(); }
    }

    [AvaloniaFact]
    public void DarkBarActionsHaveReadableLabelsAndPinExposesBothStates()
    {
        var vm = new MainViewModel(forScreenshot: true) { IsRecording = true };
        var main = new Window();
        var bar = new RecordingMonitorBar(vm, main, () => { }, () => { });
        try
        {
            main.Show();
            bar.Present(null);
            foreach (var name in new[] { "Annotations", "More" })
            {
                var foreground = Assert.IsAssignableFrom<ISolidColorBrush>(bar.FindControl<Button>(name)!.Foreground);
                Assert.True(foreground.Color.R > 180 && foreground.Color.G > 180 && foreground.Color.B > 180,
                    $"{name} has a dark foreground on a dark surface: {foreground.Color}");
            }
            var pin = bar.FindControl<ToggleButton>("Pin")!;
            Assert.Equal(vm.Strings["MonitorBarPin"], AutomationProperties.GetName(pin));
            Assert.IsNotType<string>(pin.Content);
            Assert.True(pin.IsChecked);
            var checkedTip = ToolTip.GetTip(pin);
            pin.IsChecked = false;
            Assert.NotNull(ToolTip.GetTip(pin));
            Assert.NotEqual(checkedTip, ToolTip.GetTip(pin));
        }
        finally { bar.Close(); main.Close(); vm.Cleanup(); }
    }

    [AvaloniaFact]
    public void DismissedDiskAlertStaysHiddenUntilAnotherProblemOccurs()
    {
        var vm = new MainViewModel(forScreenshot: true) { MonitorBarEnabled = true };
        var main = new MainWindow { DataContext = vm };
        try
        {
            main.Show();
            vm.IsRecording = true;
            vm.StatusMessage = vm.Strings.GetFormatted("StatusDiskSpaceWarning", 1.5);
            Dispatcher.UIThread.RunJobs();
            var bar = Assert.IsType<RecordingMonitorBar>(main.CurrentMonitorBar);
            Assert.Equal(vm.StatusMessage, bar.FindControl<TextBlock>("Alert")!.Text);
            bar.FindControl<Button>("HideBar")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            vm.StatusMessage = vm.Strings.GetFormatted("StatusDiskSpaceWarning", 1.4);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(main.CurrentMonitorBar);

            vm.StatusMessage = vm.Strings.GetFormatted("StatusRecorderHealthWarning", "Encoder stopped");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(vm.StatusMessage, main.CurrentMonitorBar?.FindControl<TextBlock>("Alert")?.Text);
        }
        finally { vm.IsRecording = false; main.Close(); }
    }

    [AvaloniaFact]
    public void HiddenBarReturnsOnceForEachWarningLevelAndClearsOnRecovery()
    {
        var vm = new MainViewModel(forScreenshot: true)
            { MonitorBarEnabled = true, RecordMicrophone = true, RecordSystemAudio = false };
        var main = new MainWindow { DataContext = vm };
        void Expect(string? key)
        {
            Dispatcher.UIThread.RunJobs();
            if (key == null) Assert.Null(main.CurrentMonitorBar);
            else Assert.Equal(vm.Strings[key], main.CurrentMonitorBar?.FindControl<TextBlock>("Alert")?.Text);
        }
        void Hide() => main.CurrentMonitorBar!.FindControl<Button>("HideBar")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        try
        {
            main.Show();
            vm.IsRecording = true;
            var live = new LiveMixStatus(new(Guid.NewGuid(),0,80,0,false,false),true,false,true,true,false,40,60,1000);
            vm.AcceptLiveAudio(live, 0);
            Dispatcher.UIThread.RunJobs();
            Hide();
            var stalled = live with { Writing = false, Issue = OutputIssue.File };
            vm.AcceptLiveAudio(stalled, 3000);
            Expect("LiveFileStalled");
            Hide();
            vm.AcceptLiveAudio(stalled, 12000);
            Expect(null);
            vm.AcceptLiveAudio(stalled, 13000);
            Expect("LiveProgressLong");
            vm.AcceptLiveAudio(live with { Frames = 41 }, 14000);
            Dispatcher.UIThread.RunJobs();
            Assert.False(main.CurrentMonitorBar!.FindControl<TextBlock>("Alert")!.IsVisible);
            var quiet = new AudioLevelsSnapshot(new(AudioMeterState.Off,0,0), new(AudioMeterState.Silent,0,0));
            for (int i = 0; i <= 30; i++) vm.ApplyAudioLevels(quiet, TimeSpan.FromSeconds(i));
            Expect("MicrophoneSilenceReminderTitle");
            Hide();
            for (int i = 31; i < 120; i++) vm.ApplyAudioLevels(quiet, TimeSpan.FromSeconds(i));
            Expect(null);
            vm.ApplyAudioLevels(quiet, TimeSpan.FromSeconds(120));
            Expect("LiveMicQuietLong");
            vm.MicrophoneSilenceReminderEnabled = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(main.CurrentMonitorBar!.FindControl<TextBlock>("Alert")!.IsVisible);
        }
        finally { vm.IsRecording = false; main.Close(); }
    }

    [AvaloniaFact]
    public void RepositioningDoesNotEnumerateCaptureDevicesAgain()
    {
        var vm = new MainViewModel(forScreenshot: true);
        var displays = new CountingDisplay();
        typeof(MainViewModel).GetField("_displayService", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, displays);
        var main = new Window();
        var bar = new RecordingMonitorBar(vm, main, () => { }, () => { });
        try
        {
            main.Show();
            bar.Present(null);
            var initial = displays.EnumerationCount;
            Assert.True(initial > 0);
            for (var i = 0; i < 20; i++) bar.Place();
            Assert.Equal(initial, displays.EnumerationCount);
            bar.RefreshTargetScreen();
            Assert.Equal(initial + 1, displays.EnumerationCount);
        }
        finally { bar.Close(); main.Close(); vm.Cleanup(); }
    }

    private sealed class CountingDisplay : IDisplayService
    {
        private readonly MonitorInfo _primary = new(0, "primary", new(0, 0, 1920, 1080), true, 1);
        public int EnumerationCount { get; private set; }
        public IReadOnlyList<MonitorInfo> GetMonitors()
        {
            EnumerationCount++;
            return [_primary];
        }
        public MonitorInfo GetPrimaryMonitor() => _primary;
        public CaptureRegion GetVirtualScreenBounds() => _primary.Bounds;
    }

    [AvaloniaFact]
    public void HiddenMonitorCanBeRecalledAndClosesAfterStop()
    {
        var vm = new MainViewModel(forScreenshot: true) { MonitorBarEnabled = true };
        var main = new MainWindow { DataContext = vm };
        try
        {
            main.Show();
            vm.IsRecording = true;
            Dispatcher.UIThread.RunJobs();
            var first = Assert.IsType<RecordingMonitorBar>(main.CurrentMonitorBar);
            first.FindControl<Button>("HideBar")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(first.IsVisible);
            var recall = main.FindControl<Button>("RecallMonitorButton")!;
            Assert.True(recall.IsVisible);
            recall.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(main.CurrentMonitorBar?.IsVisible);
            Assert.False(recall.IsVisible);

            vm.IsRecording = false;
            vm.IsPaused = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(main.CurrentMonitorBar?.IsVisible);
            vm.IsPaused = false;
            Dispatcher.UIThread.RunJobs();
            Assert.Null(main.CurrentMonitorBar);
        }
        finally
        {
            vm.IsRecording = vm.IsPaused = false;
            main.Close();
        }
    }

    [AvaloniaFact]
    public void IndependentBarShowsAlertAndReusesAnnotationEntry()
    {
        var vm = new MainViewModel(forScreenshot: true);
        var main = new Window();
        int annotations = 0;
        var bar = new RecordingMonitorBar(vm, main, () => annotations++, () => { });
        try
        {
            main.Show();
            vm.IsRecording = true;
            vm.ScreenAnnotationsEnabled = true;
            vm.SetDocumentationRecordingAudioActivity();
            bar.Present(null);
            main.WindowState = WindowState.Minimized;
            Dispatcher.UIThread.RunJobs();
            Assert.True(bar.IsVisible);
            Assert.Same(vm, bar.DataContext);
            var button = bar.FindControl<Button>("Annotations")!;
            Assert.Equal(vm.CanOpenScreenAnnotations, button.IsEnabled);
            if (button.IsEnabled)
            {
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(1, annotations);
            }
            bar.Present("Input disconnected");
            Assert.True(bar.FindControl<TextBlock>("Alert")!.IsVisible);
            Assert.Equal("Input disconnected", bar.FindControl<TextBlock>("Alert")!.Text);
            bar.Present(null);
            Assert.False(bar.FindControl<TextBlock>("Alert")!.IsVisible);
        }
        finally { bar.Close(); main.Close(); vm.Cleanup(); }
    }
}
