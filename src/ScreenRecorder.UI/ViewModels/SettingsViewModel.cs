// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScreenRecorder.Core.Interfaces;
using ScreenRecorder.Core.Enums;
using ScreenRecorder.Core;
using ScreenRecorder.Core.Localization;
using ScreenRecorder.Core.Models;
using ScreenRecorder.UI.Localization;

namespace ScreenRecorder.UI.ViewModels;

public partial class SettingsViewModel : ObservableObject, IDisposable
{
    public LanguageManager Strings => LanguageManager.Instance;
    public string DisplayVersion => ProductInfo.DisplayVersion;
    public string VersionLabelText => Strings.GetFormatted("VersionLabel", ProductInfo.PackageDisplayVersion);

    private readonly ISettingsService _settingsService;
    private UserSettings _currentSettings = new();

    public bool UsesRecordingContent { get; init; } = true;
    public bool HasCaptureChoices => AvailableCaptureModes.Count > 1;
    [ObservableProperty] private bool _isSaving;
    [ObservableProperty] private bool _annotationShortcutsExpanded;
    public event Action? RequestClose;
    internal event Action<string>? ShortcutInvalid;
    public event Action<UserSettings>? SettingsSaved;

    // 項目定義
    public record ModifierOption(uint Value, string DisplayName);
    public record KeyOption(string KeyName, int VirtualKey);
    public sealed class AnnotationShortcutRow(string id, string label, IReadOnlyList<ModifierOption> modifiers, IReadOnlyList<KeyOption> keys)
    {
        public string Id { get; } = id;
        public string Label { get; } = label;
        public IReadOnlyList<ModifierOption> Modifiers { get; } = modifiers;
        public IReadOnlyList<KeyOption> Keys { get; } = keys;
        public ModifierOption? SelectedModifier { get; set; }
        public KeyOption? SelectedKey { get; set; }
    }
    public ObservableCollection<AnnotationShortcutRow> AnnotationShortcutRows { get; } = new();
    public record LanguageOption(AppLanguage Language, string DisplayName);
    public record QualityOption(string PresetKey, string DisplayName);
    public record DiskThresholdOption(double Value, string DisplayName);
    public record CaptureModeOption(WindowsCaptureMode Mode, string DisplayName, bool Native = false);
    public record PreflightModeOption(RecordingPreflightMode Mode, string DisplayName);
    public ObservableCollection<PreflightModeOption> AvailablePreflightModes { get; } = new();
    [ObservableProperty] private PreflightModeOption? _selectedPreflightMode;
    public bool SupportsWindowsCapture { get; }
    public bool SupportsMacOsCapture => !SupportsWindowsCapture && OperatingSystem.IsMacOS();
    public bool SupportsNativeCapture => SupportsMacOsCapture;
    public bool SupportsCaptureSelection => SupportsWindowsCapture || SupportsMacOsCapture;
    public string CaptureModeNotice => Strings[RecordingBuildProfile.NativeOnlyTest
        ? (SupportsMacOsCapture ? "MacNativeOnlyCaptureNotice" : "NativeOnlyCaptureNotice")
        : SupportsWindowsCapture ? "CaptureModeNotice" : "MacCaptureModeNotice"];
    [ObservableProperty] private bool _nativeCaptureEnabled;
    [ObservableProperty] private bool _editablePointerEnabled;
    public bool SupportsEditablePointer => false;
    partial void OnEditablePointerEnabledChanged(bool value)
    {
        if (value && !SupportsEditablePointer) EditablePointerEnabled = false;
    }
    public string EditablePointerNotice => Strings[SupportsEditablePointer ? "EditablePointerNotice" : "EditablePointerWindowsUnavailable"];
    public bool CanEnableEditablePointer => SupportsEditablePointer && SupportsNativeCapture && CanEditCaptureMode && NativeCaptureEnabled;
    partial void OnNativeCaptureEnabledChanged(bool value)
    {
        if (RecordingBuildProfile.NativeOnlyTest && SupportsMacOsCapture && !value) { NativeCaptureEnabled = true; return; }
        if (SupportsWindowsCapture && value) { NativeCaptureEnabled = false; return; }
        if (!value) EditablePointerEnabled = false;
        OnPropertyChanged(nameof(CanEnableEditablePointer));
    }
    partial void OnCanEditCaptureModeChanged(bool value) => OnPropertyChanged(nameof(CanEnableEditablePointer));
    public ObservableCollection<CaptureModeOption> AvailableCaptureModes { get; } = new();
    [ObservableProperty] private CaptureModeOption? _selectedCaptureMode;
    partial void OnSelectedCaptureModeChanged(CaptureModeOption? value)
    {
        if (SupportsMacOsCapture && value is not null) NativeCaptureEnabled = value.Native;
    }
    [ObservableProperty] private bool _canEditCaptureMode = true;

