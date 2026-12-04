using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Branchline.Windows;

public partial class MainWindow
{
    private bool ConfirmAction(string title, string message, string action) =>
        CreateConfirmationDialog(title, message, action).ShowDialog() == true;

    private Window CreateConfirmationDialog(string title, string message, string action)
    {
        var dialog = new Window
        {
            Owner = this,
            Title = title,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            Width = 440,
            Background = (Brush)FindResource("Panel"),
            Foreground = (Brush)FindResource("Text"),
            FontFamily = FontFamily,
            FontSize = FontSize,
            UseLayoutRounding = true
        };
        var content = new StackPanel { Margin = new Thickness(18) };
        var body = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.None
        };
        content.Children.Add(new ScrollViewer
        {
            Content = body,
            MaxHeight = Math.Clamp(SystemParameters.WorkArea.Height * 0.55, 120, 420),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
        var buttons = new StackPanel
        {
            Margin = new Thickness(0, 17, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            Orientation = Orientation.Horizontal
        };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 72 };
        var confirm = new Button
        {
            Content = action,
            MinWidth = 72,
            Margin = new Thickness(6, 0, 0, 0),
            Style = (Style)FindResource("Outlined")
        };
        confirm.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        content.Children.Add(buttons);
        dialog.Content = content;
        dialog.Loaded += (_, _) => cancel.Focus();
        return dialog;
    }
}
