// SPDX-License-Identifier: AGPL-3.0-or-later
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;
using ScreenRecorder.Core.Localization;
using ScreenRecorder.Infrastructure.IPC;
using ScreenRecorder.UI.Localization;
using ScreenRecorder.UI.Projects;

[assembly: AvaloniaTestApplication(typeof(ScreenRecorder.Media.Tests.ProjectLayoutApp))]

namespace ScreenRecorder.Media.Tests;

public sealed class ProjectLayoutApp : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());
    public static AppBuilder BuildAvaloniaApp()
    {
        var realRendering=Environment.GetEnvironmentVariable("OPENCAM_REAL_UI_RENDER")=="1";
        var builder=AppBuilder.Configure<ProjectLayoutApp>();
        if(realRendering) builder=builder.UseSkia();
        return builder.UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=!realRendering});
    }
}

public sealed class ProjectWorkspaceLayoutTests
{
    [AvaloniaTheory]
    [InlineData(AppLanguage.ZhTw, "繁體中文（台灣） (zh-TW)", "簡體中文（中國大陸） (zh-CN)", "韓文 (ko)")]
    [InlineData(AppLanguage.ZhCn, "繁体中文（台湾） (zh-TW)", "简体中文（中国大陆） (zh-CN)", "韩文 (ko)")]
    [InlineData(AppLanguage.EnUs, "Traditional Chinese (Taiwan) (zh-TW)", "Simplified Chinese (Mainland China) (zh-CN)", "Korean (ko)")]
    public void SubtitleLanguageMenuUsesApplicationLanguageAndCodes(AppLanguage language, string tw, string cn, string ko)
    {
        var previous = LanguageManager.Instance.CurrentLanguage;
        LanguageManager.Instance.CurrentLanguage = language;
        var a = new ScreenRecorder.Core.Projects.ProjectSubtitleTrack(Guid.NewGuid(), "a.srt", "zh-TW", "", 1, new string('A',64), new string('A',64));
        var vm = new ProjectWorkspaceViewModel(new ClosedProjectClient()) { State = ProjectSnapshot.Closed with { Subtitles = new([a],a.Id) } };
        var dialog = new ProjectSubtitlesDialog(vm);
        try
        {
            dialog.Show();dialog.UpdateLayout();
            var picker = dialog.FindControl<StackPanel>("SubtitleRows")!.GetVisualDescendants().OfType<ComboBox>().Single();
            var labels = picker.ItemsSource!.Cast<object>().Select(x => x.ToString()).ToArray();
            Assert.Equal(tw, labels[0]);Assert.Equal(cn, labels[1]);Assert.Equal(ko, labels[3]);
        }
        finally { dialog.Close();LanguageManager.Instance.CurrentLanguage = previous; }
    }

