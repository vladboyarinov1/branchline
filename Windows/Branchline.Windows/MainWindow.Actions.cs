using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Branchline.Windows;

public partial class MainWindow
{
    private sealed record WorkbenchAction(string Name, string Description, string Shortcut, bool Enabled, Func<Task> Run,
        bool GuideOnly = false);

    private async Task ShowActionPicker(bool search, bool shortcutsOnly = false, string? screenshot = null)
    {
        string title = shortcutsOnly ? "Keyboard Shortcuts" : search ? "Find Action" : "VCS Operations";
        string prompt = shortcutsOnly ? "Action or shortcut" : "Search actions";
        var actions = WorkbenchActions();
        var panel = (Brush)FindResource("Panel");
        var muted = (Brush)FindResource("Muted");
        var dialog = CreateWorkbenchDialog(title, width: 530);
        dialog.SizeToContent = SizeToContent.Manual;
        dialog.ResizeMode = ResizeMode.CanResize;
        dialog.Height = 455;
        dialog.MinWidth = 390;
        dialog.MinHeight = 255;
        dialog.MaxHeight = SystemParameters.WorkArea.Height;
        var body = new DockPanel { Margin = DialogPadding };
        var heading = CreateDialogHeading(title);
        heading.Margin = new Thickness(0, 0, 0, 12);
        DockPanel.SetDock(heading, Dock.Top);
        body.Children.Add(heading);
        var field = new TextBox { MinHeight = 32, Padding = new Thickness(8, 6, 8, 6) };
        AutomationProperties.SetName(field, prompt);
        var hint = new TextBlock
        {
            Text = prompt, Foreground = muted, IsHitTestVisible = false,
            Margin = new Thickness(9, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center
        };
        var searchBox = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        searchBox.Children.Add(field);
        searchBox.Children.Add(hint);
        body.Children.Add(searchBox);
        DockPanel.SetDock(searchBox, Dock.Top);

        var list = new ListBox { BorderThickness = new Thickness(0), Background = panel };
        AutomationProperties.SetName(list, title);
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        var empty = new TextBlock
        {
            Text = "No matching actions", Foreground = muted, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
        };
        var results = new Grid();
        results.Children.Add(list);
        results.Children.Add(empty);
        body.Children.Add(results);
        dialog.Content = body;

        WorkbenchAction? chosen = null;
        bool CanSelect(ListBoxItem row) => shortcutsOnly || row.IsEnabled;
        void UpdateHint() => hint.Visibility = field.Text.Length == 0 && !field.IsKeyboardFocused
            ? Visibility.Visible : Visibility.Collapsed;

        void Filter()
        {
            string[] terms = field.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            UpdateHint();
            list.Items.Clear();
            foreach (var action in actions)
            {
                if (shortcutsOnly ? action.Shortcut.Length == 0 : action.GuideOnly) continue;
                string searchable = $"{action.Name} {action.Description} {action.Shortcut}";
                if (!terms.All(term => searchable.Contains(term, StringComparison.CurrentCultureIgnoreCase))) continue;
                var row = new ListBoxItem { DataContext = action, IsEnabled = shortcutsOnly || action.Enabled };
                AutomationProperties.SetName(row, action.Shortcut.Length == 0 ? action.Name : $"{action.Name}, {action.Shortcut}");
                AutomationProperties.SetHelpText(row, action.Description);
                var content = new DockPanel { Height = 27, Opacity = row.IsEnabled ? 1 : .53 };
                if (action.Shortcut.Length > 0)
                {
                    var keys = new TextBlock
                    {
                        Text = action.Shortcut, Foreground = muted, Margin = new Thickness(16, 0, 4, 0),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    DockPanel.SetDock(keys, Dock.Right);
                    content.Children.Add(keys);
                }
                content.Children.Add(new TextBlock
                {
                    Text = action.Name, TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0)
                });
                row.Content = content;
                list.Items.Add(row);
            }
            list.SelectedItem = list.Items.OfType<ListBoxItem>().FirstOrDefault(CanSelect);
            empty.Visibility = list.Items.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        }

        void Accept(ListBoxItem? row)
        {
            if (shortcutsOnly || row is not { IsEnabled: true, DataContext: WorkbenchAction selected }) return;
            chosen = selected;
            dialog.Close();
        }

        field.TextChanged += (_, _) => Filter();
        field.IsKeyboardFocusedChanged += (_, _) => UpdateHint();
        dialog.ContentRendered += (_, _) => field.Focus();
        list.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source)
                Accept(ItemsControl.ContainerFromElement(list, source) as ListBoxItem);
        };
        dialog.PreviewKeyDown += (_, e) =>
        {
            switch (e.Key)
            {
                case Key.Escape:
                    dialog.Close();
                    break;
                case Key.Enter:
                    Accept(list.SelectedItem as ListBoxItem);
                    break;
                case Key.Up:
                case Key.Down:
                    var selectable = list.Items.OfType<ListBoxItem>().Where(CanSelect).ToList();
                    if (selectable.Count == 0) break;
                    int current = list.SelectedItem is ListBoxItem item ? selectable.IndexOf(item) : -1;
                    list.SelectedItem = selectable[Math.Clamp(current + (e.Key == Key.Down ? 1 : -1), 0, selectable.Count - 1)];
                    list.ScrollIntoView(list.SelectedItem);
                    break;
                default:
                    return;
            }
            e.Handled = true;
        };

