using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using Branchline.Core;

namespace Branchline.Windows;

public sealed record ChangeRow(FileChange? File, string Title, string Detail, string Type,
    Brush Tone, Thickness Indent, bool? Included, bool CanInclude, string Hint, string? Group = null)
{
    public Visibility DeletedMark => File is not null && (Group == "Staged" ? File.Index == 'D' :
        File.Worktree == 'D' || File.Index == 'D' && File.Worktree == '.') ? Visibility.Visible : Visibility.Collapsed;
}

public sealed record BranchRow(string Title, GitRef? Reference, string? Revision, bool IsFavorite = false)
{
    public string Group => Reference?.Kind switch { GitRefKind.Local => "Local", GitRefKind.Remote => "Remote", GitRefKind.Tag => "Tags", _ => "" };
    public string AheadLabel => Reference is { Ahead: > 0 } branch ? $"↗{branch.Ahead}" : "";
    public string BehindLabel => Reference is { Behind: > 0 } branch ? $"↙{branch.Behind}" : "";
}

public sealed record HistoryRow(CommitEntry Commit, int Lane, int PreviousLength, int NextLength,
    (int From, int To, int Color)[] Edges, CommitDirection Direction = CommitDirection.Shared)
{
    public const int VisibleLanes = 8;
    public GridLength GraphWidth => new(82);
    public string Subject => Commit.Subject;
    public string Author => Commit.Author;
    public string Refs => Commit.Refs;
    public string Date => Commit.Date.ToLocalTime().ToString("MMM d, HH:mm", CultureInfo.CurrentCulture);
    public string Description => Direction switch
    {
        CommitDirection.Outgoing => $"Outgoing commit · {Subject}",
        CommitDirection.Incoming => $"Incoming commit · {Subject}",
        _ => Subject
    };
}

internal sealed class HistoryGraphLayout(IReadOnlyDictionary<string, CommitDirection>? directions = null)
{
    private readonly List<string> active = [];

    internal HistoryRow Add(CommitEntry commit)
    {
        int position = active.IndexOf(commit.Hash);
        var previous = active.ToArray();
        if (position < 0)
        {
            position = active.Count;
            active.Add(commit.Hash);
        }

        active.RemoveAt(position);
        foreach (var parent in commit.Parents.Reverse())
            if (!active.Contains(parent))
                active.Insert(position, parent);

        // The viewport can only draw eight lanes. Keep a little headroom for incoming merges.
        int maxLanes = HistoryRow.VisibleLanes * 2;
        if (active.Count > maxLanes) active.RemoveRange(maxLanes, active.Count - maxLanes);
        var edges = new List<(int, int, int)>();
        for (int i = 0; i < previous.Length; i++)
        {
            if (i == position) continue;
            int next = active.IndexOf(previous[i]);
            if (next >= 0) edges.Add((i, next, i));
        }
        foreach (var parent in commit.Parents)
        {
            int next = active.IndexOf(parent);
            if (next >= 0) edges.Add((position, next, next));
        }

        return new HistoryRow(commit, position, previous.Length, active.Count, edges.ToArray(),
            directions?.GetValueOrDefault(commit.Hash) ?? CommitDirection.Shared);
    }
}

