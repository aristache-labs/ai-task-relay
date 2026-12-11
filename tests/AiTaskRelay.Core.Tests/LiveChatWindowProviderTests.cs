using AiTaskRelay.Desktop;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;
using Xunit.Abstractions;
using static AiTaskRelay.Core.Tests.LiveHandoffWindowTests;

namespace AiTaskRelay.Core.Tests;

/// <summary>
/// The real desktop window, headless, against the real providers: only its own buttons and fields are used. Opt-in: runs only when
/// RELAY_LIVE_CHAT_TEST=1. Approvals are answered by clicking the card's buttons (file tools and Codex reviews kept, others denied).
/// </summary>
public sealed class LiveChatWindowProviderTests(ITestOutputHelper output)
{
    private static readonly TimeSpan TurnTimeout = TimeSpan.FromMinutes(4);

    [AvaloniaFact]
    public async Task WindowStopsEditsHandsOffAndClaudeReadsCodexsFile()
    {
        if (Environment.GetEnvironmentVariable("RELAY_LIVE_CHAT_TEST") != "1" || !OperatingSystem.IsWindows())
            return;
        var repo = Directory.CreateTempSubdirectory("relay-live-window-");
        var git = new GitWorktree(repo.FullName);
        git.Run("init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(repo.FullName, "README.md"), "Relay live window fixture.\n");
        git.Run("add", "README.md");
        git.Run("-c", "user.name=relay", "-c", "user.email=relay@example.invalid", "commit", "-q", "-m", "fixture");
        var backend = new RealLiveChatBackend();
        if (Environment.GetEnvironmentVariable("RELAY_CLAUDE_EXE") is { Length: > 0 } claudeExe)
            backend.SelectExecutable(AgentKind.Claude, claudeExe);

        var window = new DemoWindow(backend, git);
        window.Show();
        var send = Get<Button>(window, "SendButton");
        var stop = Get<Button>(window, "StopButton");
        var composer = Get<TextBox>(window, "Composer");
        var models = Get<ComboBox>(window, "ChatModelSelector");
        var efforts = Get<ComboBox>(window, "ChatEffortSelector");
        var card = Get<Border>(window, "ApprovalCard");
        var lines = (IEnumerable<DemoWindow.ChatLine>)Get<ListBox>(window, "ChatList").ItemsSource!;
        try
        {
            await Wait(() => models.SelectedItem is not null, "the Codex model list");
            CloseSetupIfOpen(window);
            Pick(models, "gpt-6.1-sol");
            efforts.SelectedItem = "low";
            output.WriteLine($"Composer: {Get<TextBlock>(window, "ChatAgentLabel").Text} · {models.SelectedItem} / {efforts.SelectedItem} · {Get<ComboBox>(window, "ChatModeSelector").SelectedItem}");

            // 1. Stop while Codex streams.
            composer.Text = "Do not use tools. Write the numbers from 1 to 3000 separated by single spaces, nothing else.";
            Click(send);
            await Wait(() => stop.IsEnabled, "Stop to enable");
            await Task.Delay(TimeSpan.FromSeconds(4));
            Click(stop);
            await Wait(() => send.IsEnabled || composer.IsEnabled && !stop.IsEnabled, "the stopped turn to settle");
            output.WriteLine($"1. Stop → activity: {Get<TextBlock>(window, "ActivityText").Text}");

            // 2. Codex edit; its Keep/Revert card is answered with Keep.
            composer.Text = "Forget the earlier numbers request; do not continue it. Create a file named handoff.txt containing exactly HANDOFF-7Q2 and nothing else. Do not run shell commands. Then reply DONE.";
            await Turn(window, send, stop, card, "Codex's edit turn");
            var content = File.Exists(Path.Combine(repo.FullName, "handoff.txt")) ? File.ReadAllText(Path.Combine(repo.FullName, "handoff.txt")).Trim() : null;
            output.WriteLine($"2. Codex edit → handoff.txt = {content ?? "missing"}");
            Assert.Equal("HANDOFF-7Q2", content);

            // 3. Switch agent → review the preview → Confirm.
            Click(Get<Button>(window, "SwitchButton"));
            var confirm = Get<Button>(window, "ConfirmButton");
            await Wait(() => confirm.IsVisible && confirm.IsEnabled, "the handoff preview");
            Pick(Get<ComboBox>(window, "DemoModelSelector"), "claude-haiku-5-5");
            Get<ComboBox>(window, "DemoEffortSelector").SelectedItem = "low";
            if (!confirm.IsEnabled || !confirm.IsVisible)
            {
                Click(Get<Button>(window, "ReviewDemoSelectionButton"));
                await Wait(() => confirm.IsVisible && confirm.IsEnabled, "the updated preview");
            }
            Click(confirm);
            await Wait(() => stop.IsEnabled, "Claude to start");
            await AnswerUntilIdle(window, send, stop, card, "Claude's handoff turn");
            output.WriteLine($"3. Handoff → composer agent: {Get<TextBlock>(window, "ChatAgentLabel").Text}");
            Assert.Equal("Claude", Get<TextBlock>(window, "ChatAgentLabel").Text);

            // 4. Claude reads Codex's file.
            composer.Text = "Read handoff.txt in the current directory and reply with exactly its contents, nothing else. Do not edit anything.";
            await Turn(window, send, stop, card, "Claude's follow-up");
            var last = lines.Last(line => line.Author.StartsWith("Claude", StringComparison.Ordinal)).Text;
            output.WriteLine($"4. Claude follow-up → {last}");
            Assert.Contains("HANDOFF-7Q2", last);
            foreach (var line in lines)
                output.WriteLine($"   [{line.Author}] {line.Text.ReplaceLineEndings(" ")[..Math.Min(160, line.Text.ReplaceLineEndings(" ").Length)]}");
        }
        finally
        {
            window.Close();
        }
    }

    private async Task Turn(DemoWindow window, Button send, Button stop, Border card, string what)
    {
        await Wait(() => send.IsEnabled, "Send to enable before " + what);
        Click(send);
        await Wait(() => stop.IsEnabled, what + " to start");
        await AnswerUntilIdle(window, send, stop, card, what);
    }

    /// <summary>Clicks the card's own buttons: Keep / Approve for file tools, Deny for anything else.</summary>
    private async Task AnswerUntilIdle(DemoWindow window, Button send, Button stop, Border card, string what)
    {
        var deadline = DateTime.UtcNow + TurnTimeout;
        while (stop.IsEnabled)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Timed out waiting for " + what);
            if (card.IsVisible)
            {
                var title = Get<TextBlock>(window, "ApprovalTitle").Text ?? "";
                var approve = Get<Button>(window, "ApproveButton");
                var fileTool = title.Contains("Keep", StringComparison.Ordinal) || title.EndsWith(": Read") || title.EndsWith(": Write") || title.EndsWith(": Edit");
                output.WriteLine($"   card: {title} → {(fileTool ? approve.Content : "Deny")}");
                Click(fileTool ? approve : Get<Button>(window, "DenyButton"));
            }

            await Task.Delay(200);
        }
    }

    private static void CloseSetupIfOpen(DemoWindow window)
    {
        if (Get<Border>(window, "SettingsCard").IsVisible)
            Click(Get<Button>(window, "CloseSettingsButton"));
    }

    private static void Pick(ComboBox box, string id) =>
        box.SelectedItem = ((System.Collections.IEnumerable)box.ItemsSource!).Cast<object>().First(item => item.ToString()!.Contains(id, StringComparison.Ordinal));

    private static async Task Wait(Func<bool> ready, string what)
    {
        var deadline = DateTime.UtcNow + TurnTimeout;
        while (!ready())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Timed out waiting for " + what);
            await Task.Delay(100);
        }
    }
}
