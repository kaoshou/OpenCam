// SPDX-License-Identifier: AGPL-3.0-or-later
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Input;
using ScreenRecorder.UI.ViewModels;

namespace ScreenRecorder.UI.Views;

public partial class SettingsWindow : Window
{
    private SettingsViewModel? _viewModel;

    public SettingsWindow()
    {
        InitializeComponent();

        DataContextChanged += (s, e) =>
        {
            if (_viewModel is not null)
            {
                _viewModel.RequestClose -= Close;
                _viewModel.ShortcutInvalid -= FocusShortcut;
            }
            _viewModel = DataContext as SettingsViewModel;
            if (_viewModel is not null)
            {
                _viewModel.RequestClose += Close;
                _viewModel.ShortcutInvalid += FocusShortcut;
            }
        };

        Closed += (s, e) =>
        {
            _viewModel?.Dispose();
            DataContext = null;
        };

        Closing += (_, e) =>
        {
            if (_viewModel?.IsSaving == true) e.Cancel = true;
        };

        KeyDown += (s, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close();
            }
        };
    }

    public SettingsWindow(SettingsViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (Screens.ScreenFromWindow(this) is not { } screen) return;
        var frame = Math.Max(0, (FrameSize?.Height ?? ClientSize.Height) - ClientSize.Height);
        var available = screen.WorkingArea.Height / screen.Scaling - frame - 16;
        if (Height <= available) return;
        Height = Math.Max(MinHeight, available);
        Position = new(Position.X, screen.WorkingArea.Y + (int)(8 * screen.Scaling));
    }

    private void FocusShortcut(string id)
    {
        // The expander and error banner must finish layout before scrolling.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!IsVisible || _viewModel?.ErrorMessage is null) return;
            UpdateLayout();
            var field = PreferencesScroll.GetVisualDescendants().OfType<ComboBox>()
                .FirstOrDefault(c => Equals(c.Tag, id));
            if (field is null) return;
            field.Focus(NavigationMethod.Tab);
            // Leave room for the preceding action when two adjacent rows conflict.
            if (PreferencesScroll.Content is Visual content && field.TranslatePoint(default, content) is { } point)
                PreferencesScroll.Offset = new Vector(0, Math.Max(0, point.Y - PreferencesScroll.Viewport.Height / 3));
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void JumpToSettingsSection(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string name } || this.FindControl<Border>(name) is not { } section) return;
        if (PreferencesScroll.Content is Visual content && section.TranslatePoint(default, content) is { } origin)
            PreferencesScroll.Offset = new Vector(0, origin.Y);
        var target = section.GetVisualDescendants().OfType<Control>()
            .FirstOrDefault(c => c.Focusable && c.IsEffectivelyVisible && c.IsEffectivelyEnabled);
        target?.Focus();
    }
}
