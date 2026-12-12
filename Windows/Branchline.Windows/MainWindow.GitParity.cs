using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Branchline.Core;

namespace Branchline.Windows;

public partial class MainWindow
{
    private Dictionary<string, string[]>? favoritePreferences;

    private Dictionary<string, string[]> FavoritePreferences => favoritePreferences ??=
        new Dictionary<string, string[]>(saved.Favorites ?? [], StringComparer.OrdinalIgnoreCase);

    private WorkspaceState CreateWorkspaceState(GitRepository git)
    {
        var target = new WorkspaceState(git) { Draft = saved.Drafts.GetValueOrDefault(git.Root, "") };
        if (FavoritePreferences.TryGetValue(git.Root, out var favorites)) target.FavoriteRefs.UnionWith(favorites);
        return target;
    }

    private void SaveFavoriteBranches(WorkspaceState target)
    {
        if (target.FavoriteRefs.Count == 0) FavoritePreferences.Remove(target.Git.Root);
        else FavoritePreferences[target.Git.Root] = target.FavoriteRefs.Order(StringComparer.Ordinal).ToArray();
    }

    private void AddBranchParityItems(ContextMenu menu, WorkspaceState target, GitRef? reference = null)
    {
        bool canMutate = operation is null && gitOperation is null;
        if (reference is null)
        {
            AddGitMenuItem(menu, "New Branch…", () => CreateBranchFromAsync(target, null), canMutate);
            return;
        }

        AddGitMenuItem(menu, "Show in Log", () => SetHistoryScopeAsync(target, reference.FullName, null));
        if (!reference.IsCurrent)
            AddGitMenuItem(menu, "Checkout", () => CheckoutFromBranchMenuAsync(target, reference), canMutate);

        AddGitMenuItem(menu, "New Branch from Selected…", () => CreateBranchFromAsync(target, reference.FullName), canMutate);
        if (!reference.IsCurrent)
        {
            AddGitMenuItem(menu, "Compare with Current", () => CompareBranchAsync(target, reference), target.Status?.Head is not null);
            bool canIntegrate = canMutate && target.Status is { Head: not null, Branch: not null };
            AddGitMenuItem(menu, "Merge into Current…", () => IntegrateBranchAsync(target, reference, rebase: false), canIntegrate);
            AddGitMenuItem(menu, "Rebase Current onto Selected…", () => IntegrateBranchAsync(target, reference, rebase: true), canIntegrate);
        }
        if (reference.Kind == GitRefKind.Local)
        {
            AddGitMenuItem(menu, "Rename…", () => RenameBranchAsync(target, reference), canMutate);
            if (!reference.IsCurrent)
                AddGitMenuItem(menu, "Delete Branch…", () => DeleteBranchAsync(target, reference), canMutate);
        }

        menu.Items.Add(new Separator());
        bool favorite = target.FavoriteRefs.Contains(reference.FullName);
        AddGitMenuItem(menu, favorite ? "Remove from Favorites" : "Add to Favorites", async () =>
        {
            if (favorite) target.FavoriteRefs.Remove(reference.FullName);
            else target.FavoriteRefs.Add(reference.FullName);
            SaveFavoriteBranches(target);
            if (ReferenceEquals(target, active) && dock == "history") await ReloadHistoryAsync();
        });
        AddGitMenuItem(menu, "Copy SHA", () =>
        {
            Clipboard.SetText(reference.Hash);
            return Task.CompletedTask;
        }, !string.IsNullOrEmpty(reference.Hash));
    }

    private async Task CheckoutFromBranchMenuAsync(WorkspaceState target, GitRef reference)
    {
        if (!ReferenceEquals(target, active) || operation is not null || gitOperation is not null ||
            !await FinishEditorAsync() || !ReferenceEquals(target, active)) return;
        await MutateAsync(async token =>
        {
            await target.Git.CheckoutAsync(reference, token);
            target.Revision = "HEAD";
            target.HistoryPath = null;
            if (ReferenceEquals(target, active)) RefreshHistoryFilterControls();
        }, updateHistory: true);
    }

    private void AddCommitParityItems(ContextMenu menu, WorkspaceState target, CommitEntry commit)
    {
        AddGitMenuItem(menu, "New Branch from Commit…", () => CreateBranchFromAsync(target, commit.Hash),
            operation is null && gitOperation is null);
    }

