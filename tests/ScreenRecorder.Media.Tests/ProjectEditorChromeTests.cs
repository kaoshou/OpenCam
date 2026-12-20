// SPDX-License-Identifier: AGPL-3.0-or-later
using Avalonia;
using Avalonia.Controls;
using Path = Avalonia.Controls.Shapes.Path;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using ScreenRecorder.Core.Localization;
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Infrastructure.IPC;
using ScreenRecorder.UI.Localization;
using ScreenRecorder.UI.Projects;
using ScreenRecorder.UI.Projects.Editor;

namespace ScreenRecorder.Media.Tests;

public sealed class ProjectEditorChromeTests
{
    [AvaloniaTheory]
    [InlineData(1440, 88)]
    [InlineData(1024, 112)]
    public async Task PreviewControlsStayCompactAndKeepTimeAndPlaybackTogether(double width, double maxHeight)
    {
        var vm = new ProjectWorkspaceViewModel(new TimedClipClient());
        await vm.RefreshAsync();
        var window = new ProjectWorkspaceView { DataContext = vm, Width = width, Height = 900 };
        try
        {
            window.Show(); window.UpdateLayout();
            var controls = window.FindControl<StackPanel>("PreviewControls")!;
            Assert.InRange(controls.Bounds.Height, 30, maxHeight);
            var time = controls.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == vm.TimelineTimeText);
            var play = controls.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, vm.PlaybackButtonText));
            Assert.InRange(Math.Abs(time.TranslatePoint(default, controls)!.Value.Y - play.TranslatePoint(default, controls)!.Value.Y), 0, 15);
        }
        finally { await window.RequestCloseAsync(); }
    }

    [AvaloniaTheory]
    [InlineData(AppLanguage.ZhTw)]
    [InlineData(AppLanguage.EnUs)]
    [InlineData(AppLanguage.JaJp)]
    [InlineData(AppLanguage.ZhCn)]
    public async Task InspectorActionsUseConsistentIconButtons(AppLanguage language)
    {
        var previous = LanguageManager.Instance.CurrentLanguage;
        LanguageManager.Instance.CurrentLanguage = language;
        var vm = new ProjectWorkspaceViewModel(new TimedClipClient());
        await vm.RefreshAsync();
        var window = new ProjectWorkspaceView { DataContext = vm, Width = 1440, Height = 900 };
        try
        {
            window.Show(); window.UpdateLayout();
            var pane = window.FindControl<Border>("InspectorPane")!;
            var buttons = pane.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Classes.Contains("inspectorAction")).ToArray();
            Assert.Equal(8, buttons.Length);
            foreach (var button in buttons)
            {
                var content = Assert.IsType<EditorToolContent>(button.Content);
                Assert.False(string.IsNullOrWhiteSpace(content.Text));
                Assert.NotNull(content.GetVisualDescendants().OfType<Path>().Single().Data);
                Assert.Equal(38, button.MinHeight);
                Assert.Equal(12, content.GetVisualDescendants().OfType<TextBlock>().Single().FontSize);
            }
            Assert.DoesNotContain(pane.GetVisualDescendants().OfType<Button>(),
                b => ReferenceEquals(b.Command, vm.ApplyPropertiesCommand) || ReferenceEquals(b.Command, vm.ResetPropertiesCommand));
            Assert.DoesNotContain(pane.GetVisualDescendants(), c => c.Name is "PointerStyleCombo" or "PointerSizeSlider");
            Assert.Null(window.FindControl<Button>("PointerSettingsButton"));
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<EditorToolContent>(),
                c => c.Text == vm.Strings["ProjectPointerMenu"]);
        }
        finally { await window.RequestCloseAsync(); LanguageManager.Instance.CurrentLanguage = previous; }
    }

    [AvaloniaTheory]
    [InlineData(AppLanguage.ZhTw, "編輯錄製內容", false)]
    [InlineData(AppLanguage.ZhCn, "编辑录制内容", false)]
    [InlineData(AppLanguage.EnUs, "Edit Recording", false)]
    [InlineData(AppLanguage.ZhTw, "編輯錄製內容", true)]
    [InlineData(AppLanguage.ZhCn, "编辑录制内容", true)]
    [InlineData(AppLanguage.EnUs, "Edit Recording", true)]
    public async Task RenameButtonRemainsBesideNameAndReachable(AppLanguage language, string title, bool longName)
    {
        var previous = LanguageManager.Instance.CurrentLanguage;
        LanguageManager.Instance.CurrentLanguage = language;
        var vm = new ProjectWorkspaceViewModel(new TimedClipClient());
        await vm.RefreshAsync();
        if (longName) vm.ApplyReply(new(true, null, vm.State with { Name = new string('錄', 200) }));
        var window = new ProjectWorkspaceView { DataContext = vm, Width = 1024, Height = 720 };
        try
        {
            window.Show(); window.UpdateLayout();
            Assert.Equal(title, window.Title);
            var button = window.FindControl<Button>("RenameProjectButton");
            Assert.NotNull(button);
            Assert.True(button.Bounds.Width >= 32);
            Assert.False(string.IsNullOrWhiteSpace(Avalonia.Automation.AutomationProperties.GetName(button)));
            Assert.True(button.BorderThickness.Left > 0);
            var name = window.FindControl<TextBlock>("ProjectNameLabel")!;
            var namePoint = name.TranslatePoint(default, window)!.Value;
            var buttonPoint = button.TranslatePoint(default, window)!.Value;
            Assert.InRange(buttonPoint.X - (namePoint.X + name.Bounds.Width), 0, 12);
            Assert.True(buttonPoint.X + button.Bounds.Width < window.ClientSize.Width);
            Assert.DoesNotContain(button.GetVisualDescendants().OfType<TextBlock>(), t => t.IsVisible && !string.IsNullOrEmpty(t.Text));
        }
        finally { await window.RequestCloseAsync(); LanguageManager.Instance.CurrentLanguage = previous; }
    }

    [AvaloniaFact]
    public async Task ExportLabelAndIconUseWhiteAgainstBlueBackground()
    {
        var vm = new ProjectWorkspaceViewModel(new TimedClipClient());
        await vm.RefreshAsync();
        var window = new ProjectWorkspaceView { DataContext = vm };
        try
        {
            window.Show(); window.UpdateLayout();
            var button = window.FindControl<Button>("ExportButton")!;
            var label = button.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == vm.Strings["ProjectExportMenu"]);
            Assert.Equal(Avalonia.Media.Colors.White, Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(label.Foreground).Color);
            var icons = button.GetVisualDescendants().OfType<Path>().ToArray();
            Assert.NotEmpty(icons);
            Assert.All(icons, icon => Assert.Equal(Avalonia.Media.Colors.White,
                Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(icon.Stroke).Color));
        }
        finally { await window.RequestCloseAsync(); }
    }

    [AvaloniaFact]
    public async Task DensityLabelUpdatesWhenLanguageChangesWhileOpen()
    {
        var previous = LanguageManager.Instance.CurrentLanguage;
        LanguageManager.Instance.CurrentLanguage = AppLanguage.ZhTw;
        var vm = new ProjectWorkspaceViewModel(new TimedClipClient());
        var window = new ProjectWorkspaceView { DataContext = vm };
        try
        {
            window.Show(); window.UpdateLayout();
            var toggle = window.FindControl<Button>("ClipDensityToggle")!;
            LanguageManager.Instance.CurrentLanguage = AppLanguage.EnUs;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal("Compact", toggle.GetVisualDescendants().OfType<EditorToolContent>().Single().Text);
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            LanguageManager.Instance.CurrentLanguage = AppLanguage.ZhTw;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal("縮圖", toggle.GetVisualDescendants().OfType<EditorToolContent>().Single().Text);
        }
        finally { await window.RequestCloseAsync(); LanguageManager.Instance.CurrentLanguage = previous; }
    }

    [AvaloniaTheory]
    [InlineData(AppLanguage.ZhTw)]
    [InlineData(AppLanguage.EnUs)]
    public async Task CompactListHidesThumbnailsAndShrinksRowsWithoutChangingEditState(AppLanguage language)
    {
        var previous = LanguageManager.Instance.CurrentLanguage;
        LanguageManager.Instance.CurrentLanguage = language;
        var client = new TimedClipClient();
        var vm = new ProjectWorkspaceViewModel(client);
        await vm.RefreshAsync();
        var window = new ProjectWorkspaceView { DataContext = vm, Width = 1440, Height = 900 };
        try
        {
            window.Show(); window.UpdateLayout();
            var list = window.FindControl<ListBox>("ClipList")!;
            vm.SelectedClip = vm.Clips[2];
            Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            var selectedRow = list.GetVisualDescendants().OfType<ListBoxItem>().Single(row => row.IsSelected);
            var presenter = selectedRow.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().First();
            Assert.True(presenter.Background is null || presenter.Background is Avalonia.Media.ISolidColorBrush brush && brush.Color.A == 0,
                "Fluent selection overlay must not cover the card's pale-blue background.");
            vm.Seek(100);
            Assert.Equal(100, vm.PlayheadTicks); // The fixture must include timing, not only clip names.
            var state = vm.State;
            var card = list.GetVisualDescendants().OfType<ProjectClipCard>().First();
            var normalHeight = card.Bounds.Height;
            Assert.True(card.GetVisualDescendants().OfType<Image>().Single().IsVisible);
            var toggle = window.FindControl<Button>("ClipDensityToggle");
            Assert.NotNull(toggle);
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            card = list.GetVisualDescendants().OfType<ProjectClipCard>().First();
            Assert.False(card.GetVisualDescendants().OfType<Image>().Single().IsVisible);
            Assert.True(card.Bounds.Height <= normalHeight * .6, $"Compact {card.Bounds.Height}, normal {normalHeight}, requested {card.Height}, desired {card.DesiredSize}, measure={card.IsMeasureValid}, arrange={card.IsArrangeValid}, parent={card.Parent?.GetType().Name}");
            Assert.Same(vm.Clips[2], list.SelectedItem);
            Assert.Equal(100, vm.PlayheadTicks);
            Assert.Equal(state, vm.State);
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(card.GetVisualDescendants().OfType<Image>().Single().IsVisible);
            Assert.Same(vm.Clips[2], vm.SelectedClip);
        }
        finally { await window.RequestCloseAsync(); LanguageManager.Instance.CurrentLanguage = previous; }
    }

    [AvaloniaTheory]
    [InlineData(AppLanguage.ZhTw, 1024)]
    [InlineData(AppLanguage.EnUs, 1024)]
    [InlineData(AppLanguage.ZhTw, 1440)]
    [InlineData(AppLanguage.EnUs, 1440)]
    public async Task ToolbarActionsHaveIconsAndRemainReachable(AppLanguage language, int width)
    {
        var previous = LanguageManager.Instance.CurrentLanguage;
        LanguageManager.Instance.CurrentLanguage = language;
        var vm = new ProjectWorkspaceViewModel(new ProjectWorkspaceClipLoadingTests.ClipClient());
        await vm.RefreshAsync();
        var window = new ProjectWorkspaceView { DataContext = vm, Width = width, Height = 900 };
        try
        {
            window.Show(); window.UpdateLayout();
            var pane = window.FindControl<Border>("TimelinePane")!;
            var buttons = pane.GetVisualDescendants().OfType<Button>().ToArray();
            Assert.True(buttons.Length >= 9);
            foreach (var button in buttons)
            {
                Assert.Contains(button.GetVisualDescendants().OfType<Path>(), p => p.Data is not null);
                var origin = button.TranslatePoint(default, pane)!.Value;
                Assert.True(origin.X >= 0 && origin.X + button.Bounds.Width <= pane.Bounds.Width + 1);
                Assert.True(button.Bounds.Height >= 32);
            }
            var clipPane = window.FindControl<Border>("ClipPane")!;
            var wasVisible = clipPane.IsVisible;
            window.FindControl<Button>("ClipsToggle")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.NotEqual(wasVisible, clipPane.IsVisible);
        }
        finally { await window.RequestCloseAsync(); LanguageManager.Instance.CurrentLanguage = previous; }
    }

    private sealed class TimedClipClient : IProjectClient
    {
        private readonly ProjectWorkspaceClipLoadingTests.ClipClient _inner = new();
        public async Task<ProjectReply> SendAsync(string command, ProjectRequest request, CancellationToken ct = default)
        {
            var reply = await _inner.SendAsync(command, request, ct);
            return reply.Clips is null ? reply : reply with { TimelineClips = reply.Clips.Select((clip, i) =>
                new ProjectTimelineClip(clip.Id, (request.Offset + i) * TimeSpan.TicksPerSecond,
                    (request.Offset + i + 1) * TimeSpan.TicksPerSecond)).ToArray() };
        }
    }
}
