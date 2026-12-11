using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace AiTaskRelay.Desktop;

/// <summary>
/// The terminal panel: PowerShell in the chat's folder, typed into on its own prompt line like a console. Each chat has its own
/// terminal (output, folder, history, running command); switching chats switches terminals, and a command keeps running behind.
/// Ctrl+C copies a selection or stops the running command, Ctrl+L clears, Up/Down recall earlier commands.
/// shortcut: each command is its own process that reports its final folder, so `cd` carries over but variables and functions do
/// not, and full-screen programs (vim, less) do not work; a real terminal needs ConPTY and a terminal control.
/// </summary>
public sealed partial class DemoWindow
{
    private const int TerminalLimit = 200_000;
    private const string FolderMarker = "\u0001RELAY-CWD:";
    private readonly Dictionary<string, TerminalSession> _terminals = [];
    private bool _sideResized;

    private sealed class TerminalSession(string folder)
    {
        public StringBuilder Text { get; } = new();
        public string Folder { get; set; } = folder;
        public Process? Process { get; set; }
        public List<string> History { get; } = [];
        public int Recall { get; set; }
    }

    private TerminalSession Terminal
    {
        get
        {
            var key = _chatHistory?.ChatId ?? "";
            if (!_terminals.TryGetValue(key, out var terminal))
                _terminals[key] = terminal = new(LinkActions.BaseFolder ?? Environment.CurrentDirectory);
            return terminal;
        }
    }

    private void SetUpTerminal() => TerminalInput.AddHandler(KeyDownEvent, TerminalKeyDown, RoutingStrategies.Tunnel);

    /// <summary>Shows the right side when either panel is open, splitting it between them when both are.</summary>
    private void LayoutSidePanels()
    {
        var (changes, terminal) = (ChangesPanel.IsVisible, TerminalPanel.IsVisible);
        SidePanels.IsVisible = changes || terminal;
        SideSplitter.IsVisible = changes && terminal;
        SideStack.RowDefinitions[0].Height = changes ? GridLength.Star : new GridLength(0);
        SideStack.RowDefinitions[2].Height = terminal ? GridLength.Star : new GridLength(0);
    }

    private void ResizeSidePanels(object? sender, VectorEventArgs args)
    {
        _sideResized = true;
        SidePanels.Width = Math.Clamp(SidePanels.Width - args.Vector.X, 280, Math.Max(280, Workspace.Bounds.Width - 360));
    }

    private void ToggleTerminal(object? sender, RoutedEventArgs args) => ShowTerminal(!TerminalPanel.IsVisible);

    private void ShowTerminal(bool show)
    {
        TerminalPanel.IsVisible = show;
        TerminalToggle.Classes.Set("drawerOpen", show);
        LayoutSidePanels();
        if (!show)
            return;
        RenderTerminal();
        TerminalInput.Focus();
    }

    // A click in the terminal's empty space puts the caret on the prompt line, unless it ended a text selection.
    private void FocusTerminal(object? sender, PointerReleasedEventArgs args)
    {
        if (string.IsNullOrEmpty(TerminalOutput.SelectedText))
            TerminalInput.Focus();
    }

    private void CopyCode(object? sender, RoutedEventArgs args) => RunAction(async () =>
    {
        if ((sender as Control)?.DataContext is MarkdownText.Block block && Clipboard is { } clipboard)
            await clipboard.SetTextAsync(block.Text);
    });

    private void RunCode(object? sender, RoutedEventArgs args)
    {
        if ((sender as Control)?.DataContext is MarkdownText.Block block)
        {
            ShowTerminal(true);
            RunInTerminal(Terminal, block.Text);
        }
    }

    private void TerminalKeyDown(object? sender, KeyEventArgs args)
    {
        var terminal = Terminal;
        var control = args.KeyModifiers == KeyModifiers.Control;
        switch (args.Key)
        {
            case Key.Enter when args.KeyModifiers == KeyModifiers.None:
                var command = TerminalInput.Text ?? "";
                TerminalInput.Text = "";
                if (command.Trim().Length > 0)
                {
                    terminal.History.Remove(command);
                    terminal.History.Add(command);
                }
                terminal.Recall = terminal.History.Count;
                RunInTerminal(terminal, command);
                break;
            case Key.C when control && TerminalInput.SelectionEnd != TerminalInput.SelectionStart:
                return; // the line's own copy
            case Key.C when control && !string.IsNullOrEmpty(TerminalOutput.SelectedText):
                _ = Clipboard?.SetTextAsync(TerminalOutput.SelectedText);
                break;
            case Key.C when control:
                if (terminal.Process is not null)
                    StopTerminalProcess(terminal);
                else
                    Append(terminal, $"{Prompt(terminal)}{TerminalInput.Text}^C\n");
                TerminalInput.Text = "";
                break;
            case Key.L when control:
                terminal.Text.Clear();
                RenderTerminal();
                break;
            case Key.Up or Key.Down when args.KeyModifiers == KeyModifiers.None && terminal.History.Count > 0:
                terminal.Recall = Math.Clamp(terminal.Recall + (args.Key == Key.Up ? -1 : 1), 0, terminal.History.Count);
                TerminalInput.Text = terminal.Recall < terminal.History.Count ? terminal.History[terminal.Recall] : "";
                TerminalInput.CaretIndex = TerminalInput.Text.Length;
                break;
            default:
                return;
        }
        args.Handled = true;
    }

