// SPDX-License-Identifier: AGPL-3.0-or-later
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Threading;
using ScreenRecorder.Platform.Windows.Capture;
using ScreenRecorder.UI.ViewModels;
using ScreenRecorder.UI.Annotations;

namespace ScreenRecorder.UI.Recording;

internal partial class RecordingMonitorBar : Window
{
    private readonly MainViewModel _vm;
    private readonly Window _main;
    private PixelPoint? _dragOrigin;
    private int _dragLeft;
    private Screen? _targetScreen;
    private bool _keyboardNavigation;
    private double _offset;
    private readonly DispatcherTimer _collapse = new() { Interval = TimeSpan.FromMilliseconds(800) };

    public RecordingMonitorBar(MainViewModel vm, Window main, Action annotations, Action hide)
    {
        InitializeComponent();
        _vm = vm;
        _main = main;
        DataContext = vm;
        _offset = double.IsFinite(vm.MonitorBarOffset) ? Math.Clamp(vm.MonitorBarOffset, 0, 1) : .5;
        Pin.IsChecked = vm.MonitorBarPinned;
        Annotations.Click += (_, _) => annotations();
        HideBar.Click += (_, _) => hide();
        More.Click += (_, _) => Actions.IsVisible = More.IsChecked == true;
        Pin.Click += (_, _) =>
        {
            _vm.SaveMonitorPlacement(Pin.IsChecked == true, _offset);
            if (Pin.IsChecked == true || Alert.IsVisible) Expand();
            else Collapse();
        };
        PointerEntered += (_, _) => Expand();
        PointerExited += (_, _) => ScheduleCollapse();
        GotFocus += (_, e) => { _keyboardNavigation = e.NavigationMethod != NavigationMethod.Pointer; Expand(); };
        LostFocus += (_, _) => ScheduleCollapse();
        Summary.Click += (_, _) => Expand();
        Summary.AddHandler(PointerPressedEvent, StartDrag, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Summary.PointerMoved += MoveDrag;
        Summary.AddHandler(PointerReleasedEvent, EndDrag, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Summary.PointerCaptureLost += (_, _) => _dragOrigin = null;
        _collapse.Tick += (_, _) =>
        {
            _collapse.Stop();
            if (Pin.IsChecked != true && !IsPointerOver && !(_keyboardNavigation && IsKeyboardFocusWithin) && !Alert.IsVisible)
                Collapse();
        };
        Closed += (_, _) => _collapse.Stop();
        SizeChanged += (_, _) => Place();
    }

    public void Present(string? alert)
    {
        SummaryStatus.IsVisible = _vm.MonitorAlert == null;
        Alert.Text = alert;
        Alert.IsVisible = alert != null;
        if (!IsVisible)
        {
            Opacity = 0;
            RefreshTargetScreen();
            Show();
            AnnotationNativeWindow.ConfigureToolbar(this);
            if (OperatingSystem.IsWindows())
                WindowsWindowCaptureExclusion.TryApply(TryGetPlatformHandle()?.Handle ?? 0);
            Opacity = 1;
        }
        if (alert != null) Expand();
        else ScheduleCollapse();
    }

    private void Expand()
    {
        _collapse.Stop();
        Controls.IsVisible = true;
    }

    private void Collapse()
    {
        _collapse.Stop();
        if (Controls.IsKeyboardFocusWithin || Actions.IsKeyboardFocusWithin)
            Summary.Focus(_keyboardNavigation ? NavigationMethod.Tab : NavigationMethod.Pointer);
        More.IsChecked = false;
        Actions.IsVisible = Controls.IsVisible = false;
    }

    private void ScheduleCollapse()
    {
        if (!_collapse.IsEnabled && Pin.IsChecked != true) _collapse.Start();
    }

    public void RefreshTargetScreen()
    {
        var region = _vm.ScreenAnnotationRegion;
        _targetScreen = (region.Width > 0 ? Screens.ScreenFromPoint(new PixelPoint(region.X + region.Width / 2,
            region.Y + region.Height / 2)) : null) ?? Screens.ScreenFromWindow(_main) ?? Screens.Primary;
        Place();
    }

    public void Place()
    {
        if (_targetScreen is not { } screen) return;
        var area = screen.WorkingArea;
        MaxWidth = area.Width / screen.Scaling;
        var travel = Math.Max(0, area.Width - (int)Math.Ceiling(Bounds.Width * screen.Scaling));
        Position = new PixelPoint(area.X + (int)Math.Round(travel * _offset), area.Y);
    }

    private void StartDrag(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(Summary).Properties.IsLeftButtonPressed) return;
        Expand();
        _dragOrigin = this.PointToScreen(e.GetPosition(this));
        _dragLeft = Position.X;
    }

    private void MoveDrag(object? sender, PointerEventArgs e)
    {
        if (_dragOrigin is not { } origin || _targetScreen is not { } screen) return;
        var travel = screen.WorkingArea.Width - (int)Math.Ceiling(Bounds.Width * screen.Scaling);
        if (travel <= 0) return;
        var delta = this.PointToScreen(e.GetPosition(this)).X - origin.X;
        _offset = Math.Clamp((double)(_dragLeft + delta - screen.WorkingArea.X) / travel, 0, 1);
        Place();
    }

    private void EndDrag(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragOrigin == null) return;
        _dragOrigin = null;
        if (_offset != _vm.MonitorBarOffset) _vm.SaveMonitorPlacement(Pin.IsChecked == true, _offset);
    }
}
