using System.Diagnostics;
using AiTaskRelay.Core;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AiTaskRelay.Desktop;

/// <summary>Settings → Setup: what Live chat needs, with one button per fix. Checking only reads.</summary>
public sealed partial class DemoWindow
{
    private const int SetupTab = 4;
    private RealLiveChatBackend? _setupBackend;
    private CancellationTokenSource? _sandboxSetup;

    /// <summary>The Live chat backend, or a probe-only one in Demo; status reads never start a turn.</summary>
    private RealLiveChatBackend SetupBackend => _chatBackend as RealLiveChatBackend ?? (_setupBackend ??= new RealLiveChatBackend(ChatSettings.ExecutablesPath));

    /// <summary>Live chat opens Setup on its own when something blocks chat.</summary>
    private async Task OpenSetupIfNeeded()
    {
        if (_chatBackend is not RealLiveChatBackend)
            return;
        var items = await CheckSetup();
        if (items.Any(item => item.State is SetupState.Missing or SetupState.NeedsAction))
        {
            OpenSettings(this, new RoutedEventArgs());
            SettingsTabs.SelectedIndex = SetupTab;
        }
    }

    private void RunSetupCheck(object? sender, RoutedEventArgs args) => _ = CheckSetup();

    private async Task<IReadOnlyList<SetupItem>> CheckSetup()
    {
        SetupCheckButton.IsEnabled = false;
        SetupNote.Text = "Checking…";
        var backend = SetupBackend;
        var codex = backend.RefreshAsync(AgentKind.Codex);
        var claude = backend.RefreshAsync(AgentKind.Claude);
        var git = Task.Run(backend.Probe.GitFound);
        // The one network read in Setup: each CLI's latest official version, cached for hours; offline it is skipped.
        var latestCodex = LatestVersions.GetAsync(AgentKind.Codex);
        var latestClaude = LatestVersions.GetAsync(AgentKind.Claude);
        IReadOnlyList<SetupItem> items = SetupCheck.Build(await git, await codex, await claude, await latestCodex, await latestClaude);
        ShowSetup(items, backend);
        SetupNote.Text = items.All(item => item.State is SetupState.Ok or SetupState.Warning) ? "Everything Live chat needs is ready." : "";
        SetupCheckButton.IsEnabled = true;
        ShowAgentStatus();
        return items;
    }

