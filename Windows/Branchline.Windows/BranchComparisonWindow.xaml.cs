using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.IO;
using Branchline.Core;

namespace Branchline.Windows;

public partial class BranchComparisonWindow : Window
{
    public static readonly DependencyProperty PaneWidthProperty = DependencyProperty.Register(
        nameof(PaneWidth), typeof(double), typeof(BranchComparisonWindow), new PropertyMetadata(0d));
    public static readonly DependencyProperty UnifiedProperty = DependencyProperty.Register(
        nameof(Unified), typeof(bool), typeof(BranchComparisonWindow), new PropertyMetadata(false));
    public static readonly DependencyProperty DiffPathProperty = DependencyProperty.Register(
        nameof(DiffPath), typeof(string), typeof(BranchComparisonWindow), new PropertyMetadata(""));
    public static readonly DependencyProperty BeforeOffsetProperty = DependencyProperty.Register(
        nameof(BeforeOffset), typeof(double), typeof(BranchComparisonWindow), new PropertyMetadata(0d));
    public static readonly DependencyProperty AfterOffsetProperty = DependencyProperty.Register(
        nameof(AfterOffset), typeof(double), typeof(BranchComparisonWindow), new PropertyMetadata(0d));

    public double PaneWidth { get => (double)GetValue(PaneWidthProperty); set => SetValue(PaneWidthProperty, value); }
    public bool Unified { get => (bool)GetValue(UnifiedProperty); set => SetValue(UnifiedProperty, value); }
    public string DiffPath { get => (string)GetValue(DiffPathProperty); set => SetValue(DiffPathProperty, value); }
    public double BeforeOffset { get => (double)GetValue(BeforeOffsetProperty); set => SetValue(BeforeOffsetProperty, value); }
    public double AfterOffset { get => (double)GetValue(AfterOffsetProperty); set => SetValue(AfterOffsetProperty, value); }

    private readonly GitRepository git;
    private readonly BranchComparison comparison;
    private CancellationTokenSource? activeRead;
    private Task? pendingRead;
    private IReadOnlyList<PatchRow> rows = [];
    private string? patch;
    private int hunkCursor = -1;
    private double beforeWidth, afterWidth;

    internal BranchComparisonWindow(GitRepository git, BranchComparison comparison, bool unified)
    {
        this.git = git;
        this.comparison = comparison;
        InitializeComponent();
        SourceInitialized += (_, _) => WindowAppearance.Apply(this);
        Unified = unified;
        ApplyLayout();
        CurrentRef.SizeChanged += (_, _) => UpdateWidths();
        ColumnSplitter.SizeChanged += (_, _) => UpdateWidths();
        FileCount.Text = comparison.Files.Count == 1 ? "1 changed file" : $"{comparison.Files.Count} changed files";
        Files.ItemsSource = comparison.Files.Select(file => new ComparisonFile(file, file.Index.ToString(),
            file.Path, file.OriginalPath is { } original ? $"{original} → {file.Path}" : file.Path,
            (Brush)FindResource(file.Index == 'D' ? "Red" : file.Index == 'A' ? "Green" : "Blue"))).ToArray();
        Closed += (_, _) => CancelRead();
        Loaded += (_, _) =>
        {
            if (Files.Items.Count > 0) { Files.SelectedIndex = 0; Files.Focus(); }
            else ShowNotice("The branches have identical file contents.");
        };
    }

    private void ComparisonFileSelected(object sender, SelectionChangedEventArgs e)
    {
        if (Files.SelectedItem is ComparisonFile file) pendingRead = LoadComparisonFileAsync(file);
    }

