using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using Branchline.Windows;
using VirtualTerminal;
using VirtualTerminal.Buffer;
using VirtualTerminal.Input;

if (args is ["--fullscreen-fixture"])
{
    FullscreenFixture.Run();
    return;
}

VerifyDecoder();
if (!OperatingSystem.IsWindows())
{
    Console.WriteLine("ConPTY process tests require Windows.");
    return;
}

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
await VerifyShellAsync(timeout.Token);
await VerifyFullscreenAsync(timeout.Token);

static void VerifyDecoder()
{
    using var buffer = new TerminalScreenBuffer(40, 10);
    using var decoder = new TerminalDecoder(buffer);
    decoder.Write("main screen\r\n"u8);
    decoder.Write("\x1b[?10"u8);
    decoder.Write("49h\x1b[2J\x1b[2;4H\x1b[38;2;32;120;220m"u8);
    decoder.Write("full screen"u8);
    Require(buffer.IsAlternate, "Alternate screen mode was not enabled.");
    Require(buffer.GetCell(1, 3).Character.Value == 'f', "Text did not land on the requested screen cell.");
    Require(buffer.GetCell(1, 3).Style != buffer.GetCell(1, 2).Style, "The true-color attribute was lost.");
    Require(!buffer.GetAllText().Contains("main screen", StringComparison.Ordinal), "Main scrollback leaked into the alternate screen.");
    decoder.Write("\x1b[?1h"u8);
    Require(KeyboardEncoder.Encode(TerminalKey.Up, TerminalModifier.None, in decoder.State.Modes) == "\x1bOA",
        "Application cursor mode must send the application Up sequence.");
    decoder.Resize(90, 30);
    Require(buffer.Columns == 90 && buffer.Rows == 30, "Decoder resize did not reach the alternate screen.");
    decoder.Write("\x1b[?1049l"u8);
    Require(!buffer.IsAlternate && buffer.GetAllText().Contains("main screen", StringComparison.Ordinal), "Leaving full screen did not restore the main content.");
    Console.WriteLine("VT decoder passed alternate screen, split escape sequence, cursor positioning, true color, and resize.");
}

static async Task VerifyShellAsync(CancellationToken token)
{
    await using var terminal = TerminalSession.Start(Path.GetTempPath(), columns: 80, rows: 24);
    using var display = new TerminalDisplaySession(terminal, "Shell", 80, 24);
    var drain = display.DrainAsync(isTask: false, token);
    try
    {
        await WaitForAsync(() => display.ReadScreen().TrimEnd().EndsWith('>'), token);
        display.Resize(110, 30);
        var marker = $"BRANCHLINE-PTY-PASS-{Guid.NewGuid():N}";
        await terminal.WriteAsync($"echo {marker}\r", token);
        await WaitForAsync(() => HasLine(display, marker), token);
        await terminal.WriteAsync("exit\r", token);
        await drain.WaitAsync(token);
        Require(terminal.ExitCode == 0, "Shell did not exit successfully.");
        Console.WriteLine("ConPTY accepted a shell command, preserved its output after resize, and reported exit code zero.");
    }
    catch
    {
        Console.Error.WriteLine(display.ReadScreen());
        throw;
    }
    finally
    {
        await terminal.DisposeAsync();
        await drain;
    }
}

