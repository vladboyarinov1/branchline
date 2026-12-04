using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Branchline.Windows;

internal static class WindowAppearance
{
    private const int CaptionColor = 35;
    private const int CaptionTextColor = 36;

    internal static bool Apply(Window window)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || SystemParameters.HighContrast) return true;
        if (window.Background is not SolidColorBrush background || window.Foreground is not SolidColorBrush foreground)
            return false;

        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return false;
        var fill = ColorRef(background.Color);
        var text = ColorRef(foreground.Color);
        int captionResult = DwmSetWindowAttribute(handle, CaptionColor, in fill, sizeof(uint));
        int textResult = DwmSetWindowAttribute(handle, CaptionTextColor, in text, sizeof(uint));
        return captionResult >= 0 && textResult >= 0;
    }

    private static uint ColorRef(Color color) => (uint)(color.R | color.G << 8 | color.B << 16);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, in uint value, int size);

}
