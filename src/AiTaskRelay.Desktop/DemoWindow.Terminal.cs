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
/// The terminal panel: runs one PowerShell command at a time in the project folder and shows its output live.
/// shortcut: each command is its own process, so `cd` and variables do not carry to the next one, and full-screen programs
/// (vim, less) do not work; a real terminal needs ConPTY and a terminal control.
/// </summary>
public sealed partial class DemoWindow
{
    private const int TerminalLimit = 200_000;
    private readonly StringBuilder _terminalText = new();
    private Process? _terminalProcess;
    private bool _sideResized;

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
        if (show)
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
            RunInTerminal(block.Text);
    }

    private void TerminalInputKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter || string.IsNullOrWhiteSpace(TerminalInput.Text))
            return;
        args.Handled = true;
        RunInTerminal(TerminalInput.Text);
        TerminalInput.Text = "";
    }

    private void RunInTerminal(string command)
    {
        ShowTerminal(true);
        if (_terminalProcess is not null)
        {
            AppendTerminal("A command is still running. Stop it first.\n");
            return;
        }
        var folder = LinkActions.BaseFolder ?? Environment.CurrentDirectory;
        AppendTerminal($"PS {folder}> {command}\n");
        // The system PowerShell by full path, so a powershell.exe planted in the project is never the one started.
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "[Console]::OutputEncoding=[Text.Encoding]::UTF8; " + command })
            start.ArgumentList.Add(argument);
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, data) => { if (data.Data is { } line) Dispatcher.UIThread.Post(() => AppendTerminal(line + "\n")); };
        process.ErrorDataReceived += (_, data) => { if (data.Data is { } line) Dispatcher.UIThread.Post(() => AppendTerminal(line + "\n")); };
        process.Exited += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            AppendTerminal($"[exit {process.ExitCode}]\n\n");
            process.Dispose();
            if (_terminalProcess == process)
                _terminalProcess = null;
            StopTerminalButton.IsEnabled = false;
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
            AppendTerminal($"Could not start PowerShell: {error.Message}\n\n");
            process.Dispose();
            return;
        }
        _terminalProcess = process;
        StopTerminalButton.IsEnabled = true;
    }

    private void StopTerminal(object? sender, RoutedEventArgs args) => StopTerminalProcess();

    private void StopTerminalProcess()
    {
        try { _terminalProcess?.Kill(entireProcessTree: true); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private void ClearTerminal(object? sender, RoutedEventArgs args)
    {
        _terminalText.Clear();
        TerminalOutput.Text = "";
    }

    private void AppendTerminal(string text)
    {
        _terminalText.Append(text);
        if (_terminalText.Length > TerminalLimit)
            _terminalText.Remove(0, _terminalText.Length - TerminalLimit);
        var follow = TerminalScroll.Offset.Y + TerminalScroll.Viewport.Height >= TerminalScroll.Extent.Height - 40;
        TerminalOutput.Text = _terminalText.ToString();
        if (follow)
            Dispatcher.UIThread.Post(TerminalScroll.ScrollToEnd, DispatcherPriority.Background);
    }
}
