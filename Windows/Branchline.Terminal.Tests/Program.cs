using Branchline.Windows;
using System.Text;
using System.Text.Json;

if (!OperatingSystem.IsWindows())
    throw new PlatformNotSupportedException("The ConPTY smoke test must run on Windows.");

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
var terminal = TerminalSession.Start(Path.GetTempPath(), columns: 80, rows: 24);
var transcript = new TerminalTranscript();
var rawOutput = new StringBuilder();
var marker = $"BRANCHLINE-PTY-PASS-{Guid.NewGuid():N}";
var sentCommand = false;
var receivedOutput = false;

try
{
    await foreach (var chunk in terminal.ReadOutputAsync(timeout.Token))
    {
        if (rawOutput.Length < 32_768)
            rawOutput.Append(chunk.AsSpan(0, Math.Min(chunk.Length, 32_768 - rawOutput.Length)));
        transcript.Append(chunk);
        var text = transcript.ToString();

        if (!sentCommand && text.TrimEnd().EndsWith('>'))
        {
            // PowerShell initializes its input editor after establishing the prompt.
            sentCommand = true;
            terminal.Resize(110, 30);
            transcript.ViewportRows = 30;
            await terminal.WriteAsync($"echo {marker}\r", timeout.Token);
            continue;
        }
        if (receivedOutput) continue;

        // The shell can echo typed input. Require an entire line with the command's result.
        receivedOutput = text.Split('\n').Any(line => line.Trim() == marker);
        if (receivedOutput)
            await terminal.WriteAsync("exit\r", timeout.Token);
    }

    if (!receivedOutput)
        throw new InvalidOperationException(sentCommand
            ? "The shell exited before printing the test marker."
            : "The shell exited before drawing its initial prompt.");

    Console.WriteLine("ConPTY received a command, printed the expected output, and exited after resize.");
}
catch
{
    Console.Error.WriteLine(transcript.ToString());
    Console.Error.WriteLine(JsonSerializer.Serialize(rawOutput.ToString()));
    throw;
}
finally
{
    await terminal.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
}
