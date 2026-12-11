using System.Diagnostics;
using AiTaskRelay.Core;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace AiTaskRelay.Desktop;

/// <summary>Settings → Agents: CLI, version, profile, sign-in and models for each provider, with refresh and sign-in.</summary>
public sealed partial class DemoWindow
{
    private CancellationTokenSource? _signIn;

    private void ShowAgentStatus()
    {
        if (_chatBackend is not RealLiveChatBackend backend)
            return;
        var lines = new[] { AgentKind.Codex, AgentKind.Claude }
            .Select(kind => backend.Status(kind)?.Describe() ?? $"{kind}\n  Not read yet. Click Refresh {kind}.");
        AgentStatusText.Text = string.Join("\n\n", lines) +
            "\n\nBoth providers keep their own transcript of chat sessions so a later turn can resume.";
        ShowChoice(CodexExecutable, backend.Status(AgentKind.Codex));
        ShowChoice(ClaudeExecutable, backend.Status(AgentKind.Claude));
    }

    private void ShowChoice(ComboBox box, AgentStatus? status)
    {
        box.IsVisible = status is { Candidates.Count: > 1 };
        if (!box.IsVisible)
            return;
        _updatingPreferences = true;
        box.ItemsSource = status!.Candidates;
        box.SelectedItem = status.Executable;
        _updatingPreferences = false;
    }

    private void ExecutableChosen(object? sender, SelectionChangedEventArgs args)
    {
        if (_updatingPreferences || _chatBackend is not RealLiveChatBackend backend || sender is not ComboBox { SelectedItem: string path } box)
            return;
        var kind = box == CodexExecutable ? AgentKind.Codex : AgentKind.Claude;
        backend.SelectExecutable(kind, path);
        _ = Refresh(kind);
    }

    private void RefreshCodex(object? sender, RoutedEventArgs args) => _ = Refresh(AgentKind.Codex);
    private void RefreshClaude(object? sender, RoutedEventArgs args) => _ = Refresh(AgentKind.Claude);

    /// <summary>Reads status and models again; a failure is shown and leaves that provider's selection cleared.</summary>
    private async Task Refresh(AgentKind kind)
    {
        if (Chat is not { } chat)
            return;
        SignInText.Text = $"Reading {kind} status…";
        try
        {
            await chat.RefreshModelsAsync(kind);
            SignInText.Text = $"{kind} refreshed.";
        }
        catch (Exception error) when (error is InvalidOperationException or IOException)
        {
            SignInText.Text = $"{kind}: {error.Message}";
        }

        _pickerFor = null;
        ShowAgentStatus();
    }

    private void SignInCodex(object? sender, RoutedEventArgs args) => _ = CodexSignIn(deviceCode: false);
    private void SignInCodexDevice(object? sender, RoutedEventArgs args) => _ = CodexSignIn(deviceCode: true);
    private void CancelSignIn(object? sender, RoutedEventArgs args) => _signIn?.Cancel();

    private async Task CodexSignIn(bool deviceCode)
    {
        if (_chatBackend is not RealLiveChatBackend backend || _signIn is not null)
            return;
        if (backend.Status(AgentKind.Codex)?.Executable is not { } executable)
        {
            SignInText.Text = "Refresh Codex first so Relay knows which codex.exe to use.";
            return;
        }

        using var cancel = _signIn = new CancellationTokenSource();
        CancelSignInButton.IsVisible = true;
        try
        {
            var error = await Task.Run(() => backend.Probe.CodexLoginAsync(executable, deviceCode, attempt => Dispatcher.UIThread.Post(() =>
            {
                SignInText.Text = attempt.UserCode is { } code
                    ? $"Open {attempt.Url} and enter the code {code}. Waiting for Codex…"
                    : $"Finish signing in in your browser. Waiting for Codex…\n{attempt.Url}";
                if (attempt.UserCode is null)
                    OpenInBrowser(attempt.Url);
            }), cancel.Token));
            SignInText.Text = error ?? "Codex is signed in.";
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or ProviderRequestException)
        {
            SignInText.Text = "Codex sign-in failed: " + error.Message;
        }
        finally
        {
            _signIn = null;
            CancelSignInButton.IsVisible = false;
        }

        await Refresh(AgentKind.Codex);
    }

    /// <summary>The official CLI signs in; Relay opens it in a terminal and never sees the credentials.</summary>
    private void SignInClaude(object? sender, RoutedEventArgs args)
    {
        if (_chatBackend is not RealLiveChatBackend backend || backend.Status(AgentKind.Claude)?.Executable is not { } executable)
        {
            SignInText.Text = "Refresh Claude first so Relay knows which claude.exe to use.";
            return;
        }

        try
        {
            using var _ = Process.Start(AgentProbe.ClaudeSignIn(executable));
            SignInText.Text = "Finish signing in in the terminal window, then click Refresh Claude.";
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            SignInText.Text = "Could not open a terminal: " + error.Message;
        }
    }

    private void OpenInBrowser(string url)
    {
        // Only the sign-in URL Codex returned, and only https.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            SignInText.Text = "Codex returned a sign-in address that is not https; it was not opened.";
            return;
        }

        try { using var _ = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { SignInText.Text += "\nOpen the address above in your browser."; }
    }
}
