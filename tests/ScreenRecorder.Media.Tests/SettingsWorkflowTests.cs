// SPDX-License-Identifier: AGPL-3.0-or-later
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using ScreenRecorder.Core.Interfaces;
using ScreenRecorder.Core.Localization;
using ScreenRecorder.Core.Models;
using ScreenRecorder.Infrastructure.Settings;
using ScreenRecorder.UI.ViewModels;
using ScreenRecorder.UI.Views;

namespace ScreenRecorder.Media.Tests;

public sealed class SettingsWorkflowTests
{
    private sealed class CountingStore : ISettingsService
    {
        internal int Reads;
        public Task<UserSettings> LoadSettingsAsync(CancellationToken cancellationToken = default)
        {
            Reads++;
            return Task.FromResult(new UserSettings());
        }
        public Task SaveSettingsAsync(UserSettings settings, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    [AvaloniaFact]
    public async Task ShowingLoadedPreferencesDoesNotOverwriteDraft()
    {
        var service = new CountingStore();
        using var vm = new SettingsViewModel(service);
        await vm.LoadSettingsAsync();
        vm.MinimizeOnRecord = true;
        var window = new SettingsWindow(vm);
        try
        {
            window.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, service.Reads);
            Assert.True(vm.MinimizeOnRecord);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task FailedReplacementKeepsEditorOpenAndRestoresHotkeys()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(directory.FullName, "prefs.json");
            var store = new SettingsService(file);
            await store.SaveSettingsAsync(new() { StartStopHotkeyKey = "F7" });
            using var vm = new SettingsViewModel(store);
            await vm.LoadSettingsAsync();
            var registrations = new List<string>();
            vm.TryApplyHotkeys = s => { registrations.Add(s.StartStopHotkeyKey); return null; };
            vm.SelectedStartStopKey = vm.AvailableKeys.Single(k => k.KeyName == "F8");
            var closed = false;
            vm.RequestClose += () => closed = true;
            var saved = false;
            vm.SettingsSaved += _ => saved = true;
            File.Move(file, file + ".original");
            Directory.CreateDirectory(file);
            await vm.SaveAsync();
            Assert.False(saved);
            Assert.False(closed);
            Assert.False(string.IsNullOrEmpty(vm.ErrorMessage));
            Assert.Null(vm.SuccessMessage);
            Assert.Equal(["F8", "F7"], registrations);
            Assert.Empty(directory.GetFiles("*.tmp"));
            Directory.Delete(file);
            await vm.SaveAsync();
            Assert.True(saved && closed);
            Assert.Null(vm.ErrorMessage);
            Assert.Equal("F8", (await store.LoadSettingsAsync()).StartStopHotkeyKey);
        }
        finally { directory.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData(AppLanguage.ZhTw)]
    [InlineData(AppLanguage.EnUs)]
    [InlineData(AppLanguage.JaJp)]
    [InlineData(AppLanguage.ZhCn)]
    public async Task ConflictNamesBothActionsAndRemainsVisibleAtBottom(AppLanguage language)
    {
        var store = new MockSettingsService { CurrentSettings = new() { Language = language } };
        using var vm = new SettingsViewModel(store);
        var old = vm.Strings.CurrentLanguage;
        var window = new SettingsWindow { DataContext = vm };
        try
        {
            vm.Strings.CurrentLanguage = language;
            await vm.LoadSettingsAsync();
            window.Show();
            window.Width = 560;
            window.Height = 540;
            typeof(Window).GetMethod("HandleResized", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(window, [new Size(560, 540), WindowResizeReason.User]);
            window.UpdateLayout();
            var scroll = window.FindControl<ScrollViewer>("PreferencesScroll")!;
            scroll.ScrollToEnd();
            window.UpdateLayout();
            Assert.True(scroll.Offset.Y > 0);
            var pen = vm.AnnotationShortcutRows.First(x => x.Id == "togglePen");
            var toolbar = vm.AnnotationShortcutRows.First(x => x.Id == "toggleToolbar");
            pen.SelectedKey = toolbar.SelectedKey;
            await vm.SaveAsync();
            window.UpdateLayout();
            Assert.Contains(pen.Label, vm.ErrorMessage);
            Assert.Contains(toolbar.Label, vm.ErrorMessage);
            Assert.Equal(0, store.SaveCount);
            Assert.True(window.CanResize);
            Assert.True(window.Bounds.Height <= 540);
            var alert = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == vm.ErrorMessage);
            Assert.DoesNotContain(scroll, alert.GetVisualAncestors());
            Assert.True(vm.AnnotationShortcutsExpanded);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var focused = Assert.IsType<ComboBox>(window.FocusManager!.GetFocusedElement());
            Assert.Same(toolbar, focused.DataContext);
            Assert.Same(toolbar.SelectedKey, focused.SelectedItem);
            var fieldTop = focused.TranslatePoint(default, scroll)!.Value.Y;
            Assert.InRange(fieldTop, -1, scroll.Viewport.Height - focused.Bounds.Height + 1);
            var otherKey = window.GetVisualDescendants().OfType<ComboBox>().Single(c => Equals(c.Tag, "togglePen"));
            Assert.InRange(otherKey.TranslatePoint(default, scroll)!.Value.Y, 0, fieldTop);
            if (Environment.GetEnvironmentVariable("OPENCAM_REAL_UI_RENDER") == "1" &&
                Environment.GetEnvironmentVariable("OC_UX_OUT") is { } dir)
            {
                using var image = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(560, 540), new Vector(96, 96));
                image.Render(window);
                image.Save(Path.Combine(dir, $"preferences-{language}.png"));
            }
            var point = alert.TranslatePoint(default, window)!.Value;
            Assert.InRange(point.Y, 0, 540 - alert.Bounds.Height);
            Assert.InRange(point.X + alert.Bounds.Width, 0, window.ClientSize.Width);
        }
        finally { window.Close(); vm.Strings.CurrentLanguage = old; }
    }

