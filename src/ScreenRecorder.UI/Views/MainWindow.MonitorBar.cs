// SPDX-License-Identifier: AGPL-3.0-or-later
using Avalonia.Threading;
using ScreenRecorder.UI.Recording;
using ScreenRecorder.UI.ViewModels;

namespace ScreenRecorder.UI.Views;

public partial class MainWindow
{
    private RecordingMonitorBar? _monitorBar;
    private (Avalonia.Platform.Screen Recording, Avalonia.Platform.Screen Destination)? _manualMonitorPlacement;
    private bool _monitorUpdateQueued, _monitorHidden, _monitorStarted;
    private string? _lastMonitorAlertKey;

    internal RecordingMonitorBar? CurrentMonitorBar => _monitorBar;

    private void OnRecallMonitorClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => RecallMonitorBar();

    internal void RecallMonitorBar()
    {
        if (DataContext is not MainViewModel vm || !vm.MonitorBarEnabled || !_monitorStarted)
        {
            WindowState = Avalonia.Controls.WindowState.Normal;
            Show();
            Activate();
            return;
        }
        _monitorHidden = false;
        QueueMonitorUpdate();
    }

    private void ResetMonitorBar()
    {
        _monitorBar?.Close();
        _monitorBar = null;
        _manualMonitorPlacement = null;
        _lastMonitorAlertKey = null;
        _monitorHidden = _monitorStarted = false;
        RecallMonitorButton.IsVisible = false;
    }

    private void QueueMonitorUpdate()
    {
        if (_monitorUpdateQueued) return;
        _monitorUpdateQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _monitorUpdateQueued = false;
            if (_identificationViewModel is not { } vm || !vm.MonitorBarEnabled) { ResetMonitorBar(); return; }
            if (vm.IsRecording && !vm.IsPreparing && vm.MonitorAlert == null) _monitorStarted = true;
            if (!_monitorStarted) return;
            if (!vm.IsRecording && !vm.IsPaused && !vm.IsPreparing && vm.MonitorAlert == null)
            {
                ResetMonitorBar();
                return;
            }
            var healthKey = MainViewModel.MonitorHealthWarningKey(vm.StatusMessage);
            var microphoneAlert = vm.IsMicrophoneSilenceWarningActive ? vm.Strings["MicrophoneSilenceReminderTitle"] : null;
            var alert = vm.MonitorAlert ?? (healthKey != null ? vm.StatusMessage : microphoneAlert);
            var alertKey = vm.MonitorAlert ?? healthKey ?? microphoneAlert;
            if (alertKey != null && alertKey != _lastMonitorAlertKey) _monitorHidden = false;
            _lastMonitorAlertKey = alertKey;
            if (_monitorHidden) return;
            try
            {
                if (_monitorBar == null)
                {
                    var bar = new RecordingMonitorBar(vm, this, () => OpenScreenAnnotations(startWithPen: true), () => _monitorBar?.Close())
                    { ManualPlacement = _manualMonitorPlacement };
                    bar.Closed += (_, _) =>
                    {
                        if (!ReferenceEquals(_monitorBar, bar)) return;
                        _manualMonitorPlacement = bar.ManualPlacement;
                        _monitorHidden = true;
                        RecallMonitorButton.IsVisible = true;
                        _monitorBar = null;
                    };
                    _monitorBar = bar;
                }
                var opening = !_monitorBar.IsVisible;
                _monitorBar.Present(alert);
                RecallMonitorButton.IsVisible = false;
                if (opening) _annotations?.MonitorShown();
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Recording monitor unavailable");
                _monitorHidden = true;
                _monitorBar?.Close();
                _monitorBar = null;
                RecallMonitorButton.IsVisible = true;
            }
        });
    }
}
