using AiTaskRelay.Core;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace AiTaskRelay.Desktop;

/// <summary>Live chat mode: real providers in a linked worktree, the composer's model and effort picker, and approval cards.</summary>
public sealed partial class DemoWindow
{
    private ILiveChatBackend? _chatBackend;
    private GitWorktree? _chatWorktree;
    private AgentKind _chatFirst;
    private bool _updatingChatPicker;
    private bool _updatingPreferences;
    private AgentKind? _pickerFor;
    private LiveChatSession? Chat => _session as LiveChatSession;

    // Live chat: nothing is sent until the operator sends a message; switching agents always shows a handoff preview first.
    internal DemoWindow(ILiveChatBackend backend, GitWorktree worktree, AgentKind first = AgentKind.Codex) : this(noSave: true)
    {
        _chatBackend = backend;
        _chatWorktree = worktree;
        _chatFirst = first;
        Title = "AI Task Relay — Live";
        ModeBadge.Text = "Live";
        SidebarNote.Text = "Linked worktree · live agents";
        Composer.Watermark = "Message…";
        ActivityLabel.Text = "LIVE";
        ActivityText.Text = "Loading the models each provider lists…";
        ChatPicker.IsVisible = true;
        DisconnectButton.IsVisible = false;
        PreviewModelLabel.Text = "Model";
    }

    private async Task InitializeChat()
    {
        _ = OpenSetupIfNeeded();
        HistoryStatus.Text = "●  In memory · nothing saved";
        var (backend, worktree, first) = (_chatBackend!, _chatWorktree!, _chatFirst);
        WorkspaceLabel.Text = worktree.PrivateGitDirectory is null ? "linked worktree" : "folder · edited in place";
        var session = await Task.Run(() => new LiveChatSession(backend, worktree, first));
        _session = session;
        foreach (var kind in new[] { AgentKind.Codex, AgentKind.Claude })
        {
            try { await session.ModelsAsync(kind); }
            catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException)
            {
                await Add("Relay", $"Could not read {kind}'s model list: {error.Message}");
            }
        }