    private void AddChangeParityItems(ContextMenu menu, WorkspaceState target, FileChange file)
    {
        menu.Items.Add(new Separator());
        if (file.IsConflicted)
            AddGitMenuItem(menu, "Resolve Conflict…", () => ResolveAsync(target, file), operation is null);
        AddGitMenuItem(menu, "Show File History", () => SetHistoryScopeAsync(target, "HEAD", file.Path));
        AddGitMenuItem(menu, "Rollback Unstaged Changes…", () => RollbackWorkingFileAsync(target, file),
            operation is null && !file.IsConflicted && file.Worktree is not ('.' or '?'));
    }

    private void AddGitMenuItem(ContextMenu menu, string title, Func<Task> command, bool enabled = true)
    {
        var item = new MenuItem { Header = title.Replace("_", "__", StringComparison.Ordinal), IsEnabled = enabled };
        item.Click += async (_, _) =>
        {
            try { await command(); }
            catch (Exception exception) { ShowError(exception); }
        };
        menu.Items.Add(item);
    }

    private async Task CreateBranchFromAsync(WorkspaceState target, string? startPoint)
    {
        if (!ReferenceEquals(target, active)) return;
        var value = PromptGitText("New Branch", "Branch name", "Create Branch", "", checkoutOption: true);
        if (value is not { Text.Length: > 0 } name || !ReferenceEquals(target, active)) return;
        if (name.Checkout && !await FinishEditorAsync()) return;
        if (!ReferenceEquals(target, active)) return;
        if (await MutateAsync(async token =>
        {
            await target.Git.CreateBranchAsync(name.Text, name.Checkout, startPoint, token);
            if (name.Checkout)
            {
                target.Revision = "HEAD";
                target.HistoryPath = null;
            }
        }, updateHistory: true, actionStatus: "Creating branch…") && ReferenceEquals(target, active))
        {
            RefreshHistoryFilterControls();
            SetStatus($"Created branch {name.Text}.");
        }
    }

    private async Task RenameBranchAsync(WorkspaceState target, GitRef reference)
    {
        if (!ReferenceEquals(target, active)) return;
        var value = PromptGitText("Rename Branch", "New branch name", "Rename Branch", reference.Name);
        if (value is not { Text.Length: > 0 } name || !ReferenceEquals(target, active) || name.Text == reference.Name) return;
        await MutateAsync(async token =>
        {
            await target.Git.RenameBranchAsync(reference, name.Text, token);
            var nextRef = "refs/heads/" + name.Text;
            if (target.Revision == reference.FullName) target.Revision = nextRef;
            if (target.FavoriteRefs.Remove(reference.FullName))
            {
                target.FavoriteRefs.Add(nextRef);
                SaveFavoriteBranches(target);
            }
        }, updateHistory: true, actionStatus: "Renaming branch…");
    }

    private async Task DeleteBranchAsync(WorkspaceState target, GitRef reference)
    {
        if (!ReferenceEquals(target, active) || !ConfirmAction("Delete Branch", $"Delete {reference.Name}? Git checks that its commits have been merged.", "Delete Branch")) return;
        if (!ReferenceEquals(target, active)) return;
        await MutateAsync(async token =>
        {
            await target.Git.DeleteBranchAsync(reference, token);
            if (target.Revision == reference.FullName) target.Revision = "HEAD";
            if (target.FavoriteRefs.Remove(reference.FullName)) SaveFavoriteBranches(target);
        }, updateHistory: true, actionStatus: "Deleting branch…");
    }

    private async Task IntegrateBranchAsync(WorkspaceState target, GitRef reference, bool rebase)
    {
        if (!ReferenceEquals(target, active) || target.Status?.Branch is not { } currentBranch) return;
        var title = rebase ? "Rebase Branch" : "Merge Branch";
        var message = rebase
            ? $"Rebase {currentBranch} onto {reference.Name}? This changes the hashes of local commits Git reapplies."
            : $"Merge {reference.Name} into {currentBranch}? Git creates a merge commit if the branches diverged.";
        if (!ConfirmAction(title, message, rebase ? "Rebase" : "Merge") || !await FinishEditorAsync() || !ReferenceEquals(target, active)) return;
        await MutateAsync(token => rebase
            ? target.Git.RebaseBranchAsync(reference, currentBranch, token)
            : target.Git.MergeBranchAsync(reference, currentBranch, token),
            updateHistory: true, actionStatus: rebase ? "Rebasing branch…" : "Merging branch…", resolveConflicts: true);
    }

