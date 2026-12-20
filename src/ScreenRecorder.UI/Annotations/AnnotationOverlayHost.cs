// SPDX-License-Identifier: AGPL-3.0-or-later
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using ScreenRecorder.Core.Annotations;
using ScreenRecorder.Core.Models;

namespace ScreenRecorder.UI.Annotations;

internal sealed class AnnotationOverlayHost:IAnnotationHost
{
    private Window _overlay;
    private AnnotationCanvas _canvas;
    private readonly PixelSize _size;
    private readonly WindowsAnnotationPresentation? _presentation;
    private readonly Func<Key,KeyModifiers,bool> _finishShortcut;
    private readonly AnnotationToolbar _toolbar;
    private readonly Func<Window?>? _recordingMonitor;
    private readonly PixelPoint _origin;
    private readonly double _scale;
    private readonly Func<bool> _shortcutAvailable;
    private readonly Func<Window,bool,bool> _setInteractive;
    private bool _closed,_paused,_shown,_toolbarHidden;
    private static PixelPoint? _lastToolbarPosition;
    public AnnotationDocument Document{get;}
    public event EventHandler? Closed;
    public AnnotationOverlayHost(Window owner,CaptureRegion region,uint color,double width,Action<uint,double> saveStyle,Func<bool>? shortcutAvailable=null,Func<Window,bool,bool>? setInteractive=null,Func<Key,KeyModifiers,bool>? finishShortcut=null,Func<string,string?>? shortcutText=null,Func<Window?>? recordingMonitor=null)
    {
        _recordingMonitor = recordingMonitor;
        var screen=owner.Screens.ScreenFromPoint(new(region.X,region.Y))??throw new InvalidOperationException("Annotation display unavailable");
        var bounds=screen.Bounds;
        if(region.X<bounds.X||region.Y<bounds.Y||(long)region.X+region.Width>bounds.Right||(long)region.Y+region.Height>bounds.Bottom)
            throw new InvalidOperationException("Annotation region spans displays");
        _scale=screen.Scaling;_origin=new(region.X,region.Y);_shortcutAvailable=shortcutAvailable??(()=>false);_setInteractive=setInteractive??AnnotationNativeWindow.SetInteractive;
        _size=new(region.Width,region.Height);_finishShortcut=finishShortcut??((k,m)=>k==Key.Escape&&m==KeyModifiers.None);
        Document=new(region.Width/_scale,region.Height/_scale){Color=color,StrokeWidth=width};
        (_overlay,_canvas)=CreateDrawingSurface();
        if(OperatingSystem.IsWindows()&&_overlay.TryGetPlatformHandle()?.HandleDescriptor=="HWND")_presentation=new();
        _toolbar=new(Document,SetMode,Dispose,saveStyle,Fail,()=>{SetMode(false);owner.WindowState=WindowState.Minimized;},ToggleToolbar,_shortcutAvailable,finishShortcut,shortcutText){WindowStartupLocation=WindowStartupLocation.Manual};
        var x=_lastToolbarPosition?.X??region.X+16;var y=_lastToolbarPosition?.Y??region.Y+16;
        _toolbar.Position=new(Math.Clamp(x,bounds.X,Math.Max(bounds.X,bounds.Right-(int)Math.Ceiling(_toolbar.Width*_scale))),
            Math.Clamp(y,bounds.Y,Math.Max(bounds.Y,bounds.Bottom-(int)Math.Ceiling(_toolbar.Height*_scale))));
        _toolbar.Closed+=(_,_)=>Dispose();
        Document.Changed+=OnDocumentChanged;
    }
    public void MonitorShown()
    {
        if (!_canvas.Interactive || _paused || _closed) return;
        SetX11ToolbarParents(true);
        RaiseDrawingControls();
    }

