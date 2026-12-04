using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Branchline.Windows;

internal sealed record DeletedProjectFile(string Root, string RelativePath, string StoredPath);

internal static class ProjectActions
{
    private const int ManifestLimit = 512 * 1024;
    private const int DeletedPathLimit = 128 * 1024;
    private const string TrashDirectory = "branchline-trash";
    private const string DeletedExtension = ".deleted";

    internal static async Task<IReadOnlyList<string>> FindScriptsAsync(string root, CancellationToken token = default)
    {
        try
        {
            var manifest = ResolveWorktreePath(root, "package.json", existingFile: true);
            await using var input = File.OpenRead(manifest);
            if (input.Length is 0 or > ManifestLimit) return [];
            var bytes = new byte[input.Length];
            await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            var preamble = bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
            using var document = JsonDocument.Parse(bytes.AsMemory(preamble));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("scripts", out var scripts) || scripts.ValueKind != JsonValueKind.Object)
                return [];
            return scripts.EnumerateObject().Where(script => script.Value.ValueKind == JsonValueKind.String && ValidScriptName(script.Name))
                .Select(script => script.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    internal static string NpmTerminalCommand(string root, string script)
    {
        if (!ValidScriptName(script)) throw new IOException("Choose a valid npm script.");
        var powerShell = FindPowerShell();
        var (node, cli) = FindNpm();
        var arguments = string.Join(' ', new[] { cli, "run", "--", script }.Select(QuoteWindowsArgument));
        // Encode the program as one PowerShell argument. Paths and script names never become shell expressions.
        var program = $$"""
            function Decode-BranchlineArgument([string] $value) {
                [System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String($value))
            }
            $start = New-Object System.Diagnostics.ProcessStartInfo
            $start.FileName = Decode-BranchlineArgument '{{EncodeValue(node)}}'
            $start.WorkingDirectory = Decode-BranchlineArgument '{{EncodeValue(Path.GetFullPath(root))}}'
            $start.Arguments = Decode-BranchlineArgument '{{EncodeValue(arguments)}}'
            $start.UseShellExecute = $false
            $process = [System.Diagnostics.Process]::Start($start)
            try {
                $process.WaitForExit()
                Write-Host "`nnpm exited with code $($process.ExitCode)."
                exit $process.ExitCode
            } finally {
                $process.Dispose()
            }
            """;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(program));
        if (encoded.Length > 8_000) throw new IOException("The npm script name is too long to send to the terminal.");
        return $"& '{powerShell}' -NoLogo -NoProfile -EncodedCommand {encoded}";
    }

    internal static Task<DeletedProjectFile> MoveToTrashAsync(string root, string path, CancellationToken token = default) =>
        Task.Run(() => MoveToTrash(root, path), token);

    internal static Task RestoreAsync(DeletedProjectFile deleted, CancellationToken token = default) =>
        Task.Run(() => Restore(deleted), token);

    internal static Task<DeletedProjectFile?> FindLatestDeletionAsync(string root, CancellationToken token = default) =>
        Task.Run(() => FindLatestDeletion(root, token), token);

    private static DeletedProjectFile MoveToTrash(string root, string path)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var source = ResolveWorktreePath(root, path, existingFile: true);
        var directory = GetTrashDirectory(root, create: true);
        if (!string.Equals(Path.GetPathRoot(source), Path.GetPathRoot(directory), FilePathComparison))
            throw new IOException("This linked worktree stores its Git data on a different drive. No file was moved.");
        var relative = Path.GetRelativePath(root, source);
        var pathBytes = Encoding.UTF8.GetBytes(relative);
        if (pathBytes.Length > DeletedPathLimit) throw new IOException("The original path is too long to save for undo.");
        var id = DateTime.UtcNow.Ticks.ToString("D19", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N");
        var stored = Path.Combine(directory, id + DeletedExtension);
        var metadata = Path.ChangeExtension(stored, ".path");

        // Record where to restore the file before moving it. A failed move leaves the original in place.
        var created = false;
        try
        {
            using (var manifest = new FileStream(metadata, FileMode.CreateNew, FileAccess.Write))
            {
                created = true;
                manifest.Write(pathBytes);
                manifest.Flush(flushToDisk: true);
            }
            File.Move(source, stored);
        }
        catch
        {
            if (created) RemoveDeletionMetadata(stored);
            throw;
        }
        return new(root, relative, stored);
    }

    private static void Restore(DeletedProjectFile deleted)
    {
        var target = ResolveWorktreePath(deleted.Root, deleted.RelativePath, existingFile: false);
        var directory = GetTrashDirectory(deleted.Root, create: false);
        var stored = Path.GetFullPath(deleted.StoredPath);
        if (!string.Equals(Path.GetDirectoryName(stored), directory, FilePathComparison))
            throw new IOException("The deleted file no longer belongs to this worktree.");
        CheckType(stored, directory: false);
        if (File.Exists(target) || Directory.Exists(target))
            throw new IOException("A file or folder already exists at the original location. Move it before undoing the deletion.");
        if (!string.Equals(Path.GetPathRoot(target), Path.GetPathRoot(stored), FilePathComparison))
            throw new IOException("The original file and its undo copy are on different drives.");
        File.Move(stored, target);
        RemoveDeletionMetadata(stored);
    }

    private static DeletedProjectFile? FindLatestDeletion(string root, CancellationToken token)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string directory;
        try { directory = GetTrashDirectory(root, create: false); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }

        DeletedProjectFile? latest = null;
        string? latestId = null;
        foreach (var stored in Directory.EnumerateFiles(directory, "*" + DeletedExtension))
        {
            token.ThrowIfCancellationRequested();
            var id = Path.GetFileNameWithoutExtension(stored);
            if (id.Length != 52 || id[19] != '-' ||
                !long.TryParse(id.AsSpan(0, 19), NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
                !Guid.TryParseExact(id.AsSpan(20), "N", out _) || string.CompareOrdinal(id, latestId) <= 0)
                continue;
            try
            {
                CheckType(stored, directory: false);
                var metadata = Path.ChangeExtension(stored, ".path");
                CheckType(metadata, directory: false);
                using var manifest = File.OpenRead(metadata);
                if (manifest.Length is 0 or > DeletedPathLimit) continue;
                var bytes = new byte[manifest.Length];
                manifest.ReadExactly(bytes);
                var relative = Encoding.UTF8.GetString(bytes);
                if (Path.IsPathRooted(relative) || relative.Contains('\0')) continue;
                latest = new(root, relative, stored);
                latestId = id;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return latest;
    }

    private static void RemoveDeletionMetadata(string stored)
    {
        try { File.Delete(Path.ChangeExtension(stored, ".path")); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static string ResolveWorktreePath(string root, string path, bool existingFile)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var full = Path.GetFullPath(path, root);
        var relative = Path.GetRelativePath(root, full);
        var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        if (Path.IsPathRooted(relative) || parts.Any(part => part is "" or "." or ".." ||
            part.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
            OperatingSystem.IsWindows() && (part.Contains(':') || part.EndsWith('.') || part.EndsWith(' '))))
        {
            throw new IOException("Choose a regular file inside the working tree.");
        }
        CheckDirectoryChain(Path.GetDirectoryName(full)!);
        if (existingFile) CheckType(full, directory: false);
        return full;
    }

    private static string GetTrashDirectory(string root, bool create)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var git = Path.Combine(root, ".git");
        var attributes = File.GetAttributes(git);
        if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("The Git directory is a link.");
        if (!attributes.HasFlag(FileAttributes.Directory))
        {
            var size = new FileInfo(git).Length;
            if (size is 0 or > 32_767) throw new IOException("Couldn't read this linked worktree's Git directory.");
            var pointer = File.ReadAllText(git).TrimEnd('\r', '\n');
            const string prefix = "gitdir: ";
            if (!pointer.StartsWith(prefix, StringComparison.Ordinal) || pointer.Length == prefix.Length)
                throw new IOException("Couldn't read this linked worktree's Git directory.");
            git = Path.GetFullPath(pointer[prefix.Length..], root);
        }
        CheckDirectoryChain(git);
        var directory = Path.Combine(git, TrashDirectory);
        if (create) Directory.CreateDirectory(directory);
        CheckType(directory, directory: true);
        return directory;
    }

    private static void CheckDirectoryChain(string path)
    {
        for (string? part = path; part is not null; part = Path.GetDirectoryName(part))
        {
            CheckType(part, directory: true);
            if (string.Equals(part, Path.GetPathRoot(part), FilePathComparison)) break;
        }
    }

    private static void CheckType(string path, bool directory)
    {
        var attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.ReparsePoint) || directory != attributes.HasFlag(FileAttributes.Directory))
            throw new IOException("Files and folders reached through a link cannot be moved or restored.");
    }

    private static StringComparison FilePathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool ValidScriptName(string name) => name.Length > 0 && !name.Any(char.IsControl);

    private static (string Node, string Cli) FindNpm()
    {
        var nodeName = OperatingSystem.IsWindows() ? "node.exe" : "node";
        var pathFolders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(path => path.Trim('"'));
        string[] standardFolders =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "nodejs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "nodejs")
        ];
        var directories = pathFolders.Concat(standardFolders).Where(Path.IsPathFullyQualified).Distinct();
        string? node = null;
        string? cli = null;
        foreach (var directory in directories)
        {
            var executable = Path.Combine(directory, nodeName);
            if (node is null && File.Exists(executable)) node = executable;
            var candidate = Path.Combine(directory, "node_modules", "npm", "bin", "npm-cli.js");
            if (cli is null && File.Exists(candidate)) cli = candidate;
            if (node is not null && cli is not null) break;
        }
        if (cli is null)
        {
            var candidate = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "npm", "node_modules", "npm", "bin", "npm-cli.js");
            if (File.Exists(candidate)) cli = candidate;
        }
        if (node is null || cli is null)
            throw new IOException("Couldn't find Node.js and npm. Install Node.js with npm and restart Branchline.");
        return (node, cli);
    }

    private static string EncodeValue(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    private static string FindPowerShell()
    {
        var system = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        var modern = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
        var path = new[] { system, modern }.FirstOrDefault(path => Path.IsPathFullyQualified(path) && File.Exists(path));
        if (path is null) throw new IOException("Running npm scripts requires PowerShell in Branchline's terminal.");
        return path.Replace("'", "''", StringComparison.Ordinal)
            .Replace("‘", "‘‘", StringComparison.Ordinal).Replace("’", "’’", StringComparison.Ordinal);
    }

    private static string QuoteWindowsArgument(string value)
    {
        var argument = new StringBuilder().Append('"');
        var backslashes = 0;
        foreach (var character in value)
        {
            if (character == '\\') { backslashes++; continue; }
            argument.Append('\\', character == '"' ? backslashes * 2 + 1 : backslashes).Append(character);
            backslashes = 0;
        }
        return argument.Append('\\', backslashes * 2).Append('"').ToString();
    }
}
