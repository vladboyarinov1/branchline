using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Branchline.Core;
using Microsoft.Win32;

namespace Branchline.Windows;

public partial class MainWindow : Window
{
    public static readonly DependencyProperty DiffColumnWidthProperty = DependencyProperty.Register(
        nameof(DiffColumnWidth), typeof(double), typeof(MainWindow), new PropertyMetadata(0d));
    public static readonly DependencyProperty IsUnifiedProperty = DependencyProperty.Register(
        nameof(IsUnified), typeof(bool), typeof(MainWindow), new PropertyMetadata(false));
    public static readonly DependencyProperty DiffFileNameProperty = DependencyProperty.Register(
        nameof(DiffFileName), typeof(string), typeof(MainWindow), new PropertyMetadata(""));
    public static readonly DependencyProperty DiffHorizontalOffsetProperty = DependencyProperty.Register(
        nameof(DiffHorizontalOffset), typeof(double), typeof(MainWindow), new PropertyMetadata(0d));
    public string DiffFileName { get => (string)GetValue(DiffFileNameProperty); set => SetValue(DiffFileNameProperty, value); }
    public double DiffHorizontalOffset { get => (double)GetValue(DiffHorizontalOffsetProperty); set => SetValue(DiffHorizontalOffsetProperty, value); }

    public double DiffColumnWidth { get => (double)GetValue(DiffColumnWidthProperty); set => SetValue(DiffColumnWidthProperty, value); }
    public bool IsUnified { get => (bool)GetValue(IsUnifiedProperty); set => SetValue(IsUnifiedProperty, value); }

    private const int PageSize = 128;
    private const int MaxHistoryRows = 10_000;
    private readonly List<WorkspaceState> workspaces = [];
    private readonly ObservableCollection<HistoryRow> history = [];
    private readonly DispatcherTimer historyDebounce = new() { Interval = TimeSpan.FromMilliseconds(225) };
    private readonly DispatcherTimer saveDebounce = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private readonly DispatcherTimer refreshDebounce = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly SavedSession saved;
    private readonly bool smokeMode;
    private WorkspaceState? active;
    private HistoryGraphLayout graph = new();
    private (string Root, string Head, string Upstream, IReadOnlyDictionary<string, CommitDirection> Directions)? trackedCommits;
    private CancellationTokenSource? refreshRequest, previewRequest, logRequest, commitRequest, operation;
    private FileSystemWatcher? watcher;
    private FileBuffer? fileBuffer;
    private Task<bool>? saveTask;
    private string? currentPatch;
    private FileChange? currentFile;
    private CommitEntry? currentCommit;
    private DiffSource currentSource;
    private double rememberedSidebar = 285;
    private double rememberedDock = 290;
    private string? dock;
    private string? sidebar = "commit";
    private bool switching, historyLoading, historyHasMore, editorLoading, editorDirty, closing, closed;
    private bool historyNeedsRefresh;
    private int historyGeneration;
    private string historyLoadedSearch = "";
    private string? gitOperation;
    private int watcherRefreshQueued;
    private long editorVersion;
    private Point tabDragStart;
    private WorkspaceState? dragTab;
    private int hunkCursor = -1;
    private double beforeCodeWidth, afterCodeWidth;

    public MainWindow(bool smokeMode = false)
    {
        this.smokeMode = smokeMode;
        saved = smokeMode ? SavedSession.Empty() : SavedSession.Load();
        InitializeComponent();
        FitInitialWindow();
        SourceInitialized += (_, _) => WindowAppearance.Apply(this);
        HistoryList.ItemsSource = history;
        rememberedSidebar = Math.Max(224, saved.SidebarWidth);
        rememberedDock = Math.Clamp(saved.DockHeight, 120, 650);
        SidebarWidth.Width = new GridLength(rememberedSidebar);
        IsUnified = saved.Unified;
        ApplyDiffLayout();
        SetWorkspaceControls();
        BeforeLabel.SizeChanged += (_, _) => UpdateDiffWidth();
        DiffSplitter.SizeChanged += (_, _) => UpdateDiffWidth();
        DiffRows.SizeChanged += (_, _) => UpdateDiffWidth();
        Workbench.SizeChanged += (_, _) => { if (dock is not null) ApplyDockHeight(); };
        TopWorkspace.SizeChanged += (_, _) =>
            SidebarWidth.MaxWidth = Math.Max(224, TopWorkspace.ActualWidth - SideSplitter.Width - EditorColumn.MinWidth);
        historyDebounce.Tick += async (_, _) => { historyDebounce.Stop(); if (dock == "history") await ReloadHistoryAsync(); };
        saveDebounce.Tick += async (_, _) => { saveDebounce.Stop(); await SaveCurrentAsync(); };
        refreshDebounce.Tick += async (_, _) => { refreshDebounce.Stop(); await RefreshAsync(true); };
        Activated += (_, _) =>
        {
            if (smokeMode) return;
            if (active is not null) ScheduleRefresh();
            StartReleaseCheck();
        };
        Closing += CloseWindow;
    }

    private void FitInitialWindow()
    {
        var workArea = SystemParameters.WorkArea;
        if (workArea.Width <= 0 || workArea.Height <= 0) return;
        MinWidth = Math.Min(MinWidth, workArea.Width);
        MinHeight = Math.Min(MinHeight, workArea.Height);
        Width = Math.Min(Width, workArea.Width);
        Height = Math.Min(Height, workArea.Height);
    }

