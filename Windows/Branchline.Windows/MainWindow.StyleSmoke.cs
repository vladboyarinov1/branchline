using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Branchline.Windows;

public partial class MainWindow
{
    private void VerifyDiffScroll()
    {
        if (IsUnified || DiffRows.ItemsSource is not IReadOnlyList<PatchRow> originalRows)
            throw new InvalidOperationException("The scroll check needs a side-by-side file diff.");

        try
        {
            string patch = "@@ -1 +1 @@\n-short\n+" + new string('x', 500);
            SetPatchRows(PatchDisplay.Parse(patch, unified: false), resetScroll: true);
            if (BeforeScroll.Maximum < 1000 || BeforeScroll.Maximum != AfterScroll.Maximum)
                throw new InvalidOperationException("The two scrollbars must share a range when only one revision has long lines.");

            BeforeScroll.Value = 160;
            if (AfterScroll.Value != 160 || DiffHorizontalOffset != 160)
                throw new InvalidOperationException("Scrolling the left revision did not move the right revision.");

            AfterScroll.Value = AfterScroll.Maximum;
            if (BeforeScroll.Value != AfterScroll.Maximum || DiffHorizontalOffset != AfterScroll.Maximum)
                throw new InvalidOperationException("Scrolling the right revision did not move the left revision to the same edge.");
        }
        finally { SetPatchRows(originalRows, resetScroll: true); }
    }

    private void VerifyHistoryLayout()
    {
        static bool Aligned(double left, double right) => Math.Abs(left - right) <= 1;

        var branchSearch = BranchSearch.TranslatePoint(new Point(), HistoryPanel);
        var branchList = BranchList.TranslatePoint(new Point(), HistoryPanel);
        var commitSearch = HistorySearch.TranslatePoint(new Point(), HistoryPanel);
        var commitList = HistoryList.TranslatePoint(new Point(), HistoryPanel);
        var branches = BranchesCard.TranslatePoint(new Point(), HistoryPanel);
        var commits = CommitsCard.TranslatePoint(new Point(), HistoryPanel);
        var files = FilesCard.TranslatePoint(new Point(), HistoryPanel);
        if (!Aligned(branchSearch.X, branchList.X) || !Aligned(commitSearch.X, commitList.X) ||
            !Aligned(HistoryTitle.TranslatePoint(new Point(), HistoryPanel).X, branchSearch.X) ||
            !Aligned(branchSearch.Y, commitSearch.Y) || !Aligned(branchList.Y, commitList.Y) ||
            !Aligned(BranchSearch.ActualWidth, BranchList.ActualWidth) || !Aligned(HistorySearch.ActualWidth, HistoryList.ActualWidth) ||
            !Aligned(BranchSearch.ActualHeight, 28) || !Aligned(HistorySearch.ActualHeight, 28) ||
            !Aligned(branchList.X - branches.X, 8) || !Aligned(commitList.X - commits.X, 8) ||
            !Aligned(BranchesCard.ActualWidth - BranchList.ActualWidth, 16) ||
            !Aligned(CommitsCard.ActualWidth - HistoryList.ActualWidth, 16) ||
            !Aligned(commits.X - branches.X - BranchesCard.ActualWidth, 6) ||
            !Aligned(files.X - commits.X - CommitsCard.ActualWidth, 6))
            throw new InvalidOperationException("Git Log filters and lists do not share their column and row edges.");

        var labels = HistoryVisuals<TextBlock>(BranchList).Where(label => label.IsVisible).ToArray();
        var positions = labels.Where(label => label.Name is "BranchLabel" or "BranchGroupLabel")
            .Select(label => (Label: label, Position: label.TranslatePoint(new Point(), BranchList)))
            .OrderBy(row => row.Position.Y)
            .ToArray();
        var groups = positions.Where(row => row.Label.Name == "BranchGroupLabel").ToArray();
        var scopes = positions.Where(row => row.Label.DataContext is BranchRow { Reference: null }).ToArray();
        var refs = positions.Where(row => row.Label.DataContext is BranchRow { Reference: not null }).ToArray();
        if (scopes.Length < 2 || refs.Length < 2 || groups.Length == 0 || !Aligned(scopes[0].Position.X, scopes[1].Position.X) ||
            !Aligned(scopes[1].Position.Y - scopes[0].Position.Y, 24) || groups.Any(row => !Aligned(row.Position.X, scopes[0].Position.X)) ||
            refs.Any(row => !Aligned(row.Position.X, scopes[0].Position.X + 14)))
        {
            var measured = string.Join(", ", positions.Select(row => $"{row.Label.Text}=({row.Position.X:F1}, {row.Position.Y:F1})"));
            throw new InvalidOperationException($"Git Log branch rows do not share their label anchors and indent. Measured from the list origin: {measured}.");
        }
    }