    public ObservableCollection<ModifierOption> AvailableModifiers { get; } = new();
    public ObservableCollection<KeyOption> AvailableKeys { get; } = new();
    public ObservableCollection<LanguageOption> AvailableLanguages { get; } = new();
    public ObservableCollection<QualityOption> AvailableQualities { get; } = new();
    public ObservableCollection<DiskThresholdOption> AvailableWarningThresholds { get; } = new();
    public ObservableCollection<DiskThresholdOption> AvailableCriticalThresholds { get; } = new();

    // 綁定屬性
    [ObservableProperty]
    private ModifierOption? _selectedStartStopModifier;

    [ObservableProperty]
    private KeyOption? _selectedStartStopKey;

    [ObservableProperty]
    private ModifierOption? _selectedPauseResumeModifier;

    [ObservableProperty]
    private KeyOption? _selectedPauseResumeKey;
    [ObservableProperty] private ModifierOption? _selectedBookmarkModifier;
    [ObservableProperty] private KeyOption? _selectedBookmarkKey;
    public Func<UserSettings, string?>? TryApplyHotkeys { get; set; }

    [ObservableProperty]
    private LanguageOption? _selectedLanguage;

    [ObservableProperty]
    private QualityOption? _selectedQuality;

    [ObservableProperty]
    private DiskThresholdOption? _selectedWarningThreshold;

    [ObservableProperty]
    private DiskThresholdOption? _selectedCriticalThreshold;

    [ObservableProperty]
    private bool _openFolderOnFinished;

    [ObservableProperty]
    private bool _deleteWorkingFileAfterRemux;

    [ObservableProperty]
    private bool _minimizeOnRecord;
    [ObservableProperty] private bool _monitorBarEnabled = true;
    [ObservableProperty] private bool _microphoneSilenceReminderEnabled = true;
    [ObservableProperty] private bool _screenAnnotationsEnabled = true;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private string? _successMessage;

    [ObservableProperty]
    private int _selectedTabIndex = 0; // 0: 偏好設定, 1: 關於本程式

    public bool IsPreferencesTab => SelectedTabIndex == 0;
    public bool IsAboutTab => SelectedTabIndex == 1;

