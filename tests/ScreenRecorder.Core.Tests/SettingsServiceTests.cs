// SPDX-License-Identifier: AGPL-3.0-or-later
using ScreenRecorder.Core.Enums;
using ScreenRecorder.Core.Localization;
using ScreenRecorder.Core.Models;
using ScreenRecorder.Infrastructure.Settings;
using Xunit;

namespace ScreenRecorder.Core.Tests;

public class SettingsServiceTests : IDisposable
{
    private readonly string _tempFile;

    public SettingsServiceTests()
    {
        _tempFile = Path.Combine(Path.GetTempPath(), $"test_settings_{Guid.NewGuid():N}.json");
    }

    public void Dispose()
    {
        if (File.Exists(_tempFile))
        {
            try { File.Delete(_tempFile); } catch { }
        }
    }

    [Theory]
    [InlineData("{\"Fps\":60}", 1)]
    [InlineData("{\"RecordingPreflightEnabled\":true}", 1)]
    [InlineData("{\"RecordingPreflightEnabled\":false}", 0)]
    [InlineData("{\"RecordingPreflightMode\":0}", 0)]
    [InlineData("{\"RecordingPreflightMode\":1}", 1)]
    [InlineData("{\"RecordingPreflightMode\":2}", 2)]
    [InlineData("{\"RecordingPreflightMode\":999}", 1)]
    [InlineData("{\"RecordingPreflightEnabled\":false,\"RecordingPreflightMode\":2}", 2)]
    [InlineData("{\"RecordingPreflightMode\":2,\"RecordingPreflightEnabled\":false}", 2)]
    public async Task PreflightModeMigratesOldSettingsAndPersistsExplicitChoice(string json, int expected)
    {
        var service = new SettingsService(_tempFile);
        await File.WriteAllTextAsync(_tempFile, json);
        var settings = await service.LoadSettingsAsync();
        await service.SaveSettingsAsync(settings);
        var reloaded = System.Text.Json.JsonSerializer.SerializeToElement(await service.LoadSettingsAsync());
        Assert.Equal(expected, reloaded.GetProperty("RecordingPreflightMode").GetInt32());
        Assert.False(reloaded.TryGetProperty("RecordingPreflightEnabled", out _));
        if (json.Contains("Fps")) Assert.Equal(30, reloaded.GetProperty("Fps").GetInt32());
    }

    [Fact]
    public async Task LoadSettings_WhenFileDoesNotExist_ShouldReturnDefaultSettings()
    {
        var service = new SettingsService(_tempFile);
        var settings = await service.LoadSettingsAsync();

        Assert.NotNull(settings);
        Assert.Equal(20, settings.Fps);
        Assert.Equal(AppLanguage.ZhTw, settings.Language);
        Assert.Equal(HardwareEncoderType.Auto, settings.EncoderType);
        Assert.Equal(CursorEffectMode.Default, settings.CursorEffect);
        Assert.True(settings.RecordSystemAudio);
        Assert.False(settings.RecordMicrophone);
    }

    [Fact]
    public async Task MissingFpsPreferenceAndNewRecordingDefaultToTwentyWithoutOverwritingStoredChoice()
    {
        await File.WriteAllTextAsync(_tempFile,"{}");
        var service = new SettingsService(_tempFile);
        Assert.Equal(20,(await service.LoadSettingsAsync()).Fps);
        Assert.Equal(20,new RecordingConfiguration().Fps);
        await service.SaveSettingsAsync(new UserSettings { Fps = 30 });
        Assert.Equal(30,(await service.LoadSettingsAsync()).Fps);
    }

