using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace AntVenomClipMixer.Services;

/// <summary>Colors the title bar and border that Windows draws around a window.</summary>
public static class WindowFrame
{
    private const int UseImmersiveDarkMode = 20; // Windows 10 2004 and newer
    private const int BorderColor = 34;          // 34-36: Windows 11 only
    private const int CaptionColor = 35;
    private const int TextColor = 36;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>
    /// Does nothing until the window has a handle. Windows versions without an attribute return an error code,
    /// which is ignored, so Windows 10 gets a plain dark or light title bar instead of exact colors.
    /// </summary>
    public static void Apply(Window window, Color caption, Color text, Color border, bool dark)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        Set(hwnd, UseImmersiveDarkMode, dark ? 1 : 0);
        Set(hwnd, CaptionColor, ToColorRef(caption));
        Set(hwnd, TextColor, ToColorRef(text));
        Set(hwnd, BorderColor, ToColorRef(border));
    }

    private static void Set(IntPtr hwnd, int attribute, int value) =>
        DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int));

    private static int ToColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);
}