static async Task VerifyFullscreenAsync(CancellationToken token)
{
    var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Could not locate the terminal test executable.");
    var fixtureArguments = Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
        ? $"\"{Assembly.GetExecutingAssembly().Location}\" --fullscreen-fixture"
        : "--fullscreen-fixture";
    await using var terminal = TerminalSession.StartCommand(Path.GetTempPath(), executable, fixtureArguments, 80, 24);
    using var display = new TerminalDisplaySession(terminal, "Fullscreen", 80, 24);
    var drain = display.DrainAsync(isTask: false, token);
    try
    {
        await WaitForAsync(() => HasLine(display, FullscreenFixture.MainScreen), token);
        display.Write("f"u8);
        await WaitForAsync(() => display.Buffer.IsAlternate && HasLine(display, FullscreenFixture.Ready), token);
        Require(!HasLine(display, FullscreenFixture.MainScreen), "Original scrollback appeared in the alternate screen.");
        var clipboardRequests = 0;
        ((TerminalDecoder)display.Decoder).ClipboardRequested += (_, _) => clipboardRequests++;
        display.ApplyOutput("\x1b]52;c;?\x07"u8);
        Require(clipboardRequests == 0, "Terminal output could access the system clipboard.");

        display.Resize(100, 30);
        display.Write("\x1b[A"u8);
        await WaitForAsync(() => HasLine(display, FullscreenFixture.Done), token);
        await drain.WaitAsync(token);
        Require(terminal.ExitCode == 0 && !display.Buffer.IsAlternate && HasLine(display, FullscreenFixture.MainScreen),
            "Full-screen input, native resize, or restoration of the main view failed.");
        Console.WriteLine("Native fullscreen fixture passed alternate buffer, keyboard input, resize, OSC clipboard blocking, and return to the shell screen.");
    }
    catch
    {
        Console.Error.WriteLine(display.ReadScreen());
        throw;
    }
    finally
    {
        await terminal.DisposeAsync();
        await drain;
    }
}

static bool HasLine(TerminalDisplaySession display, string text) =>
    display.ReadScreen().Split('\n').Any(line => line.Trim() == text);

static async Task WaitForAsync(Func<bool> ready, CancellationToken token)
{
    while (!ready()) await Task.Delay(20, token);
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

internal static class FullscreenFixture
{
    internal const string Ready = "BRANCHLINE-FULLSCREEN-READY";
    internal const string Done = "BRANCHLINE-FULLSCREEN-DONE";
    internal const string MainScreen = "BRANCHLINE-PRIMARY-SCREEN";
    private const uint ProcessedOutput = 0x0001;
    private const uint VirtualTerminalOutput = 0x0004;
    private const uint CookedInput = 0x0007;
    private const uint VirtualTerminalInput = 0x0200;

    internal static void Run()
    {
        var output = GetStdHandle(-11);
        var input = GetStdHandle(-10);
        if (!GetConsoleMode(output, out var outputMode) || !GetConsoleMode(input, out var inputMode) ||
            !SetConsoleMode(output, outputMode | ProcessedOutput | VirtualTerminalOutput) ||
            !SetConsoleMode(input, (inputMode & ~CookedInput) | VirtualTerminalInput))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not enable raw terminal mode.");

        Console.Write($"{MainScreen}\r\n");
        try
        {
            using var stream = Console.OpenStandardInput();
            if (stream.ReadByte() != 'f')
                throw new InvalidOperationException("The terminal did not send the fullscreen action.");
            Console.Write($"\x1b[?1049h\x1b[2J\x1b[?25l\x1b[3;4H\x1b[32m{Ready}\x1b[0m\r\n");
            if (stream.ReadByte() != 27 || stream.ReadByte() != '[' || stream.ReadByte() != 'A')
                throw new InvalidOperationException("The terminal did not send the Up key sequence.");
            if (!SpinWait.SpinUntil(() => Console.WindowWidth == 100 && Console.WindowHeight == 30, TimeSpan.FromSeconds(2)))
                throw new InvalidOperationException($"Unexpected native dimensions: {Console.WindowWidth}×{Console.WindowHeight}.");
        }
        finally
        {
            Console.Write("\x1b[?25h\x1b[?1049l");
            _ = SetConsoleMode(input, inputMode);
            _ = SetConsoleMode(output, outputMode);
        }
        Console.Write($"\r\n{Done}\r\n");
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int standardHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetConsoleMode(nint handle, out uint mode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleMode(nint handle, uint mode);
}
