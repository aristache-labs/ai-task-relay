using AiTaskRelay.Core;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;

namespace AiTaskRelay.Desktop;

/// <summary>Live chat mode: real providers in a linked worktree, the composer's model and effort picker, and approval cards.</summary>
public sealed partial class DemoWindow
{
    private ILiveChatBackend? _chatBackend;
    private GitWorktree? _chatWorktree;
    private ChatHistory? _chatHistory;
    private string? _workspaceProject;
    private string? _chatsRoot;
    private AgentKind _chatFirst;
    private bool _updatingChatPicker;
    private bool _updatingPreferences;
    private AgentKind? _pickerFor;
    private Guid? _dismissedQuotaRun;
    internal LiveChatSession? Chat => _session as LiveChatSession;

    // Live chat: nothing is sent until the operator sends a message; switching agents always shows a handoff preview first.
    internal DemoWindow(ILiveChatBackend backend, GitWorktree worktree, AgentKind first = AgentKind.Codex, ChatHistory? history = null, string? chatsRoot = null) : this(noSave: true)
    {
        _chatsRoot = chatsRoot;
        NewChatButton.IsVisible = history is not null && chatsRoot is not null;
        _chatBackend = backend;
        _chatHistory = history;
        _chatWorktree = worktree;
        _chatFirst = first;
        Title = "AI Task Relay — Live";
        ModeBadge.Text = "Live";
        var plain = worktree.PrivateGitDirectory is not null;
        SidebarNote.Text = plain ? "Folder edited in place · live agents" : "Linked worktree · live agents";
        TaskTitle.Text = RailTaskTitle.Text = "Live chat";
        FilesLabel.Text = plain ? "CHANGED FILES" : "WORKTREE FILES";
        Composer.Watermark = "Message…";
        ActivityLabel.Text = "LIVE";
        ActivityText.Text = "Loading the models each provider lists…";
        ChatPicker.IsVisible = true;
        DemoComposerSettings.IsVisible = false;
        DisconnectButton.IsVisible = false;
        PreviewModelLabel.Text = "Model";
    }

    private static readonly string LastAgentFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AiTaskRelay", "last-agent.txt");

    /// <summary>The agent active when Live chat last closed; Codex on first run or if the file is unreadable.</summary>
    internal static AgentKind LastAgent()
    {
        try
        {
            return Enum.TryParse<AgentKind>(File.ReadAllText(LastAgentFile).Trim(), out var kind) && Enum.IsDefined(kind) ? kind : AgentKind.Codex;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return AgentKind.Codex; }
    }

