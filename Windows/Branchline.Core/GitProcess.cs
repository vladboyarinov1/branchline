using System.Buffers;
using System.Diagnostics;
using System.Text;

namespace Branchline.Core;

internal static class GitProcess
{
    private const int DefaultOutputLimit = 8 * 1024 * 1024;
    private const int ErrorLimit = 512 * 1024;

    internal readonly record struct Result(int ExitCode, string Text, string Error);

    internal static async Task<Result> RunAsync(string root, IReadOnlyList<string> arguments,
        CancellationToken cancellationToken, byte[]? input = null, string? index = null,
        int limit = DefaultOutputLimit, bool write = false, Action<byte[]>? binary = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(FindExecutable())
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("--no-pager");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var variable in new[] { "GIT_DIR", "GIT_COMMON_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_PREFIX" })
            start.Environment.Remove(variable);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["LC_ALL"] = "C";
        if (!write) start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        if (index is not null) start.Environment["GIT_INDEX_FILE"] = index;

        using var process = new Process { StartInfo = start };
        try { process.Start(); }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new GitException("Couldn't start Git. Install Git for Windows and make sure Git is available in PATH.", inner: error);
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var terminate = stop.Token.Register(() => Kill(process));
        var stdout = ReadAsync(process.StandardOutput.BaseStream, limit, stop, binary);
        var stderr = ReadAsync(process.StandardError.BaseStream, ErrorLimit, stop);
        var stdin = WriteInputAsync(process, input, stop.Token);

        try
        {
            await Task.WhenAll(stdout, stderr, stdin, process.WaitForExitAsync()).ConfigureAwait(false);
        }
        catch when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new Result(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
    }

    private static async Task<string> ReadAsync(Stream stream, int limit, CancellationTokenSource stop, Action<byte[]>? binary = null)
    {
        using var output = new MemoryStream(Math.Min(8_192, limit));
        var buffer = ArrayPool<byte>.Shared.Rent(16_384);
        try
        {
            while (true)
            {
                var count = await stream.ReadAsync(buffer.AsMemory(), stop.Token).ConfigureAwait(false);
                if (count == 0 && binary != null) { binary(output.ToArray()); return ""; }
                if (count == 0) return Encoding.UTF8.GetString(output.GetBuffer().AsSpan(0, (int)output.Length));
                if (output.Length + count > limit)
                {
                    stop.Cancel();
                    throw new GitException($"Git output exceeded the {limit / 1024:N0} KiB limit.");
                }
                output.Write(buffer, 0, count);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static async Task WriteInputAsync(Process process, byte[]? input, CancellationToken token)
    {
        try
        {
            if (input is not null)
                await process.StandardInput.BaseStream.WriteAsync(input, token).ConfigureAwait(false);
        }
        catch (IOException) { /* Git can close stdin early. Its exit code supplies the error. */ }
        finally { process.StandardInput.Close(); }
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
    }

    private static string FindExecutable()
    {
        if (!OperatingSystem.IsWindows()) return "git";
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator,
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var path = Path.Combine(directory.Trim('"'), "git.exe");
            if (File.Exists(path)) return Path.GetFullPath(path);
        }
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                     Environment.SpecialFolder.LocalApplicationData })
        {
            var path = Path.Combine(Environment.GetFolderPath(folder), folder == Environment.SpecialFolder.LocalApplicationData
                ? "Programs/Git/cmd/git.exe" : "Git/cmd/git.exe");
            if (File.Exists(path)) return Path.GetFullPath(path);
        }
        return "git.exe";
    }
}