    private async Task LoadComparisonFileAsync(ComparisonFile file)
    {
        CancelRead();
        activeRead = new CancellationTokenSource();
        var token = activeRead.Token;
        try
        {
            if (PictureView.Supports(file.File.Path))
            {
                var left = await PictureView.LoadAsync(git, file.File.OriginalPath ?? file.File.Path, comparison.Head, token);
                var right = await PictureView.LoadAsync(git, file.File.Path, comparison.Target, token);
                token.ThrowIfCancellationRequested();
                patch = null;
                SetRows([]);
                DiffPath = file.File.Path;
                FileNameLabel.Text = file.Display;
                FileNameLabel.ToolTip = file.Hint;
                Pictures.Show(left, right, comparison.CurrentName, comparison.TargetName);
                return;
            }
            Pictures.Clear();
            var value = await git.ComparisonDiffAsync(comparison, file.File, token);
            var unified = Unified;
            var parsed = await Task.Run(() => PatchDisplay.Parse(value, unified), token);
            if (token.IsCancellationRequested) return;
            patch = value;
            DiffPath = file.File.Path;
            FileNameLabel.Text = file.Display;
            FileNameLabel.ToolTip = file.Hint;
            SetRows(unified == Unified ? parsed : PatchDisplay.Parse(value, Unified));
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (token.IsCancellationRequested) return;
            patch = null;
            SetRows([]);
            ShowNotice(exception.Message);
        }
    }

