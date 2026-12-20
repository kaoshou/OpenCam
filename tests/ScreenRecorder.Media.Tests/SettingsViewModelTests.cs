// SPDX-License-Identifier: AGPL-3.0-or-later
using ScreenRecorder.Core.Interfaces;
using ScreenRecorder.Core.Localization;
using ScreenRecorder.Core.Models;
using ScreenRecorder.Infrastructure.Settings;
using ScreenRecorder.UI.ViewModels;
using Xunit;

namespace ScreenRecorder.Media.Tests;

public class MockSettingsService : ISettingsService
{
    public UserSettings CurrentSettings { get; set; } = new();
    public int SaveCount { get; private set; }

    public Task<UserSettings> LoadSettingsAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(CurrentSettings);
    }

    public Task SaveSettingsAsync(UserSettings settings, CancellationToken cancellationToken = default)
    {
        CurrentSettings = settings;
        SaveCount++;
        return Task.CompletedTask;
    }
}

public class SettingsViewModelTests
{
    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void FirstWindowSelectsTwentyFpsAndAllowsAnotherChoice()
    {
        var main = new MainViewModel(forScreenshot: true);
        try
        {
            Assert.Contains(20,main.FpsOptions);
            Assert.Equal(20,main.SelectedFps);
            Assert.Equal(20,main.BuildProjectConfiguration().Fps);
            main.SelectedFps = 30;
            Assert.Equal(30,main.BuildProjectConfiguration().Fps);
        }
        finally { main.Cleanup(); }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task MainWindowSavingRecordingPreferencesPreservesWebLanguages()
    {
        var service = new MockSettingsService();
        var main = new MainViewModel(forScreenshot: true);
        typeof(MainViewModel).GetField("_settingsService", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(main, service);
        try
        {
            main.ApplyNewSettings(new UserSettings { WebPlayerLanguages = new()
                { EnabledLanguages = ["ja"], DefaultLanguage = "ja" } });
            main.SelectedFps = 30;
            for (var i = 0; i < 100 && service.SaveCount == 0; i++) await Task.Delay(10);
            Assert.True(service.SaveCount > 0);
            Assert.Equal(new[] { "ja" }, service.CurrentSettings.WebPlayerLanguages.EnabledLanguages);
            Assert.Equal("ja", service.CurrentSettings.WebPlayerLanguages.DefaultLanguage);
        }
        finally { main.Cleanup(); }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task WebLanguagesRequireOneAndPersistOnlyOnSave()
    {
        var service = new MockSettingsService();
        var vm = new SettingsViewModel(service);
        await vm.LoadSettingsAsync();
        vm.WebSimplifiedChineseEnabled = false;
        vm.WebEnglishEnabled = false;
        vm.WebJapaneseEnabled = false;
        vm.WebChineseEnabled = false;
        Assert.True(vm.WebChineseEnabled);
        Assert.False(vm.CanDisableWebChinese);
        Assert.Equal(4, service.CurrentSettings.WebPlayerLanguages.EnabledLanguages.Length);
        vm.WebJapaneseEnabled = true;
        vm.SelectedWebDefault = vm.AvailableWebDefaults.Single(x => x.Code == "ja");
        vm.WebJapaneseEnabled = false;
        Assert.Equal("auto", vm.SelectedWebDefault?.Code);
        await vm.SaveCommand.ExecuteAsync(null);
        var reloaded = new SettingsViewModel(service);
        await reloaded.LoadSettingsAsync();
        Assert.True(reloaded.WebChineseEnabled);
        Assert.False(reloaded.WebEnglishEnabled);
        Assert.False(reloaded.WebJapaneseEnabled);
        Assert.False(reloaded.WebSimplifiedChineseEnabled);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task SimplifiedChineseCanBeTheOnlyWebPlayerLanguage()
    {
        var service = new MockSettingsService();
        var vm = new SettingsViewModel(service);
        await vm.LoadSettingsAsync();
        vm.SelectedWebDefault = vm.AvailableWebDefaults.Single(x => x.Code == "zh-CN");
        vm.WebChineseEnabled = vm.WebJapaneseEnabled = vm.WebEnglishEnabled = false;
        Assert.False(vm.CanDisableWebSimplifiedChinese);
        vm.WebSimplifiedChineseEnabled = false;
        Assert.True(vm.WebSimplifiedChineseEnabled);
        await vm.SaveCommand.ExecuteAsync(null);
        var reloaded = new SettingsViewModel(service);
        await reloaded.LoadSettingsAsync();
        Assert.Equal("zh-CN", reloaded.SelectedWebDefault?.Code);
        Assert.Equal("zh-CN", Assert.Single(service.CurrentSettings.WebPlayerLanguages.EnabledLanguages));
        reloaded.WebChineseEnabled = true;
        reloaded.WebSimplifiedChineseEnabled = false;
        Assert.Equal("auto", reloaded.SelectedWebDefault?.Code);
    }

    [Theory]
    [InlineData("zh", AppLanguage.ZhTw)]
    [InlineData("zh-CN", AppLanguage.ZhCn)]
    [InlineData("ZH_Hans", AppLanguage.ZhCn)]
    [InlineData("ja-JP", AppLanguage.JaJp)]
    [InlineData("en", AppLanguage.EnUs)]
    public void DesktopLanguageArgumentIsSharedWithScreenshots(string code, AppLanguage expected)
    {
        Assert.Equal(expected, ScreenRecorder.UI.App.LanguageArgument(["--lang", code]));
        Assert.Equal(expected, ScreenRecorder.UI.App.LanguageArgument(["--screenshot", "preview.png", "--lang", code]));
        Assert.Null(ScreenRecorder.UI.App.LanguageArgument(["--lang"]));
        Assert.Null(ScreenRecorder.UI.App.LanguageArgument(["--lang", "unsupported"]));
    }

    [Avalonia.Headless.XUnit.AvaloniaTheory]
    [InlineData(AppLanguage.JaJp, "設定を保存")]
    [InlineData(AppLanguage.ZhCn, "保存设置")]
    public async Task DesktopLanguageCanBeSelectedSavedAndReloaded(AppLanguage language, string saveLabel)
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "preferences.json");
        var service = new SettingsService(path);
        using var vm = new SettingsViewModel(service);
        var original = vm.Strings.CurrentLanguage;
        try
        {
            await service.SaveSettingsAsync(new UserSettings { WebPlayerLanguages = new()
                { EnabledLanguages = ["ja"], DefaultLanguage = "ja" } });
            await vm.LoadSettingsAsync();
            Assert.Equal(4, vm.AvailableLanguages.Count);
            vm.SelectedLanguage = Assert.Single(vm.AvailableLanguages, option => option.Language == language);
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.Equal(saveLabel, vm.Strings["SaveSettings"]);
            vm.Strings.CurrentLanguage = AppLanguage.ZhTw;
            var reopened = new SettingsService(path);
            var settings = await reopened.LoadSettingsAsync();
            Assert.Equal(language, settings.Language);
            Assert.Equal(new[] { "ja" }, settings.WebPlayerLanguages.EnabledLanguages);
            Assert.Equal("ja", settings.WebPlayerLanguages.DefaultLanguage);
            using var reloaded = new SettingsViewModel(reopened);
            await reloaded.LoadSettingsAsync();
            Assert.Equal(language, reloaded.SelectedLanguage?.Language);
        }
        finally
        {
            vm.Strings.CurrentLanguage = original;
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void AboutVersionBindingsResolveToNonEmptyVersion()
    {
        // SettingsWindow's runtime binding must resolve against SettingsViewModel,
        // not the similarly named properties on MainViewModel.
        var vm = new SettingsViewModel(new MockSettingsService());
        foreach (var name in new[] { "DisplayVersion", "VersionLabelText" })
        {
            var property = typeof(SettingsViewModel).GetProperty(name);
            Assert.NotNull(property);
            var text = Assert.IsType<string>(property.GetValue(vm));
            Assert.Contains(ScreenRecorder.Core.ProductInfo.DisplayVersion, text);
            Assert.Matches(@"v\d+\.\d+\.\d+", text);
        }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void AboutVersionLabelRefreshesWhenLanguageChanges()
    {
        Assert.IsType<ProjectLayoutApp>(Avalonia.Application.Current);
        var vm = new SettingsViewModel(new MockSettingsService());
        var original = vm.Strings.CurrentLanguage;
        try
        {
            vm.Strings.CurrentLanguage = AppLanguage.ZhTw;
            var changed = new List<string?>();
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
            vm.Strings.CurrentLanguage = AppLanguage.EnUs;
            Assert.Contains("VersionLabelText", changed);
            var property = typeof(SettingsViewModel).GetProperty("VersionLabelText");
            Assert.StartsWith("Version: v", Assert.IsType<string>(property!.GetValue(vm)));
        }
        finally { vm.Strings.CurrentLanguage = original; }
    }

    [Fact]
    public async Task SettingsViewModel_LoadSettings_ShouldBindPropertiesCorrectly()
    {
        var mockService = new MockSettingsService
        {
            CurrentSettings = new UserSettings
            {
                StartStopHotkeyModifiers = 2, // Ctrl
                StartStopHotkeyKey = "F8",
                PauseResumeHotkeyModifiers = 3, // Ctrl+Alt
                PauseResumeHotkeyKey = "F11",
                Language = AppLanguage.EnUs,
                VideoQualityPreset = "Ultra",
                DiskWarningThresholdGb = 5.0,
                DiskCriticalThresholdMb = 1000.0,
                OpenFolderOnFinished = true,
                DeleteWorkingFileAfterSuccessfulRemux = true,
                MinimizeOnRecord = true
            }
        };

        var vm = new SettingsViewModel(mockService);
        await vm.LoadSettingsAsync();

        Assert.NotNull(vm.SelectedStartStopModifier);
        Assert.Equal((uint)2, vm.SelectedStartStopModifier.Value);
        Assert.NotNull(vm.SelectedStartStopKey);
        Assert.Equal("F8", vm.SelectedStartStopKey.KeyName);

        Assert.NotNull(vm.SelectedPauseResumeModifier);
        Assert.Equal((uint)3, vm.SelectedPauseResumeModifier.Value);
        Assert.NotNull(vm.SelectedPauseResumeKey);
        Assert.Equal("F11", vm.SelectedPauseResumeKey.KeyName);

        Assert.NotNull(vm.SelectedLanguage);
        Assert.Equal(AppLanguage.EnUs, vm.SelectedLanguage.Language);

        Assert.NotNull(vm.SelectedQuality);
        Assert.Equal("Ultra", vm.SelectedQuality.PresetKey);

        Assert.True(vm.OpenFolderOnFinished);
        Assert.True(vm.DeleteWorkingFileAfterRemux);
        Assert.True(vm.MinimizeOnRecord);
    }

    [Fact]
    public async Task SettingsViewModel_Save_HotkeyConflict_ShouldSetErrorMessageAndNotSave()
    {
        var mockService = new MockSettingsService();
        var vm = new SettingsViewModel(mockService);
        await vm.LoadSettingsAsync();

        // 人為設定兩組快捷鍵一模一樣 (例如皆為 None + F9)
        vm.SelectedStartStopModifier = vm.AvailableModifiers[0]; // None
        vm.SelectedStartStopKey = vm.AvailableKeys.First(k => k.KeyName == "F9");

        vm.SelectedPauseResumeModifier = vm.AvailableModifiers[0]; // None
        vm.SelectedPauseResumeKey = vm.AvailableKeys.First(k => k.KeyName == "F9");

        await vm.SaveAsync();

        // 應觸發防呆衝突警告
        Assert.False(string.IsNullOrEmpty(vm.ErrorMessage));
        Assert.Equal(0, mockService.SaveCount);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task SettingsViewModel_Save_ValidSettings_ShouldInvokeSavedEventAndPersist()
    {
        Assert.IsType<ProjectLayoutApp>(Avalonia.Application.Current);
        var mockService = new MockSettingsService();
        var vm = new SettingsViewModel(mockService);
        await vm.LoadSettingsAsync();

        // 設定無衝突快捷鍵
        vm.SelectedStartStopModifier = vm.AvailableModifiers[0]; // None
        vm.SelectedStartStopKey = vm.AvailableKeys.First(k => k.KeyName == "F7");

        vm.SelectedPauseResumeModifier = vm.AvailableModifiers[1]; // Alt
        vm.SelectedPauseResumeKey = vm.AvailableKeys.First(k => k.KeyName == "F8");

        vm.OpenFolderOnFinished = true;

        UserSettings? savedEventPayload = null;
        vm.SettingsSaved += (settings) =>
        {
            savedEventPayload = settings;
        };

        await vm.SaveAsync();

        Assert.Null(vm.ErrorMessage);
        Assert.Equal(1, mockService.SaveCount);
        Assert.NotNull(savedEventPayload);
        Assert.Equal("F7", savedEventPayload.StartStopHotkeyKey);
        Assert.Equal("F8", savedEventPayload.PauseResumeHotkeyKey);
        Assert.True(savedEventPayload.OpenFolderOnFinished);
    }

    [Fact]
    public void SettingsViewModel_ResetToDefaults_ShouldRestoreStandardValues()
    {
        var mockService = new MockSettingsService();
        var vm = new SettingsViewModel(mockService);

        // 先改變一些值
        vm.OpenFolderOnFinished = true;
        vm.MinimizeOnRecord = true;

        // 執行重設
        vm.ResetToDefaults();

        Assert.Equal("F9", vm.SelectedStartStopKey?.KeyName);
        Assert.Equal(2u, vm.SelectedStartStopModifier?.Value);
        Assert.Equal("F9", vm.SelectedPauseResumeKey?.KeyName);
        Assert.Equal(AppLanguage.ZhTw, vm.SelectedLanguage?.Language);
        Assert.Equal("Standard", vm.SelectedQuality?.PresetKey);
        Assert.False(vm.OpenFolderOnFinished);
        Assert.False(vm.DeleteWorkingFileAfterRemux);
        Assert.False(vm.MinimizeOnRecord);
    }

    [Fact]
    public void SettingsViewModel_TabNavigation_ShouldSwitchCorrectly()
    {
        var mockService = new MockSettingsService();
        var vm = new SettingsViewModel(mockService);

        // 預設為 0 (偏好設定)
        Assert.Equal(0, vm.SelectedTabIndex);
        Assert.True(vm.IsPreferencesTab);
        Assert.False(vm.IsAboutTab);

        // 切換到 1 (關於本程式)
        vm.SwitchToTab(1);
        Assert.Equal(1, vm.SelectedTabIndex);
        Assert.False(vm.IsPreferencesTab);
        Assert.True(vm.IsAboutTab);

        // 切換回 0
        vm.SwitchToTab(0);
        Assert.Equal(0, vm.SelectedTabIndex);
        Assert.True(vm.IsPreferencesTab);
        Assert.False(vm.IsAboutTab);
    }
}
