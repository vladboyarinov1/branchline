using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;

namespace Branchline.Windows;

internal sealed class TerminalDisplaySession : VirtualTerminal.Session.TerminalSession
{
    internal const int ScrollbackLines = 1_200;
    private readonly TerminalSession pty;
    private volatile bool ended;

    internal TerminalDisplaySession(TerminalSession pty, string title, int columns, int rows)
    {
        this.pty = pty;
        Title = title;
        Buffer.SetScrollbackMax(ScrollbackLines);
        InternalDecoder.Options.AllowClipboard = false;
        InternalDecoder.SendOutput = Write;
        base.Resize((ushort)columns, (ushort)rows, pushScrollback: false);
    }

    internal bool Ended => ended;
    internal string? Error { get; private set; }

    internal async Task DrainAsync(bool isTask, CancellationToken cancellationToken = default)
    {
        try
        {
            await foreach (var output in pty.ReadOutputAsync(cancellationToken).ConfigureAwait(false))
                ApplyOutput(output);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            Error = ex.Message;
        }
        finally
        {
            ApplyOutput(isTask && pty.ExitCode is { } code
                ? Encoding.UTF8.GetBytes($"\r\nnpm exited with code {code}.\r\n")
                : "\r\nSession ended.\r\n"u8);
            ended = true;
        }
    }

    internal string ReadScreen()
    {
        lock (Buffer.SyncRoot)
            return Buffer.GetAllText();
    }

    internal void ApplyOutput(ReadOnlySpan<byte> output)
    {
        lock (Buffer.SyncRoot)
        {
            // The WPF control assigns its display options when attached. Keep OSC 52 disabled
            // regardless of the active view. Clipboard remains a direct user action in the control.
            InternalDecoder.Options.AllowClipboard = false;
            InternalDecoder.Write(output);
            InternalDecoder.Flush();
        }
        NotifyBufferUpdated();
    }

    public override void Resize(ushort columns, ushort rows, bool pushScrollback = true)
    {
        columns = Math.Clamp(columns, (ushort)1, (ushort)500);
        rows = Math.Clamp(rows, (ushort)1, (ushort)160);
        base.Resize(columns, rows, pushScrollback);
        if (Ended) return;
        try { pty.Resize(columns, rows); }
        catch (Exception ex) when (ex is ObjectDisposedException or Win32Exception or COMException)
        {
            Error = ex.Message;
        }
    }

    public override void Write(ReadOnlySpan<byte> data)
    {
        if (!Ended && !data.IsEmpty)
            _ = SendAsync(data.ToArray());
    }

    // ShellTab owns the pseudoconsole and closes it before disposing this screen.
    protected override void Dispose(bool disposing) { }

    private async Task SendAsync(byte[] data)
    {
        try { await pty.WriteAsync(data).ConfigureAwait(false); }
        catch (Exception ex) when (ex is ChannelClosedException or ObjectDisposedException or IOException)
        {
            if (!Ended && pty.ExitCode is null) Error = ex.Message;
        }
    }
}