    private void ShowSetup(IReadOnlyList<SetupItem> items, RealLiveChatBackend backend)
    {
        SetupList.Children.Clear();
        foreach (var item in items)
        {
            var row = new StackPanel { Spacing = 6 };
            var mark = item.State switch { SetupState.Ok => "✓", SetupState.Warning => "!", _ => "✗" };
            row.Children.Add(new TextBlock
            {
                Text = $"{mark}  {item.Name}", FontWeight = FontWeight.SemiBold,
                Foreground = item.State switch { SetupState.Ok => Brushes.LightGreen, SetupState.Warning => Brushes.Khaki, _ => Brushes.LightCoral },
            });
            row.Children.Add(new TextBlock { Text = item.Detail, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas") });
            if (Actions(item, backend) is { Children.Count: > 0 } actions)
                row.Children.Add(actions);
            SetupList.Children.Add(new Border { Child = row, Padding = new(10), CornerRadius = new(6), Background = new SolidColorBrush(Color.Parse("#1E2428")) });
        }
    }

    private WrapPanel Actions(SetupItem item, RealLiveChatBackend backend)
    {
        var panel = new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Orientation = Orientation.Horizontal };
        if (SetupCheck.InstallCommand(item.Action) is { } command)
        {
            panel.Children.Add(Button("Install", $"Install {item.Name}", () => RunInTerminal($"Install {item.Name}", command)));
            panel.Children.Add(new TextBlock { Text = command, VerticalAlignment = VerticalAlignment.Center, FontFamily = new FontFamily("Consolas") });
        }

        var agent = item.Action == SetupAction.UpdateCodex ? AgentKind.Codex : AgentKind.Claude;
        if (SetupCheck.UpdateCommand(item.Action, backend.Status(agent)?.Executable) is { } update)
        {
            panel.Children.Add(Button("Update", $"Update {item.Name}", () => RunInTerminal($"Update {item.Name}", update)));
            panel.Children.Add(new TextBlock { Text = $"{update}   (then press Check again)", VerticalAlignment = VerticalAlignment.Center, FontFamily = new FontFamily("Consolas") });
        }

        switch (item.Action)
        {
            case SetupAction.ChooseExecutable:
                var kind = item.Name.StartsWith("Codex", StringComparison.Ordinal) ? AgentKind.Codex : AgentKind.Claude;
                var choice = new ComboBox { ItemsSource = backend.Status(kind)?.Candidates, PlaceholderText = "Choose the install Relay uses", MinWidth = 420 };
                Avalonia.Automation.AutomationProperties.SetName(choice, $"{kind} executable for Relay");
                choice.SelectionChanged += (_, _) =>
                {
                    if (choice.SelectedItem is string path)
                    {
                        backend.SelectExecutable(kind, path);
                        _ = CheckSetup();
                    }
                };
                panel.Children.Add(choice);
                break;
            case SetupAction.SignInCodex:
                panel.Children.Add(Button("Sign in (browser)", "Sign in to Codex in the browser", () => _ = CodexSignIn(deviceCode: false)));
                panel.Children.Add(Button("Device code", "Sign in to Codex with a device code", () => _ = CodexSignIn(deviceCode: true)));
                break;
            case SetupAction.SignInClaude:
                panel.Children.Add(Button("Sign in (terminal)", "Sign in to Claude in a terminal", () => SignInClaude(this, new RoutedEventArgs())));
                break;
            case SetupAction.CodexSandbox:
                panel.Children.Add(Button("Set up (admin, recommended)", "Set up the Codex sandbox with admin rights", () => _ = SetUpSandbox(elevated: true)));
                panel.Children.Add(Button("Set up without admin", "Set up the Codex sandbox without admin rights", () => _ = SetUpSandbox(elevated: false)));
                if (_sandboxSetup is not null)
                    panel.Children.Add(Button("Cancel", "Cancel the sandbox setup", () => _sandboxSetup?.Cancel()));
                break;
        }

        return panel;
    }

    private static Button Button(string text, string name, Action click)
    {
        var button = new Button { Content = text };
        Avalonia.Automation.AutomationProperties.SetName(button, name);
        button.Click += (_, _) => click();
        return button;
    }

    private async Task SetUpSandbox(bool elevated)
    {
        var backend = SetupBackend;
        if (_sandboxSetup is not null || backend.Status(AgentKind.Codex)?.Executable is not { } executable)
            return;
        using var cancel = _sandboxSetup = new CancellationTokenSource();
        SetupNote.Text = elevated ? "Setting up the Codex sandbox. Windows will ask for admin rights…" : "Setting up the Codex sandbox…";
        try
        {
            var error = await Task.Run(() => backend.Probe.CodexSandboxSetupAsync(executable, elevated, cancel.Token));
            SetupNote.Text = error ?? "The Codex sandbox is ready.";
        }
        catch (OperationCanceledException) { SetupNote.Text = "Sandbox setup cancelled."; }
        catch (Exception error) when (error is IOException or InvalidOperationException or ProviderRequestException)
        {
            SetupNote.Text = "Sandbox setup failed: " + error.Message;
        }
        finally { _sandboxSetup = null; }

        var note = SetupNote.Text;
        await CheckSetup();
        SetupNote.Text = note + (SetupNote.Text.Length > 0 ? "\n" + SetupNote.Text : "");
    }

    /// <summary>Runs an official installer in a visible PowerShell window, so the operator sees every prompt and the result.</summary>
    private void RunInTerminal(string title, string command)
    {
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false };
        foreach (var argument in new[] { "/c", "start", title, "powershell.exe", "-NoExit", "-NoProfile", "-Command", command })
            start.ArgumentList.Add(argument);
        try
        {
            using var _ = Process.Start(start);
            SetupNote.Text = $"{title} is running in its own window. When it finishes, click Check again.";
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            SetupNote.Text = "Could not open a terminal: " + error.Message;
        }
    }
}