    [AvaloniaFact]
    public async Task RecordingConflictFocusesKeyAndEscapeCancelsDraft()
    {
        var service = new MockSettingsService();
        using var vm = new SettingsViewModel(service);
        await vm.LoadSettingsAsync();
        var window = new SettingsWindow(vm);
        try
        {
            window.Show();
            window.UpdateLayout();
            window.FindControl<ScrollViewer>("PreferencesScroll")!.ScrollToEnd();
            vm.SelectedPauseResumeModifier = vm.SelectedStartStopModifier;
            vm.SelectedPauseResumeKey = vm.SelectedStartStopKey;
            await vm.SaveAsync();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var focused = Assert.IsType<ComboBox>(window.FocusManager!.GetFocusedElement());
            Assert.Same(vm.SelectedPauseResumeKey, focused.SelectedItem);
            Assert.Equal("pauseResume", focused.Tag);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Assert.False(window.IsVisible);
            Assert.Equal(0, service.SaveCount);
        }
        finally { if (window.IsVisible) window.Close(); }
    }

    [AvaloniaFact]
    public async Task DisabledAnnotationsDoNotBlockRecordingShortcuts()
    {
        var service = new MockSettingsService();
        using var vm = new SettingsViewModel(service);
        await vm.LoadSettingsAsync();
        vm.ScreenAnnotationsEnabled = false;
        vm.SelectedPauseResumeKey = vm.AvailableKeys.Single(x => x.KeyName == "F10");
        await vm.SaveAsync();
        Assert.Equal(1, service.SaveCount);
        Assert.Equal("F10", service.CurrentSettings.AnnotationShortcuts["togglePen"].Key);
        vm.ScreenAnnotationsEnabled = true;
        await vm.SaveAsync();
        Assert.NotNull(vm.ErrorMessage);
        Assert.Null(vm.SuccessMessage);
        Assert.Equal(1, service.SaveCount);
    }

    [AvaloniaTheory]
    [InlineData("Ultra", 18, 1, 200)]
    [InlineData("Standard", 23, 2, 500)]
    [InlineData("Compact", 28, 5, 1000)]
    [InlineData("Standard", 23, 10, 1000)]
    public async Task PreferencesRoundTripToRecordingConfiguration(string quality, int value, int warning, int critical)
    {
        var dir = Directory.CreateTempSubdirectory();
        var main = new MainViewModel(forScreenshot: true);
        try
        {
            var store = new SettingsService(Path.Combine(dir.FullName, "settings.json"));
            await store.SaveSettingsAsync(new() { Fps = 30, AutoExportRecordingOnStop = false,
                SystemAudioVolumePercent = 73, MicrophoneVolumePercent = 79 });
            using var vm = new SettingsViewModel(store);
            await vm.LoadSettingsAsync();
            vm.SelectedWarningThreshold = vm.AvailableWarningThresholds.Single(t => t.Value == warning);
            vm.SelectedCriticalThreshold = vm.AvailableCriticalThresholds.Single(t => t.Value == critical);
            vm.SelectedQuality = vm.AvailableQualities.Single(q => q.PresetKey == quality);
            vm.MonitorBarEnabled = vm.ScreenAnnotationsEnabled = vm.MicrophoneSilenceReminderEnabled = false;
            vm.MinimizeOnRecord = vm.OpenFolderOnFinished = true;
            await vm.SaveAsync();
            var saved = await store.LoadSettingsAsync();
            Assert.True(saved.OpenFolderOnFinished);
            Assert.False(saved.AutoExportRecordingOnStop);
            Assert.Equal(30, saved.Fps);
            main.ApplyNewSettings(saved);
            Assert.True(main.MinimizeOnRecord);
            Assert.False(main.MonitorBarEnabled);
            Assert.False(main.MicrophoneSilenceReminderEnabled);
            Assert.False(main.ScreenAnnotationsEnabled);
            Assert.False(main.AutoExportRecordingOnStop);
            var config = main.BuildProjectConfiguration();
            Assert.Equal(value, config.VideoQualityValue);
            Assert.Equal(warning * 1024L * 1024 * 1024, config.DiskWarningThresholdBytes);
            Assert.Equal(critical * 1024L * 1024, config.DiskCriticalThresholdBytes);
            Assert.Equal(73, config.SystemAudioVolumePercent);
            Assert.Equal(79, config.MicrophoneVolumePercent);
            await main.FlushPendingUserSettingsAsync();
        }
        finally { main.Cleanup(); dir.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData(AppLanguage.ZhTw)]
    [InlineData(AppLanguage.EnUs)]
    [InlineData(AppLanguage.JaJp)]
    [InlineData(AppLanguage.ZhCn)]
    public async Task JumpMenuReachesAllSectionsAndReturnsToShortcuts(AppLanguage language)
    {
        using var vm = new SettingsViewModel(new MockSettingsService());
        var previous = vm.Strings.CurrentLanguage;
        var window = new SettingsWindow(vm);
        try
        {
            vm.Strings.CurrentLanguage = language;
            await vm.LoadSettingsAsync();
            window.Show();
            window.UpdateLayout();
            var button = window.FindControl<Button>("JumpToSection")!;
            var menu = Assert.IsType<MenuFlyout>(button.Flyout);
            var scroll = window.FindControl<ScrollViewer>("PreferencesScroll")!;
            Assert.Equal(6, menu.Items.Count);
            foreach (var item in menu.Items.OfType<MenuItem>().Reverse())
            {
                menu.ShowAt(button);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.False(string.IsNullOrWhiteSpace(item.Header as string));
                var section = window.FindControl<Border>((string)item.Tag!)!;
                item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                menu.Hide();
                window.UpdateLayout();
                var top = section.TranslatePoint(default, scroll)!.Value.Y;
                Assert.InRange(top, -1, scroll.Viewport.Height - 10);
            }
            Assert.Equal(0, scroll.Offset.Y, 1);
            if (Environment.GetEnvironmentVariable("OPENCAM_REAL_UI_RENDER") == "1" &&
                Environment.GetEnvironmentVariable("OC_UX_OUT") is { } dir)
            {
                using var image = new Avalonia.Media.Imaging.RenderTargetBitmap(
                    new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height), new Vector(96, 96));
                image.Render(window);
                image.Save(Path.Combine(dir, $"overview-{language}.png"));
            }
        }
        finally { window.Close(); vm.Strings.CurrentLanguage = previous; }
    }