    internal async Task RunSmokeAsync(string? screenshot)
    {
        Show();
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (Files.Items.Count < 2 || pendingRead is not { } initial)
                throw new InvalidOperationException("The branch comparison did not display changed files.");
            await initial.WaitAsync(TimeSpan.FromSeconds(15));
            Files.SelectedIndex = 1;
            if (pendingRead is not { } alternative)
                throw new InvalidOperationException("The branch comparison did not load the next file.");
            await alternative.WaitAsync(TimeSpan.FromSeconds(15));
            if (string.IsNullOrEmpty(DiffPath) || rows.Count < 2)
                throw new InvalidOperationException("The files in the branch comparison did not show a text diff.");

            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            CheckComparisonLayout();
            if (screenshot is not null) CaptureComparison(screenshot);
            var previousWidth = PaneWidth;
            Width = MinWidth;
            Height = MinHeight;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (PaneWidth <= 0 || Math.Abs(PaneWidth - previousWidth) < 1)
                throw new InvalidOperationException("The comparison panes did not resize with the window.");
            CheckComparisonLayout();
            if (screenshot is not null) CaptureComparison(Path.ChangeExtension(screenshot, ".compact.png"));

            ToggleComparisonLayout(this, new RoutedEventArgs());
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (!Unified || rows.Count < 2 || HeaderGutter.ActualWidth != 0 || PaneWidth != 0)
                throw new InvalidOperationException("The branch diff did not switch to unified view.");
            CheckComparisonLayout();
            if (screenshot is not null) CaptureComparison(Path.ChangeExtension(screenshot, ".unified.png"));

            ToggleComparisonLayout(this, new RoutedEventArgs());
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (Unified || rows.Count < 2 || PaneWidth <= 0)
                throw new InvalidOperationException("The branch diff did not restore its split view.");
        }
        finally { Close(); }
    }

    private void CheckComparisonLayout()
    {
        var countCenter = FileCount.TranslatePoint(new Point(0, FileCount.ActualHeight / 2), this);
        var nameCenter = FileNameLabel.TranslatePoint(new Point(0, FileNameLabel.ActualHeight / 2), this);
        var nameRight = FileNameLabel.TranslatePoint(new Point(FileNameLabel.ActualWidth, 0), this).X;
        var actionsLeft = ((FrameworkElement)LayoutMode.Parent).TranslatePoint(new Point(), this).X;
        if (Math.Abs(countCenter.Y - nameCenter.Y) > 1 || FileNameLabel.ActualWidth < 40 || nameRight > actionsLeft + 1)
            throw new InvalidOperationException("The comparison headers did not align or fit within their panes.");
    }

    private void CaptureComparison(string path)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(this);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path);
        png.Save(output);
    }

    private void CancelRead()
    {
        activeRead?.Cancel();
        activeRead?.Dispose();
        activeRead = null;
    }

    private void SetRows(IReadOnlyList<PatchRow> value)
    {
        rows = value;
        hunkCursor = -1;
        PatchRows.ItemsSource = value;
        ScrollBefore.Value = ScrollAfter.Value = 0;
        beforeWidth = afterWidth = 0;
        foreach (var row in rows)
        {
            if (row.Before is { } before) beforeWidth = Math.Max(beforeWidth, TextWidth(before.Text));
            if (row.After is { } after) afterWidth = Math.Max(afterWidth, TextWidth(after.Text));
        }
        UpdateWidths();
        if (value.Count > 0) PatchRows.ScrollIntoView(value[0]);
        CopyComparison.Visibility = string.IsNullOrEmpty(patch) ? Visibility.Collapsed : Visibility.Visible;
        if (value.Count == 0) ShowNotice("No text changes for this file.");
        else DiffNotice.Visibility = Visibility.Collapsed;
    }

    private static double TextWidth(string value)
    {
        var text = value.AsSpan(0, Math.Min(value.Length, 4096));
        return (text.Length + text.Count('\t') * 3) * 7.3 + 62;
    }

    private void ShowNotice(string message)
    {
        DiffNotice.Text = message;
        DiffNotice.Visibility = Visibility.Visible;
    }

    private void ApplyLayout()
    {
        CurrentRef.Text = comparison.CurrentName;
        TargetRef.Text = Unified ? $"{comparison.CurrentName}  →  {comparison.TargetName}" : comparison.TargetName;
        CurrentRef.Visibility = ColumnSplitter.Visibility = Unified ? Visibility.Collapsed : Visibility.Visible;
        LeftHeader.Width = Unified ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        HeaderGutter.Width = new GridLength(Unified ? 0 : 4);
        RightHeader.Width = new GridLength(1, GridUnitType.Star);
        LayoutMode.Content = Unified ? "Side by Side" : "Unified";
        if (patch is not null) SetRows(PatchDisplay.Parse(patch, Unified));
    }

    private void UpdateWidths()
    {
        PaneWidth = Unified ? 0 : LeftHeader.ActualWidth;
        BeforeBarWidth.Width = new GridLength(PaneWidth);
        var after = Math.Max(0, PatchRows.ActualWidth - PaneWidth - 14);
        ScrollBefore.Maximum = Unified ? 0 : Math.Max(0, beforeWidth - PaneWidth);
        ScrollAfter.Maximum = Math.Max(0, afterWidth - after);
        ScrollBefore.ViewportSize = PaneWidth;
        ScrollAfter.ViewportSize = after;
        ScrollBefore.Visibility = ScrollBefore.Maximum > 0 ? Visibility.Visible : Visibility.Hidden;
        ScrollAfter.Visibility = ScrollAfter.Maximum > 0 ? Visibility.Visible : Visibility.Hidden;
        HorizontalBars.Visibility = ScrollBefore.Maximum + ScrollAfter.Maximum > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ResizeComparison(object sender, SizeChangedEventArgs e) => UpdateWidths();
    private void ScrollOldComparison(object sender, RoutedPropertyChangedEventArgs<double> e) => BeforeOffset = e.NewValue;
    private void ScrollNewComparison(object sender, RoutedPropertyChangedEventArgs<double> e) => AfterOffset = e.NewValue;

    private void ResetComparisonSplit(object sender, MouseButtonEventArgs e)
    {
        LeftHeader.Width = RightHeader.Width = new GridLength(1, GridUnitType.Star);
        UpdateWidths();
    }

    private void ToggleComparisonLayout(object sender, RoutedEventArgs e)
    {
        Unified = !Unified;
        ApplyLayout();
        UpdateWidths();
    }

    private void CopyComparisonPatch(object sender, RoutedEventArgs e)
    {
        if (patch is { Length: > 0 }) Clipboard.SetText(patch);
    }

    private void PreviousComparisonChange(object sender, RoutedEventArgs e) => JumpToChange(false);
    private void NextComparisonChange(object sender, RoutedEventArgs e) => JumpToChange(true);

    private void JumpToChange(bool next)
    {
        var hunks = Enumerable.Range(0, rows.Count).Where(index => rows[index].IsHunk).ToArray();
        if (hunks.Length == 0) return;
        hunkCursor = hunkCursor < 0 ? (next ? 0 : hunks.Length - 1) : (hunkCursor + (next ? 1 : -1) + hunks.Length) % hunks.Length;
        PatchRows.ScrollIntoView(rows[hunks[hunkCursor]]);
    }

    private void OnComparisonKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        else if (e.Key == Key.F7 && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift)
        {
            e.Handled = true;
            JumpToChange(Keyboard.Modifiers == ModifierKeys.None);
        }
    }

    private sealed record ComparisonFile(FileChange File, string Status, string Display, string Hint, Brush Color)
    {
        public string Type => FileKinds.Badge(File.Path);
    }
}