    // Managed X11 windows can be reparented by the window manager. A stacking
    // hint on the client alone cannot keep controls above an active drawing surface.
    private void SetX11ToolbarParents(bool drawing)
    {
        if (!ScreenRecorder.Platform.Linux.LinuxX11InputPolicy.IsX11 ||
            _overlay.TryGetPlatformHandle() is not { HandleDescriptor: "XID" } surface) return;
        var parent = drawing ? surface.Handle : 0;
        foreach (var window in new Window?[] { _toolbar, _recordingMonitor?.Invoke() })
            if (window?.TryGetPlatformHandle() is { HandleDescriptor: "XID" } control)
                ScreenRecorder.Platform.Linux.LinuxX11InputPolicy.TrySetToolbarParent(control.Handle, parent);
    }

    private void RaiseDrawingControls()
    {
        if (_recordingMonitor?.Invoke() is { IsVisible: true } monitor)
            AnnotationNativeWindow.ConfigureToolbar(monitor);
        if (_toolbar.IsVisible)
            AnnotationNativeWindow.ConfigureToolbar(_toolbar);
    }

    private static bool ContainsScreenPoint(Window window, PixelPoint point)
    {
        var origin = window.PointToScreen(default);
        var end = window.PointToScreen(new Point(window.ClientSize.Width, window.ClientSize.Height));
        return point.X >= origin.X && point.X < end.X && point.Y >= origin.Y && point.Y < end.Y;
    }

