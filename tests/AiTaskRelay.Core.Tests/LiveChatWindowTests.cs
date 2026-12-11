using AiTaskRelay.Core;
using AiTaskRelay.Desktop;
using AiTaskRelay.Harness;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;
using static AiTaskRelay.Core.Tests.LiveHandoffWindowTests;

namespace AiTaskRelay.Core.Tests;

public sealed class LiveChatWindowTests
{
    private static string[] Lines(Window window) =>
        Get<ListBox>(window, "ChatList").Items.Cast<DemoWindow.ChatLine>().Select(line => $"{line.Author}: {line.Text}").ToArray();

    private static async Task Close(DemoWindow window)
    {
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.Close();
        await Until(() => closed);
    }

    [AvaloniaFact]
    public async Task ChatsWithCodexApprovesAnEditThenSwitchesToClaudeWithTheChosenModel()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new FixtureScenario();
        var backend = new FakeChatBackend { AskApproval = true };
        var window = new DemoWindow(backend, fixture.Worktree);
        window.Show();
        try
        {
            var send = Get<Button>(window, "SendButton");
            var models = Get<ComboBox>(window, "ChatModelSelector");
            var efforts = Get<ComboBox>(window, "ChatEffortSelector");
            await Until(() => send.IsEnabled && models.SelectedItem is not null);
            Assert.Equal("Codex", Get<TextBlock>(window, "ChatAgentLabel").Text);
            Assert.Equal(["gpt-6.1-sol", "gpt-6.1-terra"], ((IEnumerable<ModelOption>)models.ItemsSource!).Select(model => model.Id));

            models.SelectedItem = ((IEnumerable<ModelOption>)models.ItemsSource!).Single(model => model.Id == "gpt-6.1-terra");
            efforts.SelectedItem = "medium";
            Get<TextBox>(window, "Composer").Text = "Fix the About page table";
            Click(send);

            var approval = Get<Border>(window, "ApprovalCard");
            await Until(() => approval.IsVisible);
            Assert.Contains("tracked.txt", Get<TextBlock>(window, "ApprovalDetail").Text);
            Assert.False(Get<Button>(window, "SwitchButton").IsEnabled);
            Click(Get<Button>(window, "ApproveButton"));
            await Until(() => backend.Agents.Count == 1 && backend.Agents[0].Approved == true);
            Assert.Equal(new RequestedSettings("gpt-6.1-terra", "medium"), backend.Agents[0].Settings);
            backend.Agents[0].Finish();

            var switchAgent = Get<Button>(window, "SwitchButton");
            await Until(() => switchAgent.IsEnabled);
            await Until(() => Lines(window).Contains("Codex: Codex reply to: Fix the About page table"));
            Click(switchAgent);
            var confirm = Get<Button>(window, "ConfirmButton");
            await Until(() => confirm.IsEnabled);
            var previewModels = Get<ComboBox>(window, "DemoModelSelector");
            previewModels.SelectedItem = ((IEnumerable<ModelOption>)previewModels.ItemsSource!).Single(model => model.Id == "claude-sonnet-5-5");
            Assert.False(confirm.IsEnabled);
            Click(Get<Button>(window, "ReviewDemoSelectionButton"));
            await Until(() => confirm.IsEnabled);
            Click(confirm);

            await Until(() => backend.Agents.Count == 2 && backend.Agents[1].Run is not null);
            var claude = backend.Agents[1];
            Assert.Equal(AgentKind.Claude, claude.Kind);
            Assert.Equal(new RequestedSettings("claude-sonnet-5-5", "low"), claude.Settings);
            await Until(() => Get<TextBlock>(window, "ChatAgentLabel").Text == "Claude");
            await Until(() => approval.IsVisible);
            Click(Get<Button>(window, "DenyButton"));
            await Until(() => claude.Approved == false);
            claude.Finish();
            await Until(() => send.IsEnabled);
            Assert.Equal("Claude · live\nclaude-sonnet-5-5 / low", Get<TextBlock>(window, "RailAgent").Text);
        }
        finally
        {
            await Close(window);
            backend.Cleanup();
        }
    }

    [AvaloniaFact]
    public async Task FullAccessNeedsConfirmationAndTheNextTurnUsesTheChosenMode()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new FixtureScenario();
        var backend = new FakeChatBackend();
        var window = new DemoWindow(backend, fixture.Worktree);
        window.Show();
        try
        {
            var modes = Get<ComboBox>(window, "ChatModeSelector");
            await Until(() => modes.SelectedItem is not null);
            Assert.Equal("Ask for approval", modes.SelectedItem!.ToString());
            Choice(modes, "Full access");
            Assert.True(Get<Border>(window, "ModeConfirmCard").IsVisible);
            await Until(() => modes.SelectedItem?.ToString() == "Ask for approval");
            Click(Get<Button>(window, "ModeConfirmCancel"));
            Assert.False(Get<Border>(window, "ModeConfirmCard").IsVisible);
            Assert.Equal("Ask for approval", modes.SelectedItem!.ToString());

            // The same choice made in Settings → Agents and cancelled must not leave Settings showing Full access.
            var setting = Get<ComboBox>(window, "CodexModeSetting");
            Choice(setting, "Full access");
            Assert.True(Get<Border>(window, "ModeConfirmCard").IsVisible);
            Click(Get<Button>(window, "ModeConfirmCancel"));
            await Until(() => setting.SelectedItem?.ToString() == "Ask for approval");
            Assert.Equal("Ask for approval", modes.SelectedItem!.ToString());

            Choice(modes, "Full access");
            Click(Get<Button>(window, "ModeConfirmOk"));
            await Until(() => modes.SelectedItem?.ToString() == "Full access");
            await Until(() => setting.SelectedItem?.ToString() == "Full access");
            Assert.True(Get<TextBlock>(window, "ChatModeWarning").IsVisible);

            Get<TextBox>(window, "Composer").Text = "go";
            Click(Get<Button>(window, "SendButton"));
            await Until(() => backend.Agents.Count == 1);
            Assert.Equal(PermissionMode.FullAccess, backend.Agents[0].Settings.Mode);
            backend.Agents[0].Finish();

            Choice(modes, "Approve for me · edits in the worktree");
            Assert.False(Get<Border>(window, "ModeConfirmCard").IsVisible);
        }
        finally { await Close(window); }

        static void Choice(ComboBox box, string label) =>
            box.SelectedItem = ((System.Collections.IEnumerable)box.ItemsSource!).Cast<object>().Single(item => item.ToString() == label);
    }

    [AvaloniaFact]
    public async Task SettingsAgentsLimitsTheComposerPicker()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new FixtureScenario();
        var backend = new FakeChatBackend();
        var window = new DemoWindow(backend, fixture.Worktree);
        window.Show();
        try
        {
            var models = Get<ComboBox>(window, "ChatModelSelector");
            await Until(() => models.SelectedItem is not null);
            Click(Get<Button>(window, "SettingsButton"));
            Get<TabControl>(window, "SettingsTabs").SelectedIndex = 1;
            Assert.True(Get<Grid>(window, "ChatAgentSettings").IsVisible);
            Get<ComboBox>(window, "CodexPreferredModel").SelectedItem = "gpt-6.1-terra";
            var levels = Get<Button>(window, "CodexLevels");
            Assert.Equal("All levels", levels.Content);
            foreach (var box in ((StackPanel)((Flyout)levels.Flyout!).Content!).Children.OfType<CheckBox>())
                box.IsChecked = (string)box.Tag! == "low";
            Assert.Equal("Low", levels.Content);
            Click(Get<Button>(window, "CloseSettingsButton"));

            await Until(() => (models.SelectedItem as ModelOption)?.Id == "gpt-6.1-terra");
            Assert.All((IEnumerable<ModelOption>)models.ItemsSource!, model => Assert.Equal(["low"], model.Efforts));
        }
        finally
        {
            await Close(window);
            backend.Cleanup();
        }
    }

    [AvaloniaFact]
    public async Task TheReplyStreamsInsideTheChatAndTheViewChoosesWhichStepsShow()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new FixtureScenario();
        var backend = new FakeChatBackend { Steps = true };
        var window = new DemoWindow(backend, fixture.Worktree);
        window.Show();
        try
        {
            var send = Get<Button>(window, "SendButton");
            await Until(() => send.IsEnabled && Get<ComboBox>(window, "ChatModelSelector").SelectedItem is not null);
            Get<TextBox>(window, "Composer").Text = "Update the README";
            Click(send);

            var chat = Get<ListBox>(window, "ChatList");
            DemoWindow.ChatLine? Live() => chat.Items.Cast<DemoWindow.ChatLine>().LastOrDefault(line => line.HasStatus);
            await Until(() => Live() is { Text: "Partial " } live && live.Status!.StartsWith("Thinking ", StringComparison.Ordinal));
            Assert.False(Get<Border>(window, "ActivityCard").IsVisible);
            Assert.DoesNotContain(Lines(window), line => line.Contains("git status", StringComparison.Ordinal));

            var view = Get<ComboBox>(window, "ViewSelector");
            view.SelectedIndex = 3;
            await Until(() => Lines(window).Contains("Codex · thinking: Check the README first."));
            Assert.Contains("Codex · tool: Ran `git status`", Lines(window));
            Assert.True(Live() is not null);
            view.SelectedIndex = 2;
            Assert.Contains("Codex · thinking: Check the README first.", Lines(window));
            Assert.DoesNotContain("Codex · tool: Ran `git status`", Lines(window));

            backend.Agents[0].Finish();
            await Until(() => Live() is null && Lines(window).Contains("Codex: Partial Codex reply to: Update the README"));
            view.SelectedIndex = 1;
            Assert.Equal(["You: Update the README", "Codex: Partial Codex reply to: Update the README"],
                Lines(window).Where(line => !line.StartsWith("Relay", StringComparison.Ordinal)));
            Assert.DoesNotContain(Lines(window), line => line.StartsWith("Relay:", StringComparison.Ordinal) && !line.Contains(" → "));
        }
        finally
        {
            await Close(window);
            backend.Cleanup();
        }
    }
}