public sealed class CommitGraph : FrameworkElement
{
    private static readonly Brush[] Colors = new[] { "#5CC66A", "#72B3FA", "#C392F0", "#F2B35E", "#EA7D92", "#57C6B4" }
        .Select(hex => new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex))).Select(Freeze).ToArray();
    private static readonly Brush Outgoing = Freeze(new SolidColorBrush(Color.FromRgb(92, 220, 159)));
    private static readonly Brush Incoming = Freeze(new SolidColorBrush(Color.FromRgb(148, 193, 255)));

    public static readonly DependencyProperty RowProperty = DependencyProperty.Register(
        nameof(Row), typeof(HistoryRow), typeof(CommitGraph), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public HistoryRow? Row { get => (HistoryRow?)GetValue(RowProperty); set => SetValue(RowProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        if (Row is not { } row) return;
        static double X(int lane) => Math.Min(lane, HistoryRow.VisibleLanes - 1) * 9 + 6;
        double middle = RenderSize.Height / 2;
        var brush = row.Direction switch { CommitDirection.Outgoing => Outgoing, CommitDirection.Incoming => Incoming, _ => Colors[row.Lane % Colors.Length] };
        foreach (var (from, to, color) in row.Edges)
        {
            if (from >= HistoryRow.VisibleLanes && to >= HistoryRow.VisibleLanes) continue;
            var pen = new Pen(from == row.Lane && row.Direction != CommitDirection.Shared ? brush : Colors[color % Colors.Length], 1.35);
            if (from != row.Lane) dc.DrawLine(pen, new Point(X(from), 0), new Point(X(to), RenderSize.Height));
            else dc.DrawLine(pen, new Point(X(from), middle), new Point(X(to), RenderSize.Height));
        }
        if (row.Lane < row.PreviousLength) dc.DrawLine(new Pen(brush, 1.35), new Point(X(row.Lane), 0), new Point(X(row.Lane), middle));
        var center = new Point(X(row.Lane), middle);
        if (row.Direction == CommitDirection.Shared) dc.DrawEllipse(brush, null, center, 3.25, 3.25);
        else dc.DrawEllipse(brush, new Pen(brush, 1.25), center, 3.55, 3.55);
    }

    private static Brush Freeze(SolidColorBrush brush) { brush.Freeze(); return brush; }
}

public enum PatchKind { Context, Added, Removed, Hunk, Meta }
public sealed record PatchCell(int? Number, string Text, PatchKind Kind);
public sealed record PatchRow(PatchCell? Before, PatchCell? After, bool IsHunk = false);

public static partial class PatchDisplay
{
    [GeneratedRegex(@"^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@")]
    private static partial Regex HunkStart();

    public static IReadOnlyList<PatchRow> Parse(string patch, bool unified)
    {
        var result = new List<PatchRow>();
        var removed = new List<PatchCell>();
        var added = new List<PatchCell>();
        int oldLine = 0, newLine = 0;
        bool inHunk = false;

        void Flush()
        {
            for (int i = 0; i < Math.Max(removed.Count, added.Count); i++)
                result.Add(new(i < removed.Count ? removed[i] : null, i < added.Count ? added[i] : null));
            removed.Clear();
            added.Clear();
        }

        foreach (var range in patch.AsSpan().Split('\n'))
        {
            if (result.Count + Math.Max(removed.Count, added.Count) >= 24_000)
            {
                Flush();
                result.Add(new(null, new(null, "Diff preview limited to 24,000 rows.", PatchKind.Meta)));
                break;
            }
            var line = patch.AsSpan()[range];
            if (line.Length == 0) continue;
            var text = line.TrimEnd('\r').ToString();
            if (text.StartsWith("diff --git ", StringComparison.Ordinal)) { Flush(); inHunk = false; continue; }
            var match = HunkStart().Match(text);
            if (match.Success)
            {
                Flush();
                inHunk = true;
                oldLine = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                newLine = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                var hunk = new PatchCell(null, text, PatchKind.Hunk);
                result.Add(new(unified ? null : hunk, hunk, true));
                continue;
            }

            if (!inHunk)
            {
                if (text.StartsWith("Binary files ", StringComparison.Ordinal) || text.StartsWith("rename ", StringComparison.Ordinal)
                    || text.StartsWith("old mode ", StringComparison.Ordinal) || text.StartsWith("new mode ", StringComparison.Ordinal)
                    || text.Contains("truncated", StringComparison.OrdinalIgnoreCase))
                    result.Add(new(null, new(null, text, PatchKind.Meta)));
                continue;
            }

            var content = text.Length > 0 ? text[1..] : "";
            switch (line[0])
            {
                case '-':
                    var deletion = new PatchCell(oldLine++, content, PatchKind.Removed);
                    if (unified) result.Add(new(null, deletion));
                    else removed.Add(deletion);
                    break;
                case '+':
                    var insertion = new PatchCell(newLine++, content, PatchKind.Added);
                    if (unified) result.Add(new(null, insertion));
                    else added.Add(insertion);
                    break;
                case ' ':
                    Flush();
                    var left = new PatchCell(oldLine++, content, PatchKind.Context);
                    var right = new PatchCell(newLine++, content, PatchKind.Context);
                    result.Add(new(unified ? null : left, right));
                    break;
                case '\\':
                    Flush();
                    result.Add(new(null, new(null, text, PatchKind.Meta)));
                    break;
            }
        }
        Flush();
        return result;
    }
}

public sealed class DiffLine : FrameworkElement
{
    public static readonly DependencyProperty RowProperty = DependencyProperty.Register(nameof(Row), typeof(PatchRow),
        typeof(DiffLine), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty SplitWidthProperty = DependencyProperty.Register(nameof(SplitWidth), typeof(double),
        typeof(DiffLine), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty UnifiedProperty = DependencyProperty.Register(nameof(Unified), typeof(bool),
        typeof(DiffLine), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty FileNameProperty = DependencyProperty.Register(nameof(FileName), typeof(string),
        typeof(DiffLine), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnFileNameChanged));
    public static readonly DependencyProperty BeforeOffsetProperty = DependencyProperty.Register(nameof(BeforeOffset), typeof(double),
        typeof(DiffLine), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty AfterOffsetProperty = DependencyProperty.Register(nameof(AfterOffset), typeof(double),
        typeof(DiffLine), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    public PatchRow? Row { get => (PatchRow?)GetValue(RowProperty); set => SetValue(RowProperty, value); }
    public double SplitWidth { get => (double)GetValue(SplitWidthProperty); set => SetValue(SplitWidthProperty, value); }
    public bool Unified { get => (bool)GetValue(UnifiedProperty); set => SetValue(UnifiedProperty, value); }
    public string? FileName { get => (string?)GetValue(FileNameProperty); set => SetValue(FileNameProperty, value); }
    public double BeforeOffset { get => (double)GetValue(BeforeOffsetProperty); set => SetValue(BeforeOffsetProperty, value); }
    public double AfterOffset { get => (double)GetValue(AfterOffsetProperty); set => SetValue(AfterOffsetProperty, value); }

    private static readonly Typeface Typeface = new("Cascadia Mono, Consolas");
    private static readonly Brush[] Ink = [
        FrozenBrush(0xcf, 0x8e, 0x6d), FrozenBrush(0x84, 0xc3, 0x8b), FrozenBrush(0x56, 0xc4, 0xcf),
        FrozenBrush(0x9f, 0xa2, 0xa8), FrozenBrush(0x9c, 0x9c, 0xff), FrozenBrush(0xca, 0x93, 0xc3),
        FrozenBrush(0xd5, 0xb7, 0x78)
    ];
    private CellDrawing? beforeDrawing, afterDrawing;
    private DiffLanguage language;

    private static void OnFileNameChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        var line = (DiffLine)target;
        var next = DiffHighlight.ForFile((string?)args.NewValue);
        if (next == line.language) return;
        line.language = next;
        line.beforeDrawing = line.afterDrawing = null;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (Row is not { } row || ActualWidth < 1) return;
        double split = Unified ? 0 : Math.Clamp(SplitWidth, 0, ActualWidth);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (!Unified) DrawCell(dc, row.Before, 0, split, BeforeOffset, dpi, ref beforeDrawing);
        DrawCell(dc, row.After, split, ActualWidth - split, AfterOffset, dpi, ref afterDrawing);
        if (!Unified) dc.DrawRectangle((Brush)FindResource("Stroke"), null, new Rect(split, 0, 1, ActualHeight));
    }

    private void DrawCell(DrawingContext dc, PatchCell? cell, double x, double width, double offset, double dpi, ref CellDrawing? drawing)
    {
        if (cell is null || width < 1) return;
        var bounds = new Rect(x, 0, width, ActualHeight);
        dc.PushClip(new RectangleGeometry(bounds));
        string? fill = cell.Kind switch { PatchKind.Added => "Add", PatchKind.Removed => "Remove", PatchKind.Hunk => "Hunk", _ => null };
        if (fill is not null) dc.DrawRectangle((Brush)FindResource(fill), null, bounds);
        if (drawing is null || !ReferenceEquals(drawing.Cell, cell) || drawing.Dpi != dpi)
            drawing = FormatCell(cell, dpi);

        DrawText(dc, drawing.Number, x + 7);
        DrawText(dc, drawing.Marker, x + 43);
        double gutter = cell.Number is null ? 8 : 56;
        if (drawing.Content is { } content && width > gutter)
        {
            dc.PushClip(new RectangleGeometry(new Rect(x + gutter, 0, width - gutter, ActualHeight)));
            double shift = cell.Number is not null && double.IsFinite(offset) ? Math.Max(0, offset) : 0;
            DrawText(dc, content, x + gutter - shift);
            dc.Pop();
        }
        dc.Pop();
    }

    private CellDrawing FormatCell(PatchCell cell, double dpi)
    {
        FormattedText? number = cell.Number is int n
            ? Format(n.ToString(CultureInfo.InvariantCulture).PadLeft(4), "Muted", dpi)
            : null;
        FormattedText? marker = cell.Kind switch
        {
            PatchKind.Added => Format("+", "Green", dpi),
            PatchKind.Removed => Format("−", "Red", dpi),
            _ => null
        };
        var text = cell.Text;
        if (text.Length > 4096) text = text[..4096] + "…";
        text = text.Replace("\t", "    ", StringComparison.Ordinal);
        FormattedText? content = text.Length == 0 ? null : Format(text, cell.Number is null ? "Muted" : "Text", dpi);
        if (content is not null && cell.Number.HasValue && language != DiffLanguage.Plain &&
            text.Length <= DiffHighlight.MaxLineLength)
        {
            // Only realized rows tokenize their code, and colors are reused during horizontal scrolling.
            Span<CodeRange> ranges = stackalloc CodeRange[DiffHighlight.MaxTokens];
            int count = DiffHighlight.Tokenize(text, language, ranges);
            foreach (var range in ranges[..count])
                content.SetForegroundBrush(Ink[(int)range.Ink], range.Start, range.Length);
        }
        return new(cell, dpi, content, number, marker);
    }

    private FormattedText Format(string text, string brush, double dpi) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface, 12, (Brush)FindResource(brush), dpi);

    private void DrawText(DrawingContext dc, FormattedText? text, double x)
    {
        if (text is not null) dc.DrawText(text, new Point(x, Math.Max(0, (ActualHeight - text.Height) / 2)));
    }

    private static SolidColorBrush FrozenBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    private sealed record CellDrawing(PatchCell Cell, double Dpi, FormattedText? Content, FormattedText? Number, FormattedText? Marker);
}
