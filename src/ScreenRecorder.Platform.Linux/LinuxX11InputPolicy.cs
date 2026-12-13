// SPDX-License-Identifier: AGPL-3.0-or-later
namespace ScreenRecorder.Platform.Linux;

public static class LinuxX11InputPolicy
{
    public static bool IsX11=>OperatingSystem.IsLinux()&&ScreenRecorder.Media.Capture.ObsRuntime.DefaultBackend("linux-x64")=="x11";
    public static bool TrySetInteractive(nint window,bool interactive)
    {
        if(!IsX11||window<=0||(ulong)window>uint.MaxValue)return false;
        try{using var display=new LinuxX11Connection();display.Input((uint)window,interactive);return true;}
        catch(Exception error){Serilog.Log.Warning("Optional X11 annotation input policy unavailable: ErrorType={ErrorType}",error.GetType().Name);return false;}
    }
    public static bool TrySetToolbarParent(nint toolbar, nint drawingSurface)
    {
        if (!IsX11 || toolbar <= 0 || (ulong)toolbar > uint.MaxValue ||
            drawingSurface < 0 || (ulong)drawingSurface > uint.MaxValue) return false;
        const uint wmTransientFor = 68, windowType = 33; // X11 predefined atoms.
        try
        {
            using var display = new LinuxX11Connection();
            uint parent = (uint)drawingSurface;
            display.Check(parent == 0
                ? LinuxX11Connection.X.DeleteProperty(display.Handle, (uint)toolbar, wmTransientFor)
                : LinuxX11Connection.X.ChangeProperty(display.Handle, 0, (uint)toolbar, wmTransientFor, windowType, 32, 1, ref parent));
            return true;
        }
        catch (Exception error)
        {
            Serilog.Log.Warning("Cannot update X11 toolbar stacking parent: ErrorType={ErrorType}", error.GetType().Name);
            return false;
        }
    }

    public static bool TryRaise(nint window)
    {
        if(!IsX11||window<=0||(ulong)window>uint.MaxValue)return false;
        try{using var display=new LinuxX11Connection();display.Check(LinuxX11Connection.X.Configure(display.Handle,(uint)window,64,[0]));return true;}
        catch(Exception error){Serilog.Log.Warning("Optional X11 toolbar raise failed: ErrorType={ErrorType}",error.GetType().Name);return false;}
    }
}
