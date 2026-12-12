using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.Json;
using Branchline.Core;

namespace Branchline.Windows;

internal sealed class WorkspaceState(GitRepository repository)
{
    internal Stack<List<DeletedProjectFile>> Deletions { get; } = new();
    internal GitRepository Git { get; } = repository;
    internal RepositoryStatus? Status { get; set; }
    internal string Draft { get; set; } = "";
    internal bool IndexMode { get; set; }
    internal bool Amend { get; set; }
    internal HashSet<string> Included { get; } = new(StringComparer.Ordinal);
    internal string? SelectedPath { get; set; }
    internal PreviewSnapshot? Preview { get; set; }
    internal string? Revision { get; set; }
    internal string Search { get; set; } = "";
    internal string? HistoryAuthor { get; set; }
    internal string? HistoryPath { get; set; }
    internal HashSet<string> FavoriteRefs { get; } = new(StringComparer.Ordinal);
    internal bool StartingShell { get; set; }
    internal ObservableCollection<ShellTab> Shells { get; } = [];
    internal int ActiveShell { get; set; }
}

internal sealed record PreviewSnapshot(FileChange File, DiffSource Source, string Patch, bool Unified,
    IReadOnlyList<PatchRow> Rows);

internal sealed class ShellTab(TerminalSession session, string title, int columns, int rows, bool isTask)
{
    internal TerminalSession Session { get; } = session;
    internal TerminalDisplaySession Display { get; } = new(session, title, columns, rows);
    internal VirtualTerminal.TerminalControl? View { get; set; }
    public string Title { get; } = title;
    internal bool IsTask { get; } = isTask;
    internal bool Ended => Display.Ended;
    internal Task Output { get; set; } = Task.CompletedTask;
    private Task? closeTask;

    internal Task CloseAsync() => closeTask ??= CloseCoreAsync();

    private async Task CloseCoreAsync()
    {
        if (View is { } view)
        {
            view.Session = null;
            view.Dispose();
            View = null;
        }
        try { await Session.DisposeAsync(); }
        finally
        {
            try { await Output; }
            finally { Display.Dispose(); }
        }
    }
}

