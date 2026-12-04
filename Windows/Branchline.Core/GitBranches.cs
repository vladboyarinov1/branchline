namespace Branchline.Core;

public sealed record BranchComparison(string Head, string Target, string CurrentName, string TargetName,
    IReadOnlyList<FileChange> Files);

public sealed partial class GitRepository
{
    public Task CreateBranchAsync(string name, bool checkout, string? startPoint, CancellationToken token = default)
        => MutateAsync(async () =>
        {
            await ValidateBranchNameAsync(name, token).ConfigureAwait(false);
            var args = new List<string>(checkout ? ["switch", "-c", name, "--"] : ["branch", "--", name]);
            if (startPoint is not null) args.Add(CheckRevision(startPoint));
            await RunCheckedAsync(args, token, write: true).ConfigureAwait(false);
        }, token);

    public Task RenameBranchAsync(GitRef reference, string name, CancellationToken token = default)
        => MutateAsync(async () =>
        {
            CheckLocalBranch(reference);
            await ValidateBranchNameAsync(name, token).ConfigureAwait(false);
            await RunCheckedAsync(["branch", "--move", "--", reference.Name, name], token, write: true).ConfigureAwait(false);
        }, token);

    public Task DeleteBranchAsync(GitRef reference, CancellationToken token = default)
    {
        CheckLocalBranch(reference);
        return WriteAsync(["branch", "--delete", "--", reference.Name], token);
    }

    public Task MergeBranchAsync(GitRef reference, string currentBranch, CancellationToken token = default)
        => WithCleanBranchAsync(currentBranch, ["merge", "--no-edit", "--no-autostash", "--", CheckCommitId(reference.Hash)], token);

    public Task RebaseBranchAsync(GitRef reference, string currentBranch, CancellationToken token = default)
        => WithCleanBranchAsync(currentBranch,
            ["-c", "core.editor=true", "rebase", "--no-autostash", "--no-update-refs", "--", CheckCommitId(reference.Hash)], token);

    public Task CherryPickAsync(string hash, string currentBranch, CancellationToken token = default)
        => WithCleanBranchAsync(currentBranch, ["cherry-pick", "--no-edit", "--", CheckCommitId(hash)], token);

    public Task RevertAsync(string hash, string currentBranch, CancellationToken token = default)
        => WithCleanBranchAsync(currentBranch, ["revert", "--no-edit", "--", CheckCommitId(hash)], token);

    public Task RollbackAsync(FileChange change, CancellationToken token = default)
        => MutateAsync(async () =>
        {
            var status = await StatusAsync(token).ConfigureAwait(false);
            var current = status.Files.FirstOrDefault(file => file.Path == change.Path);
            if (current is null || current.IsConflicted || current.Worktree is '.' or '?')
                throw new GitException("This file has no unstaged changes to roll back.");
            await RunCheckedAsync(["--literal-pathspecs", "restore", "--worktree", "--", current.Path],
                token, write: true).ConfigureAwait(false);
        }, token);

    public async Task<BranchComparison> CompareBranchesAsync(GitRef reference, CancellationToken token = default)
    {
        var statusTask = StatusAsync(token);
        var tipTask = TryCommitHashAsync(reference.FullName, token);
        await Task.WhenAll(statusTask, tipTask).ConfigureAwait(false);
        var status = await statusTask.ConfigureAwait(false);
        var head = status.Head ?? throw new GitException("Create a commit before comparing branches.");
        var tip = await tipTask.ConfigureAwait(false) ?? throw new GitException("The selected reference no longer points to a commit.");
        var result = await ReadAsync(["diff", "--name-status", "-z", .. DiffOptions,
            "--end-of-options", head, tip, "--"], token).ConfigureAwait(false);
        return new BranchComparison(head, tip, status.Branch ?? "HEAD", reference.Name, ParseChangedFiles(result.Text));
    }

    public async Task<string> ComparisonDiffAsync(BranchComparison comparison, FileChange change, CancellationToken token = default)
        => (await ReadAsync(["--literal-pathspecs", "diff", .. PatchOptions, "--end-of-options",
            CheckCommitId(comparison.Head), CheckCommitId(comparison.Target), "--", .. ChangePaths(change)],
            token, limit: PatchLimit).ConfigureAwait(false)).Text;

    private Task WithCleanBranchAsync(string expectedBranch, string[] arguments, CancellationToken token)
        => MutateAsync(async () =>
        {
            var current = await StatusAsync(token).ConfigureAwait(false);
            if (current.Head is null || current.Branch != expectedBranch)
                throw new GitException("The current branch changed. Open the action again.");
            if (await OperationAsync(token).ConfigureAwait(false) is not null)
                throw new GitException("Finish or abort the current Git operation first.");
            if (current.Files.Any(file => file.IsStaged || file.Worktree is not ('.' or '?')))
                throw new GitException("Commit or stash your tracked changes before continuing.");
            await RunCheckedAsync(arguments, token, write: true).ConfigureAwait(false);
        }, token);

    private async Task ValidateBranchNameAsync(string name, CancellationToken token)
    {
        if (string.IsNullOrEmpty(name) || name.StartsWith('-'))
            throw new GitException("Enter a valid branch name.");
        var result = await ReadAsync(["check-ref-format", "--branch", name], token, allowed: [1, 128]).ConfigureAwait(false);
        if (result.ExitCode != 0 || result.Text.TrimEnd('\r', '\n') != name)
            throw new GitException("Enter a valid branch name.");
    }

    private static void CheckLocalBranch(GitRef reference)
    {
        if (reference.Kind != GitRefKind.Local)
            throw new GitException("Select a local branch for this operation.");
    }

    private static string CheckCommitId(string hash) => hash.Length is 40 or 64 && hash.All(Uri.IsHexDigit)
        ? hash : throw new GitException("Choose a valid commit.");
}
