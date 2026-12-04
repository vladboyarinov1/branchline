using System.Text;

namespace Branchline.Core;

public sealed partial class GitRepository
{
    public Task StageAsync(FileChange change, CancellationToken token = default) => StageAsync([change], token);
    public Task UnstageAsync(FileChange change, CancellationToken token = default) => UnstageAsync([change], token);

    public Task StageAsync(IEnumerable<FileChange> changes, CancellationToken token = default) => ChangeIndexAsync(
        changes.SelectMany(file => file.Worktree == 'R' ? ChangePaths(file) : [file.Path]),
        ["--literal-pathspecs", "add", "-A", "--pathspec-from-file=-", "--pathspec-file-nul"], token);

    public Task UnstageAsync(IEnumerable<FileChange> changes, CancellationToken token = default) => ChangeIndexAsync(
        changes.SelectMany(file => file.Index == 'R' ? ChangePaths(file) : [file.Path]),
        ["--literal-pathspecs", "reset", "-q", "--pathspec-from-file=-", "--pathspec-file-nul"], token);

    private Task ChangeIndexAsync(IEnumerable<string> selectedPaths, string[] arguments, CancellationToken token)
    {
        var paths = selectedPaths.Distinct(StringComparer.Ordinal).ToArray();
        return paths.Length == 0 ? Task.CompletedTask : MutateAsync(async () =>
        {
            await RunCheckedAsync(arguments, token, input: PathInput(paths), write: true).ConfigureAwait(false);
        }, token);
    }

    public Task CommitAsync(string message, IEnumerable<string>? paths = null, bool amend = false,
        CancellationToken token = default) => MutateAsync(async () =>
    {
        if (string.IsNullOrWhiteSpace(message)) throw new GitException("Enter a commit message.");
        var arguments = new List<string> { "commit", "--file=-" };
        if (amend) arguments.Add("--amend");
        var input = Encoding.UTF8.GetBytes(message);
        if (paths is null)
        {
            await RunCheckedAsync(arguments, token, input: input, write: true).ConfigureAwait(false);
            return;
        }

        var selection = paths.Distinct(StringComparer.Ordinal).ToArray();
        if (selection.Length == 0 && !amend) throw new GitException("Select files to commit.");
        await CommitSelectionAsync(arguments, input, selection, token).ConfigureAwait(false);
    }, token);

