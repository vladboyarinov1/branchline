using System.Globalization;
using System.Text;

namespace Branchline.Core;

public sealed partial class GitRepository
{
    private const int PatchLimit = 1024 * 1024;
    private const int OutputLimit = 8 * 1024 * 1024;
    private const string CommitFormat = "%H%x00%P%x00%aN%x00%aE%x00%at%x00%s%x00%D";
    private static readonly string[] DiffOptions = ["--no-ext-diff", "--no-textconv", "--color=never", "-M", "--submodule=short"];
    private readonly SemaphoreSlim mutations = new(1);

    private GitRepository(string root) => Root = root;

    public string Root { get; }
    public string Name => Path.GetFileName(Path.TrimEndingDirectorySeparator(Root)) is { Length: > 0 } name ? name : Root;

    public static async Task<GitRepository> OpenAsync(string path, CancellationToken token = default)
    {
        var folder = Path.GetFullPath(path);
        if (!Directory.Exists(folder)) throw new GitException("Choose a folder inside a Git working tree.");
        var result = await GitProcess.RunAsync(folder, ["rev-parse", "--show-toplevel"], token).ConfigureAwait(false);
        if (result.ExitCode != 0) throw CommandError(result, "Couldn't open this Git working tree.");
        return new GitRepository(Path.GetFullPath(result.Text.TrimEnd('\r', '\n')));
    }

    public async Task<RepositoryStatus> StatusAsync(CancellationToken token = default)
    {
        var result = await ReadAsync(["status", "--porcelain=v2", "--branch", "--ahead-behind",
            "--untracked-files=all", "--find-renames", "-z"], token).ConfigureAwait(false);
        string? branch = null, head = null, upstream = null;
        var unborn = false;
        var ahead = 0;
        var behind = 0;
        var files = new Dictionary<string, FileChange>(StringComparer.Ordinal);
        var records = Records(result.Text);
        for (var index = 0; index < records.Length; index++)
        {
            var entry = records[index];
            if (entry.StartsWith("# branch.", StringComparison.Ordinal))
            {
                if (entry.StartsWith("# branch.head ", StringComparison.Ordinal)) branch = entry[14..];
                if (entry.StartsWith("# branch.oid ", StringComparison.Ordinal))
                {
                    head = entry[13..];
                    unborn = head == "(initial)";
                    if (unborn) head = null;
                }
                if (entry.StartsWith("# branch.upstream ", StringComparison.Ordinal)) upstream = entry[18..];
                if (entry.StartsWith("# branch.ab ", StringComparison.Ordinal))
                    (ahead, behind) = Counts(entry[12..], '+', '-');
                continue;
            }
            FileChange change;
            if (entry.StartsWith("? ", StringComparison.Ordinal)) change = new(entry[2..], null, '.', '?');
            else if (entry.Length > 0 && entry[0] is '1' or '2' or 'u')
            {
                var fields = entry.Split(' ', entry[0] switch { '1' => 9, '2' => 10, _ => 11 });
                var original = entry[0] == '2' && index + 1 < records.Length ? records[++index] : null;
                if (fields.Length < 2 || fields[1].Length != 2) throw new GitException("Couldn't read Git status.");
                change = new(fields[^1], original, fields[1][0], entry[0] == 'u' ? 'U' : fields[1][1]);
            }
            else continue;

            if (files.TryGetValue(change.Path, out var previous))
            {
                change = change with
                {
                    OriginalPath = change.OriginalPath ?? previous.OriginalPath,
                    Index = change.Index == '.' ? previous.Index : change.Index,
                    Worktree = change.Worktree == '.' ? previous.Worktree : change.Worktree,
                };
            }
            files[change.Path] = change;
        }
        return new RepositoryStatus(branch == "(detached)" ? null : branch, ahead, behind, files.Values.ToArray())
        {
            Head = head, Upstream = upstream, IsUnborn = unborn,
        };
    }