    private (Window,AnnotationCanvas) CreateDrawingSurface()
    {
        var canvas=new AnnotationCanvas(Document);
        var overlay=new Window{Title="OpenCam · " + ScreenRecorder.UI.Localization.LanguageManager.Instance["AnnotationsTitle"],SystemDecorations=SystemDecorations.None,ShowInTaskbar=false,
            CanResize=false,Topmost=true,ShowActivated=false,Background=Brushes.Transparent,
            TransparencyLevelHint=[WindowTransparencyLevel.Transparent],Content=canvas,Width=_size.Width/_scale,Height=_size.Height/_scale,
            Position=_origin,WindowStartupLocation=WindowStartupLocation.Manual};
        AnnotationNativeWindow.ConfigureOverlay(overlay,()=>canvas.Interactive);
        overlay.Closed+=(_,_)=>{if(ReferenceEquals(overlay,_overlay))Dispose();};
        overlay.KeyDown+=(_,e)=>{if(_finishShortcut(e.Key,e.KeyModifiers)){Guard(FinishDrawing);e.Handled=true;}};
        overlay.Activated+=(_,_)=>{RaiseDrawingControls();AnnotationNativeWindow.RaiseExistingPointer();};
        canvas.PointerPressed+=(_,_)=>AnnotationNativeWindow.RaiseExistingPointer();
        canvas.PointerMoved+=(_,e)=>
        {
            // If a platform raises the drawing surface above the floating toolbar,
            // repair the order as the pointer approaches it, before the next click.
            // Never interrupt an in-progress stroke that owns pointer capture.
            if (Document.IsDrawing) return;
            var point = overlay.PointToScreen(e.GetPosition(overlay));
            if ((_toolbar.IsVisible && ContainsScreenPoint(_toolbar, point)) ||
                (_recordingMonitor?.Invoke() is { IsVisible: true } monitor && ContainsScreenPoint(monitor, point)))
                RaiseDrawingControls();
        };
        return(overlay,canvas);
    }
    public void Show()
    {
        if(_closed)return;
        _overlay.Show();_overlay.Position=_origin;_overlay.UpdateLayout();
        // Create input policy before yielding to the event loop. Failure closes both windows.
        if(!_setInteractive(_overlay,false))throw new InvalidOperationException("Native annotation input policy unavailable");
        // No marks need compositing yet. Keeping the full-screen surface hidden
        // leaves the main window and other applications directly clickable.
        _overlay.Hide();
        _toolbar.ShowToolbar();AnnotationNativeWindow.ConfigureToolbar(_toolbar);
        _shown=true;AnnotationNativeWindow.RaiseExistingPointer();
    }
    private void SetMode(bool drawing)
    {
        if(_closed||_paused)return;
        _canvas.CancelGesture();
        if(drawing&&_presentation is not null&&!_overlay.IsVisible)
        {
            // A fresh HWND has no retained pre-clear composition buffer to flash.
            // The native presentation keeps current ink visible during the swap.
            var oldWindow=_overlay;var oldCanvas=_canvas;
            (_overlay,_canvas)=CreateDrawingSurface();
            oldCanvas.Dispose();oldWindow.Close();
        }
        _canvas.Interactive=drawing;
        if(drawing&&!_overlay.IsVisible){_overlay.Show();_overlay.Position=_origin;}
        if(!_setInteractive(_overlay,drawing))throw new InvalidOperationException("Cannot switch native annotation input policy");
        _toolbar.SetMode(drawing);
        SetX11ToolbarParents(drawing);
        if(drawing){_overlay.Activate();_canvas.Focus();_presentation?.Hide();}
        else if(_presentation is not null){_presentation.Update(_canvas,_size,_origin,_scale);_overlay.Hide();}
        RaiseDrawingControls();
        AnnotationNativeWindow.RaiseExistingPointer();
    }
    public void SetPaused(bool paused)
    {
        if(_closed||_paused==paused)return;
        _canvas.Interactive=false;Document.Cancel();
        if(!_setInteractive(_overlay,false))throw new InvalidOperationException("Cannot release annotation input");
        _toolbar.SetMode(false);_paused=paused;
        SetX11ToolbarParents(false);
        if(paused){_toolbar.Hide();_overlay.Hide();_presentation?.Hide();}
        else
        {
            if(_presentation is not null)_presentation.Update(_canvas,_size,_origin,_scale);
            else if(!Document.Marks.IsEmpty){_overlay.Show();_overlay.Position=_origin;}
            if(_toolbarHidden&&!_shortcutAvailable())_toolbarHidden=false;
            if(!_toolbarHidden){_toolbar.ShowToolbar();AnnotationNativeWindow.ConfigureToolbar(_toolbar);}
        }
    }
    public void ToggleToolbar()
    {
        if(_closed||_paused)return;
        if(_toolbar.IsVisible){if(!_shortcutAvailable())return;SetMode(false);_toolbar.Hide();_toolbarHidden=true;}
        else{_toolbar.ShowToolbar();_toolbarHidden=false;AnnotationNativeWindow.ConfigureToolbar(_toolbar);AnnotationNativeWindow.RaiseExistingPointer();}
    }
    public void TogglePen()
    {
        if(_canvas.Interactive){SetMode(false);return;}
        Document.Tool=AnnotationTool.Pen;SetMode(true);
    }
    public void SelectTool(AnnotationTool tool){Document.Tool=tool;SetMode(true);}
    public void FinishDrawing(){SetMode(false);Document.Clear();}
    private void OnDocumentChanged(object? sender,EventArgs e)
    {
        if(_closed||!_shown||_paused||_canvas.Interactive)return;
        Guard(()=>
        {
            if(_presentation is not null)
            {
                _presentation.Update(_canvas,_size,_origin,_scale);
                _overlay.Hide();AnnotationNativeWindow.ConfigureToolbar(_toolbar);AnnotationNativeWindow.RaiseExistingPointer();return;
            }
            // Keep an already mapped surface alive when clearing. Hiding immediately
            // after InvalidateVisual prevents the empty frame from reaching the
            // compositor, so the next Show can briefly expose the old ink buffer.
            if(Document.Marks.IsEmpty)return;
            if(_overlay.IsVisible)return;
            _overlay.Show();_overlay.Position=_origin;
            if(!_setInteractive(_overlay,false))throw new InvalidOperationException("Cannot release annotation input");
            AnnotationNativeWindow.ConfigureToolbar(_toolbar);AnnotationNativeWindow.RaiseExistingPointer();
        });
    }
    private void Guard(Action action){try{action();}catch(Exception e){Fail(e);}}
    private void Fail(Exception e){Serilog.Log.Warning(e,"Optional annotation window closed; recording is unchanged");Dispose();}
    public void Dispose()
    {
        if(_closed)return;_closed=true;
        SetX11ToolbarParents(false);
        if(_shown)_lastToolbarPosition=_toolbar.Position;
        Document.Changed-=OnDocumentChanged;
        _canvas.Dispose();
        try{_toolbar.Dispose();}finally{try{_overlay.Close();}finally{_presentation?.Dispose();Closed?.Invoke(this,EventArgs.Empty);Closed=null;}}
    }
}