    partial void OnSelectedTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsPreferencesTab));
        OnPropertyChanged(nameof(IsAboutTab));
    }

    [RelayCommand]
    public void SwitchToTab(int tabIndex)
    {
        SelectedTabIndex = tabIndex;
    }

    [RelayCommand]
    public void ShowPreferencesTab()
    {
        SelectedTabIndex = 0;
    }

    [RelayCommand]
    public void ShowAboutTab()
    {
        SelectedTabIndex = 1;
    }

    [RelayCommand]
    public void OpenGitHub()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://github.com/kaoshou/OpenCam")
            {
                UseShellExecute = true
            });
        }
        catch { }
    }

    public SettingsViewModel(ISettingsService settingsService, bool? supportsWindowsCapture = null)
    {
        SupportsWindowsCapture = supportsWindowsCapture ?? OperatingSystem.IsWindows();
        _settingsService = settingsService;
        InitializeOptions();
        Strings.PropertyChanged += OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LanguageManager.CurrentLanguage))
            RefreshOptionLabels();
    }

    public void Dispose() => Strings.PropertyChanged -= OnLanguageChanged;

    private void InitializeOptions()
    {
        RefreshWebDefaults();
        RefreshCaptureModes();
        RefreshPreflightModes();
        // 1. 修飾鍵清單 (0=None, 1=Alt, 2=Ctrl, 4=Shift, 3=Ctrl+Alt, 6=Ctrl+Shift, 5=Alt+Shift)
        AvailableModifiers.Clear();
        AvailableModifiers.Add(new ModifierOption(0, Strings["HotkeyNoModifier"]));
        AvailableModifiers.Add(new ModifierOption(2, "Ctrl"));
        AvailableModifiers.Add(new ModifierOption(1, "Alt"));
        AvailableModifiers.Add(new ModifierOption(4, "Shift"));
        AvailableModifiers.Add(new ModifierOption(6, "Ctrl + Shift"));
        AvailableModifiers.Add(new ModifierOption(3, "Ctrl + Alt"));
        AvailableModifiers.Add(new ModifierOption(5, "Alt + Shift"));

        // 2. 主按鍵清單 (F1~F12, R, S, P, Space, Insert, Home)
        AvailableKeys.Clear();
        for (int i = 1; i <= 12; i++)
        {
            AvailableKeys.Add(new KeyOption($"F{i}", 0x70 + (i - 1)));
        }
        AvailableKeys.Add(new KeyOption("R", 0x52));
        AvailableKeys.Add(new KeyOption("S", 0x53));
        AvailableKeys.Add(new KeyOption("P", 0x50));
        AvailableKeys.Add(new KeyOption("M", 0x4D));
        AvailableKeys.Add(new KeyOption("Space", 0x20));
        AvailableKeys.Add(new KeyOption("Insert", 0x2D));
        AvailableKeys.Add(new KeyOption("Home", 0x24));

        // 3. 語言清單
        PopulateLanguages();

        // 4. 畫質品質清單
        AvailableQualities.Clear();
        AvailableQualities.Add(new QualityOption("Ultra", Strings["QualityUltra"]));
        AvailableQualities.Add(new QualityOption("Standard", Strings["QualityStandard"]));
        AvailableQualities.Add(new QualityOption("Compact", Strings["QualityCompact"]));

        // 5. 磁碟警示門檻 (GB) & 危急門檻 (MB)
        PopulateDiskThresholdOptions();
    }

    private void PopulateLanguages()
    {
        AvailableLanguages.Clear();
        AvailableLanguages.Add(new LanguageOption(AppLanguage.ZhTw, Strings["LanguageOptionZhTw"]));
        AvailableLanguages.Add(new LanguageOption(AppLanguage.EnUs, Strings["LanguageOptionEnUs"]));
        AvailableLanguages.Add(new LanguageOption(AppLanguage.JaJp, Strings["LanguageOptionJaJp"]));
        AvailableLanguages.Add(new LanguageOption(AppLanguage.ZhCn, Strings["LanguageOptionZhCn"]));
    }

    private void PopulateDiskThresholdOptions()
    {
        var warnVal = SelectedWarningThreshold?.Value ?? 2.0;
        AvailableWarningThresholds.Clear();
        AvailableWarningThresholds.Add(new DiskThresholdOption(1.0, "1.0 GB"));
        AvailableWarningThresholds.Add(new DiskThresholdOption(2.0, $"2.0 GB ({Strings["RecommendedTag"]})"));
        AvailableWarningThresholds.Add(new DiskThresholdOption(5.0, "5.0 GB"));
        AvailableWarningThresholds.Add(new DiskThresholdOption(10.0, "10.0 GB"));
        SelectedWarningThreshold = AvailableWarningThresholds.FirstOrDefault(w => Math.Abs(w.Value - warnVal) < 0.1) ?? AvailableWarningThresholds[1];

        var critVal = SelectedCriticalThreshold?.Value ?? 500.0;
        AvailableCriticalThresholds.Clear();
        AvailableCriticalThresholds.Add(new DiskThresholdOption(200.0, "200 MB"));
        AvailableCriticalThresholds.Add(new DiskThresholdOption(500.0, $"500 MB ({Strings["RecommendedTag"]})"));
        AvailableCriticalThresholds.Add(new DiskThresholdOption(1000.0, "1000 MB (1.0 GB)"));
        SelectedCriticalThreshold = AvailableCriticalThresholds.FirstOrDefault(c => Math.Abs(c.Value - critVal) < 1.0) ?? AvailableCriticalThresholds[1];
    }

    private void RefreshOptionLabels()
    {
        var annotationSelection=AnnotationShortcutRows.ToDictionary(row=>row.Id,row=>new AnnotationShortcut
        {Modifiers=row.SelectedModifier?.Value??0,Key=row.SelectedKey?.KeyName??""});
        var startModifier=SelectedStartStopModifier?.Value;
        var pauseModifier=SelectedPauseResumeModifier?.Value;
        var bookmarkModifier=SelectedBookmarkModifier?.Value;
        if(AvailableModifiers.Count>0)AvailableModifiers[0]=new ModifierOption(0,Strings["HotkeyNoModifier"]);
        SelectedStartStopModifier=AvailableModifiers.FirstOrDefault(x=>x.Value==startModifier);
        SelectedPauseResumeModifier=AvailableModifiers.FirstOrDefault(x=>x.Value==pauseModifier);
        SelectedBookmarkModifier=AvailableModifiers.FirstOrDefault(x=>x.Value==bookmarkModifier);
        if(annotationSelection.Count>0)LoadAnnotationShortcuts(annotationSelection);
        RefreshWebDefaults();
        RefreshCaptureModes();
        RefreshPreflightModes();
        OnPropertyChanged(nameof(VersionLabelText));
        OnPropertyChanged(nameof(EditablePointerNotice));
        OnPropertyChanged(nameof(CaptureModeNotice));
        var lang = SelectedLanguage?.Language ?? AppLanguage.ZhTw;
        PopulateLanguages();
        SelectedLanguage = AvailableLanguages.FirstOrDefault(l => l.Language == lang) ?? AvailableLanguages[0];

        var quality = SelectedQuality?.PresetKey ?? "Standard";
        AvailableQualities.Clear();
        AvailableQualities.Add(new QualityOption("Ultra", Strings["QualityUltra"]));
        AvailableQualities.Add(new QualityOption("Standard", Strings["QualityStandard"]));
        AvailableQualities.Add(new QualityOption("Compact", Strings["QualityCompact"]));
        SelectedQuality = AvailableQualities.FirstOrDefault(q => q.PresetKey == quality) ?? AvailableQualities[1];

        PopulateDiskThresholdOptions();
    }

    private void LoadAnnotationShortcuts(Dictionary<string, AnnotationShortcut>? saved)
    {
        var defaults=AnnotationShortcut.Defaults();
        var keys=AvailableKeys.Concat(new[]{new KeyOption("Escape",0x1b)}).ToArray();
        AnnotationShortcutRows.Clear();
        foreach(var (id,label) in new[]{("togglePen","AnnotationsHotkeyTogglePen"),("toggleToolbar","AnnotationsHotkeyToolbar"),
            ("finish","AnnotationsHotkeyFinish"),("pen","AnnotationsPen"),("line","AnnotationsLine"),
            ("rectangle","AnnotationsRectangle"),("ellipse","AnnotationsEllipse")})
        {
            var value=saved is not null && saved.TryGetValue(id,out var stored) && stored is not null ? stored : defaults[id];
            var allowedKeys=id=="finish"?keys:AvailableKeys.ToArray();
            var row=new AnnotationShortcutRow(id,Strings[label],AvailableModifiers,allowedKeys)
            {
                SelectedModifier=AvailableModifiers.FirstOrDefault(x=>x.Value==value.Modifiers) ?? AvailableModifiers[0],
                SelectedKey=allowedKeys.FirstOrDefault(x=>string.Equals(x.KeyName,value.Key,StringComparison.OrdinalIgnoreCase))
                    ?? allowedKeys.First(x=>x.KeyName==defaults[id].Key)
            };
            AnnotationShortcutRows.Add(row);
        }
    }

    public async Task LoadSettingsAsync()
    {
        _currentSettings = await _settingsService.LoadSettingsAsync();
        LoadAnnotationShortcuts(_currentSettings.AnnotationShortcuts);
        LoadWebLanguages(_currentSettings.WebPlayerLanguages);
        NativeCaptureEnabled = SupportsMacOsCapture && (RecordingBuildProfile.NativeOnlyTest || _currentSettings.NativeCaptureEnabled);
        EditablePointerEnabled = SupportsEditablePointer && NativeCaptureEnabled && _currentSettings.EditablePointerEnabled;
        SelectedBookmarkModifier = AvailableModifiers.FirstOrDefault(m => m.Value == _currentSettings.BookmarkHotkeyModifiers) ?? AvailableModifiers.Single(m => m.Value == 6);
        SelectedBookmarkKey = AvailableKeys.FirstOrDefault(k => k.KeyName.Equals(_currentSettings.BookmarkHotkeyKey, StringComparison.OrdinalIgnoreCase)) ?? AvailableKeys.Single(k => k.KeyName == "M");
        SelectedCaptureMode = AvailableCaptureModes.Single(o => SupportsMacOsCapture
            ? o.Native == NativeCaptureEnabled : o.Mode == (RecordingBuildProfile.NativeOnlyTest
                ? WindowsCaptureMode.Automatic : _currentSettings.WindowsCaptureMode));

        SelectedStartStopModifier = AvailableModifiers.FirstOrDefault(m => m.Value == _currentSettings.StartStopHotkeyModifiers)
                                    ?? AvailableModifiers[0];
        SelectedStartStopKey = AvailableKeys.FirstOrDefault(k => k.KeyName.Equals(_currentSettings.StartStopHotkeyKey, StringComparison.OrdinalIgnoreCase))
                               ?? AvailableKeys.FirstOrDefault(k => k.KeyName == "F9");

        SelectedPauseResumeModifier = AvailableModifiers.FirstOrDefault(m => m.Value == _currentSettings.PauseResumeHotkeyModifiers)
                                      ?? AvailableModifiers[0];
        SelectedPauseResumeKey = AvailableKeys.FirstOrDefault(k => k.KeyName.Equals(_currentSettings.PauseResumeHotkeyKey, StringComparison.OrdinalIgnoreCase))
                                 ?? AvailableKeys.FirstOrDefault(k => k.KeyName == "F9");

        SelectedLanguage = AvailableLanguages.FirstOrDefault(l => l.Language == _currentSettings.Language)
                           ?? AvailableLanguages[0];

        SelectedQuality = AvailableQualities.FirstOrDefault(q => q.PresetKey.Equals(_currentSettings.VideoQualityPreset, StringComparison.OrdinalIgnoreCase))
                          ?? AvailableQualities[1];

        SelectedWarningThreshold = AvailableWarningThresholds.FirstOrDefault(w => Math.Abs(w.Value - _currentSettings.DiskWarningThresholdGb) < 0.1)
                                   ?? AvailableWarningThresholds[1];

        SelectedCriticalThreshold = AvailableCriticalThresholds.FirstOrDefault(c => Math.Abs(c.Value - _currentSettings.DiskCriticalThresholdMb) < 1.0)
                                    ?? AvailableCriticalThresholds[1];

        OpenFolderOnFinished = _currentSettings.OpenFolderOnFinished;
        DeleteWorkingFileAfterRemux = _currentSettings.DeleteWorkingFileAfterSuccessfulRemux;
        MinimizeOnRecord = _currentSettings.MinimizeOnRecord;
        SelectedPreflightMode = AvailablePreflightModes.Single(o => o.Mode == _currentSettings.RecordingPreflightMode);
        MonitorBarEnabled = _currentSettings.MonitorBarEnabled;
        MicrophoneSilenceReminderEnabled = _currentSettings.MicrophoneSilenceReminderEnabled;
        ScreenAnnotationsEnabled = _currentSettings.ScreenAnnotationsEnabled;

        ErrorMessage = null;
        SuccessMessage = null;
    }

    [RelayCommand]
    public async Task SaveAsync()
    {
        if (IsSaving) return;
        ErrorMessage = SuccessMessage = null;
        var bindings = new List<(ModifierOption? Mod, KeyOption? Key, string Action, string Id, bool IsAnnotation)>
        {
            (SelectedStartStopModifier, SelectedStartStopKey, Strings["HotkeyStartStopLabel"], "startStop", false),
            (SelectedPauseResumeModifier, SelectedPauseResumeKey, Strings["HotkeyPauseResumeLabel"], "pauseResume", false),
            (SelectedBookmarkModifier, SelectedBookmarkKey, Strings["BookmarkHotkey"], "bookmark", false)
        };
        if (ScreenAnnotationsEnabled)
            bindings.AddRange(AnnotationShortcutRows.Select(row =>
                (row.SelectedModifier, row.SelectedKey, row.Label, row.Id, true)));
        var used = new Dictionary<(uint, string), string>();
        foreach (var (mod, key, label, id, isAnnotation) in bindings)
        {
            var action = label.TrimEnd(':', '：', ' ');
            if (mod is null || key is null)
                ErrorMessage = Strings["HotkeyConflictError"];
            else if (SupportsWindowsCapture && key.KeyName == "F12" && id != "finish")
                ErrorMessage = Strings["HotkeyF12Reserved"];
            else if (used.TryGetValue((mod.Value, key.KeyName), out var other))
                ErrorMessage = Strings.GetFormatted("HotkeyConflictActions", other, action,
                    mod.Value == 0 ? key.KeyName : $"{mod.DisplayName} + {key.KeyName}");
            else
            {
                used.Add((mod.Value, key.KeyName), action);
                continue;
            }
            if (isAnnotation) AnnotationShortcutsExpanded = true;
            ShortcutInvalid?.Invoke(id);
            return;
        }

        var previousSettings = _currentSettings;
        var candidate = System.Text.Json.JsonSerializer.Deserialize<UserSettings>(System.Text.Json.JsonSerializer.Serialize(_currentSettings))!;
        candidate.AnnotationShortcuts = AnnotationShortcutRows.ToDictionary(row => row.Id,
            row => row.SelectedModifier is { } modifier && row.SelectedKey is { } key
                ? new AnnotationShortcut { Modifiers = modifier.Value, Key = key.KeyName }
                : AnnotationShortcut.Defaults()[row.Id]);
        candidate.ScreenAnnotationsEnabled = ScreenAnnotationsEnabled;
        candidate.StartStopHotkeyModifiers = SelectedStartStopModifier?.Value ?? 2;
        candidate.StartStopHotkeyKey = SelectedStartStopKey?.KeyName ?? "F9";
        candidate.PauseResumeHotkeyModifiers = SelectedPauseResumeModifier?.Value ?? 0;
        candidate.PauseResumeHotkeyKey = SelectedPauseResumeKey?.KeyName ?? "F9";
        candidate.BookmarkHotkeyModifiers = SelectedBookmarkModifier!.Value;
        candidate.BookmarkHotkeyKey = SelectedBookmarkKey!.KeyName;
        candidate.WebPlayerLanguages = GetWebLanguages();
        candidate.Language = SelectedLanguage?.Language ?? AppLanguage.ZhTw;
        candidate.VideoQualityPreset = SelectedQuality?.PresetKey ?? "Standard";
        if (SupportsWindowsCapture && CanEditCaptureMode)
            candidate.WindowsCaptureMode = SelectedCaptureMode?.Mode ?? WindowsCaptureMode.Automatic;
        if (CanEditCaptureMode)
            candidate.NativeCaptureEnabled = SupportsMacOsCapture && NativeCaptureEnabled;
        if (CanEditCaptureMode)
            candidate.EditablePointerEnabled = false;
        candidate.DiskWarningThresholdGb = SelectedWarningThreshold?.Value ?? 2.0;
        candidate.DiskCriticalThresholdMb = SelectedCriticalThreshold?.Value ?? 500.0;
        candidate.OpenFolderOnFinished = OpenFolderOnFinished;
        candidate.DeleteWorkingFileAfterSuccessfulRemux = DeleteWorkingFileAfterRemux;
        candidate.MinimizeOnRecord = MinimizeOnRecord;
        candidate.RecordingPreflightMode = SelectedPreflightMode?.Mode ?? RecordingPreflightMode.StartOnly;
        candidate.MonitorBarEnabled = MonitorBarEnabled;
        candidate.MicrophoneSilenceReminderEnabled = MicrophoneSilenceReminderEnabled;

        if (TryApplyHotkeys?.Invoke(candidate) is { } registrationError) { ErrorMessage = registrationError; return; }
        IsSaving = true;
        try { await _settingsService.SaveSettingsAsync(candidate); }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Could not persist preferences");
            var rollbackError = TryApplyHotkeys?.Invoke(previousSettings);
            ErrorMessage = Strings["SettingsWriteFailed"] + (rollbackError is null ? "" : " " + rollbackError);
            return;
        }
        finally { IsSaving = false; }

        _currentSettings = candidate;
        if (Strings.CurrentLanguage != candidate.Language) Strings.CurrentLanguage = candidate.Language;
        SuccessMessage = Strings["SettingsSavedSuccess"];
        SettingsSaved?.Invoke(candidate);
        RequestClose?.Invoke();
    }

    [RelayCommand]
    public void ResetToDefaults()
    {
        LoadWebLanguages(null);
        SelectedBookmarkModifier = AvailableModifiers.Single(m => m.Value == 6);
        SelectedBookmarkKey = AvailableKeys.Single(k => k.KeyName == "M");
        if (CanEditCaptureMode) SelectedCaptureMode = AvailableCaptureModes[0];
        if (CanEditCaptureMode) NativeCaptureEnabled = false;
        if (CanEditCaptureMode) EditablePointerEnabled = false;
        SelectedStartStopModifier = AvailableModifiers.Single(m => m.Value == 2);
        SelectedStartStopKey = AvailableKeys.FirstOrDefault(k => k.KeyName == "F9");

        SelectedPauseResumeModifier = AvailableModifiers[0]; // None
        SelectedPauseResumeKey = AvailableKeys.FirstOrDefault(k => k.KeyName == "F9");
        LoadAnnotationShortcuts(AnnotationShortcut.Defaults());

        SelectedLanguage = AvailableLanguages[0]; // ZhTw
        SelectedQuality = AvailableQualities[1];  // Standard (CRF 23)
        SelectedWarningThreshold = AvailableWarningThresholds[1]; // 2.0 GB
        SelectedCriticalThreshold = AvailableCriticalThresholds[1]; // 500 MB

        OpenFolderOnFinished = false;
        DeleteWorkingFileAfterRemux = false;
        MinimizeOnRecord = false;
        SelectedPreflightMode = AvailablePreflightModes.Single(o => o.Mode == RecordingPreflightMode.StartOnly);
        MonitorBarEnabled = true;
        MicrophoneSilenceReminderEnabled = true;
        ScreenAnnotationsEnabled = true;

        ErrorMessage = null;
        SuccessMessage = null;
    }

    [RelayCommand]
    public void Cancel()
    {
        RequestClose?.Invoke();
    }

    private void RefreshCaptureModes()
    {
        var selected = SelectedCaptureMode?.Mode ?? WindowsCaptureMode.Automatic;
        var native = NativeCaptureEnabled;
        AvailableCaptureModes.Clear();
        if (RecordingBuildProfile.NativeOnlyTest && SupportsMacOsCapture)
        {
            AvailableCaptureModes.Add(new(WindowsCaptureMode.ModernExperimental, Strings["MacCaptureScreenCaptureKit"], true));
            SelectedCaptureMode = AvailableCaptureModes.Single();
            return;
        }
        if (!SupportsMacOsCapture)
            AvailableCaptureModes.Add(new(WindowsCaptureMode.Automatic, Strings["CaptureModeAutomatic"]));
        if (RecordingBuildProfile.NativeOnlyTest && !SupportsMacOsCapture)
        {
            SelectedCaptureMode = AvailableCaptureModes.Single();
            return;
        }
        AvailableCaptureModes.Add(new(WindowsCaptureMode.CompatibleGdi, Strings[SupportsMacOsCapture ? "MacCaptureStandard" : "CaptureModeGdi"]));
        AvailableCaptureModes.Add(new(WindowsCaptureMode.ModernExperimental,
            Strings[SupportsMacOsCapture ? "MacCaptureScreenCaptureKit" : "CaptureModeModern"], SupportsMacOsCapture));
        SelectedCaptureMode = AvailableCaptureModes.Single(o => SupportsMacOsCapture ? o.Native == native : o.Mode == selected);
    }

    private void RefreshPreflightModes()
    {
        var selected = SelectedPreflightMode?.Mode ?? RecordingPreflightMode.StartOnly;
        AvailablePreflightModes.Clear();
        AvailablePreflightModes.Add(new(RecordingPreflightMode.Disabled, Strings["RecordingPreflightOff"]));
        AvailablePreflightModes.Add(new(RecordingPreflightMode.StartOnly, Strings["RecordingPreflightStartOnly"]));
        AvailablePreflightModes.Add(new(RecordingPreflightMode.StartAndResume, Strings["RecordingPreflightStartAndResume"]));
        SelectedPreflightMode = AvailablePreflightModes.Single(o => o.Mode == selected);
    }
}