internal sealed record SavedSession(string[] Roots, string? Active, Dictionary<string, string> Drafts,
    double SidebarWidth, double DockHeight, bool Unified, Dictionary<string, string[]>? Favorites = null)
{
    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Branchline");
    private static readonly string FileName = Path.Combine(Folder, "workspace.json");
    internal static string DataDirectory => Folder;

    internal static SavedSession Load()
    {
        try
        {
            if (File.Exists(FileName) && new FileInfo(FileName).Length < 1_048_576)
                return JsonSerializer.Deserialize<SavedSession>(File.ReadAllText(FileName)) ?? Empty();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return Empty();
    }

    internal static SavedSession Empty() => new([], null, new(StringComparer.OrdinalIgnoreCase), 285, 290, false);

    internal void Save()
    {
        Directory.CreateDirectory(Folder);
        var temporary = FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this));
            File.Move(temporary, FileName, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}

public sealed class ProjectNode(string path, bool directory, bool placeholder = false)
{
    public string Path { get; } = path;
    public string Name { get; } = placeholder ? "…" : System.IO.Path.GetFileName(path.TrimEnd(System.IO.Path.DirectorySeparatorChar));
    public bool IsDirectory { get; } = directory;
    public bool IsPlaceholder { get; } = placeholder;
    public string Icon => IsDirectory ? "▱" : FileKinds.Badge(Path);
    public ObservableCollection<ProjectNode> Children { get; } = directory ? [new("", false, true)] : [];
    internal bool Loaded { get; set; }

    internal static IReadOnlyList<ProjectNode> List(string path) =>
        new DirectoryInfo(path).EnumerateFileSystemInfos()
            .Where(item => !item.Name.Equals(".git", StringComparison.OrdinalIgnoreCase)
                && !item.Attributes.HasFlag(FileAttributes.ReparsePoint))
            .OrderByDescending(item => item.Attributes.HasFlag(FileAttributes.Directory))
            .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(item => new ProjectNode(item.FullName, item.Attributes.HasFlag(FileAttributes.Directory)))
            .ToArray();
}

internal static class FileKinds
{
    internal static string Badge(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".tsx" => "TSX", ".ts" => "TS", ".jsx" => "JSX", ".js" or ".mjs" or ".cjs" => "JS",
        ".cs" => "C#", ".swift" => "SW", ".py" => "PY", ".rs" => "RS",
        ".yml" or ".yaml" => "YML", ".json" => "{}", ".md" => "MD", ".css" => "CSS",
        ".html" => "<>", ".png" or ".jpg" or ".jpeg" or ".svg" or ".webp" => "IMG",
        _ => "FILE"
    };
}

internal sealed record FileBuffer(string Path, string BaseText, Encoding Encoding)
{
    internal const int Limit = 512 * 1024;

    internal static async Task<FileBuffer> LoadAsync(string path)
    {
        var attrs = File.GetAttributes(path);
        if (attrs.HasFlag(FileAttributes.Directory) || attrs.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Only regular text files can be edited.");
        await using var stream = File.OpenRead(path);
        if (stream.Length > Limit) throw new IOException("The editor supports text files up to 512 KiB.");
        var bytes = new byte[stream.Length];
        await stream.ReadExactlyAsync(bytes);
        Encoding encoding = DetectEncoding(bytes);
        var text = encoding.GetString(bytes, encoding.GetPreamble().Length, bytes.Length - encoding.GetPreamble().Length);
        if (text.Contains('\0')) throw new IOException("This file is binary.");
        return new(path, text, encoding);
    }

    internal static async Task<string> PreviewLargeFileAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        var buffer = new byte[Math.Min(stream.Length, Limit)];
        await stream.ReadExactlyAsync(buffer);
        var encoding = DetectEncoding(buffer);
        var decoder = encoding.GetDecoder();
        var characters = new char[encoding.GetMaxCharCount(buffer.Length)];
        int start = encoding.GetPreamble().Length;
        int read = decoder.GetChars(buffer, start, buffer.Length - start, characters, 0, flush: false);
        if (Array.IndexOf(characters, '\0', 0, read) >= 0) throw new IOException("Text preview unavailable for this file.");
        var source = characters.AsSpan(0, read);
        var visible = new StringBuilder(read);
        bool first = true;
        foreach (var range in source.Split('\n'))
        {
            if (!first) visible.Append('\n');
            first = false;
            var line = source[range];
            visible.Append(line[..Math.Min(line.Length, 8_192)]);
        }
        return visible.ToString();
    }

    private static Encoding DetectEncoding(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) return new UTF8Encoding(true, true);
        if (bytes.StartsWith(new byte[] { 0xff, 0xfe })) return new UnicodeEncoding(false, true, true);
        if (bytes.StartsWith(new byte[] { 0xfe, 0xff })) return new UnicodeEncoding(true, true, true);
        return new UTF8Encoding(false, true);
    }

    internal async Task<FileBuffer> SaveAsync(string text)
    {
        var current = await LoadAsync(Path);
        if (current.BaseText != BaseText || current.Encoding.CodePage != Encoding.CodePage ||
            !current.Encoding.GetPreamble().SequenceEqual(Encoding.GetPreamble()))
            throw new IOException("The file changed on disk. Reload it before saving.");
        if (Encoding.GetByteCount(text) + Encoding.GetPreamble().Length > Limit)
            throw new IOException("The file is larger than 512 KiB.");
        var temp = Path + ".branchline-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, text, Encoding);
            File.Replace(temp, Path, null);
        }
        finally { File.Delete(temp); }
        return this with { BaseText = text };
    }
}
