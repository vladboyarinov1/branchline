using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace Branchline.Windows;

public sealed class TerminalSession : IAsyncDisposable
{
    private readonly SafePseudoConsole console;
    private readonly FileStream input;
    private readonly SafeFileHandle output;
    private readonly WaitHandle processExited;
    private readonly RegisteredWaitHandle exitRegistration;
    private readonly Channel<string> outputQueue = Channel.CreateBounded<string>(
        new BoundedChannelOptions(32) { SingleReader = true, SingleWriter = true });
    private readonly Channel<string> inputQueue = Channel.CreateBounded<string>(
        new BoundedChannelOptions(32) { SingleReader = true });
    private readonly CancellationTokenSource stopOutputBackpressure = new();
    private readonly object lifecycle = new();
    private readonly Task inputPump;
    private readonly Task outputPump;
    private Task? shutdown;
    private long exitCode = -1;

    private TerminalSession(
        SafePseudoConsole console, FileStream input, SafeFileHandle output, SafeWaitHandle process)
    {
        this.console = console;
        this.input = input;
        this.output = output;
        processExited = new ProcessWaitHandle(process);

        // ConPTY requires independent readers and writers for its synchronous pipes.
        outputPump = Task.Factory.StartNew(
            PumpOutput, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        inputPump = Task.Factory.StartNew(
            PumpInput, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        lock (lifecycle)
        {
            exitRegistration = ThreadPool.RegisterWaitForSingleObject(
                processExited, (_, _) => HandleProcessExit(), null, Timeout.Infinite, executeOnlyOnce: true);
        }
    }

    internal int? ExitCode
    {
        get
        {
            long code = Volatile.Read(ref exitCode);
            return code < 0 ? null : unchecked((int)code);
        }
    }

    public static TerminalSession Start(string directory, int columns = 100, int rows = 24)
        => Start(directory, columns, rows, null);

    internal static TerminalSession StartCommand(string directory, string executable, string arguments, int columns, int rows)
        => Start(directory, columns, rows, (executable, arguments));

    private static TerminalSession Start(string directory, int columns, int rows, (string Path, string Arguments)? program)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
            throw new PlatformNotSupportedException("The terminal requires Windows 10 version 1809 or later.");

        var size = Coordinates.Create(columns, rows);
        SafeFileHandle? inputRead = null;
        SafeFileHandle? inputWrite = null;
        SafeFileHandle? outputRead = null;
        SafeFileHandle? outputWrite = null;
        SafePseudoConsole? console = null;
        SafeWaitHandle? process = null;
        FileStream? input = null;

        try
        {
            if (!Native.CreatePipe(out inputRead, out inputWrite, 0, 0) ||
                !Native.CreatePipe(out outputRead, out outputWrite, 0, 0))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not create terminal pipes.");

            var result = Native.CreatePseudoConsole(size, inputRead, outputWrite, 0, out var handle);
            Marshal.ThrowExceptionForHR(result);
            console = new SafePseudoConsole(handle);
            process = StartAttachedProcess(console, directory, program ?? FindShell());

            input = new FileStream(inputWrite, FileAccess.Write);
            var session = new TerminalSession(console, input, outputRead, process);
            inputWrite = null;
            outputRead = null;
            console = null;
            process = null;
            input = null;
            return session;
        }
        finally
        {
            // ConPTY owns separate handles for these two ends after the child has started.
            inputRead?.Dispose();
            outputWrite?.Dispose();
            outputRead?.Dispose();
            console?.Dispose();
            input?.Dispose();
            inputWrite?.Dispose();
            process?.Dispose();
        }
    }

    public IAsyncEnumerable<string> ReadOutputAsync(CancellationToken cancellationToken = default)
        => outputQueue.Reader.ReadAllAsync(cancellationToken);

    public ValueTask WriteAsync(string input, CancellationToken cancellationToken = default)
        => inputQueue.Writer.WriteAsync(input, cancellationToken);

    public void Resize(int columns, int rows)
    {
        var size = Coordinates.Create(columns, rows);
        lock (lifecycle)
        {
            if (shutdown is null)
                Marshal.ThrowExceptionForHR(Native.ResizePseudoConsole(console, size));
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (lifecycle)
            return new ValueTask(shutdown ??= Task.Run(CloseSessionAsync));
    }

    private void PumpOutput()
    {
        Exception? error = null;
        try
        {
            var decoder = Encoding.UTF8.GetDecoder();
            var buffer = new byte[4096];
            var characters = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
            while (true)
            {
                if (!Native.ReadFile(output, buffer, buffer.Length, out int bytesRead, 0))
                {
                    int failure = Marshal.GetLastPInvokeError();
                    if (failure is Native.BrokenPipe or Native.NoData or Native.PipeNotConnected) break;
                    throw new IOException("Could not read the terminal output.", new Win32Exception(failure));
                }

                // A zero-byte record on an open pipe is different from a broken pipe.
                if (bytesRead == 0) continue;
                var count = decoder.GetChars(buffer, 0, bytesRead, characters, 0, flush: false);
                if (count == 0) continue;
                var text = new string(characters, 0, count);
                if (outputQueue.Writer.TryWrite(text)) continue;
                try
                {
                    outputQueue.Writer.WriteAsync(text, stopOutputBackpressure.Token)
                        .AsTask().GetAwaiter().GetResult();
                }
                catch (OperationCanceledException) when (stopOutputBackpressure.IsCancellationRequested)
                {
                    // Closing a pseudoconsole can wait for its remaining output to be drained.
                }
            }
        }
        catch (IOException exception) when (!stopOutputBackpressure.IsCancellationRequested)
        {
            error = exception;
        }
        catch (IOException) { }
        finally
        {
            RecordExitCode();
            outputQueue.Writer.TryComplete(error);
        }
    }

    private void PumpInput()
    {
        Exception? error = null;
        try
        {
            while (inputQueue.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                while (inputQueue.Reader.TryRead(out var text))
                {
                    if (stopOutputBackpressure.IsCancellationRequested) return;
                    input.Write(Encoding.UTF8.GetBytes(text));
                    input.Flush();
                }
            }
        }
        catch (IOException exception) when (!stopOutputBackpressure.IsCancellationRequested)
        {
            error = exception;
        }
        catch (IOException) { }
        finally
        {
            inputQueue.Writer.TryComplete(error);
        }
    }

    private void HandleProcessExit()
    {
        lock (lifecycle)
        {
            if (shutdown is not null) return;
            RecordExitCode();
            shutdown = Task.Run(CloseSessionAsync);
        }
    }

    private void RecordExitCode()
    {
        if (Volatile.Read(ref exitCode) < 0 && processExited.WaitOne(0) &&
            Native.GetExitCodeProcess(processExited.SafeWaitHandle, out uint code))
            Volatile.Write(ref exitCode, code);
    }

    private async Task CloseSessionAsync()
    {
        stopOutputBackpressure.Cancel();
        inputQueue.Writer.TryComplete();
        exitRegistration.Unregister(null);

        try
        {
            console.Dispose();
            await Task.WhenAll(inputPump, outputPump).ConfigureAwait(false);
        }
        finally
        {
            output.Dispose();
            input.Dispose();
            processExited.Dispose();
            stopOutputBackpressure.Dispose();
        }
    }

    private static SafeWaitHandle StartAttachedProcess(
        SafePseudoConsole console, string directory, (string Path, string Arguments) program)
    {
        nuint bytes = 0;
        _ = Native.InitializeProcThreadAttributeList(0, 1, 0, ref bytes);
        if (bytes == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not size the terminal startup data.");

        var attributes = Marshal.AllocHGlobal(checked((nint)bytes));
        try
        {
            if (!Native.InitializeProcThreadAttributeList(attributes, 1, 0, ref bytes))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not initialize the terminal startup data.");

            try
            {
                if (!Native.UpdateProcThreadAttribute(attributes, 0, Native.PseudoConsoleAttribute,
                        console.DangerousGetHandle(), (nuint)IntPtr.Size, 0, 0))
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not attach the terminal to a shell.");

                var startup = new StartupInfoEx
                {
                    Startup = new StartupInfo
                    {
                        Size = Marshal.SizeOf<StartupInfoEx>(),
                        // Null standard handles let ConPTY supply its console handles, even if the host is redirected.
                        Flags = Native.UseStdHandles
                    },
                    Attributes = attributes
                };
                var commandLine = new StringBuilder($"\"{program.Path}\" {program.Arguments}");
                if (!Native.CreateProcess(program.Path, commandLine, 0, 0, false, Native.ExtendedStartupInfo,
                        0, directory, ref startup, out var process))
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not start the terminal shell.");

                _ = Native.CloseHandle(process.Thread);
                return new SafeWaitHandle(process.Process, ownsHandle: true);
            }
            finally
            {
                Native.DeleteProcThreadAttributeList(attributes);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(attributes);
        }
    }

    private static (string Path, string Arguments) FindShell()
    {
        var modern = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
        if (File.Exists(modern))
            return (modern, "-NoLogo");

        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var windowsPowerShell = Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe");
        return File.Exists(windowsPowerShell)
            ? (windowsPowerShell, "-NoLogo")
            : (Path.Combine(system, "cmd.exe"), "");
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Coordinates
    {
        private readonly short x;
        private readonly short y;

        private Coordinates(short x, short y)
        {
            this.x = x;
            this.y = y;
        }

        public static Coordinates Create(int columns, int rows) =>
            new(checked((short)Math.Clamp(columns, 1, short.MaxValue)),
                checked((short)Math.Clamp(rows, 1, short.MaxValue)));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow, ReservedSize;
        public nint ReservedData, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo Startup;
        public nint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process, Thread;
        public uint ProcessId, ThreadId;
    }

    private sealed class SafePseudoConsole : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafePseudoConsole(nint value) : base(ownsHandle: true) => SetHandle(value);

        protected override bool ReleaseHandle()
        {
            Native.ClosePseudoConsole(handle);
            return true;
        }
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(SafeWaitHandle process) => SafeWaitHandle = process;
    }

    private static class Native
    {
        internal const uint ExtendedStartupInfo = 0x00080000;
        internal const uint UseStdHandles = 0x00000100;
        internal const nuint PseudoConsoleAttribute = 0x00020016;
        internal const int BrokenPipe = 109;
        internal const int NoData = 232;
        internal const int PipeNotConnected = 233;

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CreatePipe(
            out SafeFileHandle read, out SafeFileHandle write, nint attributes, uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ReadFile(
            SafeFileHandle file, [Out] byte[] buffer, int bytesRequested, out int bytesRead, nint overlapped);

        [DllImport("kernel32.dll")]
        internal static extern int CreatePseudoConsole(
            Coordinates size, SafeFileHandle input, SafeFileHandle output, uint flags, out nint console);

        [DllImport("kernel32.dll")]
        internal static extern int ResizePseudoConsole(SafePseudoConsole console, Coordinates size);

        [DllImport("kernel32.dll")]
        internal static extern void ClosePseudoConsole(nint console);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool InitializeProcThreadAttributeList(
            nint attributes, uint count, uint flags, ref nuint bytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool UpdateProcThreadAttribute(
            nint attributes, uint flags, nuint attribute, nint value, nuint size, nint previous, nint returnSize);

        [DllImport("kernel32.dll")]
        internal static extern void DeleteProcThreadAttributeList(nint attributes);

        [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode,
            ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CreateProcess(
            string application, StringBuilder command, nint processAttributes, nint threadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, nint environment,
            string directory, ref StartupInfoEx startup, out ProcessInformation process);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetExitCodeProcess(SafeWaitHandle process, out uint exitCode);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CloseHandle(nint handle);
    }
}
