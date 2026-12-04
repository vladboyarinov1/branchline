using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Branchline.Windows;

internal static class WindowAppearance
{
    private const int CaptionColor = 35;
    private const int CaptionTextColor = 36;

    internal static void Apply(Window window)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || SystemParameters.HighContrast ||
            window.Background is not SolidColorBrush background || window.Foreground is not SolidColorBrush foreground)
            return;

        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var fill = ColorRef(background.Color);
        var text = ColorRef(foreground.Color);
        DwmSetWindowAttribute(handle, CaptionColor, in fill, sizeof(uint));
        DwmSetWindowAttribute(handle, CaptionTextColor, in text, sizeof(uint));
    }

    internal static void VerifyCaption(Window window)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || SystemParameters.HighContrast) return;
        var handle = new WindowInteropHelper(window).Handle;
        if (window.Background is not SolidColorBrush background || window.Foreground is not SolidColorBrush foreground ||
            DwmGetWindowAttribute(handle, CaptionColor, out var fill, sizeof(uint)) != 0 ||
            DwmGetWindowAttribute(handle, CaptionTextColor, out var text, sizeof(uint)) != 0 ||
            fill != ColorRef(background.Color) || text != ColorRef(foreground.Color))
            throw new InvalidOperationException("The native window caption did not use the dark palette.");
    }

    private static uint ColorRef(Color color) => (uint)(color.R | color.G << 8 | color.B << 16);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, in uint value, int size);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out uint value, int size);
}
