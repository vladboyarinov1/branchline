using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Branchline.Windows;

public partial class MainWindow
{
    private async Task VerifyPopupAppearanceAsync(string? screenshot)
    {
        await OpenBranchMenuAsync();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (BranchButton.ContextMenu is not { IsOpen: true } menu)
            throw new InvalidOperationException("The branch menu could not be opened.");
        try
        {
            if (menu.Template.FindName("MenuSurface", menu) is not Border surface)
                throw new InvalidOperationException("The branch menu did not use the application palette.");
            var item = menu.Items.OfType<MenuItem>().First();
            VerifyContrast(item.Foreground, surface.Background, "Branch menu");
            if (screenshot is not null) CaptureSmokeSurface(surface, Path.ChangeExtension(screenshot, ".branches.png"));
        }
        finally { menu.IsOpen = false; }

        TerminalPicker.IsDropDownOpen = true;
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (TerminalPicker.Template.FindName("PickerSurface", TerminalPicker) is not Border surface ||
                TerminalPicker.ItemContainerGenerator.ContainerFromIndex(0) is not ComboBoxItem item)
                throw new InvalidOperationException("The terminal session picker did not open.");
            VerifyContrast(item.Foreground, surface.Background, "Terminal session picker");
            if (screenshot is not null) CaptureSmokeSurface(surface, Path.ChangeExtension(screenshot, ".terminal-picker.png"));
        }
        finally { TerminalPicker.IsDropDownOpen = false; }

        var dialog = CreateConfirmationDialog("Reset Current Branch",
            "Reset to a selected commit? Tracked working changes and staging would be discarded.", "Reset Branch");
        try
        {
            dialog.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var body = (TextBlock)((ScrollViewer)((StackPanel)dialog.Content).Children[0]).Content;
            VerifyContrast(body.Foreground, dialog.Background, "Git confirmation");
            if (screenshot is not null) CaptureSmokeSurface(dialog, Path.ChangeExtension(screenshot, ".confirmation.png"));
        }
        finally { dialog.Close(); }
    }

    private static void VerifyContrast(Brush foreground, Brush background, string surface)
    {
        static double Linearize(byte value)
        {
            double channel = value / 255.0;
            return channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
        }

        static double Luminance(Color color) =>
            0.2126 * Linearize(color.R) + 0.7152 * Linearize(color.G) + 0.0722 * Linearize(color.B);

        if (foreground is not SolidColorBrush text || background is not SolidColorBrush fill)
            throw new InvalidOperationException($"{surface} did not resolve its text and background colors.");
        var (a, b) = (Luminance(text.Color), Luminance(fill.Color));
        if ((Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05) < 4.5)
            throw new InvalidOperationException($"{surface} text does not meet 4.5:1 contrast.");
    }
}
