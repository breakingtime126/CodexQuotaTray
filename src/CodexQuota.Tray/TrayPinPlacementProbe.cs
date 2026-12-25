using System.Runtime.InteropServices;
using CodexQuota.Core;

namespace CodexQuota.Tray;

internal static class TrayPinPlacementProbe
{
    public static TrayPinPlacement Get(Guid guid)
    {
        if (!TrayPinPolicy.IsKnown(guid) || !TrayVisibilityNative.IsSupportedWindows10()) return TrayPinPlacement.Unknown;
        try
        {
            // Do not interact while the user is working with the overflow popup.
            var overflow = FindWindow("NotifyIconOverflowWindow", null);
            if (overflow != IntPtr.Zero && IsWindowVisible(overflow)) return TrayPinPlacement.Unknown;
            var id = new Identifier { Size = (uint)Marshal.SizeOf<Identifier>(), Guid = guid };
            var hr = Shell_NotifyIconGetRect(ref id, out var r);
            if (r.Right <= r.Left || r.Bottom <= r.Top) return TrayPinPlacement.Unknown;
            if (hr == 1) return TrayPinPlacement.Folded; // Observed Win10: S_FALSE, rectangle points at the overflow chevron.
            if (hr != 0) return TrayPinPlacement.Unknown;
            var taskbar = FindWindow("Shell_TrayWnd", null);
            if (Inside(taskbar, r)) return TrayPinPlacement.Visible;
            IntPtr next = IntPtr.Zero;
            for (var i = 0; i < 16; i++)
            {
                next = FindWindowEx(IntPtr.Zero, next, "Shell_SecondaryTrayWnd", null);
                if (next == IntPtr.Zero) break;
                if (Inside(next, r)) return TrayPinPlacement.Visible;
            }
            return TrayPinPlacement.Unknown;
        }
        catch (Exception) { return TrayPinPlacement.Unknown; }
    }
    private static bool Inside(IntPtr window, Rect icon) =>
        window != IntPtr.Zero && GetWindowRect(window, out var taskbar) &&
        icon.Left >= taskbar.Left && icon.Top >= taskbar.Top && icon.Right <= taskbar.Right && icon.Bottom <= taskbar.Bottom;

    [StructLayout(LayoutKind.Sequential)]
    private struct Identifier { public uint Size; public IntPtr Window; public uint Id; public Guid Guid; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("shell32.dll", PreserveSig = true)]
    private static extern int Shell_NotifyIconGetRect(ref Identifier id, out Rect rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string? title);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);
}