        await Refresh();
        SyncMessages();
        await FillChatPicker();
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
            if (snapshot.Version == _liveSeen)
                return;
            _liveSeen = snapshot.Version;
            await Refresh();
            SyncMessages();
            ActivityLabel.Text = snapshot.Busy ? $"{snapshot.Active.ToString().ToUpperInvariant()} · LIVE" : "LIVE";
            ActivityText.Text = snapshot.Busy && snapshot.Streaming.Length > 0 ? snapshot.Streaming : snapshot.Status;
            ShowChatApproval(snapshot.Approval);
            if (_pickerFor != snapshot.Active)
                await FillChatPicker();
            if (_action.IsCompleted)
                SetControls(busy: false);
        }
        catch (Exception error)
        {
            if (!_closing && _session is not null)
            {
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
        ApprovalTitle.Text = approval.Review ? $"{approval.Agent}: {approval.Action}" : $"{approval.Agent} wants to: {approval.Action}";
        ApproveButton.Content = approval.Review ? "Keep" : "Approve";
        DenyButton.Content = approval.Review ? "Revert" : "Deny";
        ApprovalDetail.Text = approval.Detail;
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
        _updatingChatPicker = true;
        _pickerFor = kind;
        ChatAgentLabel.Text = kind.ToString();
        ChatModelSelector.ItemsSource = models;
        ChatModelSelector.SelectedItem = model;
        ChatEffortSelector.ItemsSource = model?.Efforts;
        ChatEffortSelector.SelectedItem = selection?.Effort;
        var modes = PermissionModes.For(kind).Select(mode => new ModeChoice(kind, mode)).ToList();
        ChatModeSelector.ItemsSource = modes;
        ChatModeSelector.SelectedItem = modes.First(choice => choice.Mode == chat.Mode(kind));
        ChatModeWarning.IsVisible = PermissionModes.Unrestricted(chat.Mode(kind));
        _updatingChatPicker = false;
    }

    private sealed record ModeChoice(AgentKind Agent, PermissionMode Mode)
    {
        public override string ToString() => PermissionModes.Label(Agent, Mode);
    }

    private void ChatModeChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (_updatingChatPicker || Chat is not { } chat || sender is not ComboBox { SelectedItem: ModeChoice choice })
            return;
        if (PermissionModes.Unrestricted(choice.Mode) && chat.Mode(choice.Agent) != choice.Mode)
        {
            // Not applied until the operator confirms; the pickers go back to the current mode meanwhile.
            _pendingMode = choice;
            FillModeSetting(chat, choice.Agent, sender == ChatModeSelector ? ChatModeSelector : (ComboBox)sender);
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
        FillModeSetting(chat, choice.Agent, choice.Agent == AgentKind.Codex ? CodexModeSetting : ClaudeModeSetting);
        if (_pickerFor == choice.Agent)
            _pickerFor = null;
        ChatModeWarning.IsVisible = PermissionModes.Unrestricted(chat.Mode(chat.Snapshot.Active));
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
        if (_updatingChatPicker || Chat is not { } chat || _pickerFor is not { } kind || ChatModelSelector.SelectedItem is not ModelOption model)
            return;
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
            chat.Select(kind, new RequestedSettings(model.Id, effort));
    }

    private void SendChat(LiveChatSession chat, string text) => RunAction(async () =>
    {
        if (!await Task.Run(() => chat.Send(text)))
        {
            ActivityText.Text = chat.Snapshot.Busy ? "Wait for the current turn to finish, or press Stop."
                : chat.Record.Agent is { } owner && owner != chat.Snapshot.Active ? "Use Switch agent to hand the task over first."
                : chat.Selection(chat.Snapshot.Active) is null ? $"Choose a model and effort for {chat.Snapshot.Active} first."
                : "The message could not be sent now. Windows may still report the previous agent's job; try again shortly.";
            return;
        }

        Composer.Text = "";
        Composer.Focus();
    });

    private void SetChatControls(LiveChatSession chat, bool enabled)
    {
        var snapshot = chat.Snapshot;
        SendButton.IsEnabled = enabled && !snapshot.Busy && !PreviewCard.IsVisible;
        StopButton.IsEnabled = enabled && snapshot.Busy;
        SwitchButton.IsEnabled = enabled && !snapshot.Busy && !_writerHeld && _record?.Agent is not null && !PreviewCard.IsVisible;
        ConfirmButton.IsEnabled = enabled && _preview is not null;
        CancelPreviewButton.IsEnabled = enabled && PreviewCard.IsVisible;
        DemoSelectionPanel.IsEnabled = enabled;
        ReviewDemoSelectionButton.IsEnabled = enabled && _demoPreviewReceiver is not null && _preview is null;
        ChatPicker.IsEnabled = enabled && !snapshot.Busy;
        ApproveButton.IsEnabled = DenyButton.IsEnabled = !_closing && snapshot.Approval is not null;
        RecheckButton.IsEnabled = false;
        NoSaveButton.IsVisible = NewSavedButton.IsVisible = DeleteHistoryButton.IsVisible = false;
    }

    // The handoff preview's model and effort selectors serve both Demo and Live chat.
    private RequestedSettings? PreviewSelection(AgentKind kind) => Chat is { } chat ? chat.Selection(kind) : Demo.Selection(kind);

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
        // The reviewed preview named the old pair; it is withdrawn so only a fresh review can be confirmed.
        if (_preview is { } old)
            chat.Cancel(old.Id);
    }

    private void ShowChatSettings(LiveChatSession chat)
    {
        SettingsGeneral.Text = chat.PlainFolder
            ? $"Mode: Live · plain folder, edited in place\nFolder: {chat.WorktreePath}\nChanges are tracked in Relay's own history (outside the folder); nothing is added to it.\nHistory: kept in memory only"
            : $"Mode: Live · linked worktree\nWorktree: {chat.WorktreePath}\nHistory: kept in memory only";
        SettingsAgents.Text = "One agent works on a task at a time. You switch manually from the composer. " +
            "The picker offers only models the provider listed, up to the maximum effort set here.";
        ChatAgentSettings.IsVisible = true;
        AgentStatusPanel.IsVisible = _chatBackend is RealLiveChatBackend;
        BringToFrontOnApproval.IsVisible = true;
        FillModeSetting(chat, AgentKind.Codex, CodexModeSetting);
        FillModeSetting(chat, AgentKind.Claude, ClaudeModeSetting);
        ShowAgentStatus();
        _updatingPreferences = true;
        FillPreference(chat, AgentKind.Codex, CodexPreferredModel, CodexMaxEffort, CodexEnabled);
        FillPreference(chat, AgentKind.Claude, ClaudePreferredModel, ClaudeMaxEffort, ClaudeEnabled);
        _updatingPreferences = false;
    }

    private static void FillPreference(LiveChatSession chat, AgentKind kind, ComboBox model, ComboBox effort, CheckBox enabled)
    {
        var preference = chat.Preference(kind);
        var all = chat.Listed(kind);
        model.ItemsSource = all.Select(option => option.Id).ToList();
        model.SelectedItem = preference.PreferredModel;
        effort.ItemsSource = AgentPreference.EffortRank;
        effort.SelectedItem = preference.MaxEffort;
        enabled.IsChecked = preference.Enabled;
    }

    private void PreferenceChanged(object? sender, RoutedEventArgs args)
    {
        if (_updatingPreferences || Chat is not { } chat)
            return;
        chat.SetPreference(AgentKind.Codex, new(CodexPreferredModel.SelectedItem as string, CodexMaxEffort.SelectedItem as string ?? "max", CodexEnabled.IsChecked != false));
        chat.SetPreference(AgentKind.Claude, new(ClaudePreferredModel.SelectedItem as string, ClaudeMaxEffort.SelectedItem as string ?? "max", ClaudeEnabled.IsChecked != false));
        _pickerFor = null;
    }
}
