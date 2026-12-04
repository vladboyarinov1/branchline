namespace Branchline.Core;

public static class DemoRepository
{
    public static async Task<string> CreateAsync(string root, CancellationToken token = default)
    {
        root = Path.GetFullPath(root);
        var worktree = Path.Combine(root, ".git");
        if (File.Exists(Path.Combine(worktree, "branchline-demo"))) return root;
        if (Directory.Exists(root) || File.Exists(root))
            throw new GitException("The demo folder already exists. Choose a new location for the demo.");

        var parent = Path.GetDirectoryName(root) ?? throw new GitException("Choose a folder for the demo.");
        Directory.CreateDirectory(parent);
        // Construct the demo in a sibling directory so cancellation cannot leave a half-built workspace.
        var staging = Path.Combine(parent, $".branchline-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            await GitAsync("init", "--template=", "-b", "main", "-q");
            await GitAsync("config", "user.name", "Branchline Demo");
            await GitAsync("config", "user.email", "demo@example.invalid");
            await GitAsync("config", "commit.gpgsign", "false");
            await GitAsync("config", "core.autocrlf", "false");
            await GitAsync("config", "core.hooksPath", ".git/branchline-demo-hooks");

            await WriteAsync("README.md", "# Signalboard\n\nA sample project for reviewing Git changes.\n");
            await WriteAsync("src/status.ts", "export function badge(count: number): string {\n  return `${count} alerts`;\n}\n");
            await CommitAsync("Start the Signalboard project");

            await GitAsync("switch", "-c", "feature/keyboard");
            await WriteAsync("src/keys.ts", "export const keys = { search: 'Ctrl+F', close: 'Escape' };\n");
            await CommitAsync("Add keyboard navigation");

            await GitAsync("switch", "main");
            await WriteAsync("docs/setup.md", "# Setup\n\nOpen the dashboard and check the alert count.\n");
            await CommitAsync("Document the dashboard setup");
            await GitAsync("merge", "--no-ff", "-m", "Merge keyboard navigation", "feature/keyboard");
            await GitAsync("tag", "--no-sign", "v0.1.0");

            const string origin = "./.git/branchline-demo-origin.git";
            await GitAsync("init", "--template=", "--bare", "-b", "main", "-q", origin);
            await GitAsync("remote", "add", "origin", origin);
            await GitAsync("push", "--no-follow-tags", "--recurse-submodules=no", "-u", "origin", "main");

            await WriteAsync("src/status.ts", "export function badge(count: number): string {\n  const noun = count === 1 ? 'alert' : 'alerts';\n  return `${count} ${noun}`;\n}\n");
            await CommitAsync("Use singular copy for one alert");

            await WriteAsync("src/status.ts", "export function badge(count: number): string {\n  if (count === 0) return 'No alerts';\n  const noun = count === 1 ? 'alert' : 'alerts';\n  return `${count} ${noun}`;\n}\n");
            await WriteAsync("docs/setup.md", "# Setup\n\nOpen the dashboard and check the alert count.\nAn empty dashboard displays **No alerts**.\n");
            await GitAsync("add", "--", "docs/setup.md");
            await WriteAsync("src/status.test.ts", "import { badge } from './status';\n\nconsole.assert(badge(0) === 'No alerts');\nconsole.assert(badge(1) === '1 alert');\n");
            await WriteAsync(".git/branchline-demo", "Branchline demonstration repository\n");
            token.ThrowIfCancellationRequested();
            try { Directory.Move(staging, root); }
            catch (IOException) when (File.Exists(Path.Combine(worktree, "branchline-demo"))) { }
            return root;
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                if (OperatingSystem.IsWindows())
                    foreach (var file in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
                        File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
                Directory.Delete(staging, recursive: true);
            }
        }

        async Task GitAsync(params string[] arguments)
        {
            var result = await GitProcess.RunAsync(staging, ["-c", "core.hooksPath=.git/branchline-demo-hooks", "-c", "commit.gpgsign=false",
                .. arguments], token, write: true).ConfigureAwait(false);
            if (result.ExitCode != 0) throw new GitException($"Couldn't prepare the Branchline demo. {result.Error.Trim()}", result.ExitCode);
        }

        async Task WriteAsync(string relativePath, string content)
        {
            var path = Path.Combine(staging, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, content, token).ConfigureAwait(false);
        }

        async Task CommitAsync(string message)
        {
            await GitAsync("add", "-A");
            await GitAsync("commit", "-q", "-m", message);
        }
    }
}
