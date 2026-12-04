using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Branchline.Windows;

public partial class MainWindow
{
    private bool ConfirmAction(string title, string message, string action) =>
        CreateConfirmationDialog(title, message, action).ShowDialog() == true;

    private Window CreateConfirmationDialog(string title, string message, string action)
    {
        var dialog = CreateWorkbenchDialog(title);
        var content = new Grid { Margin = DialogPadding };
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.Children.Add(CreateDialogHeading(title));
        var body = new TextBlock
        {
            Text = message,
            LineHeight = FontSize * 1.48,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.None
        };
        var messageArea = new ScrollViewer
        {
            Content = body,
            Margin = new Thickness(0, 9, 0, 0),
            MaxHeight = Math.Clamp(SystemParameters.WorkArea.Height * 0.55, 120, 420),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetRow(messageArea, 1);
        content.Children.Add(messageArea);
        var (buttons, cancel, confirm) = CreateDialogActions(action);
        confirm.Click += (_, _) => dialog.DialogResult = true;
        Grid.SetRow(buttons, 2);
        content.Children.Add(buttons);
        dialog.Content = content;
        FocusManager.SetFocusedElement(dialog, cancel);
        dialog.Loaded += (_, _) => cancel.Focus();
        return dialog;
    }

    private static Thickness DialogPadding => new(22, 20, 22, 18);

    private Window CreateWorkbenchDialog(string title, double width = 454)
    {
        var dialog = new Window
        {
            Owner = this,
            Title = "Branchline",
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            Width = width,
            Background = (Brush)FindResource("Panel"),
            Foreground = (Brush)FindResource("Text"),
            FontFamily = FontFamily,
            FontSize = FontSize,
            UseLayoutRounding = true
        };
        AutomationProperties.SetName(dialog, title);
        dialog.SourceInitialized += (_, _) => WindowAppearance.Apply(dialog);
        return dialog;
    }

    private TextBlock CreateDialogHeading(string title)
    {
        var heading = new TextBlock
        {
            Text = title,
            FontSize = FontSize + 4,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.None
        };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        return heading;
    }

    private (UniformGrid Row, Button Cancel, Button Apply) CreateDialogActions(string action)
    {
        var buttons = new UniformGrid
        {
            Rows = 1,
            Columns = 2,
            Margin = new Thickness(0, 20, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var actionStyle = (Style)FindResource("Outlined");
        var cancel = new Button
        {
            Content = "Cancel",
            IsCancel = true,
            MinWidth = 106,
            MinHeight = 32,
            Margin = new Thickness(0, 0, 4, 0),
            Style = actionStyle
        };
        var confirm = new Button
        {
            Content = action,
            MinWidth = 106,
            MinHeight = 32,
            Margin = new Thickness(4, 0, 0, 0),
            Style = actionStyle,
            Background = (Brush)FindResource("Active")
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        return (buttons, cancel, confirm);
    }
}