    [AvaloniaFact]
    public void RemovingDefaultSubtitleSelectsRemainingTrackAtMinimumWidth()
    {
        var a = new ScreenRecorder.Core.Projects.ProjectSubtitleTrack(Guid.NewGuid(), "很長的教材字幕檔名.srt", "zh-TW", "", 1, new string('A',64), new string('A',64));
        var b = a with { Id = Guid.NewGuid(), OriginalName = "English.srt", Language = "en" };
        var vm = new ProjectWorkspaceViewModel(new ClosedProjectClient()) { State = ProjectSnapshot.Closed with { Subtitles = new([a,b],a.Id) } };
        var dialog = new ProjectSubtitlesDialog(vm) { Width = 640 };
        try
        {
            dialog.Show();dialog.UpdateLayout();
            var rows = dialog.FindControl<StackPanel>("SubtitleRows")!;
            var remove = rows.GetVisualDescendants().OfType<Button>().First();
            remove.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));dialog.UpdateLayout();
            Assert.True(Assert.Single(rows.GetVisualDescendants().OfType<RadioButton>()).IsChecked);
            var language = Assert.Single(rows.GetVisualDescendants().OfType<ComboBox>());
            Assert.True(language.Bounds.Width >= 230);
            Assert.True(rows.GetVisualDescendants().OfType<Border>().First().Bounds.Width <= rows.Bounds.Width);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public void ChangingSubtitleLanguagePreservesChosenDefaultTrack()
    {
        var a = new ScreenRecorder.Core.Projects.ProjectSubtitleTrack(Guid.NewGuid(), "a.srt", "zh-TW", "", 1, new string('A', 64), new string('A', 64));
        var b = a with { Id = Guid.NewGuid(), OriginalName = "b.srt", Language = "en" };
        var vm = new ProjectWorkspaceViewModel(new ClosedProjectClient()) { State = ProjectSnapshot.Closed with { Subtitles = new([a, b], a.Id) } };
        var dialog = new ProjectSubtitlesDialog(vm);
        try
        {
            dialog.Show(); dialog.UpdateLayout();
            var defaults = dialog.FindControl<StackPanel>("SubtitleRows")!.GetVisualDescendants().OfType<RadioButton>().ToArray();
            Assert.Equal(2, defaults.Length);
            defaults[1].IsChecked = true;
            var firstLanguage = dialog.FindControl<StackPanel>("SubtitleRows")!.GetVisualDescendants().OfType<ComboBox>().First();
            firstLanguage.SelectedIndex = 3;
            Assert.True(defaults[1].IsChecked);
            Assert.False(defaults[0].IsChecked);
            Assert.True(firstLanguage.Bounds.Width >= 230);
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<ComboBox>(), c => c.Name == "DefaultSubtitlePicker");
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public async Task WorkspaceOffersSubtitleManagementAndPreviewControls()
    {
        var window = new SizedProjectWorkspace { DataContext = new ProjectWorkspaceViewModel(new ClosedProjectClient()) };
        try
        {
            window.Show(); window.UpdateLayout();
            Assert.NotNull(window.FindControl<Button>("SubtitlesButton"));
            Assert.NotNull(window.FindControl<ComboBox>("PreviewSubtitlesPicker"));
            Assert.NotNull(window.FindControl<TextBlock>("PreviewSubtitleText"));
        }
        finally { await window.RequestCloseAsync(); }
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NameDialogButtonsCenterTheirContent(bool rename, bool clip)
    {
        var dialog = new ProjectNameDialog("教材", rename, clip);
        try
        {
            dialog.Show(); dialog.UpdateLayout();
            foreach (var name in new[] { "CancelButton", "ConfirmButton" })
            {
                var button = dialog.FindControl<Button>(name)!;
                var presenter = button.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().First();
                Assert.Equal(Avalonia.Layout.HorizontalAlignment.Center, presenter.HorizontalContentAlignment);
                Assert.Equal(Avalonia.Layout.VerticalAlignment.Center, presenter.VerticalContentAlignment);
            }
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public async Task ExportArrowUsesConsistentVectorIcon()
    {
        var window = new SizedProjectWorkspace { DataContext = new ProjectWorkspaceViewModel(new ClosedProjectClient()) };
        try
        {
            window.Show(); window.UpdateLayout();
            var export = window.FindControl<Button>("ExportButton")!;
            Assert.Contains(export.GetVisualDescendants().OfType<ScreenRecorder.UI.Projects.Editor.EditorToolContent>(),
                icon => icon.Icon == "chevron-down");
            var arrow = export.GetVisualDescendants().OfType<ScreenRecorder.UI.Projects.Editor.EditorToolContent>().Single(i => i.Icon == "chevron-down");
            var path = arrow.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single();
            Assert.True(path.Bounds.Width <= 10 && path.Bounds.Height <= 6);
            Assert.Equal(Avalonia.Layout.VerticalAlignment.Center, arrow.VerticalAlignment);
        }
        finally { await window.RequestCloseAsync(); }
    }

    [AvaloniaTheory]
    [InlineData(1440, 900)]
    [InlineData(1280, 720)]
    [InlineData(1024, 640)]
    public async Task CompactChromeLeavesPreviewSpaceForEditing(int width, int height)
    {
        var window = new SizedProjectWorkspace { DataContext = new ProjectWorkspaceViewModel(new ClosedProjectClient()) };
        try
        {
            window.Show();
            window.ResizeClient(new Size(width, height));
            window.UpdateLayout();
            var preview = window.FindControl<Border>("PreviewPane")!;
            var position = preview.TranslatePoint(default, window)!.Value;
            Assert.True(position.Y <= 120, $"Header consumes {position.Y}px before the preview.");
            Assert.True(preview.Bounds.Height >= height * .4, $"Preview receives only {preview.Bounds.Height}px of {height}px.");
        }
        finally { await window.RequestCloseAsync(); }
    }

    [AvaloniaTheory]
    [InlineData(AppLanguage.ZhTw, false)]
    [InlineData(AppLanguage.ZhTw, true)]
    [InlineData(AppLanguage.ZhCn, false)]
    [InlineData(AppLanguage.ZhCn, true)]
    [InlineData(AppLanguage.EnUs, false)]
    [InlineData(AppLanguage.EnUs, true)]
    public async Task LongNamesStayBoundedAndVirtualizedSelectionSurvivesScroll(AppLanguage language, bool dark)
    {
        var previous = LanguageManager.Instance.CurrentLanguage;
        LanguageManager.Instance.CurrentLanguage = language;
        var client = new ProjectWorkspaceClipLoadingTests.ClipClient();
        var longName = string.Concat(Enumerable.Repeat(language == AppLanguage.ZhTw ? "長片段名稱測試" : "LongClipName", 16));
        client.State = client.State with { Name = longName };
        for (var index = 0; index < client.Clips.Length; index++)
            client.Clips[index] = client.Clips[index] with { Name = longName };
        var vm = new ProjectWorkspaceViewModel(client);
        await vm.RefreshAsync();
        var window = new SizedProjectWorkspace { DataContext = vm };
        try
        {
            window.Show();
            window.ResizeClient(new Size(1280, 720));
            window.RequestedThemeVariant = dark ? Avalonia.Styling.ThemeVariant.Dark : Avalonia.Styling.ThemeVariant.Light;
            window.UpdateLayout();
            var list = window.FindControl<ListBox>("ClipList")!;
            vm.SelectedClip = vm.Clips[150];
            list.ScrollIntoView(vm.Clips[199]);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Same(vm.Clips[150], vm.SelectedClip);
            Assert.Same(vm.SelectedClip, list.SelectedItem);
            var realized = list.GetVisualDescendants().OfType<ListBoxItem>().ToArray();
            Assert.InRange(realized.Length, 1, 30);
            var texts = realized.SelectMany(row => row.GetVisualDescendants().OfType<TextBlock>())
                .Where(text => text.Text == longName).ToArray();
            Assert.NotEmpty(texts);
            foreach (var text in texts)
            {
                Assert.True(text.Bounds.Height <= 50, $"Clip name consumes {text.Bounds.Height}px instead of a compact row.");
            }
            var title = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == longName &&
                !t.GetVisualAncestors().Contains(list));
            Assert.True(title.TextLayout.Width <= title.Bounds.Width + 1, "Project title renders over header actions.");
        }
        finally { await window.RequestCloseAsync(); LanguageManager.Instance.CurrentLanguage = previous; }
    }

    [AvaloniaTheory]
    [InlineData(1440, 900, true, true)]
    [InlineData(1280, 720, true, false)]
    [InlineData(1024, 640, false, false)]
    public async Task ApprovedEditorRegionsUseClientBounds(int width, int height, bool left, bool right)
    {
        var window = new SizedProjectWorkspace { DataContext = new ProjectWorkspaceViewModel(new ClosedProjectClient()),
            Width = width, Height = height };
        try
        {
            window.Show();
            window.Width = width; window.Height = height;
            window.ResizeClient(new Size(width, height));
            window.UpdateLayout();
            Assert.Equal(width, window.ClientSize.Width);
            Assert.Equal(height, window.ClientSize.Height);
            var preview = window.FindControl<Border>("PreviewPane");
            var timeline = window.FindControl<Border>("TimelinePane");
            Assert.NotNull(preview); Assert.NotNull(timeline);
            Assert.True(preview.Bounds.Width >= 500);
            Assert.True(timeline.Bounds.Height >= 190);
            Assert.Equal(left, window.FindControl<Border>("ClipPane")!.IsVisible);
            Assert.Equal(right, window.FindControl<Border>("InspectorPane")!.IsVisible);
            Assert.True(preview.TranslatePoint(default, window)!.Value.Y < timeline.TranslatePoint(default, window)!.Value.Y);
        }
        finally { await window.RequestCloseAsync(); }
    }

    // Catches inspector content escaping its card/footer at supported window sizes.
    [AvaloniaTheory]
    [InlineData(1024, 640, AppLanguage.ZhTw)]
    [InlineData(1120, 740, AppLanguage.ZhTw)]
    [InlineData(1024, 640, AppLanguage.ZhCn)]
    [InlineData(1024, 640, AppLanguage.EnUs)]
    [InlineData(1120, 740, AppLanguage.ZhCn)]
    [InlineData(1120, 740, AppLanguage.EnUs)]
    public async Task InspectorActionsRemainInsideCardAndReachable(int width, int height, AppLanguage language)
    {
        var previous = LanguageManager.Instance.CurrentLanguage;
        LanguageManager.Instance.CurrentLanguage = language;
        var vm = new ProjectWorkspaceViewModel(new ClosedProjectClient());
        var window = new SizedProjectWorkspace { DataContext = vm, Width = width, Height = height };
        try
        {
            window.Show();
            window.Width = width;
            window.Height = height;
            window.ResizeClient(new Size(width, height));
            if (!window.FindControl<Border>("InspectorPane")!.IsVisible)
                window.FindControl<Button>("PropertiesToggle")!.RaiseEvent(
                    new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            window.Measure(new Size(width, height));
            window.Arrange(new Rect(0, 0, width, height));
            window.UpdateLayout();
            var card = window.FindControl<Border>("InspectorPane")!;
            var action = card.GetVisualDescendants().OfType<Button>()
                .Single(button => button.GetVisualDescendants().OfType<TextBlock>()
                    .Any(text => text.Text == vm.Strings["ProjectRefresh"]));
            var scroll = card.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            if (scroll is not null)
            {
                scroll.ScrollToEnd();
                window.UpdateLayout();
            }
            var position = action.TranslatePoint(default, card)!.Value;
            Assert.True(position.Y >= 0 && position.Y + action.Bounds.Height <= card.Bounds.Height,
                $"Inspector action at {position.Y}..{position.Y + action.Bounds.Height} escapes card height {card.Bounds.Height}.");
            Assert.True(action.Bounds.Width > 0 && action.Bounds.Height >= 36);
            if (scroll is not null && scroll.Extent.Height > scroll.Viewport.Height)
            {
                var bar = scroll.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ScrollBar>()
                    .Single(b => b.Orientation == Avalonia.Layout.Orientation.Vertical &&
                        b.GetVisualAncestors().OfType<ScrollViewer>().First() == scroll);
                var barLeft = bar.TranslatePoint(default, scroll)!.Value.X;
                var safeText = card.GetVisualDescendants().OfType<TextBlock>()
                    .Single(t => t.Text == vm.Strings["ProjectSourceSafe"]);
                var textRight = safeText.TranslatePoint(default, scroll)!.Value.X + safeText.Bounds.Width;
                Assert.True(textRight <= barLeft, $"Inspector text ends at {textRight}, underneath scrollbar starting at {barLeft}.");
            }
        }
        finally
        {
            await window.RequestCloseAsync();
            LanguageManager.Instance.CurrentLanguage = previous;
        }
    }

    private sealed class SizedProjectWorkspace : ProjectWorkspaceView
    {
        // Avalonia 11.2.5 makes its native resize callback private-protected.
        // Test-only reflection drives the same callback as the platform; production has no test hook.
        public void ResizeClient(Size size) => typeof(Window).GetMethod("HandleResized",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(this, [size, WindowResizeReason.User]);
    }

    private sealed class ClosedProjectClient : IProjectClient
    {
        public Task<ProjectReply> SendAsync(string command, ProjectRequest request, CancellationToken ct = default)
            => Task.FromResult(new ProjectReply(true, null, ProjectSnapshot.Closed));
    }
}