    public async Task<IReadOnlyList<GitRef>> RefsAsync(CancellationToken token = default)
    {
        const string format = "%(refname)%00%(objectname)%00%(*objectname)%00%(HEAD)%00%(symref)%00%(upstream)%00%(upstream:track,nobracket)%00%(upstream:remotename)";
        var result = await ReadAsync(["for-each-ref", "--sort=refname", $"--format={format}",
            "refs/heads", "refs/remotes", "refs/tags"], token).ConfigureAwait(false);
        var refs = new List<GitRef>();
        foreach (var line in result.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.TrimEnd('\r').Split('\0');
            if (parts.Length != 8 || parts[4].Length != 0) continue;
            var slash = parts[0].IndexOf('/', "refs/".Length);
            if (slash < 0) continue;
            var kind = parts[0][5..slash] switch { "heads" => GitRefKind.Local, "remotes" => GitRefKind.Remote, _ => GitRefKind.Tag };
            var name = parts[0][(slash + 1)..];
            var remote = kind == GitRefKind.Remote ? name.Split('/')[0] : EmptyToNull(parts[7]);
            var (ahead, behind) = Counts(parts[6]);
            refs.Add(new GitRef(name, parts[0], kind)
            {
                Hash = parts[2].Length == 0 ? parts[1] : parts[2], IsCurrent = parts[3] == "*",
                Upstream = EmptyToNull(parts[5]), Remote = remote, Ahead = ahead, Behind = behind,
            });
        }
        return refs;
    }

    public Task<IReadOnlyList<CommitEntry>> HistoryAsync(string? revision, int offset, int count,
        CancellationToken token = default) => HistoryAsync(revision, offset, count, null, null, token);

    public Task<IReadOnlyList<CommitEntry>> HistoryAsync(string? revision, int offset, int count,
        string? search, string? author, CancellationToken token = default)
        => HistoryAsync(revision, offset, count, search, author, null, token);

    public async Task<IReadOnlyList<CommitEntry>> HistoryAsync(string? revision, int offset, int count,
        string? search, string? author, string? path, CancellationToken token = default)
    {
        var args = new List<string> { "log", "--topo-order", "--no-show-signature", "--decorate=short", "-z",
            $"--format={CommitFormat}", $"--skip={Math.Max(0, offset)}", $"--max-count={Math.Clamp(count, 0, 1_000)}" };
        if (path is not null) args.Insert(0, "--literal-pathspecs");
        if (!string.IsNullOrWhiteSpace(author)) args.AddRange(["--fixed-strings", "--regexp-ignore-case", $"--author={author.Trim()}"]);

        string[] scope = revision is null ? ["--exclude=refs/stash", "--all"] : ["--end-of-options", CheckRevision(revision)];
        var query = search?.Trim();
        if (query is { Length: >= 4 and <= 64 } && query.All(Uri.IsHexDigit) &&
            await TryCommitHashAsync(query, token).ConfigureAwait(false) is { } hash)
        {
            if (revision is null || (await ReadAsync(["merge-base", "--is-ancestor", hash, CheckRevision(revision)], token,
                allowed: [1, 128]).ConfigureAwait(false)).ExitCode == 0)
            {
                if (offset > 0 || count <= 0) return [];
                if (path is not null)
                {
                    var lineage = await ReadAsync(["--literal-pathspecs", "log", "--follow", "--topo-order", "--no-show-signature",
                        "-z", "--format=%H", .. scope, $"{hash}^!", "--", path], token).ConfigureAwait(false);
                    if (!Records(lineage.Text).Contains(hash, StringComparer.Ordinal)) return [];
                }
                args.AddRange(["--no-walk", "--end-of-options", hash, "--"]);
                return ParseCommits((await ReadAsync(args, token).ConfigureAwait(false)).Text);
            }
        }
        if (!string.IsNullOrEmpty(query)) args.AddRange(["--fixed-strings", "--regexp-ignore-case", $"--grep={query}"]);
        if (path is not null) args.Add("--follow");
        args.AddRange(scope);
        args.Add("--");
        if (path is not null) args.Add(path);
        var result = await ReadAsync(args, token, allowed: revision == "HEAD" ? [128] : []).ConfigureAwait(false);
        if (result.ExitCode == 128)
        {
            if (await TryCommitHashAsync("HEAD", token).ConfigureAwait(false) is null) return [];
            throw CommandError(result, "Couldn't read Git history.");
        }
        return ParseCommits(result.Text);
    }