        Filter();
        if (screenshot is not null)
        {
            dialog.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            CaptureSmokeSurface(dialog, screenshot);
            dialog.Close();
            return;
        }
        dialog.ShowDialog();
        if (chosen is not null) await RunWorkbenchActionAsync(chosen);
    }

    private async Task RunWorkbenchActionAsync(WorkbenchAction action)
    {
        try { await action.Run(); }
        catch (Exception error) { ShowError(error); }
    }

    private IReadOnlyList<WorkbenchAction> WorkbenchActions()
    {
        var target = active;
        var status = target?.Status;
        var selected = SelectedWorkbenchChange();
        bool open = target is not null;
        bool idle = open && operation is null;
        bool reviewingFile = currentFile is not null || selected is not null;
        bool index = target?.IndexMode == true;
        WorkbenchAction Action(string name, string detail, string shortcut, bool enabled, Action action) =>
            new(name, detail, shortcut, enabled, () => { action(); return Task.CompletedTask; });

        return
        [
            Action("Commit", "Focus the commit message", "Ctrl+K", open, FocusWorkbenchCommit),
            new("Create Commit", "Commit selected files from the message field", "Ctrl+Enter", idle, () => MakeCommitAsync(false)),
            new("Commit and Push…", "Create a commit and preview outgoing commits", "Ctrl+Alt+K", idle, () => MakeCommitAsync(true)),
            new("Push…", "Preview outgoing commits", "Ctrl+Shift+K", idle && status?.Branch is not null, ShowPushAsync),
            new("Fetch", "Fetch remote branches and tags", "", idle, async () =>
            {
                if (active is { } tab) await MutateAsync(token => tab.Git.FetchAsync(token), true, "Fetching…");
            }),
            new("Update Project", "Apply fetched commits to the current branch", "Ctrl+T", idle && status?.Upstream is not null, async () =>
            {
                if (active is { } tab) await MutateAsync(token => tab.Git.UpdateAsync(token), true, "Updating…", resolveConflicts: true);
            }),
            new("Refresh File Status", "Refresh changed files", "F5", idle, async () =>
            {
                await RefreshAsync(true);
                if (dock == "history") await ReloadHistoryAsync();
            }),
            Action("Branches", "Browse, compare, merge, or check out branches and tags", "", open,
                () => ShowBranchMenu(BranchButton, new RoutedEventArgs())),
            new("New Branch…", "Create a branch from HEAD", "", idle && status?.Head is not null && gitOperation is null,
                () => active is { } tab ? CreateBranchFromAsync(tab, null) : Task.CompletedTask),
            new("Git Log", "Toggle commit history", "Ctrl+9", open, () => OpenDockAsync("history", true)),
            new("Terminal", "Toggle the project terminal", "Alt+F12", open, () => OpenDockAsync("terminal", true)),
            Action("Project", "Toggle the project file tree", "Ctrl+1", open, () => ToggleSidebar("project")),
            Action("Commit Tool Window", "Toggle the Commit panel", "Ctrl+0", open, () => ToggleSidebar("commit")),
            new("Search Log", "Search commit messages, authors, or hashes", "Ctrl+F", open, async () =>
            {
                await OpenDockAsync("history");
                HistorySearch.Focus();
            }),
            new("Show File History", "View the selected file across commits", "", reviewingFile, async () =>
            {
                if (active is { } tab && (currentFile?.Path ?? SelectedWorkbenchChange()?.File?.Path) is { } path)
                    await SetHistoryScopeAsync(tab, "HEAD", path);
            }),
            new("Show Diff", "Focus the selected file’s diff", "Ctrl+D", reviewingFile, async () =>
            {
                if (await FinishEditorAsync()) DiffRows.Focus();
            }),
            new(index ? "Stage" : "Toggle Inclusion in Commit", "Choose whether the selected file goes into the next commit",
                "Ctrl+Alt+A", idle && selected is { Group: not "Staged", File.IsConflicted: false, CanInclude: true }, RunStageShortcutAsync),
            Action("Amend", "Toggle amending the last commit", "Ctrl+Alt+M", idle && status?.Head is not null && gitOperation is null,
                ToggleAmendShortcut),
            new("Rollback…", "Restore the working file from the Git index", "Ctrl+Alt+Z",
                idle && CanRollbackWorkbenchChange(selected), RunRollbackShortcutAsync),
            new("Delete File", "Move the selected working file to the Trash", "Ctrl+Delete",
                idle && selected?.File is { Worktree: not 'D' }, async () =>
                {
                    if (active is { } tab && SelectedWorkbenchChange()?.File is { } file) await DeleteWorkingFileAsync(tab, file);
                }),
            new("Undo File Deletion", "Restore the last file moved to the Trash", "Ctrl+Z", idle,
                () => active is { } tab ? UndoDeletionAsync(tab) : Task.CompletedTask),
            Action("Previous Difference", "Go to the previous change in the diff", "Shift+F7", reviewingFile, () => JumpToHunk(false)),
            Action("Next Difference", "Go to the next change in the diff", "F7", reviewingFile, () => JumpToHunk(true)),
            Action("Previous File", "Show the previous file’s diff", "Ctrl+Shift+Left", reviewingFile, () => SelectAdjacentFile(-1)),
            Action("Next File", "Show the next file’s diff", "Ctrl+Shift+Right", reviewingFile, () => SelectAdjacentFile(1)),
            Action("Open Repositories…", "Open Git project folders", "Ctrl+O", true, () => OpenRepository(this, new RoutedEventArgs())),
            new("Close Project Tab", "Close the active repository tab", "Ctrl+W", open,
                () => active is { } tab ? CloseTabAsync(tab) : Task.CompletedTask),
            new("Next Project Tab", "Switch to the next repository", "Ctrl+Tab", workspaces.Count > 1, () => SelectWorkbenchTabAsync(1)),
            new("Previous Project Tab", "Switch to the previous repository", "Ctrl+Shift+Tab", workspaces.Count > 1, () => SelectWorkbenchTabAsync(-1)),
            new("Save File", "Write the file open in the editor", "Ctrl+S", fileBuffer is not null, async () => { await SaveCurrentAsync(); }),
            new("VCS Operations", "List Git commands", "Ctrl+Alt+V", true, () => Task.CompletedTask, GuideOnly: true),
            new("Find Action", "Search commands by name or keyboard shortcut", "Ctrl+Shift+A", true, () => Task.CompletedTask, GuideOnly: true),
            new("Keyboard Shortcuts", "View the Branchline keyboard shortcuts", "F1", true, () => ShowActionPicker(true, true))
        ];
    }

    private Task SelectWorkbenchTabAsync(int offset)
    {
        if (active is not { } target || workspaces.Count < 2) return Task.CompletedTask;
        int next = (workspaces.IndexOf(target) + offset + workspaces.Count) % workspaces.Count;
        return ActivateAsync(workspaces[next]);
    }

    private ChangeRow? SelectedWorkbenchChange() =>
        sidebar == "commit" && currentCommit is null && ChangesList.SelectedItem is ChangeRow { File: not null } row ? row : null;

    private static bool CanRollbackWorkbenchChange(ChangeRow? change) =>
        change is { Group: not "Staged", File: { IsConflicted: false, Worktree: not ('.' or '?') } };

    private async Task RunStageShortcutAsync()
    {
        if (operation is not null || active is not { } target ||
            SelectedWorkbenchChange() is not { Group: not "Staged", File: { IsConflicted: false } file, CanInclude: true } row) return;
        if (target.IndexMode)
        {
            await MutateAsync(token => target.Git.StageAsync([file], token));
            return;
        }
        if (row.Included == true) target.Included.Remove(file.Path);
        else target.Included.Add(file.Path);
        UpdateChangeRows(loadPreview: false);
    }

    private Task RunRollbackShortcutAsync() =>
        operation is null && active is { } target && SelectedWorkbenchChange() is { } row &&
        CanRollbackWorkbenchChange(row) && row.File is { } file ? RollbackWorkingFileAsync(target, file) : Task.CompletedTask;

    private void ToggleAmendShortcut()
    {
        if (operation is not null || gitOperation is not null || active?.Status?.Head is null) return;
        Amend.IsChecked = Amend.IsChecked != true;
        FocusWorkbenchCommit();
    }

    private void FocusWorkbenchCommit()
    {
        if (active is null) return;
        if (sidebar != "commit") ToggleSidebar("commit");
        CommitMessage.Focus();
    }
}