    private async Task CommitSelectionAsync(List<string> arguments, byte[] message, string[] selection, CancellationToken token)
    {
        var location = await ReadAsync(["rev-parse", "--path-format=absolute", "--git-path", "index"], token).ConfigureAwait(false);
        var index = location.Text.TrimEnd('\r', '\n');
        var lockPath = index + ".lock";
        FileStream indexLock;
        try { indexLock = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
        catch (IOException error)
        {
            throw new GitException("Couldn't lock the Git index. Check for another operation in this repository.", inner: error);
        }

        var installed = false;
        try
        {
            using var scratch = new ScratchDirectory();
            var scratchIndex = Path.Combine(scratch.Path, "index");
            if (File.Exists(index)) File.Copy(index, scratchIndex);
            if (await OperationAsync(token).ConfigureAwait(false) is not null)
                throw new GitException("Finish the current Git operation in Git Index mode first.");
            var status = await StatusAsync(token).ConfigureAwait(false);
            if (status.Files.Any(file => file.IsConflicted)) throw new GitException("Resolve the index conflicts first.");
            var changes = status.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
            var chosen = selection.Select(path => changes.TryGetValue(path, out var change) ? change
                : throw new GitException("The selected files changed. Refresh and select them again.")).ToArray();

            arguments.Insert(0, "--literal-pathspecs");
            arguments.Add("--only");
            if (chosen.Length > 0)
            {
                var paths = SelectionPaths(chosen, status.Files);
                var additions = chosen.Where(file => file.IsUntracked).Select(file => file.Path).ToArray();
                if (additions.Length > 0)
                {
                    await RunCheckedAsync(["--literal-pathspecs", "add", "--intent-to-add", "--pathspec-from-file=-",
                        "--pathspec-file-nul"], token, input: PathInput(additions), index: scratchIndex, write: true).ConfigureAwait(false);
                }
                var pathspec = Path.Combine(scratch.Path, "paths");
                await File.WriteAllBytesAsync(pathspec, PathInput(paths), token).ConfigureAwait(false);
                arguments.AddRange([$"--pathspec-from-file={pathspec}", "--pathspec-file-nul"]);
            }

            // Once the commit starts, publish the corresponding index even if the caller stops waiting.
            token.ThrowIfCancellationRequested();
            await RunCheckedAsync(arguments, CancellationToken.None, input: message, index: scratchIndex, write: true).ConfigureAwait(false);
            await using (var updated = File.OpenRead(scratchIndex))
                await updated.CopyToAsync(indexLock).ConfigureAwait(false);
            await indexLock.DisposeAsync().ConfigureAwait(false);
            File.Move(lockPath, index, overwrite: true);
            installed = true;
        }
        finally
        {
            await indexLock.DisposeAsync().ConfigureAwait(false);
            if (!installed) File.Delete(lockPath);
        }
    }

    private IEnumerable<string> SelectionPaths(FileChange[] chosen, IReadOnlyList<FileChange> all)
    {
        var paths = chosen.SelectMany(ChangePaths).ToHashSet(StringComparer.Ordinal);
        var ancestors = paths.SelectMany(Ancestors).ToHashSet(StringComparer.Ordinal);
        foreach (var unselected in all.SelectMany(ChangePaths).Where(path => !paths.Contains(path)))
        {
            if (ancestors.Contains(unselected) || Ancestors(unselected).Any(paths.Contains))
                throw new GitException($"Include the linked change to '{unselected}' in this commit.");
        }
        return paths.Where(path => !ancestors.Contains(path) || !Directory.Exists(Path.Combine(Root, path)));
    }

    private static IEnumerable<string> Ancestors(string path)
    {
        for (var index = path.LastIndexOf('/'); index > 0; index = path.LastIndexOf('/', index - 1))
            yield return path[..index];
    }

    private static byte[] PathInput(IEnumerable<string> paths)
    {
        var result = new StringBuilder();
        foreach (var path in paths)
        {
            if (path.Contains('\0') || path.Split('/').Any(segment => segment is "" or "." or ".."))
                throw new GitException("Select individual files inside this working tree.");
            result.Append(path).Append('\0');
        }
        return Encoding.UTF8.GetBytes(result.ToString());
    }

    public Task FetchAsync(CancellationToken token = default) => WriteAsync(["fetch", "--all", "--no-prune", "--no-prune-tags"], token);

    public Task UpdateAsync(CancellationToken token = default) => MutateAsync(async () =>
    {
        var current = await BranchAsync(token).ConfigureAwait(false);
        if (await OperationAsync(token).ConfigureAwait(false) is not null) throw new GitException("Finish the current Git operation first.");
        var upstream = $"{current["refs/heads/".Length..]}@{{upstream}}";
        if (await TryCommitHashAsync(upstream, token).ConfigureAwait(false) is null)
            throw new GitException("No fetched upstream branch was found. Check the branch configuration and fetch again.");
        await RunCheckedAsync(["merge", "--ff", "--no-edit", "--commit", "--no-autostash", "--no-squash", "--", upstream],
            token, write: true).ConfigureAwait(false);
    }, token);

    public async Task<IReadOnlyList<string>> RemotesAsync(CancellationToken token = default)
    {
        var result = await ReadAsync(["remote"], token).ConfigureAwait(false);
        return result.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    }

    public Task<PushPreview> GetPushPreviewAsync(CancellationToken token = default, string? remote = null) =>
        GetPushPreviewAsync(remote, token);

    public async Task<PushPreview> GetPushPreviewAsync(string? remote, CancellationToken token)
    {
        var branch = await BranchAsync(token).ConfigureAwait(false);
        var head = await TryCommitHashAsync(branch, token).ConfigureAwait(false) ?? throw new GitException("Make a commit before pushing.");
        var destination = await DestinationAsync(branch, remote, token).ConfigureAwait(false);
        var destinationHead = await TryCommitHashAsync(destination.TrackingRef, token).ConfigureAwait(false);
        var requiresUpdate = false;
        string[] args;
        if (destinationHead is not null)
        {
            requiresUpdate = (await ReadAsync(["merge-base", "--is-ancestor", destinationHead, head], token,
                allowed: [1]).ConfigureAwait(false)).ExitCode == 1;
            args = [$"{destinationHead}..{head}"];
        }
        else args = [head, "--not", $"--remotes={destination.Remote}"];
        var result = await ReadAsync(["log", "--max-count=101", "--no-show-signature", "-z", $"--format={CommitFormat}",
            .. args, "--"], token).ConfigureAwait(false);
        if (branch != await BranchAsync(token).ConfigureAwait(false) ||
            head != await TryCommitHashAsync(branch, token).ConfigureAwait(false))
            throw new GitException("The branch changed. Open the push preview again.");
        var commits = ParseCommits(result.Text);
        return new PushPreview(destination.Remote, destination.Target, commits.Take(100).ToArray())
        {
            Branch = branch, Head = head, TrackingRef = destination.TrackingRef, DestinationHead = destinationHead,
            SetUpstream = destination.SetUpstream, RequiresUpdate = requiresUpdate, HasMore = commits.Count > 100,
        };
    }

    public Task PushAsync(PushPreview preview, CancellationToken token = default) => MutateAsync(async () =>
    {
        var branch = await BranchAsync(token).ConfigureAwait(false);
        var destination = await DestinationAsync(branch, preview.SetUpstream ? preview.Remote : null, token).ConfigureAwait(false);
        if (!preview.CanPush || preview.Branch != branch || preview.Destination != destination.Target || preview.Remote != destination.Remote ||
            preview.SetUpstream != destination.SetUpstream || preview.TrackingRef != destination.TrackingRef ||
            preview.Head != await TryCommitHashAsync(branch, token).ConfigureAwait(false) ||
            preview.DestinationHead != await TryCommitHashAsync(destination.TrackingRef, token).ConfigureAwait(false))
        {
            throw new GitException("The branch or push destination changed. Review the outgoing commits again.");
        }
        var args = new List<string> { "push", "--no-follow-tags", "--recurse-submodules=no" };
        if (preview.SetUpstream) args.Add("--set-upstream");
        args.AddRange(["--", destination.Remote, $"{branch}:{destination.Target}"]);
        await RunCheckedAsync(args, token, write: true).ConfigureAwait(false);
    }, token);

    private async Task<(string Remote, string Target, string TrackingRef, bool SetUpstream)> DestinationAsync(
        string branch, string? requestedRemote, CancellationToken token)
    {
        var result = await ReadAsync(["for-each-ref", "--count=1",
            "--format=%(upstream:remotename)%00%(upstream:remoteref)%00%(upstream)", branch], token).ConfigureAwait(false);
        var fields = result.Text.TrimEnd('\r', '\n').Split('\0');
        if (fields.Length == 3 && fields[0].Length > 0 && fields[1].StartsWith("refs/heads/", StringComparison.Ordinal) && fields[2].Length > 0)
            return (fields[0], fields[1], fields[2], false);
        var remotes = await RemotesAsync(token).ConfigureAwait(false);
        var remote = requestedRemote ?? (remotes.Contains("origin") ? "origin" : remotes.Count == 1 ? remotes[0] : null);
        if (remote is null || !remotes.Contains(remote)) throw new GitException("Choose a configured remote for this branch.");
        return (remote, branch, $"refs/remotes/{remote}/{branch["refs/heads/".Length..]}", true);
    }

    private async Task<string> BranchAsync(CancellationToken token)
    {
        var result = await ReadAsync(["symbolic-ref", "--quiet", "HEAD"], token, allowed: [1]).ConfigureAwait(false);
        var branch = result.Text.TrimEnd('\r', '\n');
        return result.ExitCode == 0 && branch.StartsWith("refs/heads/", StringComparison.Ordinal)
            ? branch : throw new GitException("Check out a local branch first.");
    }

    public Task CheckoutAsync(GitRef reference, CancellationToken token = default) => MutateAsync(async () =>
    {
        var args = new List<string> { "switch" };
        switch (reference.Kind)
        {
            case GitRefKind.Local:
                args.AddRange(["--no-guess", "--", reference.Name]);
                break;
            case GitRefKind.Remote:
                var remote = reference.Remote ?? reference.Name.Split('/')[0];
                var name = reference.Name[(remote.Length + 1)..];
                var upstream = await ReadAsync(["for-each-ref", "--count=1", "--format=%(upstream)", $"refs/heads/{name}"], token).ConfigureAwait(false);
                if (upstream.Text.TrimEnd('\r', '\n') == reference.FullName) args.AddRange(["--no-guess", "--", name]);
                else args.AddRange(["--track", "-c", name, "--", reference.FullName]);
                break;
            case GitRefKind.Tag:
                args.AddRange(["--detach", "--", reference.FullName]);
                break;
        }
        await RunCheckedAsync(args, token, write: true).ConfigureAwait(false);
    }, token);

    public Task CreateBranchAsync(string name, CancellationToken token = default) =>
        CreateBranchAsync(name, checkout: true, startPoint: null, token);

    public Task CherryPickAsync(string hash, CancellationToken token = default) =>
        WriteAsync(["cherry-pick", "--", CheckRevision(hash)], token);

    public Task RevertAsync(string hash, CancellationToken token = default) =>
        WriteAsync(["revert", "--no-edit", "--", CheckRevision(hash)], token);

    public Task ResetAsync(string hash, ResetMode mode, CancellationToken token = default) =>
        WriteAsync(["reset", "--" + mode.ToString().ToLowerInvariant(), CheckRevision(hash), "--"], token);

    public async Task<string?> OperationAsync(CancellationToken token = default)
    {
        var directory = (await ReadAsync(["rev-parse", "--absolute-git-dir"], token).ConfigureAwait(false)).Text.TrimEnd('\r', '\n');
        if (Directory.Exists(Path.Combine(directory, "rebase-merge")) || File.Exists(Path.Combine(directory, "rebase-apply/rebasing"))) return "rebase";
        if (File.Exists(Path.Combine(directory, "MERGE_HEAD"))) return "merge";
        if (File.Exists(Path.Combine(directory, "CHERRY_PICK_HEAD"))) return "cherry-pick";
        if (File.Exists(Path.Combine(directory, "REVERT_HEAD"))) return "revert";
        var sequence = Path.Combine(directory, "sequencer/todo");
        if (File.Exists(sequence))
        {
            using var file = File.OpenRead(sequence);
            var prefix = new byte[7];
            var count = await file.ReadAsync(prefix, token).ConfigureAwait(false);
            var command = Encoding.ASCII.GetString(prefix, 0, count);
            if (command.StartsWith("pick ", StringComparison.Ordinal)) return "cherry-pick";
            if (command == "revert ") return "revert";
        }
        return null;
    }

    public Task AbortAsync(string operation, CancellationToken token = default) =>
        WriteAsync([CheckOperation(operation), "--abort"], token);

    public Task ContinueAsync(string operation, CancellationToken token = default) =>
        WriteAsync(["-c", "core.editor=true", CheckOperation(operation), "--continue"], token);

    private static string CheckOperation(string operation) => operation is "merge" or "rebase" or "cherry-pick" or "revert"
        ? operation : throw new GitException("No supported Git operation is in progress.");

    private Task WriteAsync(string[] args, CancellationToken token) => MutateAsync(async () =>
    {
        await RunCheckedAsync(args, token, write: true).ConfigureAwait(false);
    }, token);

    private async Task MutateAsync(Func<Task> action, CancellationToken token)
    {
        await mutations.WaitAsync(token).ConfigureAwait(false);
        try { await action().ConfigureAwait(false); }
        finally { mutations.Release(); }
    }
}
