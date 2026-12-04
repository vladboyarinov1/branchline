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

    Console.WriteLine("PASS: repository discovery, unborn index, diffs, selection and index commits, literal paths, push preview, local push, stale push, fetch/update, history paging and filtering, refs, checkout, rename, Git hooks, output limit, cancellation, push retry and demo fixture.");
}
finally
{
    if (OperatingSystem.IsWindows())
        foreach (var file in Directory.EnumerateFiles(temp, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
    Directory.Delete(temp, recursive: true);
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
