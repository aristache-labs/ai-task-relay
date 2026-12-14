using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace AiTaskRelay.Desktop;

/// <summary>
/// The terminal panel: a real terminal (a shell on a pseudo console) in the chat's folder. Each chat has its own shell, started the
/// first time its terminal is shown; switching chats switches terminals and the others keep running. Every shell, with its
/// process tree, ends when the window closes. The shell is chosen in Settings → General; a change applies to new terminals.
/// </summary>
public sealed partial class DemoWindow
{
    private readonly Dictionary<string, TerminalSession> _terminals = [];
    private readonly IReadOnlyList<TerminalShell> _shells = TerminalShells.Find();
    private TerminalShell? _shell;
    private bool _sideResized;

    private TerminalSession Terminal
    {
        get
        {
            var key = _chatHistory?.ChatId ?? "";
            if (!_terminals.TryGetValue(key, out var terminal))
                _terminals[key] = terminal = new();
            return terminal;
        }
    }

    private void SetUpTerminal()
    {
        _shell = TerminalShells.Pick(_shells, null);
        TerminalShellPicker.ItemsSource = _shells;
        TerminalShellPicker.SelectedItem = _shell;
        TerminalShellPicker.SelectionChanged += (_, _) => _shell = TerminalShellPicker.SelectedItem as TerminalShell ?? _shell;
        TerminalScreen.StartRequested += StartTerminal;
    }

    /// <summary>Selects a saved shell if it is still installed; otherwise the default stays.</summary>
    private void RestoreShell(string? path)
    {
        if (TerminalShells.Pick(_shells, path) is { } shell)
            TerminalShellPicker.SelectedItem = _shell = shell;
    }

    /// <summary>Shows the right side when either panel is open, splitting it between them when both are.</summary>
    private void LayoutSidePanels()
    {
        var (changes, terminal) = (ChangesPanel.IsVisible || PlanPanel.IsVisible, TerminalPanel.IsVisible);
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
        TerminalScreen.Focus();
    }

    private void CopyCode(object? sender, RoutedEventArgs args) => RunAction(async () =>
    {
        if ((sender as Control)?.DataContext is MarkdownText.Block block && Clipboard is { } clipboard)
            await clipboard.SetTextAsync(block.Text);
    });

    /// <summary>Types a chat reply's command block into the open chat's terminal and presses Enter.</summary>
    private void RunCode(object? sender, RoutedEventArgs args)
    {
        if ((sender as Control)?.DataContext is not MarkdownText.Block block)
            return;
        ShowTerminal(true);
        TypeInTerminal(block.Text);
    }

    private void TypeInTerminal(string command) =>
        TerminalScreen.Type(command.ReplaceLineEndings("\r").TrimEnd('\r') + "\r");

    private void StopTerminal(object? sender, RoutedEventArgs args) => TerminalScreen.Type("\x03");

    private void StartTerminal()
    {
        if (_shell is null)
            Terminal.Screen.Write("No shell was found on this computer.\r\n");
        else
            _ = Terminal.StartAsync(_shell, LinkActions.BaseFolder ?? Environment.CurrentDirectory);
    }

    /// <summary>Ends every chat's shell and its process tree, when the window closes.</summary>
    private void StopTerminalProcess()
    {
        foreach (var terminal in _terminals.Values)
            terminal.Dispose();
        _terminals.Clear();
        TerminalScreen.Session = null;
    }

    /// <summary>Shows the open chat's terminal, starting its shell if it is not running; another chat's shell keeps running behind.</summary>
    private void RenderTerminal()
    {
        if (!TerminalPanel.IsVisible)
            return;
        var terminal = Terminal;
        TerminalScreen.Session = terminal;
        if (!terminal.Running)
            StartTerminal();
    }
}