    private async Task ApplyCommitFromLogAsync(WorkspaceState target, CommitEntry commit, bool revert)
    {
        if (!ReferenceEquals(target, active) || target.Status?.Branch is not { } currentBranch) return;
        var title = revert ? "Revert Commit" : "Cherry-Pick Commit";
        var message = revert
            ? $"Create a new commit on {currentBranch} that reverses “{commit.Subject}”?"
            : $"Apply “{commit.Subject}” to {currentBranch}?";
        if (!ConfirmAction(title, message, revert ? "Revert" : "Cherry-Pick") || !await FinishEditorAsync() || !ReferenceEquals(target, active)) return;
        await MutateAsync(token => revert
            ? target.Git.RevertAsync(commit.Hash, currentBranch, token)
            : target.Git.CherryPickAsync(commit.Hash, currentBranch, token),
            updateHistory: true, actionStatus: revert ? "Reverting commit…" : "Cherry-picking commit…", resolveConflicts: true);
    }

    private async Task RollbackWorkingFileAsync(WorkspaceState target, FileChange file)
    {
        if (!ReferenceEquals(target, active) ||
            !ConfirmAction("Rollback Unstaged Changes", $"Restore {Path.GetFileName(file.Path)} from the Git index? Staged changes will be kept.", "Roll Back Changes"))
            return;
        if (!await FinishEditorAsync() || !ReferenceEquals(target, active)) return;
        await MutateAsync(token => target.Git.RollbackAsync(file, token), actionStatus: "Rolling back file…");
    }

    private async Task CompareBranchAsync(WorkspaceState target, GitRef reference)
    {
        if (!ReferenceEquals(target, active)) return;
        SetStatus("Comparing branches…");
        try
        {
            var result = await target.Git.CompareBranchesAsync(reference);
            if (!ReferenceEquals(target, active) || closing) return;
            StatusLine.Text = target.Git.Root;
            var window = new BranchComparisonWindow(target.Git, result, IsUnified) { Owner = this };
            window.ShowDialog();
        }
        catch (Exception exception) { if (ReferenceEquals(target, active)) ShowError(exception); }
    }

    private async Task SetHistoryScopeAsync(WorkspaceState target, string? revision, string? path)
    {
        if (!ReferenceEquals(target, active)) return;
        var alreadyLoaded = BranchList.ItemsSource is not null;
        target.Revision = revision;
        target.HistoryPath = path;
        RefreshHistoryFilterControls();
        await OpenDockAsync("history");
        if (alreadyLoaded && ReferenceEquals(target, active)) await ReloadHistoryAsync();
    }

    private async void ClearFileHistory(object sender, RoutedEventArgs e)
    {
        if (active is { } target) await SetHistoryScopeAsync(target, target.Revision, null);
    }

    private async void HistoryAuthorChanged(object sender, RoutedEventArgs e)
    {
        if (active is not { } target) return;
        var value = PromptGitText("Filter by Author", "Name or email", "Apply Filter", target.HistoryAuthor ?? "", allowEmpty: true);
        if (value is not { } author || !ReferenceEquals(target, active)) return;
        target.HistoryAuthor = string.IsNullOrWhiteSpace(author.Text) ? null : author.Text;
        RefreshHistoryFilterControls();
        if (dock == "history") await ReloadHistoryAsync();
    }