    private static void SaveLastAgent(AgentKind kind)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LastAgentFile)!);
            File.WriteAllText(LastAgentFile, kind.ToString());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } // a lost preference only means Codex next time
    }

    private async Task InitializeChat()
    {
        _ = OpenSetupIfNeeded();
        HistoryStatus.Text = _chatHistory is null or { IsUnsaved: true } ? "●  No-save · in memory, nothing saved" : "●  Saved on this device · encrypted";
        var (backend, worktree, first, history) = (_chatBackend!, _chatWorktree!, _chatFirst, _chatHistory);
        // A linked worktree's folder is named by time; the project is the repository it came from.
        ProjectName.Text = Path.GetFileName((history?.Repository ?? worktree.Path).TrimEnd(Path.DirectorySeparatorChar));
        LinkActions.BaseFolder = worktree.Path;
        RenderTerminal();
        ShowWorkspace(history?.Repository ?? worktree.Path, worktree.Path, worktree.PrivateGitDirectory is not null);
        var session = await Task.Run(() => new LiveChatSession(backend, worktree, first, history is { IsUnsaved: true } ? null : history?.Store));
        _session = session;
        foreach (var kind in new[] { AgentKind.Codex, AgentKind.Claude })
        {
            try { await session.ModelsAsync(kind); }
            catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException)
            {
                await Add("Relay", $"Could not read {kind}'s model list: {error.Message}");
            }
        }

        // Only the app's own launch (which saves history) reads and writes the user's settings file.
        if (history is not null && ChatSettings.Load(ChatSettings.DefaultPath) is { } settings)
            RestoreSettings(settings, session);
        session.AutoSwitch = AutoSwitchOnQuota.IsChecked == true;
        if (history is not null)
            session.StatSink = stat => RouteStats.Append(RouteStats.DefaultPath, stat);
        ApplyReserves(session);
        await Refresh();
        SyncMessages();
        await FillChatPicker();
        await RefreshPastChats();
        _liveSeen = -1;
        _livePoll.Start();
        Composer.Focus();
    }

    private async void PollChat()
    {
        if (_polling || _closing || Chat is not { } chat)
            return;
        _polling = true;
        try
        {
            var snapshot = chat.Snapshot;
            ShowLive(snapshot);
            if (snapshot.Version == _liveSeen)
                return;
            _liveSeen = snapshot.Version;
            await Refresh();
            SyncMessages();
            ActivityLabel.Text = snapshot.Busy ? $"{snapshot.Active.ToString().ToUpperInvariant()} · LIVE" : "LIVE";
            ActivityText.Text = snapshot.Status;
            ShowChatApproval(snapshot.Approval);
            PlanChip.IsVisible = snapshot.Active == AgentKind.Codex && chat.Planning(AgentKind.Codex);
            ShowPlanFile(snapshot.PlanFile);
            if (_pickerFor != snapshot.Active)
                await FillChatPicker();
            if (_action.IsCompleted)
                SetControls(busy: false);
        }
        catch (Exception error)
        {
            if (!_closing && _session is not null)
            {
                ActivityCard.IsVisible = true;
                ActivityLabel.Text = "LIVE · PAUSED";
                ActivityText.Text = error.Message;
            }
        }
        finally { _polling = false; }
    }

    private string? _plainTitle;

    private void ShowChatApproval(ChatApproval? approval)
    {
        var arriving = approval is not null && !ApprovalCard.IsVisible;
        _plainTitle ??= Title;
        Title = approval is null ? _plainTitle : $"● Approval needed: {approval.Agent} · {_plainTitle}";
        if (arriving && BringToFrontOnApproval.IsChecked == true)
            Activate();
        ApprovalCard.IsVisible = approval is not null;
        ApprovalDetail.IsVisible = approval is not null;
        if (approval is null)
            return;
        ApprovalTitle.Text = approval.Questions is not null ? $"{approval.Agent} has questions"
            : approval.Plan is not null ? $"{approval.Agent} proposes this plan"
            : approval.Review ? $"{approval.Agent}: {approval.Action}" : $"{approval.Agent} wants to: {approval.Action}";
        ApproveButton.Content = approval.Questions is not null ? "Submit answers" : approval.Plan is not null ? "Approve plan"
            : approval.Review ? "Keep" : "Approve";
        DenyButton.Content = approval.Questions is not null ? "Skip" : approval.Plan is not null ? "Keep planning"
            : approval.Review ? "Revert" : "Deny";
        ApprovalDetail.Text = approval.Detail;
        ApprovalDetail.IsVisible = approval.Detail.Length > 0;
        ShowPlanAndQuestions(approval);
    }

    /// <summary>The composer shows the active agent's model and effort, limited to what its provider listed and Settings allow.</summary>
    private async Task FillChatPicker()
    {
        if (Chat is not { } chat)
            return;
        var kind = chat.Snapshot.Active;
        await Task.CompletedTask;
        var models = chat.Offered(kind);
        var selection = chat.Selection(kind);
        var model = models.FirstOrDefault(option => option.Id == selection?.Model);
        // A new chat or first start has no valid pick yet: default to Auto on the provider's default model, so the pill shows a choice,
        // Auto can send, and the effort picker has that model's efforts.
        if (model is null)
        {
            chat.Auto = true;
            model = models.FirstOrDefault(option => option.IsDefault && option.Efforts.Count > 0) ?? models.FirstOrDefault(option => option.Efforts.Count > 0);
            if (model is not null)
            {
                var efforts = model.Efforts;
                chat.Select(kind, new RequestedSettings(model.Id, model.DefaultEffort is { } usual && efforts.Contains(usual) ? usual : efforts[efforts.Count / 2]));
                selection = chat.Selection(kind);
            }
        }
        _updatingChatPicker = true;
        if (_pickerFor != kind)
            SaveLastAgent(kind);
        _pickerFor = kind;
        ChatAgentLabel.Text = kind.ToString();
        PaintAgent(kind);
        ChatModelSelector.Heading = $"MODEL FOR {kind.ToString().ToUpperInvariant()}";
        ChatEffortSelector.Heading = $"EFFORT FOR {kind.ToString().ToUpperInvariant()}";
        ChatModeSelector.Heading = $"{kind.ToString().ToUpperInvariant()} PERMISSIONS";
        ChatModelSelector.ItemsSource = models.Cast<object>().Prepend(AutoChoice).ToList();
        ChatModelSelector.SelectedItem = chat.Auto ? AutoChoice : model;
        ChatEffortSelector.ItemsSource = model?.Efforts;
        ChatEffortSelector.SelectedItem = selection?.Effort;
        ChatEffortPicker.IsVisible = model is not null; // shown on Auto too: Auto picks the model, the effort stays the operator's
        var modes = PermissionModes.For(kind).Select(mode => new ModeChoice(kind, mode)).ToList();
        ChatModeSelector.ItemsSource = modes;
        ChatModeSelector.SelectedItem = modes.First(choice => choice.Mode == chat.Mode(kind));
        _updatingChatPicker = false;
    }

    internal sealed record ModeChoice(AgentKind Agent, PermissionMode Mode)
    {
        public override string ToString() => PermissionModes.Label(Agent, Mode);

        public string Description => (Agent, Mode) switch
        {
            (AgentKind.Codex, PermissionMode.Ask) => "Reads the project and asks before actions that need more access.",
            (AgentKind.Codex, PermissionMode.AcceptEdits) => "Edits within the worktree and asks before going beyond the sandbox.",
            (AgentKind.Codex, PermissionMode.ReadOnly) => "Reads files without writing or asking to leave the sandbox.",
            (_, PermissionMode.FullAccess) => "Runs with unrestricted access and skips approval prompts.",
            (_, PermissionMode.Ask) => "Asks before tool actions that require approval.",
            (_, PermissionMode.AcceptEdits) => "Accepts file edits automatically. Other tools can still require approval.",
            (_, PermissionMode.Plan) => "Explores the project and proposes a plan in read-only mode.",
            _ => "Lets Claude evaluate whether tool actions should proceed.",
        };
    }

    private void ChatModeChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (_updatingChatPicker || Chat is not { } chat || sender is not ComboBox { SelectedItem: ModeChoice choice })
            return;
        if (PermissionModes.Unrestricted(choice.Mode) && chat.Mode(choice.Agent) != choice.Mode)
        {
            // Not applied until the operator confirms; the pickers go back to the current mode meanwhile.
            _pendingMode = choice;
            // A ComboBox ignores a reset made inside its own SelectionChanged, so both pickers are reset after it.
            Avalonia.Threading.Dispatcher.UIThread.Post(() => ShowCurrentMode(chat, choice.Agent));
            ShowModeConfirm(choice);
            return;
        }

        ApplyMode(chat, choice, sender);
    }

    private ModeChoice? _pendingMode;

    private void ShowModeConfirm(ModeChoice choice)
    {
        var codex = choice.Agent == AgentKind.Codex;
        ModeConfirmTitle.Text = codex ? "⚠ Turn on Full access?" : "Bypass all permissions?";
        ModeConfirmBody.Text = codex
            ? "Codex will be able to run commands, use the internet, and create and edit files anywhere on this computer without your permission:\n" +
              "  • Files and folders: read, create, modify or delete files anywhere on this computer\n" +
              "  • Terminal commands: run commands, install software and change system settings\n" +
              "  • Internet: access websites and send data"
            : "Claude will read, edit and execute files without asking, including potentially destructive commands.";
        ModeConfirmOk.Content = codex ? "⚠ Confirm" : "Bypass permissions";
        ModeConfirmCard.IsVisible = true;
        ModeConfirmCancel.Focus();
    }

    private void CancelModeConfirm(object? sender, RoutedEventArgs args)
    {
        if (_pendingMode is { } choice && Chat is { } chat)
            ShowCurrentMode(chat, choice.Agent);
        _pendingMode = null;
        ModeConfirmCard.IsVisible = false;
    }

    private void AcceptModeConfirm(object? sender, RoutedEventArgs args)
    {
        ModeConfirmCard.IsVisible = false;
        if (_pendingMode is { } choice && Chat is { } chat)
            ApplyMode(chat, choice, null);
        _pendingMode = null;
    }

    private void ApplyMode(LiveChatSession chat, ModeChoice choice, object? sender)
    {
        chat.SetMode(choice.Agent, choice.Mode);
        SaveSettings();
        Avalonia.Threading.Dispatcher.UIThread.Post(() => ShowCurrentMode(chat, choice.Agent));
    }

    /// <summary>Shows the agent's applied mode in Settings and, when it is the active agent, in the composer.</summary>
    private void ShowCurrentMode(LiveChatSession chat, AgentKind kind)
    {
        FillModeSetting(chat, kind, kind == AgentKind.Codex ? CodexModeSetting : ClaudeModeSetting);
        if (chat.Snapshot.Active == kind)
            FillModeSetting(chat, kind, ChatModeSelector);
    }

    private void FillModeSetting(LiveChatSession chat, AgentKind kind, ComboBox box)
    {
        _updatingChatPicker = true;
        var modes = PermissionModes.For(kind).Select(mode => new ModeChoice(kind, mode)).ToList();
        box.ItemsSource = modes;
        box.SelectedItem = modes.First(choice => choice.Mode == chat.Mode(kind));
        _updatingChatPicker = false;
    }

    private void ChatPickerChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (_updatingChatPicker || Chat is not { } chat || _pickerFor is not { } kind)
            return;
        var auto = ChatModelSelector.SelectedItem is AutoChoice;
        // On Auto the effort applies to the composer's own model, which stays the base Auto routes from.
        var model = auto ? chat.Offered(kind).FirstOrDefault(option => option.Id == chat.Selection(kind)?.Model) : ChatModelSelector.SelectedItem as ModelOption;
        chat.Auto = auto;
        if (model is null)
        {
            SaveSettings();
            return;
        }
        ChatEffortPicker.IsVisible = true;
        var effort = ChatEffortSelector.SelectedItem as string;
        if (sender == ChatModelSelector)
        {
            _updatingChatPicker = true;
            ChatEffortSelector.ItemsSource = model.Efforts;
            effort = effort is not null && model.Efforts.Contains(effort) ? effort : model.Efforts[0];
            ChatEffortSelector.SelectedItem = effort;
            _updatingChatPicker = false;
        }

        if (effort is not null)
        {
            chat.Select(kind, new RequestedSettings(model.Id, effort));
            SaveSettings(); // now, not only on close, so a crash or kill keeps the pick
        }
    }

    private void SendChat(LiveChatSession chat, string text) => RunAction(async () =>
    {
        var outgoing = Outgoing(chat, text);
        if (!await Task.Run(() => chat.Send(outgoing)))
        {
            ActivityText.Text = chat.Snapshot.Busy ? "Wait for the current turn to finish, or press Stop."
                : chat.Record.Agent is { } owner && owner != chat.Snapshot.Active ? "Use Switch agent to hand the task over first."
                : chat.Selection(chat.Snapshot.Active) is null ? $"Choose a model and effort for {chat.Snapshot.Active} first."
                : "The message could not be sent now. Windows may still report the previous agent's job; try again shortly.";
            return;
        }

        chat.DismissAsked();
        Composer.Text = "";
        SetAttachments([]);
        Composer.Focus();
    });

    private void SetChatControls(LiveChatSession chat, bool enabled)
    {
        var snapshot = chat.Snapshot;
        SetComposerAction(snapshot.Busy, enabled && !PreviewCard.IsVisible, enabled);
        SwitchButton.IsEnabled = enabled && !snapshot.Busy && !_writerHeld && !PreviewCard.IsVisible;
        ContinueAfterQuota.IsEnabled = SwitchButton.IsEnabled;
        ContinueAfterFailure.IsEnabled = SwitchButton.IsEnabled;
        ReviewItem.IsEnabled = SwitchButton.IsEnabled && chat.Record.Agent is not null;
        ShowEscalation(chat);
        UpdateChatNotice(snapshot);
        ShowUsage(chat);
        ConfirmButton.IsEnabled = enabled && _preview is not null;
        CancelPreviewButton.IsEnabled = enabled && PreviewCard.IsVisible;
        DemoSelectionPanel.IsEnabled = enabled;
        ReviewDemoSelectionButton.IsEnabled = enabled && _demoPreviewReceiver is not null && _preview is null;
        ChatPicker.IsEnabled = enabled && !snapshot.Busy;
        RerunChecksButton.IsEnabled = enabled && !snapshot.Busy && chat.Checks.Count > 0 && chat.Record.Agent is not null;
        ToolTip.SetTip(RerunChecksButton, chat.Checks.Count == 0 ? "No checks are set up yet. Use Set up checks… above."
            : snapshot.Busy ? "Wait for the current turn or check to finish."
            : chat.Record.Agent is null ? "Send a message first."
            : "Run the approved checks again. Nothing is changed and no fix job starts.");
        // Switching chats waits for the running turn: the other chats and projects grey out until it ends.
        var canLeave = !snapshot.Busy && !_writerHeld;
        foreach (var other in new Control[] { PastChatsAbove, PastChats, OtherProjectsSection, NewChatButton })
            (other.IsEnabled, other.Opacity) = (canLeave, canLeave ? 1 : 0.4);
        ApproveButton.IsEnabled = DenyButton.IsEnabled = !_closing && snapshot.Approval is not null;
        RecheckButton.IsEnabled = false;
        NoSaveButton.IsVisible = NewSavedButton.IsVisible = false;
        DeleteHistoryButton.IsVisible = OpenChatMenu.IsEnabled = _chatHistory is not null;
        DeleteHistoryButton.IsEnabled = ConfirmDeleteButton.IsEnabled = enabled && !snapshot.Busy && !_writerHeld;
    }

    /// <summary>Deletes the saved conversation and its recovery copies, then starts an empty chat in the same worktree.</summary>
    /// <remarks><paramref name="withWorktree"/> only from the sidebar's Delete, whose confirmation says the worktree goes too.</remarks>
    private async Task DeleteChat(LiveChatSession chat, bool withWorktree)
    {
        if (_chatHistory is not { } history || _chatWorktree is not { } worktree)
            return;
        if (withWorktree && worktree.PrivateGitDirectory is null && _chatsRoot is { } chatsRoot)
        {
            // A repository chat owns its linked worktree: move to a fresh one, then remove the old one with the chat.
            if (chat.Snapshot.Busy || _writerHeld)
            {
                await Add("Relay", "Stop the running turn before deleting the chat.");
                return;
            }
            var repository = history.Repository;
            var fresh = await Task.Run(() => GitWorktree.CreateLinked(repository, Path.Combine(Path.GetDirectoryName(chatsRoot)!, "worktrees")));
            await OpenChat(ChatHistory.Start(chatsRoot, repository, fresh), fresh);
            var note = await Task.Run(() => history.DeleteWithWorktree(worktree));
            await RefreshPastChats();
            if (note is not null)
                await Add("Relay", note);
            ActivityLabel.Text = "CHAT DELETED";
            ActivityText.Text = "The conversation, its worktree and its branch were removed.";
            return;
        }
        var next = await Task.Run(() => history.DeleteAndStartOver(worktree));
        if (!chat.StartOver(next.Store))
        {
            await Add("Relay", "The chat could not be cleared while an agent is working. Its saved copy was deleted; stop the turn and try again.");
            return;
        }
        _chatHistory = next;
        DeleteConfirmation.IsVisible = false;
        _chat.Clear();
        _lines.Clear();
        _shown = 0;
        _live = null;
        await Refresh();
        await FillChatPicker();
        await RefreshPastChats();
        ActivityLabel.Text = "CHAT DELETED";
        ActivityText.Text = "The conversation and its recovery copies were removed. Worktree files were kept.";
    }

    private void UpdateChatNotice(ChatSnapshot snapshot)
    {
        var quota = !snapshot.Busy && !_writerHeld && _record is { Outcome: RunOutcome.ConfirmedQuota, RunId: not null };
        QuotaNotice.IsVisible = quota && _record!.RunId != _dismissedQuotaRun && !PreviewCard.IsVisible;
        ActivityCard.IsVisible = !quota && !snapshot.Busy &&
            !snapshot.Status.EndsWith(" finished. Send a follow-up or switch agent.", StringComparison.Ordinal) &&
            !snapshot.Status.EndsWith(" stopped. Send a follow-up or switch agent.", StringComparison.Ordinal);        FailedTurnActions.IsVisible = ActivityCard.IsVisible && snapshot.Status.Contains(" ended as ", StringComparison.Ordinal);
        // Rate limit or overload: offer the other agent, but never switch on its own (only confirmed usage limits do).
        ContinueAfterFailure.IsVisible = FailedTurnActions.IsVisible && _record?.Outcome == RunOutcome.TransientFailure;
        ContinueAfterFailure.Content = $"Continue with {(snapshot.Active == AgentKind.Codex ? AgentKind.Claude : AgentKind.Codex)}";

        if (!QuotaNotice.IsVisible)
            StopAutoSwitch();
        else if (Chat is not { } chat || !ShowAutoSwitch(chat, snapshot.Active))
        {
            QuotaTitle.Text = $"{snapshot.Active} reached its usage limit";
            WaitForAgent.Content = $"Wait for {snapshot.Active}";
            ContinueAfterQuota.Content = $"Continue with {(snapshot.Active == AgentKind.Codex ? AgentKind.Claude : AgentKind.Codex)}";
        }
    }

    private void DismissQuotaNotice(object? sender, RoutedEventArgs args)
    {
        _dismissedQuotaRun = _record?.RunId;
        QuotaNotice.IsVisible = false;
        StopAutoSwitch();
        Composer.Focus();
    }

    // The handoff preview's model and effort selectors serve both Demo and Live chat.
    // On Auto the receiver runs the routed pair, so the preview shows that one rather than the composer's.
    private RequestedSettings? PreviewSelection(AgentKind kind) => Chat is { } chat ? chat.Planned(kind) ?? chat.Selection(kind) : Demo.Selection(kind);

    private IReadOnlyList<ModelOption> PreviewModels(AgentKind kind) =>
        Chat is { } chat ? chat.Offered(kind) : DemoModelOptions.For(kind);

    private void SelectForPreview(AgentKind kind, RequestedSettings settings)
    {
        if (Chat is not { } chat)
        {
            Demo.Select(kind, settings);
            return;
        }

        chat.Select(kind, settings);
        if (chat.Auto)
        {
            // Picking a pair in the preview is a manual choice, as in the composer: Auto turns off.
            chat.Auto = false;
            _ = FillChatPicker();
            SaveSettings();
        }
        // The reviewed preview named the old pair; it is withdrawn so only a fresh review can be confirmed.
        if (_preview is { } old)
            chat.Cancel(old.Id);
    }

    private void ShowChatSettings(LiveChatSession chat)
    {
        FillTiers(chat);
        var history = _chatHistory is null or { IsUnsaved: true } ? "History: kept in memory only (No-save)" : "History: saved on this device, encrypted";
        SettingsGeneral.Text = chat.PlainFolder
            ? $"Mode: Live · plain folder, edited in place\nFolder: {chat.WorktreePath}\nChanges are tracked in Relay's own history (outside the folder); nothing is added to it.\n{history}"
            : $"Mode: Live · linked worktree\nWorktree: {chat.WorktreePath}\n{history}";
        SettingsAgents.Text = "One agent works on a task at a time. You switch from the composer, or automatically when one runs low if turned on below. " +
            "The picker offers only models the provider listed, up to the maximum effort set here.";
        ChatAgentSettings.IsVisible = true;
        AgentStatusPanel.IsVisible = _chatBackend is RealLiveChatBackend;
        BringToFrontOnApproval.IsVisible = true;
        FillModeSetting(chat, AgentKind.Codex, CodexModeSetting);
        FillModeSetting(chat, AgentKind.Claude, ClaudeModeSetting);
        ShowAgentStatus();
        _updatingPreferences = true;
        FillPreference(chat, AgentKind.Codex, CodexPreferredModel, CodexLevels, CodexEnabled);
        FillPreference(chat, AgentKind.Claude, ClaudePreferredModel, ClaudeLevels, ClaudeEnabled);
        _updatingPreferences = false;
    }

    private void FillPreference(LiveChatSession chat, AgentKind kind, ComboBox model, Button levels, ToggleButton enabled)
    {
        var preference = chat.Preference(kind);
        var all = chat.Listed(kind);
        model.ItemsSource = all;
        model.SelectedItem = all.FirstOrDefault(option => option.Id == preference.PreferredModel);
        enabled.IsChecked = preference.Enabled;

        // Every level any of this provider's models lists, in the provider's order; each is a checkbox in the button's flyout.
        var listed = all.SelectMany(option => option.Efforts).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var boxes = listed.Select(effort => new CheckBox { Content = AgentPreference.Label(effort), Tag = effort, IsChecked = preference.Allows(effort) }).ToList();
        foreach (var box in boxes)
            box.IsCheckedChanged += (_, _) => LevelsChanged(chat, kind, levels, boxes);
        levels.Flyout = new Flyout { FlyoutPresenterClasses = { "pickerMenu" }, Content = new StackPanel { Spacing = 2, Children = { new TextBlock {
            Text = "Choose which levels appear in the picker. Availability varies by model.", TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxWidth = 240,
            Classes = { "muted" } } } } };
        foreach (var box in boxes)
            ((StackPanel)((Flyout)levels.Flyout).Content!).Children.Add(box);
        levels.Content = LevelsSummary(listed, preference);
    }

    private static string LevelsSummary(IReadOnlyList<string> listed, AgentPreference preference)
    {
        var shown = listed.Where(preference.Allows).ToList();
        return shown.Count == listed.Count ? "All levels" : shown.Count == 0 ? "None" : string.Join(", ", shown.Select(AgentPreference.Label));
    }

    private void LevelsChanged(LiveChatSession chat, AgentKind kind, Button levels, IReadOnlyList<CheckBox> boxes)
    {
        if (_updatingPreferences)
            return;
        var shown = boxes.Where(box => box.IsChecked == true).Select(box => (string)box.Tag!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var preference = chat.Preference(kind) with { Levels = shown };
        chat.SetPreference(kind, preference);
        levels.Content = LevelsSummary(boxes.Select(box => (string)box.Tag!).ToList(), preference);
        _pickerFor = null;
    }

    /// <summary>The project's other saved chats, newest first; the open one is the highlighted row above them.</summary>
    private async Task RefreshPastChats()
    {
        if (_chatHistory is not { } current || _chatsRoot is not { } root)
            return;
        var all = await Task.Run(() => ChatHistory.List(root, current.Repository));
        RailTaskTitle.Text = all.FirstOrDefault(entry => entry.ChatId == current.ChatId)?.Title ?? (current.IsUnsaved ? "Unsaved chat (No-save)" : "New chat");
        // The open chat's row sits where the tree puts it, so a fork shows nested under the chat it came from.
        var listed = all.Any(entry => entry.ChatId == current.ChatId) ? all : [new(current.ChatId, "", DateTime.UtcNow), .. all];
        // The open chat stays visible: its ancestors are never collapsed.
        for (var parent = listed.FirstOrDefault(entry => entry.ChatId == current.ChatId)?.ParentId; parent is not null;
             parent = listed.FirstOrDefault(entry => entry.ChatId == parent)?.ParentId)
            if (!_collapsedChats.Remove(parent))
                break;
        var nested = ChatEntry.Nest(listed, _collapsedChats);
        var at = nested.FindIndex(entry => entry.ChatId == current.ChatId);
        PastChatsAbove.ItemsSource = nested[..at];
        PastChats.ItemsSource = nested[(at + 1)..];
        RailTask.Margin = new Avalonia.Thickness(nested[at].Depth * 14, 0, 0, 0);
        RailTaskChevron.IsVisible = nested[at].HasForks;
        RailTaskChevron.Classes.Set("open", nested[at].Expanded);
        ToolTip.SetTip(RailTaskChevron, nested[at].ChevronTip);
        var others = (await Task.Run(() => ChatHistory.Projects(root)))
            .Where(path => !string.Equals(path, current.Repository, StringComparison.OrdinalIgnoreCase))
            .Select(path => new ProjectEntry(path, Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)))).ToList();
        OtherProjects.ItemsSource = others;
        OtherProjectsSection.IsVisible = others.Count > 0;
    }

    public sealed record ProjectEntry(string Path, string Name);

    /// <summary>Chats whose forks are hidden in the sidebar, for this run of the app.</summary>
    private readonly HashSet<string> _collapsedChats = [];

    /// <summary>The chevron on a chat row: shows or hides its forks.</summary>
    private void ToggleForks(object? sender, RoutedEventArgs args)
    {
        args.Handled = true;
        var id = sender == RailTaskChevron ? _chatHistory?.ChatId : ((sender as Control)?.DataContext as ChatEntry)?.ChatId;
        if (id is null)
            return;
        if (!_collapsedChats.Remove(id))
            _collapsedChats.Add(id);
        RunAction(RefreshPastChats);
    }

    /// <summary>A tap anywhere on a section header row toggles it, except on its buttons, which do their own thing.</summary>
    private void ToggleSectionRow(object? sender, Avalonia.Input.TappedEventArgs args)
    {
        if (args.Source is Avalonia.Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;
        if ((sender as Panel)?.Children.OfType<Button>().FirstOrDefault(button => button.Classes.Contains("chevron")) is { } chevron)
            ToggleSection(chevron, args);
    }

    /// <summary>A section header's chevron: shows or hides the panel named in its Tag.</summary>
    private void ToggleSection(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string name } button || this.FindControl<Control>(name) is not { } panel)
            return;
        panel.IsVisible = !panel.IsVisible;
        button.Classes.Set("open", panel.IsVisible);
        ToolTip.SetTip(button, panel.IsVisible ? "Collapse" : "Expand");
    }

    /// <summary>Switches to another project: its last chat if it still opens, otherwise a new chat there.</summary>
    private void OpenProject(object? sender, RoutedEventArgs args) => RunAction(async () =>
    {
        if ((sender as Control)?.DataContext is not ProjectEntry project || _chatsRoot is not { } root || !CanLeaveChat())
            return;
        if (await Task.Run(() => ChatHistory.Open(root, project.Path)) is var (history, worktree))
            await OpenChat(history, worktree);
        else
            await StartChatIn(project.Path);
    });

    private string? LastUserMessage() => Chat?.Record.Messages.LastOrDefault(message => message.IsUser)?.Text;

    private void RetryLastMessage(object? sender, RoutedEventArgs args)
    {
        if (Chat is { } chat && LastUserMessage() is { Length: > 0 } text)
            SendChat(chat, text);
    }

    private void EditLastMessage(object? sender, RoutedEventArgs args)
    {
        if (LastUserMessage() is not { Length: > 0 } text)
            return;
        Composer.Text = text;
        Composer.CaretIndex = text.Length;
        Composer.Focus();
    }

    private void NewChat(object? sender, RoutedEventArgs args)
    {
        if (sender is not Control button || _chatHistory is not { } current)
            return;
        var menu = new ContextMenu();
        var here = new MenuItem { Header = $"New chat in {Path.GetFileName(current.Repository.TrimEnd(Path.DirectorySeparatorChar))}" };
        here.Click += (_, _) => RunAction(() => StartChatIn(current.Repository));
        var unsaved = new MenuItem { Header = "New unsaved chat (No-save)" };
        ToolTip.SetTip(unsaved, "Kept in memory only: not listed, not reopened, gone when you close it or open another chat. Worktree files are kept.");
        unsaved.Click += (_, _) => RunAction(() => StartChatIn(current.Repository, unsaved: true));
        menu.Items.Add(PickProject("New project…", "Choose or create the folder to work in"));
        menu.Items.Add(PickProject("Import project…", "Choose an existing project or repository"));
        menu.Items.Add(new Separator());
        menu.Items.Add(here);
        menu.Items.Add(unsaved);
        menu.Open(button);
    }

    private void CopyMessage(object? sender, RoutedEventArgs args) => RunAction(async () =>
    {
        if ((sender as Control)?.DataContext is ChatLine line && Clipboard is { } clipboard)
            await clipboard.SetTextAsync(ResponseText(_lines, line));
    });

    /// <summary>The whole reply <paramref name="line"/> ends: the agent's text since your message, a Relay note or another agent's reply, which Verbose shows as several lines.</summary>
    internal static string ResponseText(List<ChatLine> lines, ChatLine line)
    {
        var end = lines.FindLastIndex(candidate => ReferenceEquals(candidate, line));
        if (end < 0)
            return line.Text;
        var start = end;
        // One section: the same agent's run of lines, ended by your message, a Relay note (a handoff) or another agent.
        while (start > 0 && lines[start - 1] is { IsUser: false, IsNote: false } previous && previous.AgentName == line.AgentName)
            start--;
        return string.Join("\n\n", lines.Skip(start).Take(end - start + 1).Where(part => part.IsAgent && part.HasText).Select(part => part.Text));
    }

    /// <summary>
    /// A saved chat nested under this one in the sidebar, holding its messages up to and including <paramref name="sender"/>'s
    /// and a "Forked from" note; it continues with the same agent.
    /// </summary>
    /// <remarks>The agent gets a new provider session; its first turn carries the copied conversation (<see cref="Handoff.WithConversation"/>).</remarks>
    private void ForkFromMessage(object? sender, RoutedEventArgs args) => RunAction(async () =>
    {
        if ((sender as Control)?.DataContext is not ChatLine { Index: >= 0 } line || Chat?.Record is not { } record || _chatHistory is not { } current)
            return;
        var title = RailTaskTitle.Text ?? "this chat";
        var fork = record with
        {
            Messages = [.. record.Messages.Take(line.Index + 1), new TaskMessage("Relay", $"Forked from [{title.Replace('[', '(').Replace(']', ')')}]({LinkActions.ChatScheme}{current.ChatId})").Stamped()],
            ProviderSessions = ProviderSessionsEmpty, RunId = null, Outcome = null, Stage = TaskStage.ReadyForHandoff,
        };
        await StartChatIn(current.Repository, current.ChatId, fork);
    });

    private static readonly System.Collections.Immutable.ImmutableDictionary<AgentKind, string> ProviderSessionsEmpty =
        System.Collections.Immutable.ImmutableDictionary<AgentKind, string>.Empty;

    private MenuItem PickProject(string header, string title)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => RunAction(async () =>
        {
            var picked = await StorageProvider.OpenFolderPickerAsync(new() { Title = title, AllowMultiple = false });
            if (picked is [var folder] && folder.TryGetLocalPath() is { } path)
                await StartChatIn(path);
        });
        return item;
    }

    /// <summary>A new chat in <paramref name="project"/>: a fresh linked worktree for a Git repository, the folder itself otherwise.</summary>
    private async Task StartChatIn(string project, string? parentId = null, TaskRecord? copied = null, bool unsaved = false)
    {
        if (_chatsRoot is not { } root || _chatWorktree is not { } open || !CanLeaveChat())
            return;
        var data = Path.GetDirectoryName(root)!;
        GitWorktree next;
        try
        {
            next = await Task.Run(() =>
                string.Equals(project, _chatHistory?.Repository, StringComparison.OrdinalIgnoreCase) && open.PrivateGitDirectory is not null ? open
                : GitWorktree.IsRepository(project) ? GitWorktree.CreateLinked(project, Path.Combine(data, "worktrees"))
                : GitWorktree.OpenPlainFolder(project, Path.Combine(data, "folder-history")));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            await Add("Relay", $"Could not open {project}: {error.Message}");
            return;
        }
        var history = unsaved ? ChatHistory.Unsaved(root, project) : ChatHistory.Start(root, project, next, parentId: parentId);
        if (copied is not null)
            await Task.Run(() => history.Store.Save(copied));
        await OpenChat(history, next);
    }

    private void OpenPastChat(object? sender, RoutedEventArgs args)
    {
        if ((sender as Control)?.DataContext is ChatEntry entry)
            OpenChatById(entry.ChatId);
    }

    /// <summary>Opens a saved chat of this project; also what a "Forked from" link does.</summary>
    private void OpenChatById(string chatId) => RunAction(async () =>
    {
        if (_chatHistory is not { } current || chatId == current.ChatId || _chatsRoot is not { } root || !CanLeaveChat())
            return;
        if (await Task.Run(() => ChatHistory.Open(root, current.Repository, chatId: chatId)) is not var (history, worktree))
        {
            await Add("Relay", "That chat's worktree is gone, so it cannot be reopened.");
            return;
        }
        await OpenChat(history, worktree);
    });

    private void AskDeletePastChat(object? sender, RoutedEventArgs args)
    {
        if ((sender as Control)?.DataContext is not ChatEntry entry)
            return;
        var row = RowOf(entry, PastChatsAbove, PastChats);
        ConfirmDelete(row, entry.Title, Linked, async () =>
        {
            var openPath = _chatWorktree?.Path;
            if (_chatHistory is { } current && _chatsRoot is { } root && await Task.Run(() =>
                {
                    string? note = null;
                    if (ChatHistory.Open(root, current.Repository, chatId: entry.ChatId) is var (history, worktree))
                        // Never remove the worktree the open chat is using.
                        note = string.Equals(worktree.Path, openPath, StringComparison.OrdinalIgnoreCase)
                            ? Run(history.Delete) : history.DeleteWithWorktree(worktree);
                    // Opening it to delete made it the one to reopen; the open chat stays that.
                    ChatHistory.Open(root, current.Repository, chatId: current.ChatId);
                    return note;
                }) is { } kept)
                    await Add("Relay", kept);
            await RefreshPastChats();
        });
    }

    private void AskDeleteOpenChat(object? sender, RoutedEventArgs args)
    {
        if (_chatHistory is null || Chat is not { } chat)
            return;
        ConfirmDelete(RailTask, RailTaskTitle.Text ?? "this chat", Linked, () => DeleteChat(chat, withWorktree: true));
    }

    private bool Linked => _chatWorktree?.PrivateGitDirectory is null;

    private static string? Run(Action action) { action(); return null; }

    private void AskDeleteProject(object? sender, RoutedEventArgs args)
    {
        if ((sender as Control)?.DataContext is not ProjectEntry project)
            return;
        var row = RowOf(project, OtherProjects);
        ConfirmDelete(row, project.Name, linked: true, async () =>
        {
            if (_chatsRoot is not { } root)
                return;
            foreach (var note in await Task.Run(() => ChatHistory.DeleteProject(root, project.Path)))
                await Add("Relay", note);
            await RefreshPastChats();
        }, $"Delete every chat of \"{project.Name}\"? Their worktrees and relay branches are removed too, with any changes in them. The project folder is kept.", "Delete chats");
    }

    // A ContextMenu opened by right-click leaves PlacementTarget null, so the confirmation anchors on the item's row in its list.
    private Control RowOf(object item, params ItemsControl[] lists) =>
        lists.Select(list => list.ContainerFromItem(item)).OfType<Control>().FirstOrDefault() ?? ProjectSidebar;

    private void ConfirmDelete(Control anchor, string title, bool linked, Func<Task> delete, string? text = null, string action = "Delete chat")
    {
        var flyout = new Flyout { Placement = PlacementMode.Right };
        var cancel = new Button { Content = "Cancel" };
        var confirm = new Button { Content = action, Classes = { "danger" } };
        cancel.Click += (_, _) => flyout.Hide();
        confirm.Click += (_, _) =>
        {
            flyout.Hide();
            RunAction(delete);
        };
        flyout.Content = new StackPanel
        {
            Spacing = 8, MaxWidth = 300,
            Children =
            {
                new TextBlock { Text = text ?? (linked ? $"Delete \"{title}\"? Its worktree and relay branch are removed too, with any changes in them." : $"Delete \"{title}\" and its recovery copy? The folder's files are kept."), TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Children = { cancel, confirm } },
            },
        };
        flyout.ShowAt(anchor);
    }

    // While a turn runs the other chats are greyed out (SetChatControls), so a refusal here needs no note.
    private bool CanLeaveChat() => Chat is not { } chat || !chat.Snapshot.Busy && !_writerHeld;

    /// <summary>Closes the open chat and opens <paramref name="history"/> in its worktree, as at launch.</summary>
    private async Task OpenChat(ChatHistory history, GitWorktree worktree)
    {
        SaveSettings();
        await EndSession();
        (_chatHistory, _chatWorktree) = (history, worktree);
        await InitializeChat();
    }

    private CheckBox[] ShareBoxes => [ShareRequest, ShareFindings, ShareFiles, ShareChecks, ShareTranscript];

    private void RestoreSettings(ChatSettings settings, LiveChatSession chat)
    {
        settings.Apply(chat);
        RestoreShell(settings.Shell);
        if (settings.View >= 0 && settings.View < TranscriptViews.Length)
            ViewSelector.SelectedIndex = settings.View;
        ShowTurnStats.IsChecked = settings.ShowTurnStats;
        AutoSwitchOnQuota.IsChecked = settings.AutoSwitch;
        UsageViewSetting.SelectedIndex = Math.Clamp(settings.UsageView, 0, 2);
        ShowReserves(settings);
        foreach (var (box, on) in ShareBoxes.Zip(settings.Share ?? []))
            box.IsChecked = on;
        RestoreCollaborate(settings, chat);
        foreach (var (key, pick) in settings.Tiers ?? [])
            if (key.Split(':') is [var agent, var tier] && Enum.TryParse<AgentKind>(agent, out var kind) && Enum.TryParse<RouteTier>(tier, out var level))
                chat.SetTier(kind, level, ParsePair(pick));
        chat.Auto = settings.Auto;
    }

    /// <summary>Written when the window closes, for the app's own launch only.</summary>
    private void SaveSettings()
    {
        if (_chatHistory is null || Chat is not { } chat)
            return;
        new ChatSettings(ViewSelector.SelectedIndex, ShowTurnStats.IsChecked == true, ShareBoxes.Select(box => box.IsChecked == true).ToArray(),
            new() { [AgentKind.Codex] = ChatSettings.Capture(chat, AgentKind.Codex), [AgentKind.Claude] = ChatSettings.Capture(chat, AgentKind.Claude) },
            AutoSwitchOnQuota.IsChecked == true, 5, 3,
            Math.Max(0, UsageViewSetting.SelectedIndex),
            new() { [AgentKind.Codex] = chat.Reserve(AgentKind.Codex), [AgentKind.Claude] = chat.Reserve(AgentKind.Claude) },
            _shell?.Path, CollaborateToggle.IsChecked == true, _projectChecks, chat.Auto,
            (from kind in new[] { AgentKind.Codex, AgentKind.Claude } from tier in Enum.GetValues<RouteTier>()
             let saved = chat.TierSetting(kind, tier) where saved is not null
             select (Key: $"{kind}:{tier}", Pick: saved.Model)).ToDictionary(row => row.Key, row => row.Pick))
            .Save(ChatSettings.DefaultPath);
    }

    private void PreferenceChanged(object? sender, RoutedEventArgs args)
    {
        if (_updatingPreferences || Chat is not { } chat)
            return;
        chat.SetPreference(AgentKind.Codex, chat.Preference(AgentKind.Codex) with { PreferredModel = (CodexPreferredModel.SelectedItem as ModelOption)?.Id, Enabled = CodexEnabled.IsChecked != false });
        chat.SetPreference(AgentKind.Claude, chat.Preference(AgentKind.Claude) with { PreferredModel = (ClaudePreferredModel.SelectedItem as ModelOption)?.Id, Enabled = ClaudeEnabled.IsChecked != false });
        _pickerFor = null;
    }

    /// <summary>
    /// The top bar's "where are we working" label: the project's folder, shortened from the left so it never crowds the buttons,
    /// and whether Relay edits it in place or in a linked worktree. The tooltip has the full paths; a click offers open and copy.
    /// </summary>
    private void ShowWorkspace(string project, string worktree, bool inPlace)
    {
        _workspaceProject = project;
        var parts = project.TrimEnd('\\', '/').Split('\\', '/');
        var shown = parts.Length <= 4 ? project.TrimEnd('\\', '/') : "…\\" + string.Join('\\', parts[^3..]);
        WorkspaceLabel.Text = $"{shown}  ·  {(inPlace ? "edited in place" : "linked worktree")}";
        ToolTip.SetTip(WorkspaceLabel, inPlace || worktree == project ? project : $"Project: {project}\nWorktree: {worktree}");
    }

    private void WorkspaceClicked(object? sender, Avalonia.Input.PointerPressedEventArgs args)
    {
        if (_workspaceProject is { } project && sender is Control label && args.GetCurrentPoint(label).Properties.IsLeftButtonPressed)
            LinkActions.Menu(project, label).Open(label);
    }
}
