using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace RaGUI.Infrastructure;

/// <summary>Flashes the taskbar button when a job finishes while RaGUI isn't in front.</summary>
public static class WindowFlash
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FLASHWINFO fi);

    private const uint FLASHW_ALL = 3, FLASHW_TIMERNOFG = 12;

    public static void Flash()
    {
        var w = Application.Current?.MainWindow;
        if (w is null || w.IsActive) return;
        var fi = new FLASHWINFO
        {
            cbSize = (uint)Marshal.SizeOf(typeof(FLASHWINFO)),
            hwnd = new WindowInteropHelper(w).Handle,
            dwFlags = FLASHW_ALL | FLASHW_TIMERNOFG,
            uCount = uint.MaxValue,
        };
        FlashWindowEx(ref fi);
    }
}
