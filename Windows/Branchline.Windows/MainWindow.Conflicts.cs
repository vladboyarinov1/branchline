using Branchline.Core;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Branchline.Windows;

public partial class MainWindow
{
    private async void ResolveGit(object sender, RoutedEventArgs e)
    {
        if (active is { } target && target.Status?.Files.FirstOrDefault(f => f.IsConflicted) is { } file)
            await ResolveAsync(target, file);
    }

    private async Task ResolveAsync(WorkspaceState target, FileChange file)
    {
        if (!ReferenceEquals(target, active) || operation is not null || !await FinishEditorAsync()) return;
        try
        {
            var path = Path.GetFullPath(file.Path, target.Git.Root);
            if (!SafeWorkingPath(target.Git.Root, path)) throw new IOException("Resolve this path outside Branchline.");
            var stages = await target.Git.ConflictStagesAsync(file.Path);
            var buffer = await FileBuffer.LoadAsync(path);
            if (!ReferenceEquals(active, target) || operation is not null) return;
            var merged = ShowMergeEditor(file.Path, buffer.BaseText, gitOperation == "rebase");
            if (merged is null || !ReferenceEquals(active, target)) return;
            await MutateAsync(async token =>
            {
                if (await target.Git.ConflictStagesAsync(file.Path, token) != stages || !SafeWorkingPath(target.Git.Root, path))
                    throw new IOException("The conflict changed. Reopen it before saving.");
                if (merged != buffer.BaseText) await buffer.SaveAsync(merged);
                else if ((await FileBuffer.LoadAsync(path)).BaseText != merged)
                    throw new IOException("The file changed on disk. Reopen it before staging.");
                await target.Git.StageAsync(file, token);
            });
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private string? ShowMergeEditor(string path, string original, bool rebase)
    {
        var doc = new MergeDocument(original);
        var dialog = CreateWorkbenchDialog("Resolve Conflict", Math.Min(SystemParameters.WorkArea.Width, 980));
        dialog.ResizeMode = ResizeMode.CanResize;
        dialog.SizeToContent = SizeToContent.Manual;
        dialog.Height = Math.Min(540, SystemParameters.WorkArea.Height);
        dialog.MinWidth = 680;
        dialog.MinHeight = 320;
        var body = new DockPanel { Margin = DialogPadding };
        dialog.Content = body;
        var header = new DockPanel { Margin = new(0,0,0,12) };
        DockPanel.SetDock(header, Dock.Top);
        body.Children.Add(header);
        var (actions, _, apply) = CreateDialogActions("Review Result");
        DockPanel.SetDock(actions, Dock.Bottom);
        body.Children.Add(actions);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0,8,0,0) };
        DockPanel.SetDock(status, Dock.Bottom);
        body.Children.Add(status);
        var columns = new UniformGrid { Rows = 1 };
        body.Children.Add(columns);
        var navigation = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(navigation, Dock.Right);
        header.Children.Add(navigation);
        header.Children.Add(new TextBlock { Text = path, FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, ToolTip = path });
        Button Add(Panel parent, string title)
        {
            var button = new Button { Content = title, Style = (Style)FindResource("Outlined"), Margin = new(3,4,3,0) };
            parent.Children.Add(button);
            return button;
        }
        var previous = Add(navigation, "Previous");
        var next = Add(navigation, "Next");
        (DockPanel Pane, TextBox Text, Button Choose) Pane(string label, string action, bool editable = false)
        {
            var pane = new DockPanel { Margin = new(3,0,3,0) };
            columns.Children.Add(pane);
            var heading = new TextBlock { Text = label, Margin = new(0,0,0,6) };
            DockPanel.SetDock(heading, Dock.Top);
            pane.Children.Add(heading);
            var choose = Add(pane, action);
            DockPanel.SetDock(choose, Dock.Bottom);
            var text = new TextBox { IsReadOnly = !editable, AcceptsReturn = true, AcceptsTab = true,
                FontFamily = new FontFamily("Consolas"), VerticalContentAlignment = VerticalAlignment.Top,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
            pane.Children.Add(text);
            return (pane, text, choose);
        }
        var left = Pane(rebase ? "Rebase target" : "Current", "Accept Left →");
        var center = Pane("Result", "Accept Both", true);
        var right = Pane(rebase ? "Replayed commit" : "Incoming", "← Accept Right");
        int index = 0;
        bool loading = false, review = false;
        string? result = null;
        string Normalize(string value) => original.Contains("\r\n", StringComparison.Ordinal) ? value : value.Replace("\r\n", "\n");
        void Update()
        {
            var remaining = doc.Blocks.Count(b => b.Result is null);
            status.Text = $"Conflict {index+1} / {doc.Blocks.Count}    ·    Line {doc.Blocks[index].Line}    ·    {remaining} unresolved";
            apply.IsEnabled = remaining == 0;
        }
        void ShowBlock(int i)
        {
            loading = true;
            index = i;
            var block = doc.Blocks[i];
            left.Text.Text = block.Left;
            right.Text.Text = block.Right;
            center.Text.Text = block.Result ?? "";
            previous.IsEnabled = i > 0;
            next.IsEnabled = i + 1 < doc.Blocks.Count;
            Update();
            loading = false;
        }
        void Review()
        {
            review = true;
            navigation.Visibility = left.Pane.Visibility = right.Pane.Visibility = center.Choose.Visibility = Visibility.Collapsed;
            result = doc.Merged();
            center.Text.Text = result;
            status.Text = "Review merged file";
            apply.Content = "Apply and Stage";
        }
        center.Text.TextChanged += (_, _) =>
        {
            if (loading) return;
            if (review) result = Normalize(center.Text.Text);
            else { doc.Blocks[index].Result = Normalize(center.Text.Text); Update(); }
        };
        previous.Click += (_, _) => ShowBlock(index-1);
        next.Click += (_, _) => ShowBlock(index+1);
        void Choose(string value) { doc.Blocks[index].Result = value; ShowBlock(index); }
        left.Choose.Click += (_, _) => Choose(doc.Blocks[index].Left);
        right.Choose.Click += (_, _) => Choose(doc.Blocks[index].Right);
        center.Choose.Click += (_, _) => Choose(doc.Blocks[index].Left + doc.Blocks[index].Right);
        apply.Click += (_, _) =>
        {
            if (!review) { Review(); return; }
            try
            {
                if (result is null || new MergeDocument(result).Blocks.Count != 0) throw new GitException("Remove unresolved conflict markers.");
                dialog.DialogResult = true;
            }
            catch (GitException ex) { status.Text = ex.Message; }
        };
        if (doc.Blocks.Count == 0) Review(); else ShowBlock(0);
        return dialog.ShowDialog() == true ? result : null;
    }
}
