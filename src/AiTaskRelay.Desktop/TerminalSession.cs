using System.Text;
using Avalonia.Threading;
using Porta.Pty;
using XTerm.Options;

namespace AiTaskRelay.Desktop;

/// <summary>
/// One chat's terminal: a long-running shell on a Windows pseudo console (ConPTY) and the VT emulator that holds its screen and
/// scrollback. Output is fed to the emulator on the UI thread; input goes to the shell as the bytes a terminal would send.
/// Porta.Pty puts the shell in a job object, so ending the session ends the whole process tree.
/// </summary>
internal sealed class TerminalSession : IDisposable
{
    private const int Scrollback = 5000;
    private IPtyConnection? _pty;
    private bool _disposed, _starting;
    private string _pending = ""; // typed while the shell was starting

    public TerminalSession(int cols = 100, int rows = 30)
    {
        Screen = new XTerm.Terminal(new TerminalOptions { Cols = cols, Rows = rows, Scrollback = Scrollback });
        Screen.DataReceived += (_, args) => Send(args.Data); // replies to queries (cursor position, device attributes), pastes
    }

    public XTerm.Terminal Screen { get; }
    public bool Running => _pty is not null || _starting;
    /// <summary>Raised on the UI thread after output changed the screen.</summary>
    public event Action? Changed;

    public async Task StartAsync(TerminalShell shell, string folder)
    {
        if (Running || _disposed)
            return;
        _starting = true;
        try
        {
            // Children inherit "ignore Ctrl+C" from a launcher that set it (test hosts, some shortcuts); clear it so Ctrl+C interrupts.
            SetConsoleCtrlHandler(IntPtr.Zero, false);
            var pty = await PtyProvider.SpawnAsync(new PtyOptions
            {
                Name = "AiTaskRelay",
                App = shell.Path,
                CommandLine = shell.Arguments,
                Cwd = Directory.Exists(folder) ? folder : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Cols = Screen.Cols,
                Rows = Screen.Rows,
                Environment = new Dictionary<string, string>(),
            }, CancellationToken.None);
            if (_disposed)
            {
                pty.Kill();
                pty.Dispose();
                return;
            }
            _pty = pty;
            Send(_pending);
            _pending = "";
            pty.ProcessExited += (_, args) => Dispatcher.UIThread.Post(() => Ended(pty, $"\r\n[{shell.Name} exited with code {args.ExitCode}. Press Enter to start it again.]\r\n"));
            _ = Task.Run(() => ReadAsync(pty));
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
            Screen.Write($"Could not start {shell.Name}: {error.Message}\r\n");
            Changed?.Invoke();
        }
        finally { _starting = false; }
    }

    private async Task ReadAsync(IPtyConnection pty)
    {
        var buffer = new byte[16384];
        try
        {
            int read;
            while ((read = await pty.ReaderStream.ReadAsync(buffer)) > 0)
            {
                var chunk = buffer[..read];
                Dispatcher.UIThread.Post(() =>
                {
                    Screen.Write(chunk.AsSpan());
                    Changed?.Invoke();
                });
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { } // the pipe closes when the shell ends
    }

    private void Ended(IPtyConnection pty, string note)
    {
        if (_pty != pty)
            return;
        _pty = null;
        pty.Dispose();
        if (_disposed)
            return;
        Screen.Write(note);
        Changed?.Invoke();
    }

    public void Send(string text)
    {
        if (_pty is not { } pty)
        {
            if (_starting)
                _pending += text;
            return;
        }
        if (text.Length == 0)
            return;
        try
        {
            pty.WriterStream.Write(Encoding.UTF8.GetBytes(text));
            pty.WriterStream.Flush();
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { } // the shell just ended; Ended reports it
    }

    public void Resize(int cols, int rows)
    {
        if (cols < 2 || rows < 1 || (cols == Screen.Cols && rows == Screen.Rows))
            return;
        Screen.Resize(cols, rows);
        try { _pty?.Resize(cols, rows); }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) { }
        Changed?.Invoke();
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_pty is { } pty)
        {
            _pty = null;
            try { pty.Kill(); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            pty.Dispose();
        }
        Screen.Dispose();
    }
}
