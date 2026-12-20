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
    private PixelPoint? _lastDragPoint;
    private double _grabX;
    private Screen? _recordingScreen;
    internal (Screen Recording, Screen Destination)? ManualPlacement { get; set; }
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
        InspectAudio.Click += (_, _) =>
        {
            MixButton.IsChecked = true;
            Expand();
            Mixer.InspectInput();
        };
        HideBar.Click += (_, _) => hide();
        More.Click += (_, _) => Actions.IsVisible = More.IsChecked == true;
        Pin.Click += (_, _) =>
        {
            _vm.SaveMonitorPlacement(Pin.IsChecked == true, _offset);
            if (Pin.IsChecked == true || Alert.IsVisible || MixButton.IsChecked == true) Expand();
            else Collapse();
        };
        PointerEntered += (_, _) => Expand();
        PointerExited += (_, _) => ScheduleCollapse();
        GotFocus += (_, e) => { _keyboardNavigation = e.NavigationMethod != NavigationMethod.Pointer; Expand(); };
        LostFocus += (_, _) => ScheduleCollapse();
        Summary.Click += (_, _) => Expand();
        Summary.AddHandler(PointerPressedEvent, StartDrag, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Summary.AddHandler(PointerMovedEvent, MoveDrag, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        Summary.AddHandler(PointerReleasedEvent, EndDrag, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Summary.PointerCaptureLost += (_, _) => _lastDragPoint = null;
        _collapse.Tick += (_, _) =>
        {
            _collapse.Stop();
            if (MixButton.IsChecked != true && _lastDragPoint == null && Pin.IsChecked != true && !IsPointerOver && !(_keyboardNavigation && IsKeyboardFocusWithin) && !Alert.IsVisible)
                Collapse();
        };
        Closed += (_, _) => _collapse.Stop();
        SizeChanged += (_, _) => Place();
    }

    public void Present(string? alert)
    {
        if (!_vm.IsRecording) MixButton.IsChecked = false;
        SummaryStatus.IsVisible = _vm.MonitorAlert == null;
        Alert.Text = alert;
        Alert.IsVisible = alert != null;
        InspectAudio.IsVisible = alert != null && _vm.IsRecording && _vm.MonitorAlert == null &&
            (_vm.SilenceAlert == alert || _vm.AudioNeedsAttention && _vm.LiveAudioWarning == alert);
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
        var bounds = _vm.GetMonitorBarDesktopBounds();
        _recordingScreen = bounds is { } rect ? Screens.ScreenFromBounds(rect) : null;
        if (_vm.LinuxPortalSelection is { } portal)
        {
            // Compare compositor geometry when provided. Older helpers expose only stream dimensions.
            var matches = Screens.All.Where(s => s.Bounds.Width == portal.Width && s.Bounds.Height == portal.Height).Take(2).ToArray();
            _recordingScreen = portal.DesktopBounds is { } b
                ? Screens.All.FirstOrDefault(s => s.Bounds == new PixelRect(b.X, b.Y, b.Width, b.Height)) : null;
            _recordingScreen ??= matches.Length == 1 ? matches[0] : null;
        }
        _recordingScreen ??= Screens.ScreenFromWindow(_main) ?? Screens.Primary;
        if (ManualPlacement is { } manual && Equals(_recordingScreen, manual.Recording) &&
            Screens.All.Contains(manual.Destination))
            _targetScreen = manual.Destination;
        else
        {
            ManualPlacement = null;
            _targetScreen = _recordingScreen;
        }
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
        var local = e.GetPosition(this);
        _lastDragPoint = this.PointToScreen(local);
        _grabX = local.X;
        e.Pointer.Capture(Summary);
        Expand();
    }

    private void MoveDrag(object? sender, PointerEventArgs e)
    {
        if (_lastDragPoint is not { } origin || _recordingScreen == null) return;
        var point = this.PointToScreen(e.GetPosition(this));
        if (point == origin) return;
        var screen = Screens.ScreenFromPoint(point);
        if (screen == null || !screen.Bounds.Contains(point)) return;
        _lastDragPoint = point;
        // Keep the time display under the pointer even when desktop scale changes.
        var area = screen.WorkingArea;
        var travel = area.Width - Math.Ceiling(Bounds.Width * screen.Scaling);
        if (travel > 0)
            _offset = Math.Clamp((point.X - area.X - _grabX * screen.Scaling) / travel, 0, 1);
        ManualPlacement = Equals(screen, _recordingScreen) ? null : (_recordingScreen, screen);
        _targetScreen = screen;
        Place();
    }

    private void EndDrag(object? sender, PointerReleasedEventArgs e)
    {
        if (_lastDragPoint == null) return;
        _lastDragPoint = null;
        if (_offset != _vm.MonitorBarOffset) _vm.SaveMonitorPlacement(Pin.IsChecked == true, _offset);
    }
}
