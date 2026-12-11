using System.Collections.ObjectModel;
using AiTaskRelay.Core;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AiTaskRelay.Desktop;

public sealed partial class DemoWindow : Window
{
    private static readonly string[] StreamBatches =
    [
        "Reading the task worktree…",
        "Reading the task worktree… Found staged and unstaged edits.",
        "Reading the task worktree… Found staged and unstaged edits. Checking the untracked notes…",
        "The fixture check is running. You can keep typing or stop this run.",
    ];

    private readonly ObservableCollection<ChatLine> _chat = [];
    private readonly DispatcherTimer _stream = new() { Interval = TimeSpan.FromMilliseconds(110) };
    private IRelaySession? _session;
    private ILiveBackend? _liveBackend;
    private readonly DispatcherTimer _livePoll = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private int _liveSeen = -1;
    private bool _polling;
    private bool _startPending;
    private LiveHandoffSession? Live => _session as LiveHandoffSession;
    private DemoSession Demo => (DemoSession)_session!;
    private const string DemoPreviewNote = "Review the exact context the receiving fake agent will get.";
    private DemoHistory? _history;
    private readonly string _historyDirectory;
    private bool _noSave;
    private bool _writerHeld;
    private TaskRecord? _record;
    private HandoffPreview? _preview;
    private bool _updatingDemoSelectors;
    private AgentKind? _demoPreviewReceiver;
    private IReadOnlyList<string> _changes = [];
    private Task _action = Task.CompletedTask;
    private bool _closing;
    private bool _allowClose;
    private bool _streaming;
    private int _batches;
    private string? _error;
    private string? _startupError;

    public DemoWindow() : this(noSave: false) { }

    // Startup error: nothing is created or loaded, and no control can reach the default history.
    public DemoWindow(string startupError) : this(noSave: false)
    {
        _startupError = startupError;
        _error = startupError;
        ActivityLabel.Text = "STARTUP ERROR";
        ActivityText.Text = startupError;
        HistoryStatus.Text = "●  Not started";
        SetControls(busy: false);
    }

    // Opt-in live handoff test: real Codex then Claude in a disposable worktree. Nothing starts until the operator confirms in the window.
    internal DemoWindow(ILiveBackend backend) : this(noSave: true)
    {
        _liveBackend = backend;
        Title = "AI Task Relay — Live handoff test";
        ModeBadge.Text = "Live handoff test";
        SidebarNote.Text = "Disposable worktree · live Codex → Claude test";
        Composer.IsEnabled = false;
        Composer.Watermark = "Free-form messages are disabled in the live handoff test.";
        ActivityLabel.Text = "LIVE HANDOFF TEST";
        ActivityText.Text = "Preparing the disposable Git worktree…";
    }

    public DemoWindow(bool noSave, string? historyDirectory = null)
    {
        _noSave = noSave;
        _historyDirectory = historyDirectory ?? DemoHistory.DefaultDirectory;
        InitializeComponent();
        ChatList.ItemsSource = _chat;
        ActivityLabel.Text = "STARTING DEMO";
        ActivityText.Text = "Preparing the disposable Git worktree…";
        _stream.Tick += (_, _) => RenderStream();
        _livePoll.Tick += (_, _) => PollLive();
        Opened += (_, _) =>
        {
            if (_startupError is null)
                RunAction(() => InitializeDemo(createAfterDeletion: false));
        };
        Closing += CloseAfterCleanup;
    }

    public void SeedHistory(int count)
    {
        for (var index = 0; index < count; index++)
        {
            var line = new ChatLine(index % 2 == 0 ? "Codex · simulated" : "Claude · simulated",
                $"Fixture history {index + 1:N0}. Keep the staged edit and review the current check.", false);
            _lines.Add(line);
            _chat.Add(line);
        }
    }

    private readonly List<ChatLine> _lines = [];
    private int _shown;
    private ChatLine? _live;
    private TranscriptView _view = TranscriptView.Normal;