    internal async Task RestoreAsync()
    {
        foreach (var root in saved.Roots.Take(32))
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                var repository = await GitRepository.OpenAsync(root);
                var state = CreateWorkspaceState(repository);
                workspaces.Add(state);
            }
            catch (Exception ex) when (ex is GitException or IOException or InvalidOperationException or Win32Exception) { }
        }
        if (workspaces.Count > 0)
            await ActivateAsync(workspaces.FirstOrDefault(w => w.Git.Root == saved.Active) ?? workspaces[0]);
    }

    internal async Task OpenPathsAsync(IEnumerable<string> paths)
    {
        foreach (var path in paths)
            await OpenPathAsync(path);
    }

    private async Task OpenPathAsync(string folder)
    {
        try
        {
            var git = await GitRepository.OpenAsync(folder);
            var project = workspaces.FirstOrDefault(w => StringComparer.OrdinalIgnoreCase.Equals(w.Git.Root, git.Root));
            if (project is null)
            {
                project = CreateWorkspaceState(git);
                workspaces.Add(project);
            }
            await ActivateAsync(project);
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private async Task ActivateAsync(WorkspaceState? workspace)
    {
        if (ReferenceEquals(workspace, active)) return;
        if (!await FinishEditorAsync()) return;
        if (active is { } previous)
        {
            previous.Search = HistorySearch.Text;
            previous.SelectedPath = (ChangesList.SelectedItem as ChangeRow)?.File?.Path ?? previous.SelectedPath;
        }
        Cancel(ref refreshRequest);
        Cancel(ref previewRequest);
        Cancel(ref logRequest);
        Cancel(ref commitRequest);
        StopWatcher();
        active = workspace;
        switching = true;
        CommitMessage.Text = workspace?.Draft ?? "";
        Amend.IsChecked = workspace?.Amend ?? false;
        IndexMode.IsChecked = workspace?.IndexMode ?? false;
        HistorySearch.Text = workspace?.Search ?? "";
        ChangesList.ItemsSource = null;
        BranchList.ItemsSource = null;
        BranchSearch.Clear();
        CommitFiles.ItemsSource = null;
        CommitDetail.Text = "";
        ProjectTree.ItemsSource = null;
        history.Clear();
        historyGeneration++;
        historyHasMore = false;
        historyLoading = false;
        currentCommit = null;
        gitOperation = null;
        OperationControls.Visibility = Visibility.Collapsed;
        currentFile = null;
        currentPatch = null;
        if (workspace?.Preview is { } preview && preview.Unified == IsUnified)
        {
            currentFile = preview.File;
            currentSource = preview.Source;
            currentPatch = preview.Patch;
            SetPatchRows(preview.Rows, resetScroll: true);
            ShowDiffTitle(preview.File, preview.Source, null);
        }
        else SetDiffEmpty("Select a file to see its diff");
        switching = false;
        SetWorkspaceControls();
        RefreshHistoryFilterControls();
        BuildTabs();
        if (workspace is null) return;
        if (dock == "terminal") BindShell(workspace);
        StartWatcher(workspace);
        if (sidebar == "project") PopulateProjectTree();
        if (workspace.Status is not null) ApplyStatus(workspace, workspace.Status);
        await RefreshAsync();
        if (!ReferenceEquals(workspace, active)) return;
        if (dock == "history") await ReloadHistoryAsync();
        if (dock == "terminal") await ShowCurrentShellAsync();
    }

    private void SetWorkspaceControls()
    {
        bool open = active is not null;
        EmptyWorkspace.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        DiffPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        SideCard.Visibility = open && sidebar is not null ? Visibility.Visible : Visibility.Collapsed;
        ProjectButton.IsEnabled = CommitButton.IsEnabled = HistoryButton.IsEnabled = TerminalButton.IsEnabled = open;
        BranchButton.IsEnabled = open;
        UpdateScriptsButton();
        FetchButton.IsEnabled = UpdateButton.IsEnabled = PushButton.IsEnabled = open && operation is null;
        if (!open)
        {
            SidebarWidth.MinWidth = 0;
            SidebarWidth.Width = new GridLength(0);
            SidebarGutter.Width = new GridLength(0);
            HideBottomDock();
            SetStatus("");
            BranchLabel.Text = "Branch";
            AheadText.Text = BehindText.Text = "";
            AheadText.Visibility = BehindText.Visibility = Visibility.Collapsed;
        }
        else ApplySidebar();
    }

    private void UpdateScriptsButton() =>
        ScriptsButton.Visibility = active is { } tab && File.Exists(Path.Combine(tab.Git.Root, "package.json"))
            ? Visibility.Visible : Visibility.Collapsed;

    private async void ShowScripts(object sender, RoutedEventArgs e)
    {
        if (active is not { } target) return;
        try
        {
            var scripts = await ProjectActions.FindScriptsAsync(target.Git.Root);
            if (!ReferenceEquals(target, active)) return;
            var menu = new ContextMenu { PlacementTarget = ScriptsButton };
            foreach (var script in scripts)
            {
                var item = new MenuItem { Header = script };
                item.Click += async (_, _) => await RunScriptAsync(target, script);
                menu.Items.Add(item);
            }
            if (scripts.Count == 0) menu.Items.Add(new MenuItem { Header = "No npm scripts", IsEnabled = false });
            menu.IsOpen = true;
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private async Task RunScriptAsync(WorkspaceState target, string script)
    {
        if (!ReferenceEquals(target, active)) return;
        try
        {
            var command = ProjectActions.PrepareNpmScript(script);
            await OpenDockAsync("terminal", initializeShell: false);
            if (ReferenceEquals(target, active)) await CreateShellAsync(target, command);
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void BuildTabs()
    {
        var existing = ProjectTabs.Children.OfType<Border>();
        if (existing.Select(tab => tab.Tag).SequenceEqual(workspaces))
        {
            foreach (var border in existing)
                border.Background = ReferenceEquals(active, border.Tag) ? (Brush)FindResource("Active") : Brushes.Transparent;
            return;
        }
        ProjectTabs.Children.Clear();
        foreach (var project in workspaces)
        {
            var tab = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var border = new Border { CornerRadius = new(5), Child = tab,
                Background = ReferenceEquals(active, project) ? (Brush)FindResource("Active") : Brushes.Transparent,
                Margin = new(0, 0, 4, 0), AllowDrop = true, ToolTip = project.Git.Root, Tag = project };
            var label = new TextBlock { Text = project.Git.Name, MaxWidth = 156 };
            var name = new Button { Content = label, Height = 28, Padding = new(8, 0, 4, 0) };
            System.Windows.Automation.AutomationProperties.SetName(name, project.Git.Name);
            name.Click += async (_, _) => await ActivateAsync(project);
            name.PreviewMouseLeftButtonDown += (_, e) => { tabDragStart = e.GetPosition(this); dragTab = project; };
            name.PreviewMouseMove += (_, e) =>
            {
                if (e.LeftButton != MouseButtonState.Pressed || !ReferenceEquals(dragTab, project)) return;
                var point = e.GetPosition(this);
                if (Math.Abs(point.X - tabDragStart.X) < SystemParameters.MinimumHorizontalDragDistance) return;
                dragTab = null;
                DragDrop.DoDragDrop(name, new DataObject("BranchlineRepoTab", project.Git.Root), DragDropEffects.Move);
                e.Handled = true;
            };
            border.Drop += (_, e) =>
            {
                if (e.Data.GetData("BranchlineRepoTab") is not string root) return;
                var from = workspaces.FindIndex(w => w.Git.Root == root);
                var to = workspaces.IndexOf(project);
                if (from >= 0 && from != to)
                {
                    var item = workspaces[from];
                    workspaces.RemoveAt(from);
                    workspaces.Insert(to, item);
                    BuildTabs();
                }
                e.Handled = true;
            };
            var close = new Button { Content = "×", Padding = new(0), Width = 24, Height = 28, ToolTip = "Close " + project.Git.Name };
            System.Windows.Automation.AutomationProperties.SetName(close, "Close " + project.Git.Name);
            close.Click += async (_, _) => await CloseTabAsync(project);
            tab.Children.Add(name);
            tab.Children.Add(close);
            ProjectTabs.Children.Add(border);
        }
    }

    private void ScrollRepositoryTabs(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer { ScrollableWidth: > 0 } tabs) return;
        tabs.ScrollToHorizontalOffset(tabs.HorizontalOffset - e.Delta / 2d);
        e.Handled = true;
    }

    private async Task CloseTabAsync(WorkspaceState state)
    {
        if (ReferenceEquals(active, state) && !await FinishEditorAsync()) return;
        var index = workspaces.IndexOf(state);
        if (index < 0) return;
        workspaces.RemoveAt(index);
        if (ReferenceEquals(active, state))
            await ActivateAsync(workspaces.Count == 0 ? null : workspaces[Math.Min(index, workspaces.Count - 1)]);
        BuildTabs();
        foreach (var shell in state.Shells) await shell.CloseAsync();
    }

    private async void OpenRepository(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Open Git repository", Multiselect = true };
        if (picker.ShowDialog(this) == true) await OpenPathsAsync(picker.FolderNames);
    }

    private async void DropRepository(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            await OpenPathsAsync(paths.Where(Directory.Exists));
    }

    private async void Refresh(object sender, RoutedEventArgs e)
    {
        await RefreshAsync(true);
        if (dock == "history") await ReloadHistoryAsync();
    }

    private async Task RefreshAsync(bool forcePreview = false)
    {
        if (active is not { } target || closing || operation is not null) return;
        var token = Restart(ref refreshRequest);
        try
        {
            var status = await target.Git.StatusAsync(token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(target, active)) return;
            UpdateScriptsButton();
            var previous = target.Status;
            bool historyChanged = previous is { } known && (known.Branch != status.Branch || known.Head != status.Head ||
                known.Upstream != status.Upstream || known.Ahead != status.Ahead || known.Behind != status.Behind);
            bool sameFiles = previous is { } old && old.Head == status.Head && old.Branch == status.Branch &&
                old.Files.SequenceEqual(status.Files);
            bool unchanged = sameFiles && !historyChanged;
            var pending = (status.Files.Any(f => f.IsConflicted) || gitOperation is not null || !unchanged)
                ? await target.Git.OperationAsync(token) : null;
            token.ThrowIfCancellationRequested();
            // A cancelled refresh must leave the last displayed snapshot available for comparison.
            target.Status = status;
            gitOperation = pending;
            int conflicts = status.Files.Count(f => f.IsConflicted);
            OperationLabel.Text = conflicts > 0 ? $"{conflicts} left" : pending ?? "";
            ResolveButton.Visibility = conflicts > 0 ? Visibility.Visible : Visibility.Collapsed;
            ContinueButton.Visibility = pending is not null && conflicts == 0 ? Visibility.Visible : Visibility.Collapsed;
            AbortButton.Visibility = pending is not null ? Visibility.Visible : Visibility.Collapsed;
            OperationControls.Visibility = pending is null && conflicts == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (unchanged)
            {
                if (forcePreview && currentFile is not null && currentCommit is null && fileBuffer is null)
                    await ReadDiffAsync(currentFile, currentSource, null);
                return;
            }
            ApplyStatus(target, status, refreshFiles: !sameFiles || forcePreview);
            if (historyChanged)
            {
                InvalidateHistory();
                if (dock == "history") await ReloadHistoryAsync();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (ReferenceEquals(target, active)) ShowError(ex); }
    }

    private void ApplyStatus(WorkspaceState target, RepositoryStatus status, bool refreshFiles = true)
    {
        BranchLabel.Text = status.Branch ?? "Detached HEAD";
        AheadText.Text = status.Ahead == 0 ? "" : $"↗ {status.Ahead}";
        BehindText.Text = status.Behind == 0 ? "" : $"↙ {status.Behind}";
        AheadText.Visibility = status.Ahead == 0 ? Visibility.Collapsed : Visibility.Visible;
        BehindText.Visibility = status.Behind == 0 ? Visibility.Collapsed : Visibility.Visible;
        SetStatus(target.Git.Root);
        if (!refreshFiles) return;
        var present = status.Files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        target.Included.IntersectWith(present);
        if (target.SelectedPath is null && sidebar == "commit" && !smokeMode)
            target.SelectedPath = status.Files.FirstOrDefault()?.Path;
        UpdateChangeRows();
    }

    private void UpdateChangeRows(bool loadPreview = true)
    {
        if (active is not { Status: { } status } target) return;
        var selected = (ChangesList.SelectedItem as ChangeRow)?.File?.Path ?? target.SelectedPath;
        var rows = new List<ChangeRow>();
        Brush regular = (Brush)FindResource("Text"), green = (Brush)FindResource("Green"),
            blue = (Brush)FindResource("Blue"), red = (Brush)FindResource("Red");
        void AddGroup(string name, IEnumerable<FileChange> items, Func<FileChange, bool?> isIncluded)
        {
            var group = items.ToArray();
            if (group.Length == 0) return;
            int checkedCount = group.Count(f => isIncluded(f) == true);
            bool? check = checkedCount == 0 ? false : checkedCount == group.Length ? true : null;
            rows.Add(new(null, name, $"{group.Length} {(group.Length == 1 ? "file" : "files")}", "",
                regular, new(0), check, group.Any(file => !file.IsConflicted), name, name));
            foreach (var file in group)
            {
                var deleted = name == "Staged" ? file.Index == 'D' : file.Worktree == 'D' || file.Index == 'D' && file.Worktree == '.';
                var tone = deleted ? (Brush)FindResource("Muted") : file.IsConflicted ? red : file.IsUntracked || file.Index == 'A' ? green : blue;
                rows.Add(new(file, Path.GetFileName(file.Path), Path.GetDirectoryName(file.Path) ?? "",
                    FileKinds.Badge(file.Path), tone, new(16, 0, 0, 0), isIncluded(file),
                    !file.IsConflicted, file.Path, name));
            }
        }
        if (target.IndexMode)
        {
            AddGroup("Staged", status.Files.Where(f => f.IsStaged), _ => true);
            AddGroup("Unstaged", status.Files.Where(f => !f.IsUntracked && f.Worktree != '.'), _ => false);
            AddGroup("Unversioned Files", status.Files.Where(f => f.IsUntracked), _ => false);
        }
        else
        {
            AddGroup("Changes", status.Files.Where(f => !f.IsUntracked), f => target.Included.Contains(f.Path));
            AddGroup("Unversioned Files", status.Files.Where(f => f.IsUntracked), f => target.Included.Contains(f.Path));
        }

        if (loadPreview && selected is not null && currentFile?.Path == selected &&
            currentCommit is null && fileBuffer is null && !status.Files.Any(file => file.Path == selected))
            target.SelectedPath = selected = rows.FirstOrDefault(row => row.File is not null)?.File?.Path;
        string? groupName = (ChangesList.SelectedItem as ChangeRow)?.Group;
        switching = true;
        ChangesList.ItemsSource = rows;
        ChangesList.SelectedItem = rows.FirstOrDefault(r => r.File?.Path == selected && r.Group == groupName)
            ?? rows.FirstOrDefault(r => r.File is not null && r.File.Path == selected);
        switching = false;
        if (!loadPreview) return;
        if (ChangesList.SelectedItem is ChangeRow { File: { } next } row && currentCommit is null && fileBuffer is null)
            _ = ReadDiffAsync(next, SourceFor(row), null);
        else if (currentFile is not null && (status.Files.Count == 0 || currentFile.Path == selected) && currentCommit is null && fileBuffer is null)
        {
            Cancel(ref previewRequest);
            currentFile = null;
            currentPatch = null;
            target.Preview = null;
            SetDiffEmpty("Select a file to see its diff");
        }
    }

    private DiffSource SourceFor(ChangeRow row) => active?.IndexMode != true ? DiffSource.Working :
        row.Group == "Staged" ? DiffSource.Staged : DiffSource.Unstaged;

    private async void ToggleInclusion(object sender, RoutedEventArgs e)
    {
        if (active is not { } target || sender is not CheckBox { DataContext: ChangeRow row }) return;
        await ToggleGroupAsync(target, row);
    }

    private async Task ToggleGroupAsync(WorkspaceState target, ChangeRow row)
    {
        if (!ReferenceEquals(target, active)) return;
        var candidates = row.File is { } one ? [one] :
            (ChangesList.ItemsSource as IEnumerable<ChangeRow>)?.Where(r => r.Group == row.Group && r.File is not null && r.CanInclude)
                .Select(r => r.File!).ToArray() ?? [];
        if (target.IndexMode)
        {
            if (row.Group == "Staged") await MutateAsync(t => target.Git.UnstageAsync(candidates, t));
            else await MutateAsync(t => target.Git.StageAsync(candidates, t));
            return;
        }
        foreach (var candidate in candidates)
        {
            if (row.Included == true) target.Included.Remove(candidate.Path);
            else target.Included.Add(candidate.Path);
        }
        UpdateChangeRows(loadPreview: false);
    }

    private async void ChangeFileSelected(object sender, SelectionChangedEventArgs e)
    {
        if (switching || active is not { } target || ChangesList.SelectedItem is not ChangeRow { File: { } change } row) return;
        if (!await FinishEditorAsync() || !ReferenceEquals(target, active) || !Equals(ChangesList.SelectedItem, row)) return;
        Cancel(ref commitRequest);
        target.SelectedPath = change.Path;
        currentCommit = null;
        await ReadDiffAsync(change, SourceFor(row), null);
    }

    private void ChangeIndexMode(object sender, RoutedEventArgs e)
    {
        if (switching || active is not { } target) return;
        target.IndexMode = IndexMode.IsChecked == true;
        UpdateChangeRows();
    }

    private void ChangeAmend(object sender, RoutedEventArgs e)
    {
        if (!switching && active is not null) active.Amend = Amend.IsChecked == true;
    }

    private void DraftChanged(object sender, TextChangedEventArgs e)
    {
        if (!switching && active is not null) active.Draft = CommitMessage.Text;
    }

    private async Task ReadDiffAsync(FileChange change, DiffSource source, string? revision)
    {
        if (active is not { } target) return;
        var token = Restart(ref previewRequest);
        try
        {
            if (PictureView.Supports(change.Path))
            {
                string beforeRef = source switch { DiffSource.Unstaged => "", DiffSource.Commit => revision + "^1", _ => "HEAD" };
                string? afterRef = source switch { DiffSource.Staged => "", DiffSource.Commit => revision, _ => null };
                var before = await PictureView.LoadAsync(target.Git, source == DiffSource.Unstaged ? change.Path : change.OriginalPath ?? change.Path, beforeRef, token);
                var after = await PictureView.LoadAsync(target.Git, change.Path, afterRef, token);
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(target, active)) return;
                currentFile = change;
                currentSource = source;
                currentPatch = null;
                target.Preview = null;
                SetPatchRows([], true);
                ShowDiffTitle(change, source, revision);
                PatchControls.Visibility = Visibility.Collapsed;
                Pictures.Show(before, after, BeforeLabel.Text, AfterLabel.Text);
                return;
            }
            var patch = await target.Git.DiffAsync(change, source, revision, token);
            var unified = IsUnified;
            var rows = patch == currentPatch ? null : await Task.Run(() => PatchDisplay.Parse(patch, unified), token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(target, active)) return;
            if (unified != IsUnified) rows = PatchDisplay.Parse(patch, IsUnified);
            var sameFile = currentFile?.Path == change.Path && currentSource == source;
            currentFile = change;
            currentSource = source;
            currentPatch = patch;
            if (rows is not null)
            {
                SetPatchRows(rows, resetScroll: !sameFile);
                hunkCursor = -1;
                if (!sameFile && rows.Count > 0) DiffRows.ScrollIntoView(rows[0]);
            }
            ShowDiffTitle(change, source, revision);
            if (source != DiffSource.Commit)
            {
                var currentRows = DiffRows.ItemsSource as IReadOnlyList<PatchRow>;
                target.Preview = patch.Length <= 131_072 && currentRows is { Count: <= 500 }
                    ? new(change, source, patch, IsUnified, currentRows) : null;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) ShowError(ex); }
    }

    private void ShowDiffTitle(FileChange change, DiffSource source, string? revision)
    {
        Pictures.Clear();
        PatchControls.Visibility = Visibility.Visible;
        DiffFileName = change.Path;
        DiffTitle.Text = change.Path;
        DiffTitle.ToolTip = change.Path;
        BeforeLabel.Text = source switch { DiffSource.Staged => "HEAD", DiffSource.Unstaged => "Index", DiffSource.Commit => "Parent", _ => "HEAD" };
        AfterLabel.Text = source switch { DiffSource.Staged => "Index", DiffSource.Commit => revision?[..Math.Min(8, revision.Length)] ?? "Commit", _ => "Working tree" };
        EditButton.Visibility = source == DiffSource.Commit ? Visibility.Collapsed : Visibility.Visible;
        CopyDiffButton.Visibility = string.IsNullOrEmpty(currentPatch) ? Visibility.Collapsed : Visibility.Visible;
        DiffMessage.Text = string.IsNullOrEmpty(currentPatch) ? "No changes for this view" : "No text diff available";
        DiffMessage.Visibility = DiffRows.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetDiffEmpty(string text)
    {
        DiffRows.ItemsSource = null;
        Pictures.Clear();
        PatchControls.Visibility = Visibility.Visible;
        DiffFileName = "";
        beforeCodeWidth = afterCodeWidth = 0;
        UpdateDiffWidth();
        DiffMessage.Text = text;
        DiffMessage.Visibility = Visibility.Visible;
        DiffTitle.Text = "Diff";
        DiffTitle.ToolTip = null;
        EditButton.Visibility = Visibility.Collapsed;
        CopyDiffButton.Visibility = Visibility.Collapsed;
    }

    private void CopyPatch(object sender, RoutedEventArgs e)
    {
        if (currentPatch is { Length: > 0 } patch) Clipboard.SetText(patch);
    }

    private void ApplyDiffLayout()
    {
        DiffLeft.MinWidth = IsUnified ? 0 : 132;
        DiffRight.MinWidth = 132;
        DiffLeft.Width = new GridLength(IsUnified ? 0 : 1, IsUnified ? GridUnitType.Pixel : GridUnitType.Star);
        DiffRight.Width = new GridLength(1, GridUnitType.Star);
        DiffDivider.Width = new GridLength(IsUnified ? 0 : 4);
        BeforeLabel.Visibility = IsUnified ? Visibility.Collapsed : Visibility.Visible;
        DiffSplitter.Visibility = IsUnified ? Visibility.Collapsed : Visibility.Visible;
        LayoutButton.Content = IsUnified ? "Side by Side" : "Unified";
        if (currentPatch is not null) SetPatchRows(PatchDisplay.Parse(currentPatch, IsUnified), resetScroll: true);
        hunkCursor = -1;
        UpdateDiffWidth();
    }

    private void SetPatchRows(IReadOnlyList<PatchRow> rows, bool resetScroll)
    {
        DiffRows.ItemsSource = rows;
        int left = 0, right = 0;
        foreach (var row in rows)
        {
            if (row.Before is { } before) left = Math.Max(left, CodeLength(before.Text));
            if (row.After is { } after) right = Math.Max(right, CodeLength(after.Text));
        }
        beforeCodeWidth = left * 7.3 + 62;
        afterCodeWidth = right * 7.3 + 62;
        if (resetScroll) BeforeScroll.Value = AfterScroll.Value = 0;
        UpdateDiffWidth();
    }

    private static int CodeLength(string text)
    {
        var supported = text.AsSpan(0, Math.Min(text.Length, 4096));
        return supported.Length + supported.Count('\t') * 3;
    }

    private void UpdateDiffWidth()
    {
        DiffColumnWidth = IsUnified ? 0 : DiffLeft.ActualWidth;
        HorizontalBeforeWidth.Width = new GridLength(DiffColumnWidth);
        double afterWidth = Math.Max(0, DiffRows.ActualWidth - DiffColumnWidth - 16);
        double afterOverflow = Math.Max(0, afterCodeWidth - afterWidth);
        double splitOverflow = Math.Max(afterOverflow, beforeCodeWidth - DiffColumnWidth);
        BeforeScroll.Maximum = IsUnified ? 0 : splitOverflow;
        AfterScroll.Maximum = IsUnified ? afterOverflow : splitOverflow;
        BeforeScroll.ViewportSize = DiffColumnWidth;
        AfterScroll.ViewportSize = afterWidth;
        BeforeScroll.Visibility = BeforeScroll.Maximum > 0 ? Visibility.Visible : Visibility.Hidden;
        AfterScroll.Visibility = AfterScroll.Maximum > 0 ? Visibility.Visible : Visibility.Hidden;
        DiffHorizontalScroll.Visibility = (BeforeScroll.Maximum + AfterScroll.Maximum) > 0
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ScrollDiffHorizontally(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IsUnified && sender == BeforeScroll) return;
        DiffHorizontalOffset = e.NewValue;
        if (!IsUnified)
        {
            var other = sender == BeforeScroll ? AfterScroll : BeforeScroll;
            if (other.Value != e.NewValue) other.Value = e.NewValue;
        }
    }
    private void ToggleDiffLayout(object sender, RoutedEventArgs e) { IsUnified = !IsUnified; ApplyDiffLayout(); }
    private void ResetDiffSplit(object sender, MouseButtonEventArgs e) => ApplyDiffLayout();
    private void PreviousHunk(object sender, RoutedEventArgs e) => JumpToHunk(false);
    private void NextHunk(object sender, RoutedEventArgs e) => JumpToHunk(true);

    private void JumpToHunk(bool next)
    {
        if (DiffRows.ItemsSource is not IReadOnlyList<PatchRow> rows) return;
        var hunks = Enumerable.Range(0, rows.Count).Where(i => rows[i].IsHunk).ToArray();
        if (hunks.Length == 0) return;
        hunkCursor = hunkCursor < 0 ? (next ? 0 : hunks.Length - 1) : Math.Clamp(hunkCursor + (next ? 1 : -1), 0, hunks.Length - 1);
        DiffRows.ScrollIntoView(rows[hunks[hunkCursor]]);
    }

    private void ToggleProject(object sender, RoutedEventArgs e) => ToggleSidebar("project");
    private void ToggleCommit(object sender, RoutedEventArgs e) => ToggleSidebar("commit");
    private void ToggleSidebar(string panel)
    {
        if (active is null) return;
        if (sidebar is not null) rememberedSidebar = Math.Max(224, SidebarWidth.Width.Value);
        sidebar = sidebar == panel ? null : panel;
        ApplySidebar();
        if (sidebar == "project" && ProjectTree.ItemsSource is null) PopulateProjectTree();
    }

    private void ApplySidebar()
    {
        SidebarWidth.MinWidth = sidebar is null ? 0 : 224;
        SidebarWidth.Width = new GridLength(sidebar is null ? 0 : rememberedSidebar);
        SidebarGutter.Width = new GridLength(sidebar is null ? 0 : 6);
        SideCard.Visibility = sidebar is null ? Visibility.Collapsed : Visibility.Visible;
        ProjectPanel.Visibility = sidebar == "project" ? Visibility.Visible : Visibility.Collapsed;
        CommitPanel.Visibility = sidebar == "commit" ? Visibility.Visible : Visibility.Collapsed;
        SetActive(ProjectButton, sidebar == "project");
        SetActive(CommitButton, sidebar == "commit");
    }

    private void SetActive(Button button, bool selected) =>
        button.Background = selected ? (Brush)FindResource("Active") : Brushes.Transparent;

    private async void ToggleHistory(object sender, RoutedEventArgs e) => await OpenDockAsync("history", true);
    private async void ToggleTerminal(object sender, RoutedEventArgs e) => await OpenDockAsync("terminal", true);
    private void HideDock(object sender, RoutedEventArgs e) => HideBottomDock();

    private async Task OpenDockAsync(string panel, bool toggle = false, bool initializeShell = true)
    {
        if (active is null) return;
        if (toggle && dock == panel) { HideBottomDock(); return; }
        dock = panel;
        DockGutter.Height = new GridLength(6);
        ApplyDockHeight();
        DockCard.Visibility = Visibility.Visible;
        HistoryPanel.Visibility = panel == "history" ? Visibility.Visible : Visibility.Collapsed;
        TerminalPanel.Visibility = panel == "terminal" ? Visibility.Visible : Visibility.Collapsed;
        if (panel != "terminal") DetachTerminalView();
        SetActive(HistoryButton, panel == "history");
        SetActive(TerminalButton, panel == "terminal");
        if (panel == "history" && (BranchList.ItemsSource is null || historyNeedsRefresh)) await ReloadHistoryAsync();
        if (panel == "terminal")
        {
            if (initializeShell) await ShowCurrentShellAsync();
            else if (active is { } target) BindShell(target);
        }
    }

    private void HideBottomDock()
    {
        dock = null;
        DockHeight.Height = new GridLength(0);
        DockGutter.Height = new GridLength(0);
        DockCard.Visibility = Visibility.Collapsed;
        DetachTerminalView();
        SetActive(HistoryButton, false);
        SetActive(TerminalButton, false);
    }

    private void RememberDockHeight(object sender, RoutedEventArgs e)
    {
        if (DockHeight.ActualHeight > 90) rememberedDock = DockHeight.ActualHeight;
    }

    private void ApplyDockHeight() =>
        DockHeight.Height = new GridLength(Math.Clamp(rememberedDock, 105, Math.Max(105, Workbench.ActualHeight - 281)));

    private void InvalidateHistory()
    {
        historyNeedsRefresh = true;
        Cancel(ref logRequest);
    }

    private async Task ReloadHistoryAsync()
    {
        if (active is not { } target) return;
        var token = Restart(ref logRequest);
        Cancel(ref commitRequest);
        int generation = ++historyGeneration;
        historyLoading = true;
        historyHasMore = false;
        try
        {
            var filter = target.Search.Trim();
            var readRefs = target.Git.RefsAsync(token);
            var readCommits = ReadHistoryAsync(target, 0, filter, token);
            await Task.WhenAll(readRefs, readCommits);
            var refs = await readRefs;
            var commits = await readCommits;
            var directions = await ReadCommitDirectionsAsync(target, refs, token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(target, active) || generation != historyGeneration) return;
            var rows = new List<BranchRow> { new("All branches", null, null), new("HEAD (current)", null, "HEAD") };
            rows.AddRange(refs.OrderBy(reference => reference.Kind)
                .ThenByDescending(reference => target.FavoriteRefs.Contains(reference.FullName))
                .Select(reference => new BranchRow(reference.Name, reference, reference.FullName, target.FavoriteRefs.Contains(reference.FullName))));
            switching = true;
            var grouped = new ListCollectionView(rows);
            grouped.GroupDescriptions.Add(new PropertyGroupDescription(nameof(BranchRow.Group)));
            grouped.Filter = BranchMatchesSearch;
            BranchList.ItemsSource = grouped;
            BranchList.SelectedItem = rows.FirstOrDefault(b => b.Revision == target.Revision);
            history.Clear();
            graph = new(directions);
            AppendHistory(commits);
            var retained = currentCommit is null ? null : history.FirstOrDefault(row => row.Commit.Hash == currentCommit.Hash);
            if (retained is not null)
                HistoryList.SelectedItem = retained;
            else
            {
                CommitFiles.ItemsSource = null;
                CommitDetail.Text = "";
                CommitDetail.ToolTip = null;
                currentCommit = null;
            }
            historyLoadedSearch = filter;
            switching = false;
            historyHasMore = commits.Count > PageSize;
            historyNeedsRefresh = false;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) ShowError(ex); }
        finally { if (generation == historyGeneration) historyLoading = false; }
    }

    private async Task<IReadOnlyDictionary<string, CommitDirection>?> ReadCommitDirectionsAsync(
        WorkspaceState target, IReadOnlyList<GitRef> refs, CancellationToken token)
    {
        var branch = refs.FirstOrDefault(r => r.Kind == GitRefKind.Local && r.FullName == target.Revision)
            ?? refs.FirstOrDefault(r => r.IsCurrent);
        if (branch is null || branch.Ahead + branch.Behind == 0 || branch.Upstream is not { } link ||
            refs.FirstOrDefault(r => r.FullName == link)?.Hash is not { } upstream) return null;
        if (trackedCommits is { } known && (known.Root, known.Head, known.Upstream) == (target.Git.Root, branch.Hash, upstream))
            return known.Directions;
        try
        {
            var directions = await target.Git.CommitDirectionsAsync(branch.Hash, upstream, token);
            trackedCommits = (target.Git.Root, branch.Hash, upstream, directions);
            return directions;
        }
        catch (GitException) { return null; }
    }

    private bool BranchMatchesSearch(object item)
    {
        var query = BranchSearch.Text.Trim();
        return query.Length == 0 || item is BranchRow row &&
            (row.Title.Contains(query, StringComparison.OrdinalIgnoreCase) || row.Revision?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
    }

    private void FilterBranches(object sender, TextChangedEventArgs e)
    {
        if (switching || BranchList.ItemsSource is not ListCollectionView view) return;
        switching = true;
        view.Refresh();
        BranchList.SelectedItem = view.OfType<BranchRow>().FirstOrDefault(row => row.Revision == active?.Revision);
        switching = false;
    }

    private static Task<IReadOnlyList<CommitEntry>> ReadHistoryAsync(WorkspaceState target, int offset, string filter, CancellationToken token)
        => target.Git.HistoryAsync(target.Revision, offset, PageSize + 1, filter, target.HistoryAuthor, target.HistoryPath, token);

    private void AppendHistory(IReadOnlyList<CommitEntry> commits)
    {
        foreach (var item in commits.Take(PageSize)) history.Add(graph.Add(item));
    }

    private async void HistoryScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeight - e.VerticalOffset - e.ViewportHeight <= 420 && !smokeMode)
            await LoadNextHistoryPageAsync();
    }

    private async Task LoadNextHistoryPageAsync()
    {
        if (!historyHasMore || historyLoading || historyNeedsRefresh || dock != "history" || active is not { } target ||
            history.Count >= MaxHistoryRows) return;
        historyLoading = true;
        int generation = historyGeneration;
        var token = logRequest?.Token ?? CancellationToken.None;
        try
        {
            var commits = await ReadHistoryAsync(target, history.Count, historyLoadedSearch, token);
            token.ThrowIfCancellationRequested();
            if (generation != historyGeneration || !ReferenceEquals(target, active)) return;
            AppendHistory(commits);
            historyHasMore = commits.Count > PageSize;
            if (history.Count >= MaxHistoryRows && historyHasMore)
                StatusLine.Text = "Showing the most recent 10,000 matching commits. Narrow the search to go further.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) { historyHasMore = false; ShowError(ex); } }
        finally { if (generation == historyGeneration) historyLoading = false; }
    }

    private async void BranchSelected(object sender, SelectionChangedEventArgs e)
    {
        if (switching || active is not { } target || BranchList.SelectedItem is not BranchRow row || row.Revision == target.Revision) return;
        target.Revision = row.Revision;
        await ReloadHistoryAsync();
    }

    private void FilterHistory(object sender, TextChangedEventArgs e)
    {
        if (switching || active is not { } target) return;
        target.Search = HistorySearch.Text;
        historyDebounce.Stop();
        historyDebounce.Start();
    }

    private async void CommitSelected(object sender, SelectionChangedEventArgs e)
    {
        if (switching || active is not { } target || HistoryList.SelectedItem is not HistoryRow row) return;
        var token = Restart(ref commitRequest);
        try
        {
            var details = await target.Git.CommitDetailsAsync(row.Commit.Hash, token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(active, target) || !Equals(HistoryList.SelectedItem, row)) return;
            currentCommit = row.Commit;
            CommitDetail.Text = $"{row.Commit.Subject}\n{row.Commit.Author}  <{row.Commit.Email}>\n{row.Commit.Hash[..Math.Min(10, row.Commit.Hash.Length)]}  ·  {row.Date}";
            CommitDetail.ToolTip = details.Message;
            CommitFiles.ItemsSource = details.Files;
            if (details.Files.Count > 0) CommitFiles.SelectedIndex = 0;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) ShowError(ex); }
    }

    private async void CommitFileSelected(object sender, SelectionChangedEventArgs e)
    {
        if (switching || active is not { } target || currentCommit is not { } commit || CommitFiles.SelectedItem is not FileChange file ||
            !await FinishEditorAsync() || !ReferenceEquals(target, active) || !Equals(CommitFiles.SelectedItem, file)) return;
        await ReadDiffAsync(file, DiffSource.Commit, commit.Hash);
    }

    private async void ShowBranchMenu(object sender, RoutedEventArgs e) => await OpenBranchMenuAsync();

    private async Task OpenBranchMenuAsync()
    {
        if (active is not { } target) return;
        try
        {
            var refs = await target.Git.RefsAsync();
            if (!ReferenceEquals(target, active)) return;
            var menu = new ContextMenu
            {
                PlacementTarget = BranchButton,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
                MinWidth = 180, MaxHeight = 360,
            };
            System.Windows.Automation.AutomationProperties.SetName(menu, "Branches");
            var browse = new MenuItem { Header = "Browse Git Log" };
            browse.Click += async (_, _) => await OpenDockAsync("history");
            menu.Items.Add(browse);
            AddBranchParityItems(menu, target);
            bool canSwitch = operation is null && gitOperation is null;
            var branches = refs.Where(reference => reference.Kind == GitRefKind.Local)
                .OrderByDescending(reference => reference.IsCurrent).Take(120).ToArray();
            if (branches.Length > 0) menu.Items.Add(new Separator());
            foreach (var reference in branches)
            {
                var name = new TextBlock { Text = reference.Name, MaxWidth = 280 };
                var item = new MenuItem
                {
                    Header = name, ToolTip = reference.Name, IsCheckable = reference.IsCurrent,
                    IsChecked = reference.IsCurrent, IsEnabled = canSwitch && !reference.IsCurrent,
                };
                System.Windows.Automation.AutomationProperties.SetName(item, reference.Name);
                if (reference.IsCurrent)
                    System.Windows.Automation.AutomationProperties.SetItemStatus(item, "Current branch");
                else item.Click += async (_, _) => await CheckoutFromBranchMenuAsync(target, reference);
                menu.Items.Add(item);
            }
            BranchButton.ContextMenu = menu;
            menu.IsOpen = true;
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void SelectRowUnderPointer(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBox list || e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(list, source) is not ListBoxItem row) return;
        row.IsSelected = true;
        if (list == BranchList && row.DataContext is BranchRow { Reference: { } reference } && active is { } target)
        {
            var menu = new ContextMenu();
            AddBranchParityItems(menu, target, reference);
            row.ContextMenu = menu;
        }
        else if (list == HistoryList && row.DataContext is HistoryRow item && active is { } historyProject)
        {
            var commit = item.Commit;
            var copy = new MenuItem { Header = "Copy commit hash" };
            copy.Click += (_, _) => Clipboard.SetText(commit.Hash);
            var pick = new MenuItem { Header = "Cherry-Pick", IsEnabled = commit.Parents.Count <= 1 };
            pick.Click += async (_, _) => await ApplyCommitFromLogAsync(historyProject, commit, revert: false);
            var revert = new MenuItem { Header = "Revert Commit…", IsEnabled = commit.Parents.Count == 1 };
            revert.Click += async (_, _) => await ApplyCommitFromLogAsync(historyProject, commit, revert: true);
            var reset = new MenuItem { Header = "Reset Current Branch to Here…" };
            foreach (var mode in Enum.GetValues<ResetMode>())
            {
                var choice = new MenuItem { Header = mode.ToString() + "…" };
                choice.Click += async (_, _) => await ResetBranchAsync(historyProject, commit, mode);
                reset.Items.Add(choice);
            }
            var menu = new ContextMenu { Items = { copy, new Separator(), pick, revert, reset } };
            AddCommitParityItems(menu, historyProject, commit);
            row.ContextMenu = menu;
        }
        else if (list == ChangesList && row.DataContext is ChangeRow { File: null } group && active is { } project)
        {
            var files = ChangesList.Items.OfType<ChangeRow>().Where(r => r.Group == group.Group && r.File != null).Select(r => r.File!).ToArray();
            var candidates = files.Where(f => !f.IsConflicted && f.Worktree != 'D' && !(f.Index == 'D' && f.Worktree == '.')).ToArray();
            var toggle = new MenuItem { Header = project.IndexMode ? (group.Group == "Staged" ? "Unstage All" : "Stage All")
                : group.Included == true ? "Exclude All from Commit" : "Include All in Commit", IsEnabled = group.CanInclude };
            toggle.Click += async (_, _) => await ToggleGroupAsync(project, group);
            var copy = new MenuItem { Header = "Copy Paths" };
            copy.Click += (_, _) => Clipboard.SetText(string.Join(Environment.NewLine, files.Select(f => f.Path)));
            var remove = new MenuItem { Header = "Delete Files…", IsEnabled = candidates.Length > 0 && operation == null };
            remove.Click += async (_, _) =>
            {
                if (!ConfirmAction("Delete Files", $"Delete {candidates.Length} file(s) from {group.Group}? Includes unchecked files. Staged content stays in the index. Use Ctrl+Z to restore.", "Delete Files")) return;
                if (!ReferenceEquals(project, active) || !await FinishEditorAsync() || !ReferenceEquals(project, active)) return;
                if (await MutateAsync(async token =>
                {
                    var current = (await project.Git.StatusAsync(token)).Files.ToHashSet();
                    if (!candidates.All(current.Contains)) throw new IOException("Files changed. Refresh and try again.");
                    var batch = new List<DeletedProjectFile>();
                    try
                    {
                        foreach (var item in candidates)
                        {
                            batch.Add(await ProjectActions.MoveToTrashAsync(project.Git.Root, item.Path, token));
                            project.Included.Remove(item.Path);
                        }
                    }
                    finally { if (batch.Count > 0) project.Deletions.Push(batch); }
                }))
                {
                    if (ReferenceEquals(project, active)) ChangesList.Focus();
                    SetStatus("Files deleted. Ctrl+Z to restore.");
                }
            };
            row.ContextMenu = new ContextMenu { Items = { toggle, copy, new Separator(), remove } };
        }
        else if (list == ChangesList && row.DataContext is ChangeRow { File: { } file } && active is { } changeProject)
        {
            var edit = new MenuItem { Header = "Edit working copy" };
            edit.Click += async (_, _) => await OpenEditorAsync(file.Path);
            var copy = new MenuItem { Header = "Copy path" };
            copy.Click += (_, _) => Clipboard.SetText(file.Path);
            var delete = new MenuItem { Header = "Delete File", InputGestureText = "Ctrl+Delete", IsEnabled = file.Worktree != 'D' };
            delete.Click += async (_, _) => await DeleteWorkingFileAsync(changeProject, file);
            var undo = new MenuItem { Header = "Undo File Deletion", InputGestureText = "Ctrl+Z" };
            undo.Click += async (_, _) => await UndoDeletionAsync(changeProject);
            var menu = new ContextMenu { Items = { edit, copy, new Separator(), delete, undo } };
            AddChangeParityItems(menu, changeProject, file);
            row.ContextMenu = menu;
        }
        else row.ContextMenu = null;
    }

    private async Task DeleteWorkingFileAsync(WorkspaceState target, FileChange file)
    {
        if (!ReferenceEquals(target, active) || file.Worktree == 'D' || !await FinishEditorAsync()) return;
        if (!ReferenceEquals(target, active)) return;
        if (await MutateAsync(async token => target.Deletions.Push([await ProjectActions.MoveToTrashAsync(target.Git.Root, file.Path, token)])))
        {
            if (ReferenceEquals(target, active)) ChangesList.Focus();
            SetStatus($"Deleted {Path.GetFileName(file.Path)}. Ctrl+Z to restore.");
        }
    }

    private async Task UndoDeletionAsync(WorkspaceState target)
    {
        if (!ReferenceEquals(target, active)) return;
        if (target.Deletions.TryPeek(out var batch))
        {
            if (await MutateAsync(async token =>
            {
                while (batch.Count > 0)
                {
                    await ProjectActions.RestoreAsync(batch[^1], token);
                    batch.RemoveAt(batch.Count - 1);
                }
                target.Deletions.Pop();
            })) SetStatus("Restored deleted files.");
            return;
        }
        DeletedProjectFile? deleted = null;
        if (await MutateAsync(async token =>
        {
            deleted = await ProjectActions.FindLatestDeletionAsync(target.Git.Root, token);
            if (deleted is not null) await ProjectActions.RestoreAsync(deleted, token);
        }))
            SetStatus(deleted is null ? "No file deletion to undo." : $"Restored {Path.GetFileName(deleted.RelativePath)}.");
    }

    private async Task ResetBranchAsync(WorkspaceState target, CommitEntry commit, ResetMode mode)
    {
        if (!ReferenceEquals(target, active)) return;
        string consequence = mode switch
        {
            ResetMode.Soft => "Moves the branch tip and keeps the index and working files.",
            ResetMode.Mixed => "Moves the branch tip and clears staging. Working files are kept.",
            ResetMode.Hard => "Moves the branch tip and discards tracked working changes and staging. Git may also remove untracked files that block checkout.",
            _ => "Moves the branch tip while keeping local changes where possible. Git stops if those changes would be overwritten."
        };
        var id = commit.Hash[..Math.Min(8, commit.Hash.Length)];
        if (ConfirmAction("Reset Current Branch", $"Reset to {id} ({mode})?\n\n{consequence}", "Reset Branch"))
            await MutateAsync(t => target.Git.ResetAsync(commit.Hash, mode, t), true);
    }

    private async void ContinueGit(object sender, RoutedEventArgs e)
    {
        if (active is { } target && gitOperation is { } value)
            await MutateAsync(t => target.Git.ContinueAsync(value, t), true, resolveConflicts: true);
    }

    private async void AbortGit(object sender, RoutedEventArgs e)
    {
        if (active is { } target && gitOperation is { } value &&
            ConfirmAction("Abort Git Operation", $"Abort the in-progress {value}?", "Abort Operation"))
            await MutateAsync(t => target.Git.AbortAsync(value, t), true);
    }

    private async void Fetch(object sender, RoutedEventArgs e)
    {
        if (active is { } target) await MutateAsync(t => target.Git.FetchAsync(t), true, "Fetching…");
    }

    private async void Update(object sender, RoutedEventArgs e)
    {
        if (active is { } target) await MutateAsync(t => target.Git.UpdateAsync(t), true, "Updating…", resolveConflicts: true);
    }

    private async void Push(object sender, RoutedEventArgs e) => await ShowPushAsync();
    private async Task ShowPushAsync()
    {
        if (active is not { } target || operation is not null) return;
        try
        {
            var snapshot = await target.Git.StatusAsync();
            if (!ReferenceEquals(target, active) || operation is not null) return;
            if (snapshot.Branch is null) { SetStatus("Check out a local branch first."); return; }
            if (snapshot.Head is null) { SetStatus("Make a commit before pushing."); return; }
            var remotes = snapshot.Upstream is null ? await target.Git.RemotesAsync() : [];
            if (!ReferenceEquals(target, active) || operation is not null) return;
            if (ShowPushPreview(target, snapshot, remotes) is not { } preview || !ReferenceEquals(target, active)) return;
            await MutateAsync(t => target.Git.PushAsync(preview, t), true, "Pushing…", refreshPreview: false);
        }
        catch (Exception ex) { if (ReferenceEquals(target, active)) ShowError(ex); }
    }

    private PushPreview? ShowPushPreview(WorkspaceState target, RepositoryStatus snapshot, IReadOnlyList<string> remotes)
    {
        var (dialog, result) = CreatePushPreviewDialog(target, snapshot, remotes);
        return dialog.ShowDialog() == true ? result() : null;
    }

    private (Window Dialog, Func<PushPreview?> Result) CreatePushPreviewDialog(
        WorkspaceState target, RepositoryStatus snapshot, IReadOnlyList<string> remotes)
    {
        const string title = "Push Commits";
        var dialog = CreateWorkbenchDialog(title, width: 580);
        dialog.SizeToContent = SizeToContent.Manual;
        dialog.ResizeMode = ResizeMode.CanResize;
        dialog.Height = 410;
        dialog.MinWidth = 400;
        dialog.MinHeight = 320;
        var body = new DockPanel { Margin = DialogPadding };
        var route = new StackPanel { Margin = new(0, 0, 0, 14) };
        DockPanel.SetDock(route, Dock.Top); body.Children.Add(route);
        route.Children.Add(CreateDialogHeading(title));
        var destination = new TextBlock
        {
            Margin = new(0, 8, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis
        };
        route.Children.Add(destination);
        var remote = new ComboBox
        {
            ItemsSource = remotes, MinWidth = 140, MinHeight = 32, Margin = new(8, 0, 0, 0),
            SelectedItem = remotes.Contains("origin") ? "origin" : remotes.FirstOrDefault()
        };
        System.Windows.Automation.AutomationProperties.SetName(remote, "Push remote");
        if (remotes.Count > 1)
        {
            var remoteRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0, 9, 0, 0) };
            remoteRow.Children.Add(new TextBlock { Text = "Remote", VerticalAlignment = VerticalAlignment.Center });
            remoteRow.Children.Add(remote);
            route.Children.Add(remoteRow);
        }
        var (buttons, _, confirm) = CreateDialogActions("Push");
        buttons.Margin = new(0, 12, 0, 0);
        confirm.IsDefault = true;
        confirm.IsEnabled = false;
        DockPanel.SetDock(buttons, Dock.Bottom); body.Children.Add(buttons);
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Muted"), Margin = new(0, 6, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetLiveSetting(note, System.Windows.Automation.AutomationLiveSetting.Polite);
        var noteArea = new ScrollViewer
        {
            Content = note, MinHeight = 24, MaxHeight = 64,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        DockPanel.SetDock(noteArea, Dock.Bottom); body.Children.Add(noteArea);
        var commits = new ListBox
        {
            Background = (Brush)FindResource("Control"), Foreground = (Brush)FindResource("Text"),
            BorderBrush = (Brush)FindResource("Stroke"),
            BorderThickness = new(1), Padding = new(5)
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(commits, ScrollBarVisibility.Disabled);
        System.Windows.Automation.AutomationProperties.SetName(commits, "Outgoing commits");
        body.Children.Add(commits);
        dialog.Content = body;

        CancellationTokenSource? request = null;
        PushPreview? loaded = null;
        async Task LoadAsync()
        {
            request?.Cancel();
            request?.Dispose();
            var source = request = new CancellationTokenSource();
            var token = source.Token;
            loaded = null;
            confirm.IsEnabled = false;
            commits.ItemsSource = null;
            var selectedRemote = remote.SelectedItem as string;
            destination.Text = snapshot.Upstream is { } upstream ? $"{snapshot.Branch}  →  {upstream}"
                : selectedRemote is null ? snapshot.Branch : $"{snapshot.Branch}  →  {selectedRemote}/{snapshot.Branch}";
            destination.ToolTip = destination.Text;
            if (snapshot.Upstream is null && selectedRemote is null)
            {
                note.Text = "Add a Git remote before pushing.";
                return;
            }
            note.Text = "Loading commits…";
            try
            {
                var preview = await target.Git.GetPushPreviewAsync(selectedRemote, token);
                token.ThrowIfCancellationRequested();
                if (preview.Branch != $"refs/heads/{snapshot.Branch}" || preview.Head != snapshot.Head ||
                    preview.SetUpstream != (snapshot.Upstream is null) || (snapshot.Upstream is null && preview.Remote != selectedRemote))
                    throw new GitException("The branch or push destination changed. Open the preview again.");
                destination.Text = $"{snapshot.Branch}  →  {preview.Remote}/{preview.Destination["refs/heads/".Length..]}";
                destination.ToolTip = destination.Text;
                var names = preview.Commits.Select(c => $"{c.Hash[..Math.Min(8, c.Hash.Length)]}   {c.Subject}").ToList();
                if (preview.HasMore) names.Add("Additional outgoing commits are included.");
                commits.ItemsSource = names;
                note.Text = preview.RequiresUpdate ? "Fetch and update the branch before pushing."
                    : preview.Commits.Count == 0 ? (preview.SetUpstream ? "This branch will be published." : "No commits to push.") : "";
                loaded = preview;
                confirm.IsEnabled = preview.CanPush;
            }
            catch (OperationCanceledException) { }
            catch (Exception exception) { if (!token.IsCancellationRequested) note.Text = exception.Message; }
        }

        dialog.Loaded += async (_, _) => await LoadAsync();
        remote.SelectionChanged += async (_, _) => await LoadAsync();
        dialog.Closed += (_, _) => { request?.Cancel(); request?.Dispose(); };
        confirm.Click += (_, _) => { if (loaded?.CanPush == true) dialog.DialogResult = true; };
        return (dialog, () => loaded);
    }

    private async void CommitOnly(object sender, RoutedEventArgs e) => await MakeCommitAsync(false);
    private async void CommitAndPush(object sender, RoutedEventArgs e) => await MakeCommitAsync(true);

    private async Task MakeCommitAsync(bool push)
    {
        if (active is not { } target || !await SaveCurrentAsync() || !ReferenceEquals(target, active)) return;
        var draft = target.Draft;
        if (string.IsNullOrWhiteSpace(draft)) { CommitMessage.Focus(); StatusLine.Text = "Enter a commit message."; return; }
        string[]? files = target.IndexMode ? null : target.Included.ToArray();
        if (files is { Length: 0 } && target.Amend) files = null;
        if (files is { Length: 0 }) { StatusLine.Text = "Select files to include, or switch to Git Index."; return; }
        if (target.IndexMode && !target.Amend && target.Status?.Files.Any(f => f.IsStaged) != true)
        { StatusLine.Text = "Stage at least one file to commit."; return; }
        bool success = await MutateAsync(t => target.Git.CommitAsync(draft, files, target.Amend, t), true, "Committing…");
        if (success && ReferenceEquals(active, target))
        {
            Amend.IsChecked = false;
            if (push) await ShowPushAsync();
        }
    }

    private async Task<bool> MutateAsync(Func<CancellationToken, Task> action, bool updateHistory = false, string? actionStatus = null, bool refreshPreview = true, bool resolveConflicts = false)
    {
        if (operation is not null || active is not { } target) return false;
        if (fileBuffer is not null && !await SaveCurrentAsync()) return false;
        if (!ReferenceEquals(target, active) || operation is not null) return false;
        using var request = new CancellationTokenSource();
        operation = request;
        Cancel(ref refreshRequest);
        SetNetworkState(actionStatus);
        bool success = false;
        string? failure = null;
        try { await action(request.Token); success = true; }
        catch (OperationCanceledException) { failure = "Operation cancelled."; }
        catch (Exception ex) { failure = ex.Message; }
        finally
        {
            operation = null;
            SetNetworkState(null);
            if (updateHistory && ReferenceEquals(active, target)) InvalidateHistory();
            if (actionStatus is not null && StatusLine.Text == actionStatus)
                SetStatus(active?.Git.Root ?? "");
        }
        await RefreshAsync(refreshPreview);
        if (updateHistory && historyNeedsRefresh && dock == "history" && ReferenceEquals(active, target))
            await ReloadHistoryAsync();
        if (failure is not null && operation is null && ReferenceEquals(active, target))
        {
            if (resolveConflicts && gitOperation is not null && target.Status?.Files.FirstOrDefault(f => f.IsConflicted) is { } conflict)
            {
                if (sidebar != "commit") ToggleSidebar("commit");
                await ResolveAsync(target, conflict);
            }
            else SetStatus(failure);
        }
        return success;
    }

    private void SetNetworkState(string? label)
    {
        FetchButton.IsEnabled = UpdateButton.IsEnabled = PushButton.IsEnabled = active is not null && operation is null;
        CancelOperation.Visibility = label is "Fetching…" or "Pushing…" ? Visibility.Visible : Visibility.Collapsed;
        if (label is not null) SetStatus(label);
    }

    private void CancelNetwork(object sender, RoutedEventArgs e) => operation?.Cancel();

    private void RefreshProjectTree(object sender, RoutedEventArgs e) => PopulateProjectTree();
    private void PopulateProjectTree()
    {
        if (active is not { } target) return;
        ProjectTree.ItemsSource = new[] { new ProjectNode(target.Git.Root, true) };
        ProjectTree.UpdateLayout();
        if (ProjectTree.ItemContainerGenerator.ContainerFromIndex(0) is TreeViewItem root)
            root.IsExpanded = true;
    }

    private async void ExpandProjectDirectory(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not TreeViewItem { DataContext: ProjectNode { IsDirectory: true, Loaded: false } node }) return;
        node.Loaded = true;
        try
        {
            var entries = await Task.Run(() => ProjectNode.List(node.Path));
            node.Children.Clear();
            foreach (var item in entries) node.Children.Add(item);
        }
        catch (Exception ex) { node.Children.Clear(); ShowError(ex); }
    }

    private async void ProjectFileSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is ProjectNode { IsDirectory: false, IsPlaceholder: false } item)
            await OpenEditorAsync(item.Path);
    }

    private async void ReopenSelectedProjectFile(object sender, MouseButtonEventArgs e)
    {
        if (EditorPanel.IsVisible || e.OriginalSource is not DependencyObject source) return;
        if (ItemsControl.ContainerFromElement(null, source) is TreeViewItem
            { IsSelected: true, DataContext: ProjectNode { IsDirectory: false, IsPlaceholder: false } item })
            await OpenEditorAsync(item.Path);
    }

    private async void OpenSelectedProjectFile(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyboardDevice.Modifiers != ModifierKeys.None ||
            ProjectTree.SelectedItem is not ProjectNode { IsDirectory: false, IsPlaceholder: false } item) return;
        e.Handled = true;
        await OpenEditorAsync(item.Path);
    }

    private async void EditCurrentFile(object sender, RoutedEventArgs e)
    {
        if (currentFile is { } file && currentSource != DiffSource.Commit)
            await OpenEditorAsync(file.Path);
    }

    private async Task OpenEditorAsync(string path)
    {
        if (active is not { } target) return;
        long version = ++editorVersion;
        try
        {
            string full = Path.GetFullPath(path, target.Git.Root);
            if (string.Equals(fileBuffer?.Path, full, StringComparison.OrdinalIgnoreCase)) return;
            if (!SafeWorkingPath(target.Git.Root, full)) throw new IOException("The selected file is outside the working tree or is a link.");
            if (PictureView.Supports(path))
            {
                var picture = await PictureView.LoadAsync(target.Git, path, null, CancellationToken.None);
                if (version != editorVersion || !ReferenceEquals(target, active)) return;
                if (editorDirty && !await SaveCurrentAsync()) return;
                if (version != editorVersion || !ReferenceEquals(target, active)) return;
                Cancel(ref previewRequest);
                fileBuffer = null;
                Editor.Clear();
                EditorTitle.Text = Path.GetRelativePath(target.Git.Root, full);
                EditorSaveButton.Visibility = Visibility.Collapsed;
                Editor.Visibility = Visibility.Collapsed;
                ProjectPicture.Show(null, picture, null, Path.GetFileName(path));
                EditorPanel.Visibility = Visibility.Visible;
                DiffPanel.Visibility = Visibility.Collapsed;
                return;
            }
            bool readOnly = new FileInfo(full).Length > FileBuffer.Limit;
            var buffer = readOnly ? null : await FileBuffer.LoadAsync(full);
            var text = buffer?.BaseText ?? await FileBuffer.PreviewLargeFileAsync(full);
            if (version != editorVersion || !ReferenceEquals(target, active)) return;
            while (fileBuffer is not null && editorDirty)
            {
                if (!await SaveCurrentAsync() || version != editorVersion || !ReferenceEquals(target, active)) return;
            }
            Cancel(ref previewRequest);
            ProjectPicture.Clear();
            Editor.Visibility = Visibility.Visible;
            fileBuffer = buffer;
            editorLoading = true;
            Editor.IsReadOnly = readOnly;
            EditorSaveButton.Visibility = readOnly ? Visibility.Collapsed : Visibility.Visible;
            Editor.IsUndoEnabled = false;
            Editor.Text = text;
            Editor.IsUndoEnabled = true;
            editorLoading = false;
            editorDirty = false;
            EditorTitle.Text = Path.GetRelativePath(target.Git.Root, full) + (readOnly ? "  ·  Preview" : "");
            EditorPanel.Visibility = Visibility.Visible;
            DiffPanel.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) { if (version == editorVersion) ShowError(ex); }
    }

    internal static bool SafeWorkingPath(string root, string full)
    {
        string prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        for (string? part = full; part is not null && !part.Equals(root, StringComparison.OrdinalIgnoreCase); part = Path.GetDirectoryName(part))
        {
            if (Path.GetFileName(part).Equals(".git", StringComparison.OrdinalIgnoreCase)) return false;
            if (File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint)) return false;
        }
        return true;
    }

    private void EditorChanged(object sender, TextChangedEventArgs e)
    {
        if (editorLoading || fileBuffer is null) return;
        editorDirty = true;
        saveDebounce.Stop();
        saveDebounce.Start();
    }

    private async void SaveEditor(object sender, RoutedEventArgs e) => await SaveCurrentAsync();
    private async void CloseEditor(object sender, RoutedEventArgs e)
    {
        if (await FinishEditorAsync()) return;
        if (!ConfirmAction("Close Editor", "The file could not be saved. Discard the unsaved editor text?", "Discard Changes")) return;
        editorDirty = false;
        await FinishEditorAsync();
    }

    private async Task<bool> SaveCurrentAsync()
    {
        saveDebounce.Stop();
        if (saveTask is not null && !await saveTask) return false;
        if (fileBuffer is not { } file || !editorDirty) return true;
        var text = Editor.Text;
        if (!file.BaseText.Contains("\r\n", StringComparison.Ordinal))
            text = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        var write = SaveBufferAsync(file, text);
        saveTask = write;
        try { return await write; }
        finally { if (ReferenceEquals(saveTask, write)) saveTask = null; }
    }

    private async Task<bool> SaveBufferAsync(FileBuffer file, string text)
    {
        try
        {
            if (active is null || !SafeWorkingPath(active.Git.Root, file.Path))
                throw new IOException("This file is outside the working tree or is a link.");
            var editorAtSave = Editor.Text;
            if (text != file.BaseText) fileBuffer = await file.SaveAsync(text);
            if (Editor.Text == editorAtSave) editorDirty = false;
            if (!smokeMode) ScheduleRefresh();
            return true;
        }
        catch (Exception ex) { ShowError(ex); return false; }
    }

    private async Task<bool> FinishEditorAsync()
    {
        long version = ++editorVersion;
        while (fileBuffer is not null && editorDirty)
        {
            if (!await SaveCurrentAsync() || version != editorVersion) return false;
        }
        fileBuffer = null;
        editorDirty = false;
        ProjectPicture.Clear();
        EditorPanel.Visibility = Visibility.Collapsed;
        DiffPanel.Visibility = active is not null ? Visibility.Visible : Visibility.Collapsed;
        if (Editor.Text.Length > 0) Editor.Clear();
        return true;
    }

    private async void OpenDemo(object sender, RoutedEventArgs e)
    {
        try
        {
            StatusLine.Text = "Opening demo…";
            var demo = Path.Combine(SavedSession.DataDirectory, "Demo", "Signalboard");
            await OpenPathAsync(await DemoRepository.CreateAsync(demo));
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private async Task ShowCurrentShellAsync()
    {
        if (active is not { } target) return;
        if (target.Shells.Count == 0)
        {
            BindShell(target);
            await CreateShellAsync(target);
            return;
        }
        BindShell(target);
        ActiveShell()?.View?.Focus();
    }

    private async void NewTerminal(object sender, RoutedEventArgs e)
    {
        if (active is { } target) await CreateShellAsync(target);
    }

    private async void CloseTerminal(object sender, RoutedEventArgs e)
    {
        if (active is not { } target || ActiveShell() is not { } terminal) return;
        int index = target.ActiveShell;
        switching = true;
        target.Shells.RemoveAt(index);
        target.ActiveShell = Math.Clamp(index, 0, Math.Max(0, target.Shells.Count - 1));
        switching = false;
        BindShell(target);
        await terminal.CloseAsync();
    }

    private async Task CreateShellAsync(WorkspaceState target, NpmScriptLaunch? script = null)
    {
        if (target.StartingShell) return;
        var title = script is null ? "Local " + (target.Shells.Count + 1) : "npm run " + script.Name;
        var previousRun = script is null ? null : target.Shells.LastOrDefault(t => t.IsTask && t.Ended && t.Title == title);
        if (target.Shells.Count >= 12 && previousRun is null)
        {
            SetStatus("Close a terminal tab before opening another.");
            return;
        }
        target.StartingShell = true;
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            var (width, height) = ShellDimensions();
            var process = await Task.Run(() => script is null
                ? TerminalSession.Start(target.Git.Root, width, height)
                : TerminalSession.StartCommand(target.Git.Root, script.Executable, script.Arguments, width, height));
            if (closing || !workspaces.Contains(target)) { await process.DisposeAsync(); return; }
            var terminal = new ShellTab(process, title, width, height, script is not null);
            terminal.Output = ObserveTerminalAsync(terminal);
            if (previousRun is not null)
            {
                switching = true;
                target.Shells.Remove(previousRun);
                switching = false;
            }
            target.Shells.Add(terminal);
            target.ActiveShell = target.Shells.Count - 1;
            if (ReferenceEquals(target, active) && dock == "terminal")
            {
                BindShell(target);
                terminal.View?.Focus();
            }
            if (previousRun is not null) await previousRun.CloseAsync();
        }
        catch (Exception ex) { ShowError(ex); }
        finally { target.StartingShell = false; }
    }

    private async Task ObserveTerminalAsync(ShellTab shell)
    {
        await shell.Display.DrainAsync(shell.IsTask);
        if (shell.View is { } view) view.CursorVisible = false;
        if (!closing && ActiveShell() == shell && shell.Display.Error is { } error) SetStatus(error);
    }

    private ShellTab? ActiveShell() => active is { } project && project.ActiveShell >= 0 && project.ActiveShell < project.Shells.Count
        ? project.Shells[project.ActiveShell] : null;

    private void BindShell(WorkspaceState target)
    {
        switching = true;
        TerminalPicker.ItemsSource = target.Shells;
        TerminalPicker.DisplayMemberPath = "Title";
        TerminalPicker.SelectedIndex = target.ActiveShell;
        switching = false;
        ShowTerminalView(ActiveShell());
    }

    private void ShowTerminalView(ShellTab? shell)
    {
        if (shell is null) { DetachTerminalView(); return; }
        var view = shell.View;
        if (view is not null && ReferenceEquals(TerminalHost.Content, view)) return;
        DetachTerminalView();
        if (view is null)
        {
            view = new VirtualTerminal.TerminalControl
            {
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                Padding = new Thickness(4, 0, 4, 0),
                ScreenBackground = ((SolidColorBrush)FindResource("Panel")).Color,
                ScreenForeground = ((SolidColorBrush)FindResource("Text")).Color,
                ScrollbackLines = TerminalDisplaySession.ScrollbackLines,
                CursorVisible = !shell.Ended,
                ClipToBounds = true
            };
            System.Windows.Automation.AutomationProperties.SetName(view, shell.Title + " terminal");
            shell.View = view;
        }
        TerminalHost.Content = view;
        lock (shell.Display.Buffer.SyncRoot)
        {
            view.Session = shell.Display;
            if (shell.Display.Decoder is VirtualTerminal.TerminalDecoder decoder)
                decoder.Options.AllowClipboard = false;
        }
    }

    private void DetachTerminalView()
    {
        if (TerminalHost.Content is not VirtualTerminal.TerminalControl view) return;
        view.Session = null;
        TerminalHost.Content = null;
    }

    private void SelectTerminal(object sender, SelectionChangedEventArgs e)
    {
        if (switching || active is not { } target || TerminalPicker.SelectedIndex < 0) return;
        target.ActiveShell = TerminalPicker.SelectedIndex;
        ShowTerminalView(ActiveShell());
        ActiveShell()?.View?.Focus();
    }

    private (int Width, int Height) ShellDimensions() =>
        (Math.Clamp((int)((TerminalHost.ActualWidth - 8) / 7.3), 24, 370),
         Math.Clamp((int)(TerminalHost.ActualHeight / 15), 6, 90));

    private void StartWatcher(WorkspaceState target)
    {
        if (smokeMode) return;
        try
        {
            var fs = new FileSystemWatcher(target.Git.Root) {
                IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
            };
            FileSystemEventHandler changed = (_, e) =>
            {
                var folders = e.Name?.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) ?? [];
                if (folders.Any(p => p is "node_modules" or "obj" or "bin" or ".next")) return;
                if (folders.FirstOrDefault() == ".git" && folders.Skip(1).FirstOrDefault() is not
                    ("index" or "HEAD" or "FETCH_HEAD" or "packed-refs" or "refs" or "MERGE_HEAD" or "CHERRY_PICK_HEAD" or "REVERT_HEAD")) return;
                if (Interlocked.Exchange(ref watcherRefreshQueued, 1) != 0) return;
                Dispatcher.BeginInvoke(() =>
                {
                    Interlocked.Exchange(ref watcherRefreshQueued, 0);
                    if (ReferenceEquals(active, target)) ScheduleRefresh();
                });
            };
            fs.Changed += changed; fs.Created += changed; fs.Deleted += changed; fs.Renamed += (s, e) => changed(s, e);
            fs.EnableRaisingEvents = true;
            watcher = fs;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    private void StopWatcher()
    {
        watcher?.Dispose();
        watcher = null;
        refreshDebounce.Stop();
    }

    private void ScheduleRefresh()
    {
        if (closing) return;
        refreshDebounce.Stop();
        refreshDebounce.Start();
    }

    private async void OnShortcut(object sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        if (TerminalHost.IsKeyboardFocusWithin && (key != Key.F12 || modifiers != ModifierKeys.Alt)) return;
        if (modifiers == ModifierKeys.Control && ChangesList.IsKeyboardFocusWithin &&
            active is { } changeProject && key is Key.Delete or Key.Z)
        {
            e.Handled = true;
            if (key == Key.Z) await UndoDeletionAsync(changeProject);
            else if (ChangesList.SelectedItem is ChangeRow { File: { } file }) await DeleteWorkingFileAsync(changeProject, file);
            return;
        }
        if (key == Key.F7 && modifiers is ModifierKeys.None or ModifierKeys.Shift) JumpToHunk(modifiers == ModifierKeys.None);
        else if (key == Key.F5 && modifiers == ModifierKeys.None) Refresh(this, e);
        else if (key == Key.F12 && modifiers == ModifierKeys.Alt) await OpenDockAsync("terminal", true);
        else if (key == Key.F1 && modifiers == ModifierKeys.None) await ShowActionPicker(search: true, shortcutsOnly: true);
        else if (key == Key.A && modifiers == (ModifierKeys.Control | ModifierKeys.Shift)) await ShowActionPicker(search: true);
        else if (key == Key.V && modifiers == (ModifierKeys.Control | ModifierKeys.Alt)) await ShowActionPicker(search: false);
        else if (key == Key.A && modifiers == (ModifierKeys.Control | ModifierKeys.Alt)) await RunStageShortcutAsync();
        else if (key == Key.Z && modifiers == (ModifierKeys.Control | ModifierKeys.Alt)) await RunRollbackShortcutAsync();
        else if (key == Key.M && modifiers == (ModifierKeys.Control | ModifierKeys.Alt)) ToggleAmendShortcut();
        else if (key == Key.Enter && modifiers == ModifierKeys.Control && CommitMessage.IsKeyboardFocusWithin) await MakeCommitAsync(false);
        else if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.K) await ShowPushAsync();
        else if (modifiers == (ModifierKeys.Control | ModifierKeys.Alt) && key == Key.K) await MakeCommitAsync(true);
        else if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && key is Key.Left or Key.Right)
            SelectAdjacentFile(key == Key.Right ? 1 : -1);
        else if ((modifiers == ModifierKeys.Control || modifiers == (ModifierKeys.Control | ModifierKeys.Shift)) && key == Key.Tab)
        {
            if (active is { } target && workspaces.Count > 1)
            {
                int next = workspaces.IndexOf(target) + (modifiers == ModifierKeys.Control ? 1 : -1);
                await ActivateAsync(workspaces[(next + workspaces.Count) % workspaces.Count]);
            }
        }
        else if (modifiers == ModifierKeys.Control)
        {
            switch (key)
            {
                case Key.O: OpenRepository(this, e); break;
                case Key.W: if (active is { } target) await CloseTabAsync(target); break;
                case Key.D0: ToggleSidebar("commit"); break;
                case Key.D1: ToggleSidebar("project"); break;
                case Key.D9: await OpenDockAsync("history", true); break;
                case Key.K: if (sidebar != "commit") ToggleSidebar("commit"); CommitMessage.Focus(); break;
                case Key.S: await SaveCurrentAsync(); break;
                case Key.T: Update(this, e); break;
                case Key.D: await FinishEditorAsync(); DiffRows.Focus(); break;
                case Key.F: await OpenDockAsync("history"); HistorySearch.Focus(); break;
                default: return;
            }
        }
        else return;
        e.Handled = true;
    }

    private void SelectAdjacentFile(int direction)
    {
        if (currentCommit is not null && CommitFiles.Items.Count > 0)
        {
            CommitFiles.SelectedIndex = Math.Clamp(CommitFiles.SelectedIndex + direction, 0, CommitFiles.Items.Count - 1);
            CommitFiles.ScrollIntoView(CommitFiles.SelectedItem);
        }
        else if (ChangesList.ItemsSource is IEnumerable<ChangeRow> rows)
        {
            var files = rows.Where(r => r.File is not null).ToArray();
            if (files.Length == 0) return;
            int i = ChangesList.SelectedItem is ChangeRow selected ? Array.IndexOf(files, selected) : -1;
            ChangesList.SelectedItem = files[Math.Clamp(i + direction, 0, files.Length - 1)];
            ChangesList.ScrollIntoView(ChangesList.SelectedItem);
        }
    }

    private void SetStatus(string message)
    {
        StatusLine.Text = message.Replace("\r", " ").Replace("\n", " ");
        StatusLine.ToolTip = message;
    }

    private void ShowError(Exception ex)
    {
        if (smokeMode) Console.Error.WriteLine(ex);
        SetStatus(ex.Message);
    }

    private static CancellationToken Restart(ref CancellationTokenSource? slot)
    {
        Cancel(ref slot);
        slot = new();
        return slot.Token;
    }

    private static void Cancel(ref CancellationTokenSource? slot)
    {
        slot?.Cancel();
        slot?.Dispose();
        slot = null;
    }

    private async void CloseWindow(object? sender, CancelEventArgs e)
    {
        if (closed || smokeMode) return;
        e.Cancel = true;
        if (closing) return;
        closing = true;
        await Dispatcher.Yield(DispatcherPriority.Background);
        if (pendingReleaseStage is not null && operation is not null)
        {
            CancelReleaseHandoff();
            closing = false;
            SetStatus("Finish the Git operation before restarting Branchline.");
            return;
        }
        if (!await FinishEditorAsync())
        {
            if (pendingReleaseStage is not null)
            {
                CancelReleaseHandoff();
                closing = false;
                return;
            }
            if (!ConfirmAction("Close Branchline", "A file could not be saved. Close and discard the unsaved editor text?",
                    "Discard and Close")) { closing = false; return; }
        }
        if (!smokeMode)
        {
            try
            {
                var drafts = saved.Drafts is null ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) :
                    new Dictionary<string, string>(saved.Drafts, StringComparer.OrdinalIgnoreCase);
                foreach (var repo in workspaces) drafts[repo.Git.Root] = repo.Draft;
                new SavedSession(workspaces.Select(w => w.Git.Root).ToArray(), active?.Git.Root, drafts,
                    sidebar is null ? rememberedSidebar : Math.Max(224, SidebarWidth.Width.Value),
                    rememberedDock, IsUnified, FavoritePreferences).Save();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (pendingReleaseStage is not null)
                {
                    CancelReleaseHandoff();
                    closing = false;
                    ReportUpdateFailure(ex.Message);
                    return;
                }
            }
        }
        if (!PrepareReleaseHandoff()) { closing = false; return; }
        StopWatcher();
        Cancel(ref refreshRequest);
        Cancel(ref previewRequest);
        Cancel(ref logRequest);
        Cancel(ref commitRequest);
        operation?.Cancel();
        DetachTerminalView();
        await Task.WhenAll(workspaces.SelectMany(w => w.Shells)
            .Select(async t => { try { await t.CloseAsync(); } catch (Exception) { } }));
        closed = true;
        Close();
    }

    internal async Task RunSmokeAsync(string repo, string report, string? screenshot, bool large)
    {
        using var process = Process.GetCurrentProcess();
        var layoutFailures = new List<string>();
        void CheckLayout(string view, Action verify)
        {
            try { verify(); }
            catch (InvalidOperationException failure) { layoutFailures.Add($"{view}: {failure.Message}"); }
        }

        object Memory()
        {
            process.Refresh();
            return new
            {
                workingSetBytes = process.WorkingSet64,
                privateBytes = process.PrivateMemorySize64,
                managedHeapBytes = GC.GetTotalMemory(forceFullCollection: false)
            };
        }

        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (!WindowAppearance.Apply(this))
            throw new InvalidOperationException("Windows did not accept the dark caption colors.");
        if (!large && screenshot is not null) CaptureSmokeWindow(Path.ChangeExtension(screenshot, ".welcome.png"));
        var emptyMemory = Memory();
        var clock = Stopwatch.StartNew();
        await OpenPathAsync(repo);
        if (active?.Status is not { } status) throw new InvalidOperationException("The repository did not open. " + StatusLine.Text);
        long openMs = clock.ElapsedMilliseconds;
        var repositoryMemory = Memory();
        var file = status.Files.FirstOrDefault(x => !x.IsUntracked) ?? throw new InvalidOperationException("Fixture has no tracked change.");
        clock.Restart();
        await ReadDiffAsync(file, DiffSource.Working, null);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        long diffMs = clock.ElapsedMilliseconds;
        int patchRows = DiffRows.Items.Count;
        if (patchRows < (large ? 5_000 : 1)) throw new InvalidOperationException("The selected file did not display the expected diff.");
        if (!large) VerifyDiffScroll();
        var diffMemory = Memory();
        clock.Restart();
        await OpenDockAsync("history");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        long historyFirstPageMs = clock.ElapsedMilliseconds;
        int historyInitialRows = history.Count;
        if (historyInitialRows < (large ? PageSize : 2)) throw new InvalidOperationException("The fixture commit history did not load.");
        clock.Restart();
        while (large && historyHasMore)
        {
            int before = history.Count;
            await LoadNextHistoryPageAsync();
            if (history.Count == before) throw new InvalidOperationException("History pagination stalled.");
        }
        long historyAllPagesMs = clock.ElapsedMilliseconds;
        if (large && history.Count < 600) throw new InvalidOperationException("The long-history fixture did not paginate.");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var historyMemory = Memory();
        if (screenshot is not null) CaptureSmokeWindow(screenshot);
        CheckLayout("Workbench", VerifyWorkbenchAlignment);
        CheckLayout("Git Log", VerifyHistoryLayout);
        bool editAndUndo = false;
        bool npmScriptRan = false;
        bool terminalDockRestored = false;
        bool popupContrastVerified = false;
        bool gitOperationFeedbackVerified = false;
        object? terminalMemory = null;
        if (!large && active is { } target)
        {
            double previousWidth = Width, previousHeight = Height;
            var originalSidebar = SidebarWidth.Width;
            var available = TopWorkspace.ActualWidth - SideSplitter.Width - EditorColumn.MinWidth;
            SidebarWidth.Width = new GridLength(Math.Min(760, available));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (Math.Abs(SidebarWidth.ActualWidth - Math.Min(760, available)) > 1 ||
                EditorColumn.ActualWidth < EditorColumn.MinWidth - 1)
                throw new InvalidOperationException("The sidebar cannot use the available workspace.");
            SidebarWidth.Width = originalSidebar;
            Width = MinWidth;
            Height = MinHeight;
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
            var svg = Encoding.UTF8.GetBytes("""<svg xmlns="http://www.w3.org/2000/svg" width="12" height="8"><rect width="12" height="8" fill="red"/></svg>""");
            if (await Task.Run(() => PictureView.Decode(png, "pixel.png") == null || PictureView.Decode(svg, "logo.svg") == null ||
                PictureView.Decode("<svg><script/></svg>"u8.ToArray(), "unsafe.svg") != null))
                throw new InvalidOperationException("Image preview failed.");
            ReleaseUpdateButton.Visibility = Visibility.Visible;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (screenshot is not null) CaptureSmokeWindow(Path.ChangeExtension(screenshot, ".compact.png"));
            if (HistoryList.ActualWidth < 175 || ChangesList.ActualHeight < 60 || DiffLeft.ActualWidth < 125 || DiffRight.ActualWidth < 125 ||
                ReleaseUpdateButton.TranslatePoint(new Point(), Workbench).Y >= TerminalButton.TranslatePoint(new Point(), Workbench).Y)
                throw new InvalidOperationException("The compact workbench layout is unusable.");
            CheckLayout("Compact workbench", VerifyWorkbenchAlignment);
            CheckLayout("Compact Git Log", VerifyHistoryLayout);
            ReleaseUpdateButton.Visibility = Visibility.Collapsed;
            Width = previousWidth;
            Height = previousHeight;
            BranchSearch.Text = "sample/next";
            if (BranchList.Items.Count != 1) throw new InvalidOperationException("Branch search did not filter the tree.");
            BranchSearch.Clear();
            await RunGitParitySmokeAsync(target, screenshot is null ? null : Path.Combine(Path.GetDirectoryName(screenshot)!, "branch-comparison.png"));
            if (screenshot is not null)
            {
                ToggleDiffLayout(this, new RoutedEventArgs());
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                CaptureSmokeWindow(Path.ChangeExtension(screenshot, ".unified.png"));
                ToggleDiffLayout(this, new RoutedEventArgs());
                await ShowActionPicker(search: true, screenshot: Path.ChangeExtension(screenshot, ".actions.png"));
                await VerifyProjectTabsAsync(target, screenshot);
            }
            string oversized = Path.Combine(target.Git.Root, "preview-smoke.txt");
            try
            {
                await File.WriteAllTextAsync(oversized, new string('x', FileBuffer.Limit + 20));
                await OpenEditorAsync(oversized);
                if (!Editor.IsReadOnly || Editor.Text.Length is 0 or > FileBuffer.Limit)
                    throw new InvalidOperationException("The read-only large file preview did not open.");
                await FinishEditorAsync();
            }
            finally { File.Delete(oversized); }
            var untracked = status.Files.Single(change => change.IsUntracked);
            string path = Path.Combine(target.Git.Root, untracked.Path);
            await OpenEditorAsync(untracked.Path);
            if (fileBuffer is null) throw new InvalidOperationException("The selected file did not open for editing.");
            if (screenshot is not null)
            {
                ToggleSidebar("project");
                if (ProjectTree.Items.GetItemAt(0) is not ProjectNode root)
                    throw new InvalidOperationException("The Project tree did not create its root.");
                using var projectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (!root.Children.Any(child => child.Name == untracked.Path && !child.IsPlaceholder))
                    await Task.Delay(25, projectTimeout.Token);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (!ProjectPanel.IsVisible || ProjectTree.Items.Count != 1)
                    throw new InvalidOperationException("The Project tree did not share the workbench with the file editor.");
                CheckLayout("Project and editor", VerifyWorkbenchAlignment);
                CaptureSmokeWindow(Path.ChangeExtension(screenshot, ".project-editor.png"));
                ToggleSidebar("commit");
            }
            const string line = "Autosave smoke test.\n";
            Editor.AppendText(line);
            await Task.Delay(TimeSpan.FromMilliseconds(850));
            if (saveTask is not null) await saveTask;
            var edited = await File.ReadAllTextAsync(path);
            if (!edited.EndsWith(line, StringComparison.Ordinal)) throw new InvalidOperationException("The editor did not autosave.");
            bool editorDisappeared = false;
            DependencyPropertyChangedEventHandler trackEditor = (_, change) => editorDisappeared |= change.NewValue is false;
            EditorPanel.IsVisibleChanged += trackEditor;
            try
            {
                Editor.AppendText("Save on switch.\n");
                await OpenEditorAsync("README.md");
                if (editorDisappeared || EditorTitle.Text != "README.md" || Editor.CanUndo)
                    throw new InvalidOperationException("Switching files hid the editor or carried over its undo history.");
                await OpenEditorAsync(untracked.Path);
                edited = await File.ReadAllTextAsync(path);
                if (!edited.EndsWith("Save on switch.\n", StringComparison.Ordinal))
                    throw new InvalidOperationException("Switching files lost unsaved edits.");
            }
            finally { EditorPanel.IsVisibleChanged -= trackEditor; }
            await DeleteWorkingFileAsync(target, untracked);
            if (File.Exists(path)) throw new InvalidOperationException("Deleting an untracked file did not remove it.");
            await UndoDeletionAsync(target);
            if (await File.ReadAllTextAsync(path) != edited) throw new InvalidOperationException("Undo did not restore the file contents.");
            var scripts = await ProjectActions.FindScriptsAsync(target.Git.Root);
            if (!scripts.Contains("format")) throw new InvalidOperationException("The npm script was not discovered.");
            editAndUndo = true;
            await RunScriptAsync(target, "format");
            if (ActiveShell() is not { IsTask: true } shell)
                throw new InvalidOperationException("The npm script did not open a shell. " + StatusLine.Text);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (!npmScriptRan)
            {
                var output = shell.Display.ReadScreen();
                npmScriptRan = output.Split('\n').Any(line => line.Trim() == "branchline-format-smoke")
                    && output.Contains("npm exited with code 0.", StringComparison.Ordinal);
                if (npmScriptRan) break;
                if (shell.Ended || timeout.IsCancellationRequested)
                    throw new InvalidOperationException("The terminal did not finish the npm script. " + output);
                await Task.Delay(150);
            }
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            double dockHeight = DockHeight.ActualHeight;
            HideBottomDock();
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            await OpenDockAsync("terminal", initializeShell: false);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            terminalDockRestored = Math.Abs(DockHeight.ActualHeight - dockHeight) <= 1
                && shell.View is { IsVisible: true } view && ReferenceEquals(TerminalHost.Content, view)
                && view.GetVisibleScreenText().Contains("npm exited with code 0.", StringComparison.Ordinal);
            if (!terminalDockRestored)
                throw new InvalidOperationException("The terminal did not preserve its view and dock height.");
            CheckLayout("Terminal", VerifyWorkbenchAlignment);
            terminalMemory = Memory();
            if (screenshot is not null)
                CaptureSmokeWindow(Path.ChangeExtension(screenshot, ".terminal.png"));
            await VerifyPopupAppearanceAsync(screenshot);
            popupContrastVerified = true;
            await VerifyGitOperationFeedbackAsync(target);
            gitOperationFeedbackVerified = true;
        }
        if (layoutFailures.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, layoutFailures));
        await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new
        {
            scenario = large ? "large" : "small",
            repositoryOpenMs = openMs, diffMs, historyFirstPageMs, historyAllPagesMs, historyInitialRows,
            historyRows = history.Count, changedFiles = status.Files.Count, diffRows = patchRows,
            editDeleteUndoAndNpmDiscovery = editAndUndo, npmScriptRan, terminalDockRestored, popupContrastVerified,
            gitOperationFeedbackVerified,
            memory = new { empty = emptyMemory, repository = repositoryMemory, diff = diffMemory, history = historyMemory, terminal = terminalMemory },
            architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString()
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private void VerifyWorkbenchAlignment()
    {
        Point Position(FrameworkElement element) => element.TranslatePoint(new Point(), this);
        double Center(FrameworkElement element) => Position(element).Y + element.ActualHeight / 2;
        if (new[] { BranchButton, FetchButton, UpdateButton, PushButton }.Any(button =>
            Math.Abs(Center(button) - Center(BranchButton)) > 1 || Position(button).X + button.ActualWidth > ActualWidth))
            throw new InvalidOperationException("The toolbar buttons are not centered within the window.");
        if (CommitPanel.IsVisible && (Math.Abs(Position(CommitHeading).X - Position(CommitMessage).X) > 1 ||
            (DiffPanel.IsVisible && Math.Abs(Center(CommitHeading) - Center(DiffTitle)) > 1)))
            throw new InvalidOperationException("The Commit form and panel headers do not share their alignment.");
        if (ProjectPanel.IsVisible && EditorPanel.IsVisible && Math.Abs(Center(ProjectHeading) - Center(EditorTitle)) > 1)
            throw new InvalidOperationException("The Project and editor headers do not share a baseline.");
        if (DiffPanel.IsVisible && !IsUnified && (Math.Abs(Position(DiffTitle).X - Position(BeforeLabel).X) > 1 ||
            Math.Abs(Center(BeforeLabel) - Center(AfterLabel)) > 1))
            throw new InvalidOperationException("The diff columns do not share their alignment.");
        if (TerminalPanel.IsVisible && Math.Abs(Center(TerminalHeading) - Center(TerminalPicker)) > 1)
            throw new InvalidOperationException("The Terminal heading and session controls are not centered.");
    }

    private async Task VerifyProjectTabsAsync(WorkspaceState target, string screenshot)
    {
        var secondary = Path.Combine(Path.GetDirectoryName(target.Git.Root)!, "Release operations dashboard");
        await OpenPathAsync(secondary);
        if (active is not { } other || ReferenceEquals(target, other) || ProjectTabs.Children.Count != 2)
            throw new InvalidOperationException("The second project did not open in a tab.");

        var firstTab = ProjectTabs.Children[0];
        var secondTab = ProjectTabs.Children[1];
        await ActivateAsync(target);
        await ActivateAsync(other);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (!ReferenceEquals(firstTab, ProjectTabs.Children[0]) || !ReferenceEquals(secondTab, ProjectTabs.Children[1]))
            throw new InvalidOperationException("Switching projects rebuilt the tab bar.");
        CaptureSmokeWindow(Path.ChangeExtension(screenshot, ".projects.png"));
        await CloseTabAsync(other);
        if (!ReferenceEquals(active, target))
            throw new InvalidOperationException("Closing a tab did not restore the previous project.");
    }

    private void CaptureSmokeWindow(string fileName) => CaptureSmokeSurface(this, fileName);

    private static void CaptureSmokeSurface(FrameworkElement element, string fileName)
    {
        var dpi = VisualTreeHelper.GetDpi(element);
        var image = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth * dpi.DpiScaleX), (int)Math.Ceiling(element.ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        image.Render(element);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(fileName);
        png.Save(stream);
    }
}
