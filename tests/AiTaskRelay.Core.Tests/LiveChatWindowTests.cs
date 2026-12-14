using AiTaskRelay.Core;
using AiTaskRelay.Desktop;
using AiTaskRelay.Harness;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Xunit;
using static AiTaskRelay.Core.Tests.LiveHandoffWindowTests;

namespace AiTaskRelay.Core.Tests;

public sealed class LiveChatWindowTests
{
    [AvaloniaFact]
    public async Task QuotaNoticeOpensTheReviewedHandoffAndWaitingDoesNotStartAnotherTurn()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new FixtureScenario();
        var backend = new FakeChatBackend { Outcome = RunOutcome.ConfirmedQuota };
        var window = new DemoWindow(backend, fixture.Worktree);
        window.Show();
        try
        {
            var send = Get<Button>(window, "SendButton");
            await Until(() => send.IsEnabled);
            Get<TextBox>(window, "Composer").Text = "Check the task";
            Click(send);
            await Until(() => backend.Agents.Count == 1 && backend.Agents[0].Run is not null);
            backend.Agents[0].Finish();
            var quota = Get<Border>(window, "QuotaNotice");
            await Until(() => quota.IsVisible);

            Click(Get<Button>(window, "ContinueAfterQuota"));
            await Until(() => Get<Button>(window, "ConfirmButton").IsEnabled);
            Assert.False(quota.IsVisible);
            Assert.Contains("usage limit", Get<TextBlock>(window, "PreviewTitle").Text);
            Assert.Single(backend.Agents);
            Click(Get<Button>(window, "CancelPreviewButton"));
            await Until(() => quota.IsVisible);
            Click(Get<Button>(window, "WaitForAgent"));
            Assert.False(quota.IsVisible);
            Assert.Single(backend.Agents);
        }
        finally
        {
            await Close(window);
            backend.Cleanup();
        }
    }

    [AvaloniaFact]
    public async Task RateLimitOffersTheOtherAgentWithoutSwitchingOnItsOwn()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new FixtureScenario();
        var backend = new FakeChatBackend { Outcome = RunOutcome.TransientFailure };
        var window = new DemoWindow(backend, fixture.Worktree);
        window.Show();
        try
        {
            var send = Get<Button>(window, "SendButton");
            await Until(() => send.IsEnabled);
            Get<TextBox>(window, "Composer").Text = "Check the task";
            Click(send);
            await Until(() => backend.Agents.Count == 1 && backend.Agents[0].Run is not null);
            backend.Agents[0].Finish();
            var next = Get<Button>(window, "ContinueAfterFailure");
            await Until(() => next.IsEffectivelyVisible && next.IsEnabled);
            Assert.False(Get<Border>(window, "QuotaNotice").IsVisible);
            Assert.Single(backend.Agents);

            Click(next);
            await Until(() => Get<Button>(window, "ConfirmButton").IsEnabled);
            Assert.Single(backend.Agents);
        }
        finally
        {
            await Close(window);
            backend.Cleanup();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutoSwitchCountsDownThenHandsOffUnlessCancelled(bool cancel)
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new FixtureScenario();
        var backend = new FakeChatBackend { Outcome = RunOutcome.ConfirmedQuota };
        var window = new DemoWindow(backend, fixture.Worktree);
        DemoWindow.AutoSwitchSeconds = 2;
        window.Show();
        try
        {
            var send = Get<Button>(window, "SendButton");
            await Until(() => send.IsEnabled);
            Get<CheckBox>(window, "AutoSwitchOnQuota").IsChecked = true;
            Get<TextBox>(window, "Composer").Text = "Check the task";
            Click(send);
            await Until(() => backend.Agents.Count == 1 && backend.Agents[0].Run is not null);
            backend.Agents[0].Finish();
            var quota = Get<Border>(window, "QuotaNotice");
            await Until(() => quota.IsVisible);
            Assert.Contains("switching to Claude", Get<TextBlock>(window, "QuotaTitle").Text);
            Assert.Equal("Cancel", Get<Button>(window, "WaitForAgent").Content);

            if (cancel)
            {
                Click(Get<Button>(window, "WaitForAgent"));
                await Task.Delay(TimeSpan.FromSeconds(3));
                Assert.Single(backend.Agents);
            }
            else
            {
                await Until(() => backend.Agents.Count == 2);
                Assert.Equal(AgentKind.Claude, backend.Agents[1].Kind);
            }
        }
        finally
        {
            DemoWindow.AutoSwitchSeconds = 10;
            await Close(window);
            backend.Cleanup();
        }
    }

    [AvaloniaFact]
    public async Task SidebarShowsEachAgentsReportedUsageAndFollowsTheSetting()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new FixtureScenario();
        var backend = new FakeChatBackend { Limits = kind => [new(false, kind == AgentKind.Codex ? 42 : 10, null), new(true, 61, null)] };
        var window = new DemoWindow(backend, fixture.Worktree);
        window.Show();
        try
        {
            var send = Get<Button>(window, "SendButton");
            await Until(() => send.IsEnabled);
            var card = Get<Border>(window, "UsageCard");
            string Texts() => string.Join(" ", Get<StackPanel>(window, "UsageRows").GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text));
            await Until(() => card.IsVisible);
            Assert.Contains("Shows after its first turn", Texts());

            Get<TextBox>(window, "Composer").Text = "Check the task";
            Click(send);
            await Until(() => backend.Agents.Count == 1 && backend.Agents[0].Run is not null);
            backend.Agents[0].Finish();
            await Until(() => Texts().Contains("42%"));
            Assert.Contains("61%", Texts());

            Get<ComboBox>(window, "UsageViewSetting").SelectedIndex = 1;
            Assert.DoesNotContain("Claude", Texts());
            Get<ComboBox>(window, "UsageViewSetting").SelectedIndex = 2;
            Assert.False(card.IsVisible);
        }
        finally
        {
            await Close(window);
            backend.Cleanup();
        }
    }

    [AvaloniaFact]
    public async Task EditedHandoffTextIsExactlyWhatTheReceiverGets()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new FixtureScenario();
        var backend = new FakeChatBackend();
        var window = new DemoWindow(backend, fixture.Worktree);
        window.Show();
        try
        {
            var send = Get<Button>(window, "SendButton");
            await Until(() => send.IsEnabled);
            Get<TextBox>(window, "Composer").Text = "Check the task with secret-token-123";
            Click(send);
            await Until(() => backend.Agents.Count == 1 && backend.Agents[0].Run is not null);
            backend.Agents[0].Finish();
            var switchAgent = Get<Button>(window, "SwitchButton");
            await Until(() => switchAgent.IsEnabled);
            Click(switchAgent);
            var confirm = Get<Button>(window, "ConfirmButton");
            await Until(() => confirm.IsEnabled);
            var edit = Get<ToggleButton>(window, "EditPreviewButton");
            Assert.True(edit.IsVisible);
            edit.IsChecked = true;
            var editor = Get<TextBox>(window, "PreviewEditor");
            Assert.Contains("secret-token-123", editor.Text);
            editor.Text = "Continue the task. The token was removed.";
            Click(confirm);
            await Until(() => backend.Agents.Count == 2 && backend.Agents[1].Run is not null);
            Assert.Equal("Continue the task. The token was removed.", backend.Agents[1].Run!.Input);
            await Until(() => !edit.IsVisible);
        }
        finally
        {
            await Close(window);
            backend.Cleanup();
        }
    }

    [AvaloniaFact]
    public async Task CollaborateAsksForChecksOnceThenRunsThemAfterAChangeAndReviewRunsReadOnly()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new FixtureScenario();
        var backend = new FakeChatBackend();
        var window = new DemoWindow(backend, fixture.Worktree);
        window.Show();
        try
        {
            var send = Get<Button>(window, "SendButton");
            await Until(() => send.IsEnabled);
            var toggle = Get<ToggleButton>(window, "CollaborateToggle");
            var card = Get<Border>(window, "ChecksCard");
            toggle.IsChecked = true;
            Assert.True(card.IsVisible);

            var editor = Get<TextBox>(window, "ChecksEditor");
            editor.Text = "npm test && npm run lint";
            Click(Get<Button>(window, "ApproveChecksButton"));
            Assert.True(card.IsVisible);
            Assert.Contains("without pipes", Get<TextBlock>(window, "ChecksError").Text);

            var check = $"\"{Path.Combine(Environment.SystemDirectory, "whoami.exe")}\"";
            editor.Text = check;
            Click(Get<Button>(window, "ApproveChecksButton"));
            Assert.False(card.IsVisible);
            Assert.True(toggle.IsChecked);

            Get<TextBox>(window, "Composer").Text = "Add a file";
            Click(send);
            await Until(() => backend.Agents.Count == 1 && backend.Agents[0].Run is not null);
            File.WriteAllText(Path.Combine(fixture.Worktree.Path, "collaborate.txt"), "changed");
            backend.Agents[0].Finish();
            await Until(() => Lines(window).Any(line => line.Contains("✓ Check") && line.Contains("whoami.exe")));
            Assert.Single(backend.Agents);

            var review = Get<MenuItem>(window, "ReviewItem");
            await Until(() => review.IsEnabled);
            review.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            await Until(() => backend.Agents.Count == 2 && backend.Agents[1].Run is not null);
            Assert.Equal(PermissionMode.Plan, backend.Agents[1].Settings.Mode);
            backend.Agents[1].Finish();
            await Until(() => send.IsEnabled || review.IsEnabled);
        }
        finally
        {
            await Close(window);
            backend.Cleanup();
        }
    }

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
            Assert.Equal(["gpt-6.1-sol", "gpt-6.1-terra"], models.ItemsSource!.Cast<object>().OfType<ModelOption>().Select(model => model.Id));
            // The one-row fit depends on actual font measurements, so check it with Skia.
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RELAY_SCREENSHOT")))
            {
                var permissions = Get<ComboBox>(window, "ChatModeSelector");
                var switchButton = Get<Button>(window, "SwitchButton");
                await Until(() => permissions.Bounds.Height > 0 && switchButton.Bounds.Height > 0);
                Control[] toolbar = [models, efforts, permissions, switchButton];
                Assert.All(toolbar, control => Assert.InRange(Math.Abs(CenterY(control) - CenterY(switchButton)), 0, 2));
                var arrow = efforts.GetVisualDescendants().OfType<PathIcon>().Single(icon => icon.Name == "DropDownGlyph");
                Assert.Equal(HorizontalAlignment.Left, arrow.HorizontalAlignment);
                Assert.Equal(VerticalAlignment.Center, arrow.VerticalAlignment);

                var composer = Get<TextBox>(window, "Composer");
                var inputBorder = composer.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "PART_BorderElement");
                models.Focus();
                window.MouseMove(composer.TranslatePoint(new Point(16, 16), window)!.Value);
                await Until(() => inputBorder.Background is ISolidColorBrush brush && brush.Color == Color.Parse("#20252A"));

                await CheckMenu(efforts, "EFFORT FOR CODEX", "Less time spent reasoning.");
                await CheckMenu(permissions, "CODEX PERMISSIONS", "Reads the project and asks before actions that need more access.");
                await CheckMenu(models, "MODEL FOR CODEX", "gpt-6.1-sol");
                await CheckMenu(Get<ComboBox>(window, "ViewSelector"), "TRANSCRIPT VIEW", "Conversation, Relay notes, and simple progress.", hasFooter: false);
                var approveForMe = new DemoWindow.ModeChoice(AgentKind.Codex, PermissionMode.AcceptEdits);
                var label = permissions.SelectionBoxItemTemplate!.Build(approveForMe) as TextBlock;
                Assert.NotNull(label);
                label.DataContext = approveForMe;
                Assert.Equal("Approve for me", label.Text);

                async Task CheckMenu(ComboBox menu, string heading, string rowText, bool hasFooter = true)
                {
                    menu.IsDropDownOpen = true;
                    var popup = menu.GetVisualDescendants().OfType<Popup>().Single();
                    IEnumerable<TextBlock> Texts() => popup.Child!.GetVisualDescendants().OfType<TextBlock>();
                    await Until(() => Texts().Any(text => text.Text == rowText));
                    Assert.Contains(Texts(), text => text.Text == heading);
                    Assert.Equal(hasFooter, Texts().Any(text => text.Text == "Applies from the next message" && text.IsEffectivelyVisible));
                    Assert.Single(Texts(), text => text.Text == "✓" && text.IsVisible);
                    menu.IsDropDownOpen = false;
                }

                double CenterY(Control control) =>
                    control.TranslatePoint(new Point(0, control.Bounds.Height / 2), window)!.Value.Y;
            }

            models.SelectedItem = models.ItemsSource!.Cast<object>().OfType<ModelOption>().Single(model => model.Id == "gpt-6.1-terra");
            efforts.SelectedItem = "medium";
            Get<TextBox>(window, "Composer").Text = "Fix the About page table";
            Click(send);

            var approval = Get<Border>(window, "ApprovalCard");
            await Until(() => approval.IsVisible);
            var transcript = Get<ListBox>(window, "ChatList");
            await Until(() => transcript.ContainerFromIndex(0) is { Bounds.Height: > 0 });
            var firstMessage = transcript.ContainerFromIndex(0)!;
            Assert.InRange(firstMessage.TranslatePoint(default, transcript)!.Value.Y, 0, 20);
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
            var payload = Get<SelectableTextBlock>(window, "PreviewText");
            var lastReviewed = payload.Text;
            Assert.StartsWith("Continue the existing task in this worktree.", lastReviewed);
            var previewModels = Get<ComboBox>(window, "DemoModelSelector");
            previewModels.SelectedItem = ((IEnumerable<ModelOption>)previewModels.ItemsSource!).Single(model => model.Id == "claude-sonnet-5-5");
            Assert.False(confirm.IsEnabled);
            Assert.Equal(lastReviewed, payload.Text);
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
            var preferredModel = Get<ComboBox>(window, "CodexPreferredModel");
            preferredModel.SelectedItem = preferredModel.Items.OfType<ModelOption>().Single(model => model.Id == "gpt-6.1-terra");
            var levels = Get<Button>(window, "CodexLevels");
            Assert.Equal("All levels", levels.Content);
            foreach (var box in ((StackPanel)((Flyout)levels.Flyout!).Content!).Children.OfType<CheckBox>())
                box.IsChecked = (string)box.Tag! == "low";
            Assert.Equal("Low", levels.Content);
            Click(Get<Button>(window, "CloseSettingsButton"));

            await Until(() => (models.SelectedItem as ModelOption)?.Id == "gpt-6.1-terra");
            Assert.All(models.ItemsSource!.Cast<object>().OfType<ModelOption>(), model => Assert.Equal(["low"], model.Efforts));
        }
        finally
        {
            await Close(window);
            backend.Cleanup();
        }
    }

    [AvaloniaTheory]
    [InlineData(AgentKind.Codex, true)]
    [InlineData(AgentKind.Claude, false)]
    public async Task TheReplyStreamsInsideTheChatAndTheViewChoosesWhichStepsShow(AgentKind agent, bool hasSummary)
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new FixtureScenario();
        var backend = new FakeChatBackend { Steps = true, ReasoningSummary = hasSummary };
        var window = new DemoWindow(backend, fixture.Worktree, agent);
        window.Show();
        try
        {
            var send = Get<Button>(window, "SendButton");
            await Until(() => send.IsEnabled && Get<ComboBox>(window, "ChatModelSelector").SelectedItem is not null);
            Get<TextBox>(window, "Composer").Text = "Update the README";
            Click(send);

            var chat = Get<ListBox>(window, "ChatList");
            DemoWindow.ChatLine? Live() => chat.Items.Cast<DemoWindow.ChatLine>().LastOrDefault(line => line.HasStatus);
            var partial = hasSummary ? "Partial " : "";
            var reply = $"{agent}: {partial}{agent} reply to: Update the README";
            var summary = $"{agent} · thinking: Check the README first.";
            var tool = $"{agent} · tool: Ran `git status`\n\nEdited 1 file · +1 −0\nREADME.md";
            var activity = $"{agent} · activity: 2 tool steps reported." +
                (hasSummary ? "" : " The provider did not send a reasoning summary.");
            await Until(() => Live() is { Status: "Working…" } live && live.Text == partial &&
                Lines(window).Contains("You: Update the README"));
            Assert.False(Get<Border>(window, "ActivityCard").IsVisible);
            Assert.DoesNotContain(tool, Lines(window));
            Assert.DoesNotContain(summary, Lines(window));

            var view = Get<ComboBox>(window, "ViewSelector");
            view.SelectedIndex = 1;
            Assert.Null(Live());
            Assert.Equal(hasSummary ? ["You: Update the README", $"{agent}: Partial "] : ["You: Update the README"], Lines(window));

            view.SelectedIndex = 3;
            await Until(() => Lines(window).Contains(tool) && Live()?.Status?.StartsWith("Thinking ", StringComparison.Ordinal) == true);
            Assert.Equal(hasSummary, Lines(window).Contains(summary));
            var tools = chat.Items.Cast<DemoWindow.ChatLine>().Single(line => line.IsTool);
            Assert.Equal("Ran a command, edited 1 file", tools.ToolHeading);
            Assert.Equal(["Ran", "Edited"], tools.Steps.Select(step => step.Verb));
            Assert.False(tools.ToolExpanded);
            if (hasSummary)
            {
                var verbose = Lines(window);
                Assert.True(Array.IndexOf(verbose, $"{agent} · commentary: Partial ") is var index &&
                            index >= 0 && index < Array.IndexOf(verbose, tool));
            }
            view.SelectedIndex = 2;
            Assert.Equal(hasSummary, Lines(window).Contains(summary));
            Assert.DoesNotContain(tool, Lines(window));
            Assert.StartsWith("Thinking ", Live()!.Status);

            backend.Agents[0].Finish();
            await Until(() => Live() is null && Lines(window).Contains(reply));
            Assert.Contains(activity, Lines(window));
            Assert.DoesNotContain(tool, Lines(window));
            view.SelectedIndex = 3;
            Assert.Contains(tool, Lines(window));
            if (hasSummary)
            {
                var verbose = Lines(window);
                Assert.DoesNotContain(reply, verbose);
                Assert.True(Array.IndexOf(verbose, tool) <
                            Array.IndexOf(verbose, $"{agent} · commentary: {agent} reply to: Update the README"));
            }
            view.SelectedIndex = 0;
            Assert.DoesNotContain(activity, Lines(window));
            Assert.DoesNotContain(Lines(window), line => line.StartsWith($"Relay: {agent} reported model", StringComparison.Ordinal));
            Get<CheckBox>(window, "ShowTurnStats").IsChecked = true;
            Assert.Contains(Lines(window), line => line.StartsWith($"Relay: {agent} reported model", StringComparison.Ordinal));
            Get<CheckBox>(window, "ShowTurnStats").IsChecked = false;
            view.SelectedIndex = 1;
            // The turn's "Changed files" card shows in every view, like Claude Code's.
            // The fake agent reports an edit but writes nothing: the Changed files card follows the folder, so there is none.
            Assert.Equal(["You: Update the README", reply], Lines(window));
        }
        finally
        {
            await Close(window);
            backend.Cleanup();
        }
    }

    [AvaloniaFact]
    public async Task TheModelPillOpensItsMenuWithoutThrowing()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new FixtureScenario();
        var window = new DemoWindow(new FakeChatBackend(), fixture.Worktree);
        window.Show();
        try
        {
            await Until(() => Get<ComboBox>(window, "ChatModelSelector").SelectedItem is not null);
            Click(Get<Button>(window, "ChatModelButton"));
        }
        finally { await Close(window); }
    }

    [AvaloniaFact]
    public async Task AutoInTheModelPickerKeepsEffortAndPickingAModelTurnsItOff()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new FixtureScenario();
        var window = new DemoWindow(new FakeChatBackend(), fixture.Worktree);
        window.Show();
        try
        {
            var models = Get<ComboBox>(window, "ChatModelSelector");
            var effort = Get<Border>(window, "ChatEffortPicker");
            await Until(() => models.SelectedItem is ModelOption);
            Assert.True(effort.IsVisible);
            models.SelectedItem = DemoWindow.AutoChoice;
            Assert.True(effort.IsVisible); // Auto picks the model; the effort stays the operator's
            models.SelectedItem = models.ItemsSource!.Cast<object>().OfType<ModelOption>().First();
            Assert.True(effort.IsVisible);
        }
        finally { await Close(window); }
    }
}
