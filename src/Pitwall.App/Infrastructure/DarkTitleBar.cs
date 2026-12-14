using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Pitwall.App.Infrastructure;

/// <summary>Makes a window's native title bar dark to match the app theme (Windows 10 20H1+ / 11).</summary>
public static class DarkTitleBar
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaCaptionColor = 35; // Windows 11 only; ignored elsewhere

    // BgSurface #121820 as a COLORREF (0x00BBGGRR).
    private const int CaptionColor = 0x00201812;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void Attach(Window window)
    {
        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            var on = 1;
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref on, sizeof(int));
            var color = CaptionColor;
            DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref color, sizeof(int));
        };
    }
}
