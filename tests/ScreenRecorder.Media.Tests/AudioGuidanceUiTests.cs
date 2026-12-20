// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ScreenRecorder.Core.Enums;
using ScreenRecorder.Core.Localization;
using ScreenRecorder.Core.Models;
using ScreenRecorder.Core.Preflight;
using ScreenRecorder.Infrastructure.IPC;
using ScreenRecorder.UI.Localization;
using ScreenRecorder.UI.Preflight;
using ScreenRecorder.UI.Recording;
using ScreenRecorder.UI.ViewModels;

namespace ScreenRecorder.Media.Tests;

public class AudioGuidanceUiTests
{
    [AvaloniaTheory]
    [InlineData(AppLanguage.ZhTw)]
    [InlineData(AppLanguage.ZhCn)]
    [InlineData(AppLanguage.EnUs)]
    [InlineData(AppLanguage.JaJp)]
    public void TeachingHomeRetainsRecordingLanguage(AppLanguage language)
    {
        var previous = LanguageManager.Instance.CurrentLanguage;
        var vm = new MainViewModel(forScreenshot: true);
        var window = new ScreenRecorder.UI.Views.MainWindow();
        try
        {
            vm.ConfigureRecordingContent(new ScreenRecorder.UI.Projects.ProjectClient(
                (_, _, _) => Task.FromResult(new IpcResponse { Success = false })), () => true, () => Task.CompletedTask);
            vm.Strings.CurrentLanguage = language == AppLanguage.EnUs ? AppLanguage.ZhTw : AppLanguage.EnUs;
            window.DataContext = vm;
            window.Show();
            vm.ApplyNewSettings(new UserSettings { Language = language }, alreadyCommitted: true);
            window.UpdateLayout();
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                t => t.IsEffectivelyVisible && t.Text == vm.Strings["ProjectModeClosed"]);
            Assert.Equal(language, vm.BuildProjectConfiguration().InterfaceLanguage);
            if (!vm.AvailableCursorEffects.Any(x => x.Mode == CursorEffectMode.PresentationStick)) return;
            vm.SelectedCursorEffect = vm.AvailableCursorEffects.Single(x => x.Mode == CursorEffectMode.PresentationStick);
            vm.RecordSystemAudio = vm.SupportsSystemAudio;
            vm.RecordMicrophone = true;
            var microphone = new AudioDeviceOption("test", "USB Microphone", true, true);
            vm.AvailableMicrophones.Add(microphone);
            vm.SelectedMicrophone = microphone;
            vm.OutputDirectory = "OpenCam";
            Resize(window, new Size(1000, 1000));
            var config = vm.BuildProjectConfiguration();
            Assert.Equal(language, config.InterfaceLanguage);
            Assert.Equal(CursorEffectMode.PresentationStick, config.CursorEffect);
            Capture(window, $"home-{language}");
        }
        finally
        {
            window.Close();
            vm.Cleanup();
            LanguageManager.Instance.CurrentLanguage = previous;
        }
    }

    private static void Resize(Window window, Size size)
    {
        typeof(Window).GetMethod("HandleResized", System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)!.Invoke(window, [size, WindowResizeReason.User]);
        window.UpdateLayout();
    }

    private static void Capture(Window window, string name, double scale = 1)
    {
        if (Environment.GetEnvironmentVariable("OPENCAM_REAL_UI_RENDER") != "1" ||
            Environment.GetEnvironmentVariable("OC_UX_OUT") is not { } dir) return;
        using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(
            new PixelSize((int)Math.Ceiling(window.Bounds.Width * scale), (int)Math.Ceiling(window.Bounds.Height * scale)),
            new Vector(96 * scale, 96 * scale));
        bitmap.Render(window);
        bitmap.Save(Path.Combine(dir, name + ".png"));
    }

    [AvaloniaTheory]
    [InlineData(AppLanguage.ZhTw)]
    [InlineData(AppLanguage.EnUs)]
    [InlineData(AppLanguage.JaJp)]
    [InlineData(AppLanguage.ZhCn)]
    public async Task PreflightKeepsRelevantGuidanceAboveActions(AppLanguage language)
    {
        var strings = LanguageManager.Instance;
        var old = strings.CurrentLanguage;
        strings.CurrentLanguage = language;
        var server = Guid.NewGuid();
        long sequence = 0;
        var state = PreflightStatus.Empty with { Phase = PreflightPhase.Checking, AudioReady = true,
            Microphone = new(PreflightSourceState.Silent), SystemAudio = new(PreflightSourceState.Live, .2, .4) };
        var window = new RecordingPreflightWindow(new() { AudioSource = AudioSourceType.SystemAndMicrophone },
            (command, request, _) =>
            {
                if (command == "EndPreflight") state = state with { Phase = PreflightPhase.Closed };
                return Task.FromResult(new IpcResponse { Success = true, DataJson = JsonSerializer.Serialize(
                    new PreflightReply(server, state with { OperationId = request.OperationId, ConfigurationRevision = 1 },
                        Sequence: ++sequence)) });
            }) { Width = 640, Height = 480 };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try
        {
            window.Show();
            Resize(window, new Size(640, 480));
            Assert.Equal(new Size(640, 480), window.Bounds.Size);
            var notice = window.FindControl<TextBlock>("SilenceNotice")!;
            var start = window.FindControl<Button>("StartButton")!;
            var scroll = window.GetVisualDescendants().OfType<ScrollViewer>().First();
            Assert.DoesNotContain(scroll, notice.GetVisualAncestors());
            async Task Expect(string key)
            {
                while (notice.Text != strings[key]) await Task.Delay(10, timeout.Token);
                window.UpdateLayout();
                Assert.True(notice.IsEffectivelyVisible);
                Assert.True(start.IsEnabled);
                Assert.InRange(notice.TranslatePoint(default, window)!.Value.Y, 0, start.TranslatePoint(default, window)!.Value.Y - notice.Bounds.Height);
                Assert.True(start.TranslatePoint(default, window)!.Value.Y + start.Bounds.Height <= window.Bounds.Height);
            }
            await Expect("PreflightMicrophoneSilent");
            Capture(window, $"preflight-{language}");
            Resize(window, new Size(740, 610));
            Capture(window, $"audio-{language}");
            Resize(window, new Size(640, 480));
            scroll.ScrollToEnd();
            window.UpdateLayout();
            window.FindControl<Button>("InspectAudio")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Same(window.FindControl<Slider>("MicrophoneVolume"), window.FocusManager!.GetFocusedElement());
            state = state with { Microphone = new(PreflightSourceState.Live), SystemAudio = new(PreflightSourceState.Silent) };
            await Expect("PreflightSystemSilent");
            state = state with { SystemAudio = new(PreflightSourceState.Unavailable) };
            await Expect("PreflightSystemUnknown");
            state = state with { Phase = PreflightPhase.Failed, ErrorCode = "probe" };
            await Expect("PreflightFailed");
            state = state with { Phase = PreflightPhase.Checking, ErrorCode = null, SystemAudio = new(PreflightSourceState.Live) };
            while (notice.IsEffectivelyVisible) await Task.Delay(10, timeout.Token);
        }
        finally { window.Close(); strings.CurrentLanguage = old; }
    }

    [AvaloniaTheory]
    [InlineData(AppLanguage.ZhTw)]
    [InlineData(AppLanguage.EnUs)]
    [InlineData(AppLanguage.JaJp)]
    [InlineData(AppLanguage.ZhCn)]
    public void MeterStatesRecoverAndPauseShowsRegisteredKey(AppLanguage language)
    {
        var vm = new MainViewModel(forScreenshot: true);
        var old = vm.Strings.CurrentLanguage;
        var main = new Window();
        var bar = new RecordingMonitorBar(vm, main, () => { }, () => { });
        try
        {
            var defaults = new UserSettings { Language = language };
            Assert.Equal(0u, defaults.PauseResumeHotkeyModifiers);
            Assert.Equal("F9", defaults.PauseResumeHotkeyKey);
            using var hotkeys = new BookmarkHotkeyTests.FakeHotkeys();
            typeof(MainViewModel).GetField("_globalHotkeyService", System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!.SetValue(vm, hotkeys);
            Assert.Null(vm.TryApplyHotkeys(defaults));
            Assert.Equal((0x78, 0u), hotkeys.Active[9002]);
            vm.ApplyNewSettings(defaults, alreadyCommitted: true);
            vm.RecordMicrophone = vm.RecordSystemAudio = true;
            vm.SelectedMicrophone = new AudioDeviceOption("test", "USB Microphone", true, true);
            vm.AvailableMicrophones.Add(vm.SelectedMicrophone);
            vm.IsRecording = true;
            main.Show();
            bar.Present(null);
            var mic = Assert.IsType<TextBlock>(bar.FindControl<TextBlock>("MicState"));
            var system = bar.FindControl<TextBlock>("SystemState")!;
            var key = bar.FindControl<TextBlock>("PauseKey")!;
            Assert.Equal("F9", key.Text);
            Assert.True(key.IsEffectivelyVisible);
            int clock = 0;
            void Feed(AudioMeterState s, AudioMeterState m)
            {
                vm.ApplyAudioLevels(new(new(s, .4, .5), new(m, .3, .5)), TimeSpan.FromSeconds(clock += 2));
                bar.UpdateLayout();
            }
            Feed(AudioMeterState.Silent, AudioMeterState.Live);
            Assert.Equal(vm.Strings["MonitorWaiting"], system.Text);
            Assert.False(mic.IsEffectivelyVisible);
            Assert.False(vm.IsMicrophoneSilenceWarningActive);
            var panel = Assert.IsType<StackPanel>(bar.Content);
            var size = panel.DesiredSize;
            Assert.InRange(size.Width, 300, 665);
            Resize(bar, size);
            Capture(bar, $"waiting-{language}");
            Feed(AudioMeterState.Unavailable, AudioMeterState.Silent);
            Assert.Equal(vm.Strings["MonitorLow"], mic.Text);
            Assert.Equal(vm.Strings["MonitorUnknown"], system.Text);
            Assert.Equal(size, panel.DesiredSize);
            Capture(bar, $"monitor-{language}");
            foreach (var scale in new[] { 1.25, 1.5, 2.0 })
            {
                Capture(bar, $"monitor-{language}-{scale * 100:0}", scale);
                foreach (var button in bar.GetVisualDescendants().OfType<Button>()
                             .Where(b => b.IsEffectivelyVisible && b.Classes.Contains("barAction")))
                {
                    var origin = button.TranslatePoint(default, bar)!.Value;
                    Assert.InRange(Math.Round(origin.X * scale), 0, Math.Ceiling(size.Width * scale));
                    Assert.True(Math.Round((origin.X + button.Bounds.Width) * scale) <= Math.Ceiling(size.Width * scale));
                    Assert.True(Math.Round((origin.Y + button.Bounds.Height) * scale) <= Math.Ceiling(size.Height * scale));
                    Assert.False(string.IsNullOrWhiteSpace(ToolTip.GetTip(button)?.ToString()));
                }
            }
            Feed(AudioMeterState.Live, AudioMeterState.Live);
            Assert.False(system.IsEffectivelyVisible || mic.IsEffectivelyVisible);
            Assert.Equal(size, panel.DesiredSize);
            var live = new LiveMixStatus(new(Guid.NewGuid(), 0, 85, 42, false, false), true,true,true,true,true,100,235,45000);
            vm.AcceptLiveAudio(live);
            var open = bar.FindControl<ToggleButton>("MixButton")!;
            open.IsChecked = true;
            var mixer = bar.FindControl<LiveAudioPanel>("Mixer")!;
            mixer.FindControl<ToggleButton>("Sources")!.IsChecked = true;
            bar.UpdateLayout();
            // The earlier simulated user resize disables SizeToContent on the headless window.
            panel.Measure(new Size(665, double.PositiveInfinity));
            Resize(bar, panel.DesiredSize);
            Assert.True(mixer.IsEffectivelyVisible);
            Assert.True(mixer.Bounds.Bottom <= bar.Bounds.Height);
            Assert.True(mixer.Bounds.Height > 100);
            Assert.All(mixer.GetVisualDescendants().OfType<Slider>(), slider => Assert.True(slider.Bounds.Width > 40));
            Capture(bar, $"live-audio-{language}");
            open.IsChecked = false;
            vm.AcceptLiveAudio(live with { MicFresh = false });
            bar.Present(vm.LiveAudioWarning);
            var inspect = bar.FindControl<Button>("InspectAudio")!;
            Assert.Equal(vm.Strings["MonitorUnknown"], mic.Text);
            Assert.True(inspect.IsEffectivelyVisible);
            inspect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            bar.UpdateLayout();
            panel.Measure(new Size(665, double.PositiveInfinity));
            Resize(bar, panel.DesiredSize);
            var retry = mixer.FindControl<Button>("RetryMic")!;
            Assert.True(retry.IsEffectivelyVisible);
            Assert.True(retry.DesiredSize.Width <= retry.Bounds.Width + 1);
            Capture(bar, $"mic-retry-{language}");
            Assert.True(mixer.Bounds.Bottom <= bar.Bounds.Height, $"mixer={mixer.Bounds} bar={bar.Bounds} panel={panel.DesiredSize}");
            vm.AcceptLiveAudio(live);
            bar.Present(vm.LiveAudioWarning);
            Assert.False(retry.IsEffectivelyVisible);
            Assert.False(inspect.IsVisible);
            open.IsChecked = false;
            bar.UpdateLayout();
            Resize(bar, size);
            defaults.PauseResumeHotkeyKey = "F8";
            Assert.Null(vm.TryApplyHotkeys(defaults));
            Assert.Equal((0x77, 0u), hotkeys.Active[9002]);
            vm.ApplyNewSettings(defaults, alreadyCommitted: true);
            Assert.Equal("F8", key.Text);
            vm.IsPaused = true;
            bar.UpdateLayout();
            Assert.Equal(vm.Strings["AudioMeterPaused"], mic.Text);
            vm.InvalidateHotkeyRegistrations();
            Assert.False(key.IsEffectivelyVisible);
        }
        finally { bar.Close(); main.Close(); vm.Cleanup(); vm.Strings.CurrentLanguage = old; }
    }

    [Theory]
    [InlineData(0, 0, "PreflightBothMuted")]
    [InlineData(0, 100, "PreflightMicMuted")]
    [InlineData(85, 0, "PreflightSystemMuted")]
    [InlineData(85, 80, "PreflightBothUnknown")]
    public void ZeroVolumeAndConnectionLossAreIndependentOfSilence(int mic, int system, string key)
    {
        var config = new RecordingConfiguration { AudioSource = AudioSourceType.SystemAndMicrophone,
            MicrophoneVolumePercent = mic, SystemAudioVolumePercent = system };
        var op = Guid.NewGuid();
        var model = new RecordingPreflightViewModel(op);
        model.Apply(new(Guid.NewGuid(), PreflightStatus.Empty with { OperationId = op,
            Phase = PreflightPhase.Checking, Microphone = new(PreflightSourceState.Unavailable),
            SystemAudio = new(PreflightSourceState.Unavailable) }));
        Assert.Equal(key, model.Guidance(config).Key);
        Assert.True(model.CanStart);
        model.ConnectionFailed = true;
        Assert.Equal("PreflightConnectionError", model.Guidance(config).Key);
        Assert.False(model.CanStart);
    }

    [AvaloniaFact]
    public void LostDeviceAndStaleSamplesAreDifferentAndRecoveryClearsTheWarning()
    {
        var health = new RecorderTelemetry { IsMicrophoneHealthy = false, State = RecordingState.Recording,
            HealthWarning = "A selected audio source is not providing fresh samples." };
        var missing = MainViewModel.ResolveRecorderHealthStatus(health, "");
        Assert.Contains(LanguageManager.Instance["MonitorMicrophoneMissing"], missing);
        health.HealthWarning = "A selected audio device is no longer available.";
        var lost = MainViewModel.ResolveRecorderHealthStatus(health, missing);
        Assert.Contains(LanguageManager.Instance["MonitorDeviceLost"], lost);
        health.IsMicrophoneHealthy = true;
        health.HealthWarning = null;
        Assert.Equal(LanguageManager.Instance["StatusRecordingActive"], MainViewModel.ResolveRecorderHealthStatus(health, lost));
    }

    [AvaloniaFact]
    public void BriefGapsKeepWaveformButLostMonitoringIsImmediate()
    {
        var vm = new MainViewModel(forScreenshot: true) { IsRecording = true, RecordMicrophone = true };
        try
        {
            void Feed(int ms, AudioMeterState state) => vm.ApplyAudioLevels(
                new(new(state, 0, 0), new(state, 0, 0)), TimeSpan.FromMilliseconds(ms));
            Feed(0, AudioMeterState.Live);
            Feed(200, AudioMeterState.Silent);
            Assert.Null(vm.MicrophoneMonitorText);
            Assert.Null(vm.SystemMonitorText);
            Feed(800, AudioMeterState.Live);
            Feed(1200, AudioMeterState.Silent);
            Assert.Null(vm.MicrophoneMonitorText);
            Feed(2400, AudioMeterState.Silent);
            Assert.Equal(vm.Strings["MonitorLow"], vm.MicrophoneMonitorText);
            Assert.Equal(vm.Strings["MonitorWaiting"], vm.SystemMonitorText);
            Feed(2600, AudioMeterState.Live);
            Feed(2800, AudioMeterState.Unavailable);
            Assert.Equal(vm.Strings["MonitorUnknown"], vm.MicrophoneMonitorText);
            Feed(3000, AudioMeterState.Live);
            Assert.Null(vm.MicrophoneMonitorText);
            Assert.False(vm.IsMicrophoneSilenceWarningActive);
        }
        finally { vm.Cleanup(); }
    }
}