    [AvaloniaTheory]
    [InlineData(AppLanguage.ZhTw)]
    [InlineData(AppLanguage.EnUs)]
    [InlineData(AppLanguage.JaJp)]
    [InlineData(AppLanguage.ZhCn)]
    public async Task HomeNoticeReflectsActualExportPreference(AppLanguage language)
    {
        var main = new MainViewModel(forScreenshot: true);
        var previous = main.Strings.CurrentLanguage;
        var window = new MainWindow { DataContext = main };
        try
        {
            window.Show();
            foreach (var auto in new[] { false, true, false })
            {
                main.ApplyNewSettings(new UserSettings { Language = language, AutoExportRecordingOnStop = auto });
                window.UpdateLayout();
                var visible = window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).ToArray();
                var text = main.Strings[auto ? "SafeContainerNotice" : "ManualContainerNotice"];
                Assert.Contains("MKV", text);
                Assert.Contains(visible, t => t.Text == text);
                Assert.DoesNotContain(visible, t => t.Text == main.Strings[!auto ? "SafeContainerNotice" : "ManualContainerNotice"]);
            }
            await main.FlushPendingUserSettingsAsync();
        }
        finally { window.Close(); main.Cleanup(); main.Strings.CurrentLanguage = previous; }
    }
    [AvaloniaFact]
    public async Task ChangingLanguageAndPreferencesRebuildsOptionsOnceAndCommitsOneSnapshot()
    {
        var service = new MockSettingsService();
        var main = new MainViewModel(forScreenshot: true);
        var original = main.Strings.CurrentLanguage;
        typeof(MainViewModel).GetField("_settingsService", System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Instance)!.SetValue(main, service);
        try
        {
            using var vm = new SettingsViewModel(service);
            await vm.LoadSettingsAsync();
            vm.SettingsSaved += s => main.ApplyNewSettings(s, alreadyCommitted: true);
            vm.SelectedLanguage = vm.AvailableLanguages.First(x => x.Language != original);
            vm.MinimizeOnRecord = true;
            vm.MonitorBarEnabled = false;
            vm.SelectedQuality = vm.AvailableQualities.Single(x => x.PresetKey == "Ultra");
            int rebuilds = 0;
            main.AvailableEncoders.CollectionChanged += (_, e) =>
            {
                if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) rebuilds++;
            };
            await vm.SaveAsync();
            await main.FlushPendingUserSettingsAsync();
            Assert.Equal((1, 1), (rebuilds, service.SaveCount));
            Assert.Equal("Ultra", service.CurrentSettings.VideoQualityPreset);
            Assert.False(service.CurrentSettings.MonitorBarEnabled);
            Assert.True(service.CurrentSettings.MinimizeOnRecord);
        }
        finally { main.Cleanup(); main.Strings.CurrentLanguage = original; }
    }
}