    public async Task<IReadOnlyList<FileChange>> CommitFilesAsync(string hash, CancellationToken token = default)
    {
        var result = await ReadAsync(["show", "--format=", "--name-status", "-z", "--diff-merges=first-parent",
                .. DiffOptions, "--end-of-options", CheckRevision(hash), "--"], token).ConfigureAwait(false);
        return ParseChangedFiles(result.Text);
    }

    private static IReadOnlyList<FileChange> ParseChangedFiles(string output)
    {
        var records = Records(output);
        var files = new List<FileChange>();
        for (var index = 0; index < records.Length;)
        {
            var status = records[index++].TrimStart('\r', '\n');
            if (status.Length == 0 || index >= records.Length) break;
            var path = records[index++];
            var original = status[0] is 'R' or 'C' && index < records.Length ? path : null;
            if (original is not null) path = records[index++];
            files.Add(new FileChange(path, original, status[0], '.'));
        }
        return files;
    }

    public async Task<CommitDetails> CommitDetailsAsync(string hash, CancellationToken token = default)
    {
        var header = ReadAsync(["show", "--no-patch", "--no-show-signature", "--decorate=short", "-z",
            $"--format={CommitFormat}%x00%B", "--end-of-options", CheckRevision(hash), "--"], token);
        var files = CommitFilesAsync(hash, token);
        await Task.WhenAll(header, files).ConfigureAwait(false);
        var fields = Records((await header.ConfigureAwait(false)).Text);
        if (fields.Length < 8) throw new GitException("Couldn't read Git commit details.");
        return new CommitDetails(ParseCommit(fields.AsSpan(0, 7)), fields[7], await files.ConfigureAwait(false));
    }

    public async Task<byte[]?> ImageBlobAsync(string revision, string path, CancellationToken token = default)
    {
        byte[]? data = null;
        var result = await GitProcess.RunAsync(Root, ["cat-file", "blob", "--", revision + ":" + path],
            token, limit: 16 * 1024 * 1024, binary: bytes => data = bytes).ConfigureAwait(false);
        return result.ExitCode == 0 ? data : null;
    }

    public async Task<string> DiffAsync(FileChange change, DiffSource source = DiffSource.Working,
        string? revision = null, CancellationToken token = default)
    {
        var paths = ChangePaths(change);
        var options = PatchOptions;
        if ((source == DiffSource.Unstaged && change.IsUntracked) ||
            (source == DiffSource.Working && change.IsUntracked && !change.IsStaged))
            return await NewFileDiffAsync(change, options, token).ConfigureAwait(false);

        var args = new List<string> { "--literal-pathspecs", source == DiffSource.Commit ? "show" : "diff" };
        args.AddRange(options);
        switch (source)
        {
            case DiffSource.Commit:
                args.AddRange(["--format=", "--diff-merges=first-parent", "-p", "--end-of-options",
                    CheckRevision(revision ?? throw new GitException("Choose a commit to compare."))]);
                break;
            case DiffSource.Staged: args.Add("--cached"); break;
            case DiffSource.Unstaged:
                if (change.IsConflicted) args.Add("--ours");
                break;
            default: args.Add("HEAD"); break;
        }
        args.Add("--");
        args.AddRange(paths);

        if (source == DiffSource.Working && change.Index == 'D' && change.IsUntracked)
        {
            using var temporary = new ScratchDirectory();
            var index = Path.Combine(temporary.Path, "index");
            await RunCheckedAsync(["read-tree", "HEAD"], token, index: index, write: true).ConfigureAwait(false);
            return (await RunCheckedAsync(args, token, index: index, limit: PatchLimit).ConfigureAwait(false)).Text;
        }
        var result = await ReadAsync(args, token, limit: PatchLimit, allowed: source == DiffSource.Working ? [128] : []).ConfigureAwait(false);
        if (result.ExitCode == 128)
        {
            if (await TryCommitHashAsync("HEAD", token).ConfigureAwait(false) is null)
                return change.Worktree == 'D' ? "" : await NewFileDiffAsync(change, options, token).ConfigureAwait(false);
            throw CommandError(result, "Couldn't open this diff.");
        }
        return result.Text;
    }