    private static IEnumerable<T> HistoryVisuals<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T element) yield return element;
            foreach (var descendant in HistoryVisuals<T>(child)) yield return descendant;
        }
    }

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
            var current = menu.Items.OfType<MenuItem>().Single(branch => branch.IsChecked);
            var separator = menu.Items.OfType<Separator>().Single();
            if (item.Template.FindName("MenuHeader", item) is not ContentPresenter header ||
                current.Template.FindName("MenuHeader", current) is not ContentPresenter currentHeader ||
                current.Template.FindName("MenuRow", current) is not Border currentRow ||
                current.Template.FindName("MenuCheck", current) is not FrameworkElement check ||
                separator.Template.FindName("MenuRule", separator) is not Border rule)
                throw new InvalidOperationException("The branch menu uses fallback Windows styles.");
            VerifyContrast(current.Foreground, surface.Background, "Current branch");
            var labelX = header.TranslatePoint(new Point(), surface).X;
            if (Math.Abs(currentHeader.TranslatePoint(new Point(), surface).X - labelX) > 1 ||
                Math.Abs(rule.TranslatePoint(new Point(), surface).X - labelX) > 1 ||
                Math.Abs(rule.ActualHeight - 1) > 1 || currentRow.Opacity != 1 || !check.IsVisible ||
                current.IsEnabled || menu.Items.IndexOf(current) != menu.Items.IndexOf(separator) + 1)
                throw new InvalidOperationException("The branch menu did not align its labels or distinguish the current branch.");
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
            if (!WindowAppearance.Apply(dialog))
                throw new InvalidOperationException("Windows did not accept the dark dialog caption colors.");
            var grid = (Grid)dialog.Content;
            var heading = grid.Children.OfType<TextBlock>().Single();
            var messageArea = grid.Children.OfType<ScrollViewer>().Single();
            var body = (TextBlock)messageArea.Content;
            var actions = grid.Children.OfType<UniformGrid>().Single().Children.OfType<Button>().ToArray();
            VerifyContrast(heading.Foreground, dialog.Background, "Git confirmation title");
            VerifyContrast(body.Foreground, dialog.Background, "Git confirmation");
            VerifyContrast(actions[1].Foreground, actions[1].Background, "Git confirmation action");
            var cancel = actions[0].TranslatePoint(new Point(), grid);
            var confirm = actions[1].TranslatePoint(new Point(), grid);
            var title = heading.TranslatePoint(new Point(), grid);
            var message = messageArea.TranslatePoint(new Point(), grid);
            if (heading.Text != "Reset Current Branch" || Math.Abs(title.X - message.X) > 1 ||
                Math.Abs(cancel.Y - confirm.Y) > 1 ||
                Math.Abs(actions[0].ActualWidth - actions[1].ActualWidth) > 1 ||
                Math.Abs(confirm.X + actions[1].ActualWidth - grid.ActualWidth) > 1 ||
                !actions[0].IsCancel || actions[1].IsDefault || FocusManager.GetFocusedElement(dialog) != actions[0])
                throw new InvalidOperationException("The Git confirmation has misaligned controls or an unsafe default action.");
            if (screenshot is not null) CaptureSmokeSurface(dialog, Path.ChangeExtension(screenshot, ".confirmation.png"));
        }
        finally { dialog.Close(); }

        var (prompt, input, _) = CreateGitTextDialog("Filter by Author", "Name or email", "Apply Filter",
            "smoke@example.invalid", checkoutOption: false, allowEmpty: true);
        try
        {
            prompt.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var panel = (StackPanel)prompt.Content;
            var heading = panel.Children.OfType<TextBlock>().First();
            VerifyContrast(heading.Foreground, prompt.Background, "Git filter title");
            VerifyContrast(input.Foreground, input.Background, "Git filter field");
            if (heading.Text != "Filter by Author" || input.SelectedText != input.Text ||
                Math.Abs(heading.TranslatePoint(new Point(), panel).X - input.TranslatePoint(new Point(), panel).X) > 1)
                throw new InvalidOperationException("The author filter did not align its input or select the existing filter.");
            if (screenshot is not null) CaptureSmokeSurface(prompt, Path.ChangeExtension(screenshot, ".author-filter.png"));
        }
        finally { prompt.Close(); }

        if (active is not { } target) throw new InvalidOperationException("The push preview requires a repository.");
        var snapshot = await target.Git.StatusAsync();
        var (push, result) = CreatePushPreviewDialog(target, snapshot, []);
        try
        {
            push.Show();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (result() is null && DateTime.UtcNow < deadline) await Task.Delay(50);
            if (result() is not { CanPush: true } preview || preview.Commits.Single().Subject != "Add counter model")
                throw new InvalidOperationException("The push dialog did not preview the local fixture's outgoing commit.");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var panel = (DockPanel)push.Content;
            var heading = panel.Children.OfType<StackPanel>().Single().Children.OfType<TextBlock>().First();
            var commits = panel.Children.OfType<ListBox>().Single();
            VerifyContrast(heading.Foreground, push.Background, "Push title");
            VerifyContrast(commits.Foreground, commits.Background, "Push commit list");
            if (heading.Text != "Push Commits" || commits.Items.Count != 1 || commits.ActualHeight < 90 ||
                Math.Abs(heading.TranslatePoint(new Point(), panel).X - commits.TranslatePoint(new Point(), panel).X) > 1)
                throw new InvalidOperationException("The push dialog did not align its outgoing commits with the title.");
            if (screenshot is not null) CaptureSmokeSurface(push, Path.ChangeExtension(screenshot, ".push-preview.png"));
        }
        finally { push.Close(); }
    }

    private async Task VerifyGitOperationFeedbackAsync(WorkspaceState target)
    {
        await OpenDockAsync("history");
        if (!BranchList.Items.OfType<BranchRow>().Any(row => row.Reference is { IsCurrent: true, Ahead: 1 }))
            throw new InvalidOperationException("The push fixture did not start with one outgoing commit.");
        await OpenDockAsync("terminal", initializeShell: false);

        var outgoing = await target.Git.GetPushPreviewAsync();
        if (!await MutateAsync(token => target.Git.PushAsync(outgoing, token), updateHistory: true, actionStatus: "Pushing…"))
            throw new InvalidOperationException($"The fixture push failed. {StatusLine.Text}");
        var pushed = await target.Git.GetPushPreviewAsync();
        if (pushed.Commits.Count != 0 || target.Status?.Ahead != 0 || AheadText.Visibility != Visibility.Collapsed ||
            StatusLine.Text != target.Git.Root)
            throw new InvalidOperationException("The push did not clear the outgoing count and activity text.");
        await OpenDockAsync("history");
        if (!BranchList.Items.OfType<BranchRow>().Any(row => row.Reference is { IsCurrent: true, Ahead: 0 }))
            throw new InvalidOperationException("Git Log showed the old outgoing count after reopening the dock.");
        await OpenDockAsync("terminal", initializeShell: false);

        if (!await MutateAsync(target.Git.FetchAsync, updateHistory: true, actionStatus: "Fetching…") || StatusLine.Text != target.Git.Root)
            throw new InvalidOperationException("An up-to-date fetch left an incorrect status.");
        if (!await MutateAsync(target.Git.UpdateAsync, updateHistory: true, actionStatus: "Updating…") || StatusLine.Text != target.Git.Root)
            throw new InvalidOperationException("An up-to-date update left an incorrect status.");

        var pending = MutateAsync(token => Task.Delay(Timeout.Infinite, token), updateHistory: true, actionStatus: "Fetching…");
        var canCancel = CancelOperation.Visibility == Visibility.Visible && !PushButton.IsEnabled;
        CancelNetwork(this, new RoutedEventArgs());
        if (await pending || !canCancel || CancelOperation.Visibility != Visibility.Collapsed || !PushButton.IsEnabled ||
            StatusLine.Text != "Operation cancelled.")
            throw new InvalidOperationException("Cancelling a fetch did not restore the idle controls and show its result.");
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