    private void ViewChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (ViewSelector is null || ViewSelector.SelectedIndex < 0 || (TranscriptView)ViewSelector.SelectedIndex == _view)
            return;
        _view = (TranscriptView)ViewSelector.SelectedIndex;
        _chat.Clear();
        foreach (var line in _lines.Where(line => line.ShownIn(_view)))
            _chat.Add(line);
        if (_live is not null)
            _chat.Add(_live);
        if (_chat.Count > 0)
            ChatList.ScrollIntoView(_chat[^1]);
    }

    /// <summary>The running turn's reply grows inside the transcript, under a "Thinking 12s" style line, until the turn ends.</summary>
    private void ShowLive(AgentKind agent, bool busy, string text, string activity, DateTime since)
    {
        var line = busy ? new ChatLine(agent.ToString(), text, false, $"{activity} {Math.Max(0, (int)(DateTime.UtcNow - since).TotalSeconds)}s") : null;
        if (line == _live)
            return;
        var grew = line is not null && line.Text != _live?.Text;
        if (_live is not null && line is not null)
            _chat[^1] = line;
        else if (_live is not null)
            _chat.Remove(_live);
        else
            _chat.Add(line!);
        _live = line;
        if (line is not null && (grew || _chat.Count == 1) && NearBottom())
            Avalonia.Threading.Dispatcher.UIThread.Post(() => ChatList.ScrollIntoView(line), Avalonia.Threading.DispatcherPriority.Background);
    }

    // Follow the stream only when the reader is already at the end, so scrolling up to read is not undone.
    private bool NearBottom() => ChatList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is not { } viewer ||
        viewer.Offset.Y + viewer.Viewport.Height >= viewer.Extent.Height - 80;

    private async Task InitializeLive()
    {
        HistoryStatus.Text = "●  In memory · nothing saved";
        var backend = _liveBackend!;
        _session = await Task.Run(() => new LiveHandoffSession(backend));
        await Refresh();
        SyncMessages();
        _liveSeen = -1;
        _livePoll.Start();
        ShowStartConfirmation();
    }

    // First confirmation: show who receives what, with the safeguards. Nothing has launched or been sent.
    private void ShowStartConfirmation()
    {
        _startPending = true;
        PreviewTitle.Text = "Start the Codex turn · live test";
        PreviewNote.Text = "Review exactly what will be sent to Codex. Nothing runs until you confirm. Cancel sends nothing and starts no provider process.";
        PreviewText.Text = Live!.StartDescription;
        PreviewRequested.Text = Live.Requested(AgentKind.Codex).Describe(AgentKind.Codex);
        PreviewRequested.IsVisible = true;
        ConfirmButton.Content = "Start Codex turn";
        PreviewCard.IsVisible = true;
        ConfirmButton.Focus();
    }

    private async void PollLive()
    {
        if (Chat is not null)
        {
            PollChat();
            return;
        }
        if (_polling || _closing || Live is not { } live)
            return;
        _polling = true;
        try
        {
            var snapshot = live.Snapshot;
            if (snapshot.Version == _liveSeen)
                return;
            _liveSeen = snapshot.Version;
            await Refresh();
            SyncMessages();
            // Label and controls change together, after the transcript, so what the operator sees is consistent.
            ActivityLabel.Text = snapshot.Label;
            ActivityText.Text = snapshot.Text;
            if (_action.IsCompleted)
                SetControls(busy: false);
        }
        catch (Exception error)
        {
            if (!_closing && _session is not null)
            {
                _error = error.Message;
                ActivityLabel.Text = "DIAGNOSTIC PAUSED";
                ActivityText.Text = error.Message;
            }
        }
        finally { _polling = false; }
    }

    private void SyncMessages()
    {
        for (var index = _shown; _record is not null && index < _record.Messages.Length; index++)
            ShowMessage(_record.Messages[index]);
    }

    private async Task InitializeDemo(bool createAfterDeletion)
    {
        if (_liveBackend is not null)
        {
            await InitializeLive();
            return;
        }
        if (_chatBackend is not null)
        {
            await InitializeChat();
            return;
        }

        HistoryStatus.Text = _noSave ? "●  No-save · in memory" : "●  Encrypted local history";
        var (session, restored) = await Task.Run(() =>
        {
            if (_noSave)
                return (new DemoSession(new MemoryTaskStore(), null), false);
            _history ??= new DemoHistory(_historyDirectory);
            if (_history.IsDeleted && !createAfterDeletion)
            {
                _history.Delete();
                return ((DemoSession?)null, false);
            }
            var checkpoint = _history.Load();
            return (new DemoSession(_history, checkpoint), checkpoint is not null);
        });
        _session = session;
        if (session is null)
        {
            ActivityLabel.Text = "HISTORY DELETED";
            ActivityText.Text = "Start a new demo to create a fresh conversation.";
            return;
        }
        await Refresh();
        foreach (var message in _record!.Messages)
            ShowMessage(message);
        if (restored)
            ShowRecoveryState();
        else
            StartStream();
    }

    private void ShowRecoveryState()
    {
        ActivityLabel.Text = _writerHeld ? "HANDOFF BLOCKED" : "HISTORY RESTORED";
        ActivityText.Text = _writerHeld
            ? "Windows still reports a writer reservation. Handoff stays blocked until ownership is reconciled."
            : "No agent restarted. Windows confirmed the worktree is available for a manual handoff.";
        RecheckButton.IsVisible = _writerHeld;
    }

    private void RecheckWriter(object? sender, RoutedEventArgs args) => RunAction(async () =>
    {
        await Refresh();
        ShowRecoveryState();
    });

    private void NewNoSave(object? sender, RoutedEventArgs args) => ChangeHistoryMode(noSave: true);
    private void OpenSaved(object? sender, RoutedEventArgs args) => ChangeHistoryMode(noSave: false);

    private void ChangeHistoryMode(bool noSave) => RunAction(async () =>
    {
        await EndSession();
        _noSave = noSave;
        await InitializeDemo(createAfterDeletion: !noSave);
    });

    private void AskDeleteHistory(object? sender, RoutedEventArgs args) => DeleteConfirmation.IsVisible = true;
    private void CancelDeleteHistory(object? sender, RoutedEventArgs args) => DeleteConfirmation.IsVisible = false;
    private void DeleteHistory(object? sender, RoutedEventArgs args) => RunAction(async () =>
    {
        if (!DeleteConfirmation.IsVisible || _history is null)
            return;
        var history = _history;
        await EndSession(keepHistoryLock: true);
        await Task.Run(history.Delete);
        ActivityLabel.Text = "HISTORY DELETED";
        ActivityText.Text = "Conversation and recovery copies removed. Worktree files were kept.";
    });

    private async Task EndSession(bool keepHistoryLock = false)
    {
        _stream.Stop();
        _livePoll.Stop();
        while (_polling)
            await Task.Delay(10);
        _startPending = false;
        _liveSeen = -1;
        _streaming = false;
        ApprovalCard.IsVisible = false;
        RecheckButton.IsVisible = false;
        DeleteConfirmation.IsVisible = false;
        ClearPreview();
        await Task.Run(() =>
        {
            try { _session?.Dispose(); }
            finally
            {
                if (!keepHistoryLock)
                    _history?.Dispose();
            }
        });
        _session = null;
        if (!keepHistoryLock)
            _history = null;
        _record = null;
        _error = null;
        _chat.Clear();
        _lines.Clear();
        _shown = 0;
        _live = null;
        Composer.Text = "";
        CheckRows.Text = FileRows.Text = ChangeSummary.Text = "";
        ActiveAgent.Text = RailAgent.Text = "No active run";
    }

    private void StartStream()
    {
        _batches = 0;
        _streaming = true;
        ActivityLabel.Text = "STREAMING · SIMULATED";
        ActivityText.Text = StreamBatches[0];
        _stream.Start();
    }

    private void RenderStream()
    {
        var index = Math.Min(++_batches / 4, StreamBatches.Length - 1);
        ActivityText.Text = StreamBatches[index];
        if (_batches == 9)
            ApprovalCard.IsVisible = true;
        // Keep showing distinct streamed progress while the fixture writer is held.
        if (_batches > 15)
            ActivityText.Text = $"Fixture check running · {_batches / 9}s elapsed. You can keep typing or stop this run.";
    }

    private void Stop(object? sender, RoutedEventArgs args)
    {
        if (Chat is { } chat)
            chat.Interrupt();
        else if (Live is { } live)
            live.Interrupt();
        else
            EndRun(disconnected: false);
    }
    private void Disconnect(object? sender, RoutedEventArgs args) => EndRun(disconnected: true);

    private void EndRun(bool disconnected)
    {
        if (!_streaming)
            return;

        _streaming = false;
        _stream.Stop();
        ApprovalCard.IsVisible = false;
        ActivityLabel.Text = "HANDOFF BLOCKED";
        ActivityText.Text = "Turn ended. Windows still reports an active writer; waiting for the job to empty.";
        RunAction(async () =>
        {
            var session = Demo;
            var wasHeld = await Task.Run(() =>
            {
                session.EndTurn();
                return session.WriterHeld;
            });
            await Refresh();
            await Add("Relay", disconnected
                ? "The simulated connection closed. The pending approval is no longer available. The fixture check is Unverified."
                : "Stop interrupted the fixture check. Its result is Unverified.");
            if (wasHeld)
            {
                await Task.Delay(TimeSpan.FromSeconds(2.5));
                await Task.Run(session.RequestShutdown);
            }
            for (var attempt = 0; attempt < 50; attempt++)
            {
                if (await Task.Run(session.ConfirmShutdown))
                {
                    await Refresh();
                    ActivityLabel.Text = "READY TO HAND OFF";
                    ActivityText.Text = "Windows confirmed zero active processes. Review the context before switching.";
                    return;
                }
                await Task.Delay(50);
            }
            ActivityText.Text = "Windows could not confirm writer exit. Handoff remains blocked.";
        });
    }

    private void Switch(object? sender, RoutedEventArgs args) => RunAction(async () =>
    {
        _preview = await Task.Run(_session!.Preview);
        if (_preview is not { } preview)
            return;
        PreviewTitle.Text = Live is null && Chat is null ? $"Continue with {preview.Receiver}" : $"Continue with {preview.Receiver} · live";
        PreviewNote.Text = Chat is not null ? $"Review what {preview.Receiver} will receive. Nothing is sent until you confirm. Any change to the worktree or the model and effort needs a fresh review."
            : Live is null ? DemoPreviewNote
            : $"Review the exact text that will be sent to {preview.Receiver}. Nothing is sent until you confirm. Cancel sends nothing and starts no Claude process. Any change to the payload or worktree invalidates this preview.";
        PreviewRequested.IsVisible = Live is not null;
        SharePanel.IsVisible = Live is null;
        if (Live is { } requestedFor)
            PreviewRequested.Text = requestedFor.Requested(preview.Receiver).Describe(preview.Receiver) + " The values the session reports are shown in Changes & Checks once it starts.";
        else
        {
            _demoPreviewReceiver = preview.Receiver;
            var selection = PreviewSelection(preview.Receiver);
            var models = PreviewModels(preview.Receiver);
            var model = models.FirstOrDefault(option => option.Id == selection?.Model);
            _updatingDemoSelectors = true;
            DemoModelSelector.ItemsSource = models;
            DemoModelSelector.SelectedItem = model;
            DemoEffortSelector.ItemsSource = model?.Efforts;
            DemoEffortSelector.SelectedItem = selection?.Effort;
            _updatingDemoSelectors = false;
            DemoSelectionPanel.IsVisible = true;
            ReviewDemoSelectionButton.IsVisible = false;
            ConfirmButton.IsVisible = true;
        }
        PreviewText.Text = preview.Text;
        PreviewCard.IsVisible = true;
        ConfirmButton.Focus();
    });

    /// <summary>A share checkbox changed: withdraw the shown preview and show a fresh one built with the new choice.</summary>
    private void ShareChanged(object? sender, RoutedEventArgs args)
    {
        if (_session is null)
            return;
        _session.Share = new HandoffShare(ShareRequest.IsChecked == true, ShareFindings.IsChecked == true, ShareFiles.IsChecked == true,
            ShareChecks.IsChecked == true, ShareTranscript.IsChecked == true);
        if (_preview is not { } shown || !PreviewCard.IsVisible)
            return;
        _session.Cancel(shown.Id);
        _preview = null;
        Switch(sender, args);
    }

    private void DemoSelectionChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (_updatingDemoSelectors || _demoPreviewReceiver is not { } receiver ||
            DemoModelSelector.SelectedItem is not ModelOption model)
            return;

        var effort = DemoEffortSelector.SelectedItem as string;
        if (sender == DemoModelSelector)
        {
            _updatingDemoSelectors = true;
            DemoEffortSelector.ItemsSource = model.Efforts;
            effort = effort is not null && model.Efforts.Contains(effort) ? effort : model.Efforts[0];
            DemoEffortSelector.SelectedItem = effort;
            _updatingDemoSelectors = false;
        }

        if (effort is null)
            return;
        var updated = new RequestedSettings(model.Id, effort);
        if (PreviewSelection(receiver) == updated)
            return;

        SelectForPreview(receiver, updated);
        _preview = null;
        PreviewNote.Text = "The model or effort changed. Review the updated handoff before confirming.";
        PreviewText.Text = "";
        ConfirmButton.IsVisible = false;
        ReviewDemoSelectionButton.IsVisible = true;
        SetControls(busy: false);
    }

    private void Confirm(object? sender, RoutedEventArgs args) => RunAction(async () =>
    {
        if (_startPending && Live is { } start)
        {
            ClearPreview();
            await Task.Run(start.BeginCodex);
            return;
        }
        if (_preview is not { } preview)
            return;
        if (Live is { } live)
        {
            ClearPreview();
            await Task.Run(() => live.BeginHandoff(preview));
            return;
        }
        if (Chat is { } chat)
        {
            var started = await Task.Run(() => chat.Confirm(preview));
            ClearPreview();
            if (!started)
                ActivityText.Text = "The handoff changed or could not start. Nothing was sent. Open Switch agent to review a fresh preview.";
            return;
        }
        var previous = _record!.Agent;
        var confirmed = await Task.Run(() => Demo.Confirm(preview));
        ClearPreview();
        if (!confirmed)
        {
            ActivityText.Text = "The handoff changed. Open Switch agent to review a fresh preview.";
            return;
        }
        await Refresh();
        await Add("Relay", $"{previous} → {preview.Receiver} · confirmed handoff");
        await Add($"{preview.Receiver} · simulated",
            "I received the reviewed context. The same worktree still has the staged, unstaged, and untracked changes. I’ll continue the check here.");
        StartStream();
    });

    private void CancelPreview(object? sender, RoutedEventArgs args) => RunAction(async () =>
    {
        if (_startPending && Live is { } start)
        {
            ClearPreview();
            await Task.Run(start.CancelStart);
            return;
        }
        if (_preview is { } preview)
            await Task.Run(() => _session!.Cancel(preview.Id));
        ClearPreview();
        SwitchButton.Focus();
    });

    private void Send(object? sender, RoutedEventArgs args) => SendMessage();

    private void ComposerKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter && !args.KeyModifiers.HasFlag(KeyModifiers.Shift) && SendButton.IsEnabled)
        {
            args.Handled = true;
            SendMessage();
        }
    }

    private void SendMessage()
    {
        if (Composer.Text?.Trim() is not { Length: > 0 } text)
            return;
        if (Chat is { } chat)
        {
            SendChat(chat, text);
            return;
        }
        RunAction(async () =>
        {
            await Add("You", text, true);
            Composer.Text = "";
            Composer.Focus();
        });
    }

    // Test seam: lets a test capture what would be copied. Production uses the system clipboard.
    internal Func<string, Task>? CopyTextOverride { get; set; }

    private async void CopyDiagnostics(object? sender, RoutedEventArgs args)
    {
        if (Live is not { } live || live.Diagnostics.Count == 0)
            return;
        // Only provider, requested and reported model and effort, outcome and the Windows job check; built fresh from in-memory entries.
        var text = LiveDiagnostics.CopyText(live.Diagnostics);
        try
        {
            if (CopyTextOverride is { } copy)
                await copy(text);
            else if (Clipboard is { } clipboard)
                await clipboard.SetTextAsync(text);
            else
                return;
            CopyDiagnosticsButton.Content = "Copied";
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException or IOException)
        {
            CopyDiagnosticsButton.Content = "Copy failed";
        }
    }

    private void ToggleChanges(object? sender, RoutedEventArgs args) => ChangesPanel.IsVisible = !ChangesPanel.IsVisible;

    private void OpenSettings(object? sender, RoutedEventArgs args)
    {
        ChatAgentSettings.IsVisible = false;
        // Read-only summary: every value shown here is changed where it already lives (handoff preview, rail buttons).
        SettingsGeneral.Text = (Live is null ? "Mode: Demo · simulated agents on a local fixture" : "Mode: Live") +
            $"\nHistory: {(_noSave ? "No-save · kept in memory only" : "Saved · encrypted local history")}";
        SettingsAgents.Text = string.Join("\n\n", new[] { AgentKind.Codex, AgentKind.Claude }.Select(kind =>
        {
            if (Live is { } live)
                return $"{kind}\n{live.Requested(kind).Describe(kind)}";
            if (_session is DemoSession demo)
            {
                var selection = demo.Selection(kind);
                return $"{kind} · simulated\nRequested {selection.Model} / {selection.Effort}. Change it in the handoff preview.";
            }
            return $"{kind}\nNo session.";
        })) + "\n\nRequested effort is not proof of effective effort; session-reported values appear in Changes & Checks.";
        SettingsPrivacy.Text = "Saved history is always encrypted with Windows CurrentUser DPAPI; there is no unencrypted mode.\n" +
            "No-save tasks write no Relay history files.\n" +
            "Use \"Delete Relay history…\" in the sidebar to remove the saved conversation and its recovery copies. Worktree files stay in place.";
        if (Chat is { } chat)
            ShowChatSettings(chat);
        SettingsKeyboard.Text = "Enter          Send message\nShift+Enter    New line\nTab            Move focus\nEsc            Close Settings";
        SettingsCard.IsVisible = true;
        CloseSettingsButton.Focus();
    }

    private void CloseSettings(object? sender, RoutedEventArgs args)
    {
        SettingsCard.IsVisible = false;
        SettingsButton.Focus();
    }

    private void SettingsKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape)
            return;
        CloseSettings(sender, args);
        args.Handled = true;
    }
    private void Approve(object? sender, RoutedEventArgs args) => DecideApproval("Approved for the simulated run.", true);
    private void Deny(object? sender, RoutedEventArgs args) => DecideApproval("Denied for the simulated run.", false);

    private void DecideApproval(string message, bool approved)
    {
        if (Chat is { } chat)
        {
            chat.Decide(approved);
            ApprovalCard.IsVisible = false;
            return;
        }
        if (!ApprovalCard.IsVisible || !_streaming)
            return;
        ApprovalCard.IsVisible = false;
        RunAction(() => Add("Relay", message));
    }

    private void ClearPreview()
    {
        _preview = null;
        _startPending = false;
        _demoPreviewReceiver = null;
        DemoSelectionPanel.IsVisible = false;
        ReviewDemoSelectionButton.IsVisible = false;
        ConfirmButton.IsVisible = true;
        PreviewCard.IsVisible = false;
        PreviewRequested.IsVisible = false;
        ConfirmButton.Content = "Confirm handoff";
    }

    private async Task Refresh()
    {
        (_record, _changes, _writerHeld) = await Task.Run(() => (_session!.Record, _session.Changes, _session.WriterHeld));
        ActiveAgent.Text = _record.Agent is null ? "●  No active run" : $"●  {_record.Agent} active";
        RailAgent.Text = _record.Agent is null ? "No active run" : $"{_record.Agent} · {(Live is null && Chat is null ? "simulated" : "live")}";
        if (Chat is { } live && live.Selection(live.Snapshot.Active) is { } chosen)
            RailAgent.Text = $"{live.Snapshot.Active} · live\n{chosen.Model} / {chosen.Effort}";
        if (_record.Agent is not null && _session is DemoSession { ActiveAdapter: { Requested: { } settings } adapter })
            RailAgent.Text = $"{adapter.Kind} · simulated\n{settings.Model} / {settings.Effort}";
        CheckRows.Text = string.Join(Environment.NewLine, _record.Checks.TakeLast(4).Select(check => $"{check.Name}  ·  {check.Status}"));
        FileRows.Text = string.Join(Environment.NewLine, _changes);
        RunsSection.IsVisible = Live is not null;
        if (Live is { } runs)
        {
            RunRows.Text = LiveDiagnostics.Entries(runs.Diagnostics);
            CopyDiagnosticsButton.Content = "Copy diagnostics";
        }
        ChangeSummary.Text = Chat is not null ? Chat.PlainFolder ? "Changes in this folder since Relay opened it, tracked in Relay's own history." : "Changes in the linked worktree. Your main checkout is untouched." : Live is null ? "MM  Staged and unstaged changes\n??   Untracked file" : "Synthetic fixture only. Any change here stops the test.";
    }

    private async Task Add(string author, string message, bool user = false)
    {
        var entry = new TaskMessage(author, message, user);
        await Task.Run(() => _session!.AddMessage(entry));
        ShowMessage(entry);
    }

    private void ShowMessage(TaskMessage entry)
    {
        var line = new ChatLine(entry.Author, entry.Text, entry.IsUser);
        _lines.Add(line);
        _shown++;
        if (!line.ShownIn(_view))
            return;
        if (_live is not null)
            _chat.Insert(_chat.Count - 1, line);
        else
            _chat.Add(line);
        // Scrolling a just-added item into view before it is measured can leave virtualized rows drawn on top of each other.
        Avalonia.Threading.Dispatcher.UIThread.Post(() => ChatList.ScrollIntoView(line), Avalonia.Threading.DispatcherPriority.Background);
    }

    private void RunAction(Func<Task> action)
    {
        if (!_action.IsCompleted || _closing)
            return;
        _action = CompleteAction(action);
    }

    private async Task CompleteAction(Func<Task> action)
    {
        SetControls(busy: true);
        try { await action(); }
        catch (Exception error)
        {
            _error = error.Message;
            _stream.Stop();
            _streaming = false;
            ApprovalCard.IsVisible = false;
            ActivityLabel.Text = "DEMO PAUSED";
            ActivityText.Text = _error;
        }
        finally { SetControls(busy: false); }
    }

    private void SetControls(bool busy)
    {
        var enabled = !busy && !_closing && _error is null && _session is not null;
        if (Chat is { } chatSession)
        {
            SetChatControls(chatSession, enabled);
            return;
        }
        if (Live is { } live)
        {
            // Live handoff test: Switch agent unlocks only after Windows confirmed Codex's job empty, and each provider turn needs its own confirmation.
            SendButton.IsEnabled = false;
            StopButton.IsEnabled = enabled && live.CanStop;
            DisconnectButton.IsEnabled = false;
            SwitchButton.IsEnabled = enabled && live.CanSwitch && !_writerHeld && _preview is null && !_startPending;
            ConfirmButton.IsEnabled = enabled && (_preview is not null || _startPending);
            CancelPreviewButton.IsEnabled = ConfirmButton.IsEnabled;
            RecheckButton.IsEnabled = false;
            CopyDiagnosticsButton.IsEnabled = !_closing && live.Diagnostics.Count > 0;
            NoSaveButton.IsVisible = NewSavedButton.IsVisible = DeleteHistoryButton.IsVisible = false;
            NoSaveButton.IsEnabled = NewSavedButton.IsEnabled = DeleteHistoryButton.IsEnabled = ConfirmDeleteButton.IsEnabled = false;
            return;
        }

        SendButton.IsEnabled = enabled && !PreviewCard.IsVisible;
        StopButton.IsEnabled = enabled && _streaming;
        DisconnectButton.IsEnabled = enabled && _streaming;
        SwitchButton.IsEnabled = enabled && !_writerHeld &&
            _record?.Stage is TaskStage.ReadyForHandoff or TaskStage.Interrupted && !PreviewCard.IsVisible;
        ConfirmButton.IsEnabled = enabled && _preview is not null;
        CancelPreviewButton.IsEnabled = enabled && PreviewCard.IsVisible;
        DemoSelectionPanel.IsEnabled = enabled;
        ReviewDemoSelectionButton.IsEnabled = enabled && _demoPreviewReceiver is not null && _preview is null;
        RecheckButton.IsEnabled = enabled;
        var settingsEnabled = !busy && !_closing && _startupError is null;
        NoSaveButton.IsVisible = !_noSave;
        NoSaveButton.IsEnabled = settingsEnabled;
        NewSavedButton.IsVisible = _noSave || _session is null;
        NewSavedButton.Content = _noSave ? "Open saved demo" : "New saved task";
        NewSavedButton.IsEnabled = settingsEnabled;
        DeleteHistoryButton.IsVisible = !_noSave;
        DeleteHistoryButton.IsEnabled = settingsEnabled && _history is not null;
        ConfirmDeleteButton.IsEnabled = DeleteHistoryButton.IsEnabled;
    }

    private async void CloseAfterCleanup(object? sender, WindowClosingEventArgs args)
    {
        if (_allowClose)
            return;
        args.Cancel = true;
        if (_closing)
            return;
        _closing = true;
        _stream.Stop();
        _livePoll.Stop();
        SetControls(busy: true);
        try
        {
            await _action;
            _stream.Stop();
            await EndSession();
        }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // Cleanup errors leave the fixture intact. Closing the job handle still stops owned processes.
        }
        finally
        {
            _allowClose = true;
            Close();
        }
    }

    /// <summary>Which lines the transcript shows, like Claude Code's Transcript view. Your messages and agent replies always show.</summary>
    internal enum TranscriptView { Normal, Focus, Thinking, Verbose }

    /// <param name="Status">Only on the live line of a running turn: what the agent is doing and for how long.</param>
    public sealed record ChatLine(string Author, string Text, bool IsUser, string? Status = null)
    {
        public bool IsDetail => !IsUser && (Author.EndsWith(" · thinking", StringComparison.Ordinal) || Author.EndsWith(" · tool", StringComparison.Ordinal));
        public bool HasStatus => Status is not null;
        public bool HasText => Text.Length > 0;
        internal bool ShownIn(TranscriptView view) => view switch
        {
            TranscriptView.Focus => !IsNote && !IsDetail || IsHandoff,
            TranscriptView.Normal => !IsDetail,
            TranscriptView.Thinking => !IsDetail || Author.EndsWith(" · thinking", StringComparison.Ordinal),
            _ => true,
        };
        public string AccessibleName => $"{Author}: {Text}";
        // Layout from the Agent Relay prototype: your messages are bubbles on the right, agent replies are plain text under
        // the agent's name, and Relay's own notes are small muted lines; a handoff note is a centred pill.
        public bool IsNote => !IsUser && Author.StartsWith("Relay", StringComparison.Ordinal);
        public bool IsHandoff => IsNote && Text.Contains(" → ", StringComparison.Ordinal);
        public bool IsAgent => !IsUser && !IsNote && !IsDetail;
        public HorizontalAlignment Alignment => IsUser ? HorizontalAlignment.Right : IsHandoff ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        public double Width => IsUser ? 600 : double.PositiveInfinity;
        public double TextSize => IsNote || IsDetail ? 12.5 : 14;
        public double TextLine => IsNote || IsDetail ? 18 : 21;
        public IBrush TextBrush => IsNote || IsDetail ? NoteBrush : IsUser ? UserBrush : AgentBrush;

        private static readonly IBrush NoteBrush = new SolidColorBrush(Color.Parse("#A4ACB5"));
        private static readonly IBrush AgentBrush = new SolidColorBrush(Color.Parse("#DADDE1"));
        private static readonly IBrush UserBrush = new SolidColorBrush(Color.Parse("#E7EAEE"));
    }
}