    private static readonly string[] PatchOptions = [.. DiffOptions, "--src-prefix=a/", "--dst-prefix=b/", "--unified=3", "--no-color-moved"];

    private async Task<string> NewFileDiffAsync(FileChange change, string[] options, CancellationToken token)
    {
        var result = await ReadAsync(["diff", "--no-index", .. options, "--", "/dev/null", change.Path], token,
            limit: PatchLimit, allowed: [1]).ConfigureAwait(false);
        if (result.ExitCode == 1 && result.Text.Length == 0 && result.Error.Length != 0)
            throw CommandError(result, "Couldn't open this file.");
        return result.Text;
    }

    private static string[] ChangePaths(FileChange change) => change.OriginalPath is { } original
        ? [original, change.Path] : [change.Path];

    private static (int Ahead, int Behind) Counts(string text, char? aheadSign = null, char? behindSign = null)
    {
        var ahead = 0;
        var behind = 0;
        foreach (var piece in text.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (aheadSign.HasValue && piece[0] == aheadSign) int.TryParse(piece[1..], out ahead);
            if (behindSign.HasValue && piece[0] == behindSign) int.TryParse(piece[1..], out behind);
        }
        if (!aheadSign.HasValue)
        {
            var words = text.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (var i = 0; i < words.Length - 1; i++)
            {
                if (words[i] == "ahead") int.TryParse(words[i + 1], out ahead);
                if (words[i] == "behind") int.TryParse(words[i + 1], out behind);
            }
        }
        return (ahead, behind);
    }

    private static string[] Records(string data) => data.Length == 0 ? [] : data.EndsWith('\0') ? data[..^1].Split('\0') : data.Split('\0');
    private static string? EmptyToNull(string value) => value.Length == 0 ? null : value;
    private static string CheckRevision(string revision) => revision.Length > 0 && revision[0] != '-'
        ? revision : throw new GitException("Invalid Git revision.");

    private static IReadOnlyList<CommitEntry> ParseCommits(string text)
    {
        var records = Records(text);
        if (records.Length % 7 != 0) throw new GitException("Couldn't read Git history.");
        var entries = new List<CommitEntry>(records.Length / 7);
        for (var index = 0; index < records.Length; index += 7) entries.Add(ParseCommit(records.AsSpan(index, 7)));
        return entries;
    }

    private static CommitEntry ParseCommit(ReadOnlySpan<string> fields)
    {
        var date = long.TryParse(fields[4], CultureInfo.InvariantCulture, out var epoch)
            ? DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(epoch, -62135596800, 253402300799)) : DateTimeOffset.UnixEpoch;
        return new CommitEntry(fields[0], fields[1].Split(' ', StringSplitOptions.RemoveEmptyEntries),
            fields[2], fields[3], date, fields[5], fields[6]);
    }

    private async Task<string?> TryCommitHashAsync(string revision, CancellationToken token)
    {
        var result = await ReadAsync(["rev-parse", "--verify", "--quiet", "--end-of-options", $"{CheckRevision(revision)}^{{commit}}"],
            token, allowed: [1]).ConfigureAwait(false);
        return result.ExitCode == 0 ? result.Text.TrimEnd('\r', '\n') : null;
    }

    private Task<GitProcess.Result> ReadAsync(IReadOnlyList<string> args, CancellationToken token,
        int limit = OutputLimit, int[]? allowed = null) => RunCheckedAsync(args, token, limit: limit, allowed: allowed);

    private async Task<GitProcess.Result> RunCheckedAsync(IReadOnlyList<string> args, CancellationToken token,
        int limit = OutputLimit, int[]? allowed = null, byte[]? input = null, string? index = null, bool write = false)
    {
        var result = await GitProcess.RunAsync(Root, args, token, input, index, limit, write).ConfigureAwait(false);
        if (result.ExitCode != 0 && !(allowed?.Contains(result.ExitCode) ?? false))
            throw CommandError(result, "Git couldn't complete the operation.");
        return result;
    }

    private static GitException CommandError(GitProcess.Result result, string fallback) =>
        new(result.Error.Trim() is { Length: > 0 } message ? message : fallback, result.ExitCode);

    private sealed class ScratchDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("branchline-").FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