    [Fact]
    public async Task SaveAndLoadSettings_ShouldPreserveValues()
    {
        var service = new SettingsService(_tempFile);
        var original = new UserSettings
        {
            Fps = 40,
            Language = AppLanguage.EnUs,
            EncoderType = HardwareEncoderType.NvidiaNvenc,
            CursorEffect = CursorEffectMode.HighlightHalo,
            RecordSystemAudio = false,
            RecordMicrophone = true,
            SelectedMicrophoneId = "usb_mic_1",
            CaptureRangeMode = "CustomRegion",
            RegionX = 200,
            RegionY = 150,
            RegionWidth = 1920,
            RegionHeight = 1080,
            CustomOutputDirectory = @"D:\MyRecordings",
            MinimizeOnRecord = true
        };

        await service.SaveSettingsAsync(original);
        var loaded = await service.LoadSettingsAsync();

        Assert.NotNull(loaded);
        Assert.Equal(40, loaded.Fps);
        Assert.Equal(AppLanguage.EnUs, loaded.Language);
        Assert.Equal(HardwareEncoderType.NvidiaNvenc, loaded.EncoderType);
        Assert.Equal(CursorEffectMode.HighlightHalo, loaded.CursorEffect);
        Assert.False(loaded.RecordSystemAudio);
        Assert.True(loaded.RecordMicrophone);
        Assert.Equal("usb_mic_1", loaded.SelectedMicrophoneId);
        Assert.Equal("CustomRegion", loaded.CaptureRangeMode);
        Assert.Equal(200, loaded.RegionX);
        Assert.Equal(150, loaded.RegionY);
        Assert.Equal(1920, loaded.RegionWidth);
        Assert.Equal(1080, loaded.RegionHeight);
        Assert.Equal(@"D:\MyRecordings", loaded.CustomOutputDirectory);
        Assert.True(loaded.MinimizeOnRecord);
    }

    [Theory]
    [InlineData(5, 5)]
    [InlineData(10, 10)]
    [InlineData(20, 20)]
    [InlineData(30, 30)]
    [InlineData(40, 40)]
    [InlineData(60, 30)]
    public async Task RemovedSixtyFpsPreferenceMigratesWithoutChangingOtherFrameRates(int oldFps, int expected)
    {
        await File.WriteAllTextAsync(_tempFile, $"{{\"Fps\":{oldFps}}}");
        var service = new SettingsService(_tempFile);
        var loaded = await service.LoadSettingsAsync();
        Assert.Equal(expected, loaded.Fps);
        await service.SaveSettingsAsync(loaded);
        Assert.Equal(expected, (await service.LoadSettingsAsync()).Fps);
        // Existing projects/sessions retain their original timing metadata.
        var recording = System.Text.Json.JsonSerializer.Deserialize<RecordingConfiguration>("{\"Fps\":60}");
        Assert.Equal(60, recording!.Fps);
    }

    [Fact]
    public async Task LoadSettings_WhenFileCorrupted_ShouldFallbackToDefaults()
    {
        await File.WriteAllTextAsync(_tempFile, "{ corrupted json !!!");
        var service = new SettingsService(_tempFile);
        var loaded = await service.LoadSettingsAsync();

        Assert.NotNull(loaded);
        Assert.Equal(20, loaded.Fps);
        Assert.Equal(AppLanguage.ZhTw, loaded.Language);
    }
}

public sealed class SettingsWriteTests
{
    [Fact]
    public async Task ConcurrentSavesAndCancellationKeepTheLastCommittedSnapshot()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(dir.FullName, "prefs.json");
            var service = new SettingsService(file);
            await Task.WhenAll(Enumerable.Range(1, 32).Select(i =>
                service.SaveSettingsAsync(new() { RegionX = i, RegionY = i * 2 })));
            var last = await service.LoadSettingsAsync();
            Assert.Equal(last.RegionX * 2, last.RegionY);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.SaveSettingsAsync(new(), new CancellationToken(true)));
            Assert.Equal(last.RegionX, (await service.LoadSettingsAsync()).RegionX);
            Assert.Empty(dir.GetFiles("*.tmp"));
        }
        finally { dir.Delete(true); }
    }
}