    private static string Prompt(TerminalSession terminal) => $"PS {terminal.Folder}> ";

    private void RunInTerminal(TerminalSession terminal, string command)
    {
        if (terminal.Process is not null)
        {
            Append(terminal, "A command is still running. Press Ctrl+C to stop it.\n");
            return;
        }
        Append(terminal, Prompt(terminal) + command + "\n");
        if (command.Trim().Length == 0)
            return;
        if (!Directory.Exists(terminal.Folder))
            terminal.Folder = LinkActions.BaseFolder ?? Environment.CurrentDirectory;
        // The system PowerShell by full path, so a powershell.exe planted in the project is never the one started.
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            WorkingDirectory = terminal.Folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        var script = "[Console]::OutputEncoding=[Text.Encoding]::UTF8; try {\n" + command +
            $"\n}} finally {{ [Console]::Out.WriteLine('{FolderMarker}' + (Get-Location).ProviderPath) }}";
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script })
            start.ArgumentList.Add(argument);
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, data) => Post(terminal, data.Data);
        process.ErrorDataReceived += (_, data) => Post(terminal, data.Data);
        process.Exited += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            var code = process.ExitCode;
            process.Dispose();
            terminal.Process = null;
            if (code != 0)
                Append(terminal, $"[exit {code}]\n");
            else
                RenderTerminal();
        });
        try
        {
            process.Start();
            process.StandardInput.Close();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Append(terminal, $"Could not start PowerShell: {error.Message}\n");
            process.Dispose();
            return;
        }
        terminal.Process = process;
        RenderTerminal();
    }

    private void Post(TerminalSession terminal, string? line)
    {
        if (line is null)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (line.StartsWith(FolderMarker, StringComparison.Ordinal))
                terminal.Folder = line[FolderMarker.Length..];
            else
                Append(terminal, line + "\n");
        });
    }

    private void StopTerminal(object? sender, RoutedEventArgs args) => StopTerminalProcess(Terminal);

    private static void StopTerminalProcess(TerminalSession terminal)
    {
        try { terminal.Process?.Kill(entireProcessTree: true); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        terminal.Text.Append("^C\n");
    }

    /// <summary>Stops every chat's running command, when the window closes.</summary>
    private void StopTerminalProcess()
    {
        foreach (var terminal in _terminals.Values.Where(terminal => terminal.Process is not null))
            StopTerminalProcess(terminal);
    }

    private void ClearTerminal(object? sender, RoutedEventArgs args)
    {
        Terminal.Text.Clear();
        RenderTerminal();
    }

    private void Append(TerminalSession terminal, string text)
    {
        terminal.Text.Append(text);
        if (terminal.Text.Length > TerminalLimit)
            terminal.Text.Remove(0, terminal.Text.Length - TerminalLimit);
        RenderTerminal();
    }

    /// <summary>Shows the open chat's terminal; output from another chat's terminal is kept until that chat is opened.</summary>
    private void RenderTerminal()
    {
        if (!TerminalPanel.IsVisible)
            return;
        var terminal = Terminal;
        var follow = TerminalScroll.Offset.Y + TerminalScroll.Viewport.Height >= TerminalScroll.Extent.Height - 40;
        TerminalOutput.Text = terminal.Text.ToString().TrimEnd('\n');
        TerminalOutput.IsVisible = terminal.Text.Length > 0;
        var running = terminal.Process is not null;
        TerminalPrompt.Text = running ? "" : Prompt(terminal).TrimEnd();
        StopTerminalButton.IsEnabled = running;
        if (follow)
            Dispatcher.UIThread.Post(TerminalScroll.ScrollToEnd, DispatcherPriority.Background);
    }
}