    private void RefreshHistoryFilterControls()
    {
        var author = active?.HistoryAuthor;
        HistoryAuthorButton.Content = new TextBlock { Text = author ?? "Author…", MaxWidth = 130, TextTrimming = TextTrimming.CharacterEllipsis };
        HistoryAuthorButton.ToolTip = author is null ? "Filter by author" : $"Filter by author: {author}";
        var file = active?.HistoryPath;
        HistoryPathButton.Visibility = file is null ? Visibility.Collapsed : Visibility.Visible;
        HistoryPathButton.Content = new TextBlock
        {
            Text = file is null ? "" : Path.GetFileName(file) + " ×", MaxWidth = 150,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        HistoryPathButton.ToolTip = file is null ? null : $"Clear file history filter for {file}";
    }

    private void ProjectTreeContext(object sender, MouseButtonEventArgs e)
    {
        if (active is not { } target || e.OriginalSource is not DependencyObject source) return;
        TreeViewItem? item = null;
        for (var element = source; element is not null; element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element))
            if (element is TreeViewItem row) { item = row; break; }
        if (item?.DataContext is not ProjectNode { IsPlaceholder: false } node) return;

        var menu = new ContextMenu { PlacementTarget = item, Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
        if (!node.IsDirectory)
        {
            AddGitMenuItem(menu, "Edit File…", () => OpenEditorAsync(node.Path));
            AddGitMenuItem(menu, "Open in External App", () =>
            {
                if (SafeWorkingPath(target.Git.Root, node.Path))
                    Process.Start(new ProcessStartInfo(node.Path) { UseShellExecute = true })?.Dispose();
                return Task.CompletedTask;
            });
            AddGitMenuItem(menu, "Show File History", () => SetHistoryScopeAsync(target, "HEAD", Path.GetRelativePath(target.Git.Root, node.Path)));
        }
        AddGitMenuItem(menu, "Show in File Explorer", () =>
        {
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            Process.Start(new ProcessStartInfo(explorer, $"/select,\"{node.Path}\"") { UseShellExecute = false })?.Dispose();
            return Task.CompletedTask;
        });
        AddGitMenuItem(menu, "Copy Path", () => { Clipboard.SetText(node.Path); return Task.CompletedTask; });
        e.Handled = true;
        menu.IsOpen = true;
    }

    private async Task RunGitParitySmokeAsync(WorkspaceState target, string? screenshot)
    {
        var (revision, author, path) = (target.Revision, target.HistoryAuthor, target.HistoryPath);
        try
        {
            await OpenDockAsync("history");
            var originals = await target.Git.HistoryAsync("HEAD", 0, count: 8);
            var initial = originals.Last();
            var comparison = await target.Git.CompareBranchesAsync(new GitRef("Initial commit", initial.Hash, GitRefKind.Tag));
            var comparisonWindow = new BranchComparisonWindow(target.Git, comparison, unified: false) { Owner = this };
            await comparisonWindow.RunSmokeAsync(screenshot);

            target.HistoryAuthor = "no-such-author@example.invalid";
            await ReloadHistoryAsync();
            if (history.Count != 0 || HistoryList.Items.Count != 0)
                throw new InvalidOperationException("The Git Log author filter did not remove nonmatching commits.");
            target.HistoryAuthor = originals[0].Email;
            var file = target.Status?.Files.First(change => !change.IsUntracked)
                ?? throw new InvalidOperationException("File history smoke requires a tracked change.");
            await SetHistoryScopeAsync(target, "HEAD", file.Path);
            if (history.Count != 1 || HistoryPathButton.Visibility != Visibility.Visible)
                throw new InvalidOperationException("File history did not restrict the Git Log to the selected file.");
        }
        finally
        {
            target.HistoryAuthor = author;
            await SetHistoryScopeAsync(target, revision, path);
        }
    }

    private (string Text, bool Checkout)? PromptGitText(string title, string label, string action, string initial,
        bool checkoutOption = false, bool allowEmpty = false)
    {
        var (dialog, input, checkout) = CreateGitTextDialog(title, label, action, initial, checkoutOption, allowEmpty);
        return dialog.ShowDialog() == true ? (input.Text.Trim(), checkoutOption && checkout.IsChecked == true) : null;
    }

    private (Window Dialog, TextBox Input, CheckBox Checkout) CreateGitTextDialog(
        string title, string label, string action, string initial, bool checkoutOption, bool allowEmpty)
    {
        var dialog = CreateWorkbenchDialog(title);
        var panel = new StackPanel { Margin = DialogPadding };
        panel.Children.Add(CreateDialogHeading(title));
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 14, 0, 5) });
        var textBox = new TextBox { Text = initial, MinHeight = 32, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(textBox, label);
        panel.Children.Add(textBox);
        var checkout = new CheckBox { Content = "Check out after creation", IsChecked = true, Margin = new Thickness(0, 10, 0, 0) };
        if (checkoutOption) panel.Children.Add(checkout);
        var (buttons, _, apply) = CreateDialogActions(action);
        apply.IsDefault = true;
        apply.IsEnabled = allowEmpty || !string.IsNullOrWhiteSpace(initial);
        panel.Children.Add(buttons);
        dialog.Content = panel;
        textBox.TextChanged += (_, _) => apply.IsEnabled = allowEmpty || !string.IsNullOrWhiteSpace(textBox.Text);
        apply.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => { textBox.Focus(); textBox.SelectAll(); };
        return (dialog, textBox, checkout);
    }
}
