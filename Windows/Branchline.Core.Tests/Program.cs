using System.Diagnostics;
using Branchline.Core;

var temp = Directory.CreateTempSubdirectory("branchline-integration-").FullName;
try
{
    var origin = Path.Combine(temp, "remote.git");
    var root = Path.Combine(temp, "main worktree");
    var peer = Path.Combine(temp, "second worktree");
    Directory.CreateDirectory(root);
    await Git(temp, "init", "--bare", "-b", "main", origin);
    await Git(root, "init", "-b", "main");
    await Identity(root);
    await Git(root, "remote", "add", "origin", origin);
    var repo = await GitRepository.OpenAsync(root);

    var unborn = await repo.StatusAsync();
    Check(unborn is { Branch: "main", Head: null, IsUnborn: true }, "new repository status");
    Check((await repo.HistoryAsync("HEAD", 0, 128)).Count == 0, "new repository history");
    byte[] binary = [0, 0xff, 0x80, 10, 0];
    await File.WriteAllBytesAsync(Path.Combine(root, "photo.png"), binary);
    await Git(root, "add", "photo.png");
    Check((await repo.ImageBlobAsync("", "photo.png"))!.SequenceEqual(binary), "binary blob preserves non-UTF8 bytes");
    await Git(root, "rm", "-f", "photo.png");
    var name = "space [literal] ü.txt";
    var stagedName = "other.txt";
    await File.WriteAllTextAsync(Path.Combine(root, name), "start\n");
    await File.WriteAllTextAsync(Path.Combine(root, stagedName), "other start\n");
    var initial = await repo.StatusAsync();
    var initialFile = initial.Files.Single(file => file.Path == name);
    Check(initialFile.IsUntracked && !initialFile.IsStaged, "untracked literal Unicode path");
    Check((await repo.DiffAsync(initialFile)).Contains("+start"), "untracked file diff");
    await repo.StageAsync(initialFile);
    Check((await repo.StatusAsync()).Files.Single(file => file.Path == name).IsStaged, "stage in unborn repository");
    await repo.UnstageAsync((await repo.StatusAsync()).Files.Single(file => file.Path == name));
    Check((await repo.StatusAsync()).Files.Single(file => file.Path == name).IsUntracked, "unstage in unborn repository");
    await repo.CommitAsync("Initial", [name, stagedName]);
    Check((await repo.StatusAsync()).Files.Count == 0, "selected-file first commit");

    var firstPreview = await repo.GetPushPreviewAsync();
    Check(firstPreview is { SetUpstream: true, CanPush: true, Remote: "origin", Destination: "refs/heads/main" }
          && firstPreview.Commits.Single().Subject == "Initial", "first push preview");
    await repo.PushAsync(firstPreview);
    Check(!(await repo.GetPushPreviewAsync()).CanPush, "push published and established upstream");

    await File.AppendAllTextAsync(Path.Combine(root, name), "selected\n");
    await File.AppendAllTextAsync(Path.Combine(root, stagedName), "staged independently\n");
    var changed = await repo.StatusAsync();
    await repo.StageAsync(changed.Files.Single(file => file.Path == stagedName));
    var staged = (await repo.StatusAsync()).Files.Single(file => file.Path == stagedName);
    Check((await repo.DiffAsync(staged, DiffSource.Staged)).Contains("+staged independently"), "staged patch");
    await repo.CommitAsync("Single selection", [name]);
    var preserved = await repo.StatusAsync();
    Check(preserved.Files.Count == 1 && preserved.Files[0].Path == stagedName && preserved.Files[0].IsStaged,
        "selected-file commit preserves the rest of the index");
    var outdatedPreview = await repo.GetPushPreviewAsync();
    Check(outdatedPreview.Commits.Single().Subject == "Single selection", "outgoing commit metadata");
    await repo.CommitAsync("Index commit");
    try { await repo.PushAsync(outdatedPreview); throw new Exception("Stale push preview was accepted."); }
    catch (GitException error) when (error.Message.Contains("destination changed", StringComparison.Ordinal)) { }
    await repo.PushAsync(await repo.GetPushPreviewAsync());

    await Git(temp, "clone", origin, peer);
    await Identity(peer);
    await File.WriteAllTextAsync(Path.Combine(peer, "incoming.txt"), "remote only\n");
    await Git(peer, "add", "incoming.txt");
    await Git(peer, "commit", "-m", "Peer commit");
    await Git(peer, "push");
    await repo.FetchAsync();
    Check((await repo.StatusAsync()).Behind == 1 && !File.Exists(Path.Combine(root, "incoming.txt")), "fetch does not update worktree");
    var trackingRefs = await repo.RefsAsync();
    var tracked = trackingRefs.Single(reference => reference.IsCurrent);
    var upstream = trackingRefs.Single(reference => reference.FullName == tracked.Upstream);
    var incoming = await repo.CommitDirectionsAsync(tracked.Hash, upstream.Hash);
    Check(incoming.Count == 1 && incoming[upstream.Hash] == CommitDirection.Incoming, "incoming commit direction");
    var outgoing = await repo.CommitDirectionsAsync(upstream.Hash, tracked.Hash);
    Check(outgoing.Count == 1 && outgoing[upstream.Hash] == CommitDirection.Outgoing, "outgoing commit direction");
    var needsUpdate = await repo.GetPushPreviewAsync();
    Check(needsUpdate is { RequiresUpdate: true, CanPush: false }, "push preview flags remote changes");
    await repo.UpdateAsync();
    Check((await repo.StatusAsync()).Behind == 0 && File.Exists(Path.Combine(root, "incoming.txt")), "update applies fetched commits");

    var page1 = await repo.HistoryAsync("HEAD", 0, 2);
    var page2 = await repo.HistoryAsync("HEAD", 2, 2);
    Check(page1.Count == 2 && page2.Count == 2 && !page1.Select(x => x.Hash).Intersect(page2.Select(x => x.Hash)).Any(),
        "history paging does not duplicate commits");
    Check(page1[0].Author == "Branchline Test" && page1[0].Email == "test@example.invalid" && page1[0].Parents.Count == 1,
        "history metadata");
    var detail = await repo.CommitDetailsAsync(page1[0].Hash);
    Check(detail.Files.Single().Path == "incoming.txt" && detail.Message.Contains("Peer commit"), "commit details and paths");
    Check((await repo.DiffAsync(detail.Files.Single(), DiffSource.Commit, detail.Commit.Hash)).Contains("+remote only"), "historic file diff");
    Check((await repo.HistoryAsync("HEAD", 0, 128, "Peer commit", "Branchline Test")).Count == 1, "history search");
    Check((await repo.HistoryAsync("HEAD", 0, 128, page1[0].Hash[..8], null)).Count == 1, "hash search");

    await repo.CreateBranchAsync("feature/review");
    var refs = await repo.RefsAsync();
    Check(refs.Any(r => r.IsCurrent && r.Name == "feature/review") &&
          refs.Any(r => r.Kind == GitRefKind.Remote && r.FullName == "refs/remotes/origin/main"), "local and remote refs");
    await repo.CheckoutAsync(refs.Single(r => r.Kind == GitRefKind.Local && r.Name == "main"));
    Check((await repo.StatusAsync()).Branch == "main", "checkout selected branch");

    var renamedName = "renamed ü.txt";
    await Git(root, "mv", "--", name, renamedName);
    var rename = (await repo.StatusAsync()).Files.Single();
    Check(rename.OriginalPath == name && rename.Path == renamedName && rename.Index == 'R', "rename status paths");
    await repo.UnstageAsync(rename);
    Check((await repo.StatusAsync()).Files.Count == 2, "unstage rename as deletion and untracked addition");
    await repo.CommitAsync("Rename", [name, renamedName]);
    var latest = (await repo.HistoryAsync("HEAD", 0, 1)).Single();
    Check((await repo.CommitFilesAsync(latest.Hash)).Single().OriginalPath == name, "rename in commit history");
    var fileHistory = await repo.HistoryAsync("HEAD", 0, 20, null, "test@example.invalid", renamedName);
    Check(fileHistory.Any(commit => commit.Subject == "Initial") && fileHistory.Any(commit => commit.Hash == latest.Hash)
          && !fileHistory.Any(commit => commit.Subject == "Peer commit"), "file history follows literal names and renames");
    var original = fileHistory.Single(commit => commit.Subject == "Initial");
    Check((await repo.HistoryAsync("HEAD", 0, 20, original.Hash[..8], null, renamedName)).Single().Hash == original.Hash,
        "hash search follows prior file names");
    Check((await repo.HistoryAsync("HEAD", 0, 20, page1[0].Hash[..8], null, renamedName)).Count == 0,
        "file history excludes an exact hash that did not touch the file");

    await VerifyBranchWorkflows(temp);

    var hooks = Path.Combine(root, ".unused-hooks");
    await Git(root, "config", "core.hooksPath", hooks);
    await File.AppendAllTextAsync(Path.Combine(root, renamedName), "after rename\n");
    await Hook(hooks, "pre-commit", "exit 1");
    try { await repo.CommitAsync("Rejected commit", [renamedName]); throw new Exception("Git hook was ignored."); }
    catch (GitException error) when (error.ExitCode == 1) { }
    Check((await repo.StatusAsync()).Head == latest.Hash && !File.Exists(Path.Combine(root, ".git", "index.lock")),
        "failed commit hook releases index lock and preserves HEAD");
    File.Delete(Path.Combine(hooks, "pre-commit"));
    await repo.CommitAsync("Accepted commit", [renamedName]);

    await Hook(hooks, "pre-push", "touch pre-push-started\nsleep 15");
    using (var network = new CancellationTokenSource(TimeSpan.FromSeconds(6)))
    {
        var sending = repo.PushAsync(await repo.GetPushPreviewAsync(), network.Token);
        var started = Path.Combine(root, "pre-push-started");
        while (!File.Exists(started) && !sending.IsCompleted) await Task.Delay(25);
        Check(File.Exists(started), "push reached its Git hook");
        await network.CancelAsync();
        try { await sending.WaitAsync(TimeSpan.FromSeconds(4)); throw new Exception("Cancelled push completed normally."); }
        catch (OperationCanceledException) { }
        Check((await repo.GetPushPreviewAsync()).CanPush, "cancelled push can be retried");
    }
    File.Delete(Path.Combine(hooks, "pre-push"));
    await repo.PushAsync(await repo.GetPushPreviewAsync());

    var large = "large.txt";
    await File.WriteAllTextAsync(Path.Combine(root, large), new string('x', 1_100_000) + "\n");
    try
    {
        await repo.DiffAsync((await repo.StatusAsync()).Files.Single(file => file.Path == large));
        throw new Exception("Oversized diff was returned.");
    }
    catch (GitException error) when (error.Message.Contains("limit", StringComparison.Ordinal)) { }

    using var cancelled = new CancellationTokenSource();
    await cancelled.CancelAsync();
    try { await repo.StatusAsync(cancelled.Token); throw new Exception("Cancelled operation returned normally."); }
    catch (OperationCanceledException) { }

    var demoRoot = Path.Combine(temp, "Signalboard demo");
    var demo = await GitRepository.OpenAsync(await DemoRepository.CreateAsync(demoRoot));
    var demoStatus = await demo.StatusAsync();
    Check(demoStatus.Ahead == 1 && demoStatus.Files.Any(file => file.IsStaged) && demoStatus.Files.Any(file => file.IsUntracked),
        "demo ships with staged, untracked and outgoing changes");
    var demoPreview = await demo.GetPushPreviewAsync();
    Check(demoPreview.CanPush && (await demo.HistoryAsync("HEAD", 0, 128)).Any(commit => commit.Parents.Count == 2),
        "demo includes a merge and local push preview");
    await demo.PushAsync(demoPreview);
    Check(await DemoRepository.CreateAsync(demoRoot) == demoRoot && (await demo.StatusAsync()).Ahead == 0,
        "demo push works locally and reopening preserves the demo state");

    var conflictRoot = Directory.CreateDirectory(Path.Combine(temp, "conflict")).FullName;
    await Git(conflictRoot, "init", "-b", "main");
    await Identity(conflictRoot);
    await Git(conflictRoot, "config", "merge.conflictStyle", "diff3");
    await Git(conflictRoot, "config", "core.autocrlf", "false");
    var conflictRepo = await GitRepository.OpenAsync(conflictRoot);
    const string literal = "both [1].txt";
    var conflictPath = Path.Combine(conflictRoot, literal);
    var common = string.Concat(Enumerable.Repeat("common\n", 12));
    async Task Change(string line)
    {
        await File.WriteAllTextAsync(conflictPath, line + "\n" + common + line + "\n");
        await Git(conflictRoot, "add", ".");
        await Git(conflictRoot, "commit", "-m", line);
    }
    await Change("base");
    await Git(conflictRoot, "checkout", "-b", "other");
    await Change("theirs");
    await Git(conflictRoot, "checkout", "main");
    await Change("ours");
    var otherBranch = (await conflictRepo.RefsAsync()).Single(r => r.Name == "other");
    try { await conflictRepo.MergeBranchAsync(otherBranch, "main"); }
    catch (GitException) { }
    var unresolved = (await conflictRepo.StatusAsync()).Files.Single(f => f.IsConflicted);
    Check((await conflictRepo.ConflictStagesAsync(unresolved.Path)).Length > 0, "conflict index");
    var mergeDoc = new MergeDocument(await File.ReadAllTextAsync(conflictPath));
    Check(mergeDoc.Blocks.Count == 2, "diff3 conflict ranges");
    mergeDoc.Blocks[0].Result = mergeDoc.Blocks[0].Left;
    mergeDoc.Blocks[1].Result = mergeDoc.Blocks[1].Right;
    Check(mergeDoc.Merged() == "ours\n" + common + "theirs\n", "mixed resolution");
    await File.WriteAllTextAsync(conflictPath, mergeDoc.Merged());
    await conflictRepo.StageAsync(unresolved);
    await conflictRepo.ContinueAsync("merge");
    Check((await conflictRepo.StatusAsync()).Files.Count == 0 && await conflictRepo.OperationAsync() is null, "continued merge");
    Console.WriteLine("PASS: conflict resolution, repository discovery, unborn index, diffs, selection and index commits, literal paths, push preview, local push, stale push, fetch/update, history paging and filtering across renames, refs, branch creation and rename, comparison, merge, rebase, safe branch deletion, rollback, Git hooks, output limit, cancellation, push retry and demo fixture.");
}
finally
{
    if (OperatingSystem.IsWindows())
        foreach (var file in Directory.EnumerateFiles(temp, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
    Directory.Delete(temp, recursive: true);
}

static async Task VerifyBranchWorkflows(string temp)
{
    var root = Path.Combine(temp, "branch workflows");
    Directory.CreateDirectory(root);
    await Git(root, "init", "-b", "main");
    await Identity(root);
    var repo = await GitRepository.OpenAsync(root);
    const string shared = "[literal] tree.txt";
    await File.WriteAllTextAsync(Path.Combine(root, shared), "base\n");
    await repo.CommitAsync("Base", [shared]);
    var initial = (await repo.StatusAsync()).Head;

    await repo.CreateBranchAsync("feature/from-base", checkout: false, initial);
    Check((await repo.StatusAsync()).Branch == "main", "create branch without checkout");
    var feature = (await repo.RefsAsync()).Single(r => r.Name == "feature/from-base");
    await repo.RenameBranchAsync(feature, "feature/review");
    await repo.CheckoutAsync((await repo.RefsAsync()).Single(r => r.Name == "feature/review"));
    await File.AppendAllTextAsync(Path.Combine(root, shared), "feature\n");
    await repo.CommitAsync("Feature update", [shared]);
    await repo.CheckoutAsync((await repo.RefsAsync()).Single(r => r.Name == "main"));
    await File.WriteAllTextAsync(Path.Combine(root, "main.txt"), "main\n");
    await repo.CommitAsync("Main update", ["main.txt"]);

    feature = (await repo.RefsAsync()).Single(r => r.Name == "feature/review");
    var comparison = await repo.CompareBranchesAsync(feature);
    var change = comparison.Files.Single(f => f.Path == shared);
    Check(comparison.CurrentName == "main" && comparison.TargetName == feature.Name && comparison.Files.Count == 2 &&
          (await repo.ComparisonDiffAsync(comparison, change)).Contains("+feature"), "comparison shows both snapshots with literal paths");

    await File.AppendAllTextAsync(Path.Combine(root, shared), "staged\n");
    await repo.StageAsync((await repo.StatusAsync()).Files.Single(f => f.Path == shared));
    await File.AppendAllTextAsync(Path.Combine(root, shared), "unstaged\n");
    var workingChange = (await repo.StatusAsync()).Files.Single(f => f.Path == shared);
    try { await repo.MergeBranchAsync(feature, "main"); throw new InvalidOperationException("Dirty branch was accepted."); }
    catch (GitException error) when (error.Message.Contains("tracked changes", StringComparison.Ordinal)) { }
    await repo.RollbackAsync(workingChange);
    Check((await File.ReadAllLinesAsync(Path.Combine(root, shared))).SequenceEqual(["base", "staged"]) &&
          (await repo.StatusAsync()).Files.Single(f => f.Path == shared) is { IsStaged: true, Worktree: '.' },
        "rollback removes only unstaged changes");
    await Git(root, "--literal-pathspecs", "restore", "--staged", "--worktree", "--", shared);

    try { await repo.DeleteBranchAsync(feature); throw new InvalidOperationException("Unmerged branch was deleted."); }
    catch (GitException) { }
    await repo.MergeBranchAsync(feature, "main");
    Check((await repo.HistoryAsync("HEAD", 0, 1)).Single().Parents.Count == 2, "merge creates both parents");
    await repo.DeleteBranchAsync(feature);
    Check(!(await repo.RefsAsync()).Any(r => r.Name == feature.Name), "merged branch is deletable");
    Check((await repo.ComparisonDiffAsync(comparison, change)).Contains("+feature"), "comparison pins both commit snapshots");

    await repo.CreateBranchAsync("rebase-target", checkout: true, initial);
    await File.WriteAllTextAsync(Path.Combine(root, "new-target.txt"), "target\n");
    await repo.CommitAsync("Target update", ["new-target.txt"]);
    var target = (await repo.RefsAsync()).Single(r => r.Name == "rebase-target");
    await repo.CreateBranchAsync("rebase-source", checkout: true, initial);
    await File.WriteAllTextAsync(Path.Combine(root, "new-source.txt"), "source\n");
    await repo.CommitAsync("Source update", ["new-source.txt"]);
    try { await repo.RebaseBranchAsync(target, "obsolete-branch"); throw new InvalidOperationException("Stale branch was accepted."); }
    catch (GitException error) when (error.Message.Contains("changed", StringComparison.Ordinal)) { }
    await repo.RebaseBranchAsync(target, "rebase-source");
    Check((await repo.HistoryAsync("HEAD", 0, 1)).Single().Parents.Single() == target.Hash &&
          File.Exists(Path.Combine(root, "new-target.txt")), "rebase reapplies commits on the requested target");

    var alternate = Path.Combine(temp, "alternate remote.git");
    var primary = Path.Combine(temp, "primary remote.git");
    await Git(temp, "init", "--bare", alternate);
    await Git(temp, "init", "--bare", primary);
    await Git(root, "remote", "add", "primary", primary);
    await Git(root, "remote", "add", "alternate", alternate);
    var alternatePreview = await repo.GetPushPreviewAsync(remote: "alternate");
    var primaryPreview = await repo.GetPushPreviewAsync(remote: "primary");
    Check(alternatePreview is { Remote: "alternate", CanPush: true, SetUpstream: true } &&
          primaryPreview is { Remote: "primary", CanPush: true, SetUpstream: true },
        "explicit remote selection builds separate push previews");
    await repo.PushAsync(alternatePreview);
    Check((await repo.StatusAsync()).Upstream == "alternate/rebase-source" &&
          (await repo.GetPushPreviewAsync()).CanPush == false, "push only publishes through the chosen remote");
}

static async Task Identity(string directory)
{
    await Git(directory, "config", "user.name", "Branchline Test");
    await Git(directory, "config", "user.email", "test@example.invalid");
    await Git(directory, "config", "commit.gpgsign", "false");
    await Git(directory, "config", "core.hooksPath", Path.Combine(directory, ".unused-hooks"));
}

static async Task Hook(string directory, string name, string script)
{
    Directory.CreateDirectory(directory);
    var path = Path.Combine(directory, name);
    await File.WriteAllTextAsync(path, "#!/bin/sh\n" + script + "\n");
    if (!OperatingSystem.IsWindows())
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
}

static async Task Git(string directory, params string[] arguments)
{
    var start = new ProcessStartInfo("git", arguments)
    {
        WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
    };
    using var process = Process.Start(start) ?? throw new Exception("Couldn't start the test fixture's Git process.");
    var stdout = process.StandardOutput.ReadToEndAsync();
    var stderr = process.StandardError.ReadToEndAsync();
    await Task.WhenAll(process.WaitForExitAsync(), stdout, stderr);
    if (process.ExitCode != 0) throw new Exception($"Fixture Git command {arguments[0]} failed: {await stderr}");
}

static void Check(bool succeeded, string name)
{
    if (!succeeded) throw new Exception($"Test failed: {name}.");
}
