namespace Branchline.Core;

public sealed record RepositoryStatus(string? Branch, int Ahead, int Behind, IReadOnlyList<FileChange> Files)
{
    public string? Head { get; init; }
    public string? Upstream { get; init; }
    public bool IsUnborn { get; init; }
}

public sealed record FileChange(string Path, string? OriginalPath, char Index, char Worktree)
{
    public bool IsUntracked => Worktree == '?';
    public bool IsStaged => Index is not ('.' or '?' or 'U');
    public bool IsConflicted => Worktree == 'U';
}

public sealed record CommitEntry(string Hash, IReadOnlyList<string> Parents, string Author, string Email,
    DateTimeOffset Date, string Subject, string Refs);

public sealed record CommitDetails(CommitEntry Commit, string Message, IReadOnlyList<FileChange> Files);

public enum GitRefKind { Local, Remote, Tag }

public sealed record GitRef(string Name, string FullName, GitRefKind Kind)
{
    public bool IsCurrent { get; init; }
    public string Hash { get; init; } = "";
    public string? Upstream { get; init; }
    public string? Remote { get; init; }
    public int Ahead { get; init; }
    public int Behind { get; init; }
}

public enum DiffSource { Working, Staged, Unstaged, Commit, WorkingTree = Working, Index = Staged }

public enum ResetMode { Soft, Mixed, Hard, Keep }

public sealed record PushPreview(string Remote, string Destination, IReadOnlyList<CommitEntry> Commits)
{
    public required string Branch { get; init; }
    public required string Head { get; init; }
    public required string TrackingRef { get; init; }
    public string? DestinationHead { get; init; }
    public bool RequiresUpdate { get; init; }
    public bool SetUpstream { get; init; }
    public bool HasMore { get; init; }
    public bool CanPush => !RequiresUpdate && (SetUpstream || Head != DestinationHead);
}

public sealed class GitException(string message, int? exitCode = null, Exception? inner = null)
    : Exception(message, inner)
{
    public int? ExitCode { get; } = exitCode;
}
