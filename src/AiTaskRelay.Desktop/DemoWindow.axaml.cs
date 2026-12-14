using System.Collections.ObjectModel;
using AiTaskRelay.Core;
using Avalonia;
using Avalonia.Automation;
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
    private readonly DispatcherTimer _agoTimer = new() { Interval = TimeSpan.FromSeconds(30) };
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
    private bool? _sidebarOverride;
    private readonly Size _minimumWindowSize;
    private PixelRect? _moveStartWorkArea;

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
        // Tunnel: the TextBox accepts Return and would insert the newline before a bubbling handler saw the key.
        Composer.AddHandler(KeyDownEvent, ComposerKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Composer.TextChanged += ComposerTextChanged;
        DragDrop.SetAllowDrop(Composer, true);
        Composer.AddHandler(DragDrop.DragOverEvent, ComposerDragOver);
        Composer.AddHandler(DragDrop.DropEvent, ComposerDrop);
        ChatList.AddHandler(Avalonia.Controls.Primitives.ToggleButton.IsCheckedChangedEvent, RevealOpened);
        _minimumWindowSize = new Size(MinWidth, MinHeight);
        Win32Properties.AddWndProcHookCallback(this, ObserveWindowMove);
        ChatList.ItemsSource = _chat;
        AddHandler(KeyDownEvent, WorkspaceKeyDown, RoutingStrategies.Tunnel);
        ActivityLabel.Text = "STARTING DEMO";
        ActivityText.Text = "Preparing the disposable Git worktree…";
        _stream.Tick += (_, _) => RenderStream();
        _livePoll.Tick += (_, _) => PollLive();
        _agoTimer.Tick += (_, _) => Clock.Tick();
        _agoTimer.Start();
        LinkActions.OpenChat = OpenChatById;
        SetUpTerminal();
        Opened += (_, _) =>
        {
            if (_startupError is null)
                RunAction(() => InitializeDemo(createAfterDeletion: false));
        };
        Closing += CloseAfterCleanup;
    }

    private IntPtr ObserveWindowMove(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const uint enterSizeMove = 0x0231;
        const uint exitSizeMove = 0x0232;

        if (message == enterSizeMove)
            _moveStartWorkArea = Screens.ScreenFromWindow(this)?.WorkingArea;
        else if (message == exitSizeMove && _moveStartWorkArea is { } source)
        {
            _moveStartWorkArea = null;
            Dispatcher.UIThread.Post(() => FitAfterMonitorMove(source), DispatcherPriority.Background);
        }

        return IntPtr.Zero;
    }

    private void FitAfterMonitorMove(PixelRect source)
    {
        if (_closing || WindowState != WindowState.Normal ||
            Screens.ScreenFromWindow(this)?.WorkingArea is not { } target || target == source)
            return;

        var scale = RenderScaling;
        var frameSize = FrameSize ?? ClientSize;
        var frame = new PixelRect(Position, PixelSize.FromSize(frameSize, scale));
        var fitted = FitWindowToWorkArea(frame, target);
        var borderWidth = Math.Max(0, frameSize.Width - ClientSize.Width);
        var borderHeight = Math.Max(0, frameSize.Height - ClientSize.Height);
        var availableWidth = Math.Max(1, target.Width / scale - borderWidth);
        var availableHeight = Math.Max(1, target.Height / scale - borderHeight);

        MinWidth = Math.Min(_minimumWindowSize.Width, availableWidth);
        MinHeight = Math.Min(_minimumWindowSize.Height, availableHeight);
        if (frame.Width > fitted.Width)
            Width = availableWidth;
        if (frame.Height > fitted.Height)
            Height = availableHeight;
        if (frame.Position != fitted.Position)
            Position = fitted.Position;
    }

    internal static PixelRect FitWindowToWorkArea(PixelRect frame, PixelRect workArea)
    {
        if (frame.Width <= workArea.Width && frame.Height <= workArea.Height)
            return frame;

        var width = Math.Min(frame.Width, workArea.Width);
        var height = Math.Min(frame.Height, workArea.Height);
        return new PixelRect(Math.Clamp(frame.X, workArea.X, workArea.Right - width),
            Math.Clamp(frame.Y, workArea.Y, workArea.Bottom - height), width, height);
    }

    private void ResizeWorkspace(object? sender, SizeChangedEventArgs args)
    {
        var compact = args.NewSize.Width < 1200;
        SetSidebar(_sidebarOverride ?? !compact);
        Grid.SetColumn(SidePanels, compact ? 0 : 1);
        if (!_sideResized)
            SidePanels.Width = compact ? 340 : 440;
        FileCount.IsVisible = args.NewSize.Width >= 900;
        PreviewScroll.MaxHeight = Math.Clamp(args.NewSize.Height - 310, 170, 425);
    }

    private void SetSidebar(bool expanded)
    {
        RailDetails.IsVisible = expanded;
        RailCompact.IsVisible = !expanded;
        Shell.ColumnDefinitions[0].Width = new GridLength(expanded ? 248 : 48);
        AutomationProperties.SetName(SidebarToggle, expanded ? "Collapse sidebar" : "Expand sidebar");
    }

    private void ToggleSidebar(object? sender, RoutedEventArgs args)
    {
        _sidebarOverride = !RailDetails.IsVisible;
        SetSidebar(_sidebarOverride.Value);
        SidebarToggle.Focus();
    }

    private void WorkspaceKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key != Key.K || args.KeyModifiers != KeyModifiers.Control || SettingsCard.IsVisible || ModeConfirmCard.IsVisible)
            return;
        SearchTasks(sender, args);
        args.Handled = true;
    }

    private void SearchTasks(object? sender, RoutedEventArgs args)
    {
        SetSidebar(true);
        TaskSearch.Focus();
        TaskSearch.SelectAll();
    }

    private void FilterTasks(object? sender, TextChangedEventArgs args)
    {
        if (RailTask is null)
            return;
        var query = TaskSearch.Text?.Trim() ?? "";
        RailTask.IsVisible = (RailTaskTitle.Text?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
            (ProjectName.Text?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private void ReturnToTask(object? sender, RoutedEventArgs args)
    {
        SettingsCard.IsVisible = false;
        Workspace.IsVisible = true;
        DeleteConfirmation.IsVisible = false;
        if (!Composer.Focus())
            ChangesToggle.Focus();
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
        RebuildChat();
    }

    private void TurnStatsChanged(object? sender, RoutedEventArgs args) => RebuildChat();

    // Model and token notes are for diagnosing; they show only when Settings asks for them.
    private bool Shown(ChatLine line) => line.ShownIn(_view) && (!line.IsTurnStats || ShowTurnStats.IsChecked == true);

    private void RebuildChat()
    {
        _chat.Clear();
        _live = null;
        foreach (var line in _lines.Where(Shown))
            AppendVisibleLine(line);
        if (Chat?.Snapshot is { } snapshot)
            ShowLive(snapshot, follow: false);
        if (_chat.Count > 0)
            ScrollToLatest();
    }

    private void ShowLive(ChatSnapshot snapshot, bool follow = true)
    {
        var line = snapshot.Busy && (_view != TranscriptView.Focus || !string.IsNullOrWhiteSpace(snapshot.Streaming))
            ? new ChatLine(snapshot.Active.ToString(), _view == TranscriptView.Verbose ? snapshot.VerboseStreaming ?? snapshot.Streaming : snapshot.Streaming, false, _view switch
            {
                TranscriptView.Focus => null,
                TranscriptView.Normal => "Working…",
                _ => $"{snapshot.Activity} {Math.Max(0, (int)(DateTime.UtcNow - snapshot.ActivitySince).TotalSeconds)}s",
            }) { Model = Chat?.ModelLabel(snapshot.Active) }
            : null;
        if (line == _live)
            return;
        var followReply = follow && line is not null && line.Text != _live?.Text && NearBottom();
        if (_live is not null && line is not null)
            _chat[^1] = line;
        else if (_live is not null)
            _chat.Remove(_live);
        else
            _chat.Add(line!);
        _live = line;
        if (followReply)
            ScrollToLatest();
    }

    // Follow the stream only while the reader is following, so scrolling up to read is not undone.
    private bool NearBottom() => ChatViewer is null || _followTail;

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
        var titled = _shown > 0;
        for (var index = _shown; _record is not null && index < _record.Messages.Length; index++)
            ShowMessage(_record.Messages[index]);
        // The first message names the chat in the sidebar.
        if (!titled && _shown > 0 && _chatHistory is not null)
            _ = RefreshPastChats();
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
        if (DeleteConfirmation.IsVisible && Chat is { } chat)
        {
            await DeleteChat(chat, withWorktree: false);
            RouteStats.Delete(RouteStats.DefaultPath);
            return;
        }
        if (!DeleteConfirmation.IsVisible || _history is null)
            return;
        var history = _history;
        await EndSession(keepHistoryLock: true);
        await Task.Run(history.Delete);
        RouteStats.Delete(RouteStats.DefaultPath);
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
        SetChangeRows([], []);
        ChangeSummary.Text = "";
        ActiveAgent.Text = RailAgent.Text = "No active run";
        RailAgentBadge.Text = ChatAgentLabel.Text = "Idle";
        PaintAgent(null);
        ChangesAgent.Text = "";
        DemoComposerSettings.IsVisible = false;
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
        if (Chat is { } chat && chat.Record.Agent is null)
        {
            var other = chat.Snapshot.Active == AgentKind.Codex ? AgentKind.Claude : AgentKind.Codex;
            if (chat.TrySelectFirst(other))
                await FillChatPicker();
            return;
        }
        if (Live is null)
            _session!.Share = SelectedShare();
        _preview = await Task.Run(_session!.Preview);
        if (_preview is not { } preview)
            return;
        PreviewTitle.Text = Live is null && Chat is null ? $"Continue with {preview.Receiver}" : $"Continue with {preview.Receiver} · live";
        if (Chat is not null)
        {
            if (_record?.Outcome == RunOutcome.ConfirmedQuota)
                PreviewTitle.Text = $"{_record.Agent} reached its usage limit — continue with {preview.Receiver}";
            ConfirmButton.Content = $"Share and continue with {preview.Receiver}";
        }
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
            DemoModelSelector.Heading = $"MODEL FOR {preview.Receiver.ToString().ToUpperInvariant()}";
            DemoEffortSelector.Heading = $"EFFORT FOR {preview.Receiver.ToString().ToUpperInvariant()}";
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
        EditPreviewButton.IsChecked = false;
        EditPreviewButton.IsVisible = Chat is not null;
        PreviewScroll.Offset = default;
        PreviewCard.IsVisible = true;
        ConfirmButton.Focus();
    });

    /// <summary>A share checkbox changed: withdraw the shown preview and show a fresh one built with the new choice.</summary>
    private void ShareChanged(object? sender, RoutedEventArgs args)
    {
        if (_session is null)
            return;
        _session.Share = SelectedShare();
        if (_preview is not { } shown || !PreviewCard.IsVisible)
            return;
        _session.Cancel(shown.Id);
        _preview = null;
        Switch(sender, args);
    }

    private HandoffShare SelectedShare() => new(ShareRequest.IsChecked == true, ShareFindings.IsChecked == true,
        ShareFiles.IsChecked == true, ShareChecks.IsChecked == true, ShareTranscript.IsChecked == true);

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
        PreviewNote.Text = "The text below is from the previous review. Review the updated handoff before confirming.";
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
            var edited = EditPreviewButton.IsChecked == true && PreviewEditor.Text != preview.Text ? PreviewEditor.Text ?? "" : null;
            var started = await Task.Run(() => edited is null ? chat.Confirm(preview) : chat.ConfirmEdited(preview, edited));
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
        if (args.Key == Key.V && args.KeyModifiers.HasFlag(KeyModifiers.Control) && Chat is not null)
            PasteAttachments(args);
        // Enter sends, Shift+Enter adds a line. Enter never adds a line, even while sending is unavailable.
        if (args.Key != Key.Enter || args.KeyModifiers.HasFlag(KeyModifiers.Shift))
            return;
        args.Handled = true;
        if (SendButton.IsEnabled)
            SendMessage();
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

    private void ToggleChanges(object? sender, RoutedEventArgs args)
    {
        ChangesPanel.IsVisible = !ChangesPanel.IsVisible;
        ChangesToggle.Classes.Set("drawerOpen", ChangesPanel.IsVisible);
        if (ChangesPanel.IsVisible)
            ShowPlan(false);
        LayoutSidePanels();
        if (ChangesPanel.IsVisible)
        {
            CloseChangesButton.Focus();
            _ = RefreshDiffPanel(force: true);
        }
        else
            ChangesToggle.Focus();
    }

    /// <summary>
    /// A row opened near the bottom grows below the window. Once it has laid out, scroll just enough to show what opened,
    /// never so far that the row's own header leaves the top.
    /// </summary>
    private void RevealOpened(object? sender, RoutedEventArgs args)
    {
        if (args.Source is not Avalonia.Controls.Primitives.ToggleButton { IsChecked: true } toggle || toggle.Parent is not Control opened)
            return;
        _followTail = false; // the reader is looking at this step; growing it must not pull the view to the end
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (ChatList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is not { } viewer ||
                opened.TranslatePoint(default, viewer) is not { } top)
                return;
            const double Gap = 12;
            var overflow = top.Y + opened.Bounds.Height + Gap - viewer.Viewport.Height;
            var room = top.Y - Gap;
            if (overflow > 0 && room > 0)
                viewer.Offset = viewer.Offset.WithY(viewer.Offset.Y + Math.Min(overflow, room));
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void ViewChanges(object? sender, RoutedEventArgs args)
    {
        if (!ChangesPanel.IsVisible)
            ToggleChanges(sender, args);
    }

    /// <summary>Undo asks first (it overwrites the files); Redo runs at once, since the session refuses it if the files changed.</summary>
    private void UndoChanges(object? sender, RoutedEventArgs args)
    {
        if (Chat is null || sender is not Button button || button.DataContext is not ChatLine { Undo: { CanAct: true } undo } line)
            return;
        if (undo.Undone is not null)
        {
            ApplyUndo(line, undo);
            return;
        }

        var flyout = new Flyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        var confirm = new Button { Content = "Undo changes", Background = new SolidColorBrush(Color.Parse("#5A2A2E")) };
        var cancel = new Button { Content = "Cancel" };
        confirm.Click += (_, _) => { flyout.Hide(); ApplyUndo(line, undo); };
        cancel.Click += (_, _) => flyout.Hide();
        var count = line.Steps.Count;
        flyout.Content = new StackPanel
        {
            Spacing = 10, MaxWidth = 320,
            Children =
            {
                new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = $"Put {count} {(count == 1 ? "file" : "files")} back as {(count == 1 ? "it was" : "they were")} before this turn? " +
                        "Any later edits to these files are replaced too. You can Redo while the files stay unchanged.",
                },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, confirm } },
            },
        };
        flyout.ShowAt(button);
    }

    private void ApplyUndo(ChatLine line, ChangesUndo undo) => RunAction(async () =>
    {
        if (Chat is not { } chat)
            return;
        var paths = line.Steps.Select(step => step.FullTarget).ToList();
        undo.Busy = true;
        try
        {
            if (await Task.Run(() => chat.Undo(undo, paths)) is { } refused)
            {
                ActivityText.Text = refused;
                return;
            }
        }
        finally { undo.Busy = false; }
        await Refresh();
        SyncMessages();
    });
    private void ChangesKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape)
            return;
        ToggleChanges(sender, args);
        args.Handled = true;
    }

    private void OpenSettings(object? sender, RoutedEventArgs args)
    {
        ChatAgentSettings.IsVisible = false;
        AgentSummary.IsVisible = Chat is null;
        SettingsGeneral.Text = (Live is null ? "Mode: Demo · simulated agents on a local fixture" : "Mode: Live") +
            $"\nHistory: {(_noSave ? "No-save · kept in memory only" : "Saved · encrypted local history")}";
        SettingsAgents.Text = "One agent works on a task at a time. Choose the receiving agent’s model and effort during handoff.";
        CodexSummary.Text = AgentSettingsSummary(AgentKind.Codex);
        ClaudeSummary.Text = AgentSettingsSummary(AgentKind.Claude);
        string AgentSettingsSummary(AgentKind kind)
        {
            if (Live is { } live)
                return live.Requested(kind).Describe(kind);
            if (_session is DemoSession demo)
            {
                var selection = demo.Selection(kind);
                return $"Simulated · {selection.Model} / {AgentPreference.Label(selection.Effort)}";
            }
            return "No session";
        }
        SettingsPrivacy.Text = Chat is not null && _chatHistory is { IsUnsaved: false }
            ? "Relay encrypts this chat's saved history with Windows CurrentUser DPAPI. The providers process messages you send."
            : Live is not null || Chat is not null
            ? "Relay keeps this conversation in memory. The providers process messages you send."
            : "Relay encrypts saved history with Windows CurrentUser DPAPI. An unsaved session keeps the conversation in memory.";
        HandoffDefaults.IsVisible = Live is null;
        if (Chat is { } chat)
            ShowChatSettings(chat);
        SettingsKeyboard.Text = "Enter          Send message\nShift+Enter    New line\nCtrl+K         Search tasks\nTab            Move focus\nEsc            Close Settings";
        SettingsCard.IsVisible = true;
        Workspace.IsVisible = false;
        CloseSettingsButton.Focus();
    }

    private void CloseSettings(object? sender, RoutedEventArgs args)
    {
        SettingsCard.IsVisible = false;
        Workspace.IsVisible = true;
        DeleteConfirmation.IsVisible = false;
        SettingsButton.Focus();
    }

    private void SettingsKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape)
            return;
        CloseSettings(sender, args);
        args.Handled = true;
    }
    private void Approve(object? sender, RoutedEventArgs args)
    {
        if (Chat is { Snapshot.Approval: { } approval } && !CollectAnswers(approval))
            return;
        if (Chat is { Snapshot.Approval: { Plan: not null, Agent: AgentKind.Claude } })
        {
            ApprovePlan(PermissionMode.Auto);
            return;
        }
        DecideApproval("Approved for the simulated run.", true);
    }
    private void Deny(object? sender, RoutedEventArgs args) => DecideApproval("Denied for the simulated run.", false);

    private void DecideApproval(string message, bool approved)
    {
        if (Chat is { } chat)
        {
            chat.DecideFromOperator(approved);
            ApprovalCard.IsVisible = false;
            return;
        }
        if (!ApprovalCard.IsVisible || !_streaming)
            return;
        ApprovalCard.IsVisible = false;
        RunAction(() => Add("Relay", message));
    }

    /// <summary>Live chat: swap the reviewed text for an editor, so the operator can remove sensitive material before it is sent.</summary>
    private void EditPreviewChanged(object? sender, RoutedEventArgs args)
    {
        var editing = EditPreviewButton.IsChecked == true;
        if (editing && _preview is { } preview)
            PreviewEditor.Text = preview.Text;
        PreviewEditor.IsVisible = editing;
        PreviewText.IsVisible = !editing;
        if (editing)
            PreviewEditor.Focus();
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
        EditPreviewButton.IsChecked = false;
        EditPreviewButton.IsVisible = false;
    }

    private async Task Refresh()
    {
        (_record, _changes, _writerHeld) = await Task.Run(() => (_session!.Record, _session.Changes, _session.WriterHeld));
        ActiveAgent.Text = _record.Agent is null ? "●  No active run" : $"●  {_record.Agent} active";
        RailAgentBadge.Text = _record.Agent?.ToString() ?? "Idle";
        ChatAgentLabel.Text = (Chat?.Snapshot.Active ?? _record.Agent)?.ToString() ?? "Idle";
        PaintAgent(Chat?.Snapshot.Active ?? _record.Agent);
        if (Live is null)
            Composer.Watermark = _record.Agent is { } replyingTo ? $"Reply to {replyingTo}…" : "Message…";
        ChangesAgent.Text = _record.Agent is { } agent ? $"by {agent}" : "";
        RailAgent.Text = _record.Agent is null ? "No active run" : $"{_record.Agent} · {(Live is null && Chat is null ? "simulated" : "live")}";
        if (Chat is { } live && live.Selection(live.Snapshot.Active) is { } chosen)
            RailAgent.Text = $"{live.Snapshot.Active} · live\n{chosen.Model} / {chosen.Effort}";
        DemoComposerSettings.IsVisible = _record.Agent is not null && _session is DemoSession;
        if (_record.Agent is not null && _session is DemoSession { ActiveAdapter: { Requested: { } settings } adapter })
        {
            RailAgent.Text = $"{adapter.Kind} · simulated\n{settings.Model} / {settings.Effort}";
            DemoComposerSelection.Text = $"{settings.Model}  ·  {AgentPreference.Label(settings.Effort)}";
        }
        else if (DemoComposerSettings.IsVisible)
            DemoComposerSelection.Text = "Simulated";
        SetChangeRows(GroupChecks(_record.Checks, Chat?.CheckRuns, _openChecks), _changes);
        RunsSection.IsVisible = Live is not null;
        if (Live is { } runs)
        {
            RunRows.Text = LiveDiagnostics.Entries(runs.Diagnostics);
            CopyDiagnosticsButton.Content = "Copy diagnostics";
        }
        _ = RefreshDiffPanel();
        ChangeSummary.Text = Chat is not null ? Chat.PlainFolder ? "Changes in this folder since Relay opened it, tracked in Relay's own history." : "Changes in the linked worktree. Your main checkout is untouched." : Live is null ? "MM  Staged and unstaged changes\n??   Untracked file" : "Synthetic fixture only. Any change here stops the test.";
    }

    // The palette: Claude clay, Codex periwinkle, sage when idle.
    private static readonly IBrush ClaudeInk = new SolidColorBrush(Color.Parse("#D4926F")), CodexInk = new SolidColorBrush(Color.Parse("#8FA3D6")),
        IdleInk = new SolidColorBrush(Color.Parse("#A3B49A"));

    private void PaintAgent(AgentKind? kind)
    {
        var ink = kind switch { AgentKind.Claude => ClaudeInk, AgentKind.Codex => CodexInk, _ => IdleInk };
        ChatAgentLabel.Foreground = ChatAgentDot.Fill = ActiveAgent.Foreground = RailAgentBadge.Foreground = ink;
        // Tinted agent chip, as in the design: Codex periwinkle, Claude clay, sage when idle.
        (ChatAgentPill.Background, ChatAgentPill.BorderBrush) = kind switch
        {
            AgentKind.Claude => (Brush.Parse("#33261F"), Brush.Parse("#5A3E30")),
            AgentKind.Codex => (Brush.Parse("#262B3D"), Brush.Parse("#3F4A6E")),
            _ => (Brush.Parse("#1E2B29"), Brush.Parse("#33564A")),
        };
    }

    private void SetChangeRows(IReadOnlyList<CheckRow> checks, IReadOnlyList<string> files)
    {
        CheckRows.ItemsSource = checks;
        FileRows.ItemsSource = files;
        NoChecks.IsVisible = checks.Count == 0;
        ClearChecksButton.IsVisible = checks.Count > 0 && Chat is not null;
        NoFiles.IsVisible = files.Count == 0;
        FileCount.Text = files.Count == 1 ? "1 file" : $"{files.Count} files";
    }

    private async Task Add(string author, string message, bool user = false)
    {
        var entry = new TaskMessage(author, message, user).Stamped();
        await Task.Run(() => _session!.AddMessage(entry));
        ShowMessage(entry);
    }

    private void ShowMessage(TaskMessage entry)
    {
        var line = new ChatLine(entry.Author, entry.Text, entry.IsUser) { HasOrderedParts = entry.HasOrderedParts, At = entry.At, Index = _shown, Model = entry.Model };
        _lines.Add(line);
        _shown++;
        if (!Shown(line))
            return;
        var follow = NearBottom();
        var visible = AppendVisibleLine(line);
        if (follow)
            ScrollToLatest();
    }

    private ChatLine AppendVisibleLine(ChatLine line)
    {
        var index = _chat.Count - (_live is null ? 0 : 1);
        if (line.IsTool && index > 0 && _chat[index - 1] is { IsTool: true } previous && previous.Author == line.Author)
        {
            var grouped = previous with
            {
                Text = previous.Text + "\n\n" + line.Text,
                ToolCount = previous.ToolCount + 1,
                EditCount = previous.EditCount + line.EditCount,
                Steps = [.. previous.Steps, .. line.Steps],
            };
            _chat[index - 1] = grouped;
            return grouped;
        }
        _chat.Insert(index, line);
        return line;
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

    private void SetComposerAction(bool running, bool canSend, bool enabled)
    {
        SendButton.IsVisible = !running;
        SendButton.IsEnabled = !running && canSend;
        StopButton.IsVisible = running;
        StopButton.IsEnabled = running && enabled;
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
            SetComposerAction(live.CanStop, canSend: false, enabled);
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

        SetComposerAction(_streaming, enabled && !PreviewCard.IsVisible, enabled);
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
        SaveSettings();
        StopTerminalProcess();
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

    /// <summary>One shared tick for every message's relative-time label.</summary>
    public sealed class AgoClock : System.ComponentModel.INotifyPropertyChanged
    {
        public DateTime Now { get; private set; } = DateTime.UtcNow;
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        internal void Tick()
        {
            Now = DateTime.UtcNow;
            PropertyChanged?.Invoke(this, new(nameof(Now)));
        }
    }

    public static AgoClock Clock { get; } = new();
    public static Avalonia.Data.Converters.FuncMultiValueConverter<object?, string> AgoConverter { get; } =
        new(values => values.ToArray() is [DateTime at, DateTime now] ? RelativeTime(at, now) : "");

    internal static string RelativeTime(DateTime at, DateTime now)
    {
        var elapsed = now - at;
        static string Unit(int count, string unit) => $"{count} {unit}{(count == 1 ? "" : "s")} ago";
        return elapsed.TotalMinutes < 1 ? "just now"
            : elapsed.TotalHours < 1 ? Unit((int)elapsed.TotalMinutes, "minute")
            : elapsed.TotalDays < 1 ? Unit((int)elapsed.TotalHours, "hour")
            : Unit((int)elapsed.TotalDays, "day");
    }

    /// <summary>Which lines the transcript shows, like Claude Code's Transcript view. Your messages and agent replies always show.</summary>
    internal enum TranscriptView { Normal, Focus, Thinking, Verbose }

    public static Array TranscriptViews { get; } = Enum.GetValues<TranscriptView>();

    /// <param name="Status">The progress line shown during a running turn, when the selected view includes it.</param>
    public sealed record ChatLine(string Author, string Text, bool IsUser, string? Status = null)
    {
        /// <summary>The saved message's position in the record, for Fork; -1 for the streaming line.</summary>
        public int Index { get; init; } = -1;
        public DateTime? At { get; init; }
        public bool HasActions => IsAgent && Index >= 0;
        /// <summary>Agent replies split into prose and command blocks; everything else is one prose block.</summary>
        public IReadOnlyList<MarkdownText.Block> Blocks => IsAgent ? MarkdownText.Blocks(Text) : [new(IsUser ? PromptAttachments.Split(Text).Text : Text, false)];
        public IReadOnlyList<AttachmentChip> AttachedFiles => IsUser ? [.. PromptAttachments.Split(Text).Paths.Select(path => new AttachmentChip(path))] : [];
        public bool HasAttachments => AttachedFiles.Count > 0;

        public bool IsTool => !IsUser && Author.EndsWith(" · tool", StringComparison.Ordinal);
        public int ToolCount { get; init; } = 1;
        public bool ToolExpanded { get; set; }
        public int EditCount { get; init; } = Text.StartsWith("Edit", StringComparison.Ordinal) ||
            Text.StartsWith("Write ", StringComparison.Ordinal) || Text.StartsWith("MultiEdit ", StringComparison.Ordinal) ? 1 : 0;
        public IReadOnlyList<ToolStep> Steps { get; init; } =
            IsUser ? [] : Author.EndsWith(" · tool", StringComparison.Ordinal) ? [ToolStep.Parse(Text)]
            : Author.EndsWith(" · changes", StringComparison.Ordinal) ? ToolStep.Changed(Text) : [];
        public bool IsChanges => !IsUser && Author.EndsWith(" · changes", StringComparison.Ordinal);
        public ChangesUndo? Undo { get; init; } =
            !IsUser && Author.EndsWith(" · changes", StringComparison.Ordinal) && ToolStep.Baseline(Text) is { } tree ? new(tree) : null;
        public string ChangesHeading => $"Changed {Steps.Count} {(Steps.Count == 1 ? "file" : "files")}";
        public string ToolHeading => ToolStep.Summarize(Steps);
        private int Added => Steps.Sum(step => step.Added);
        private int Removed => Steps.Sum(step => step.Removed);
        public bool HasChanges => Added + Removed > 0;
        public string AddedText => $"+{Added}";
        public string RemovedText => $"−{Removed}";
        public bool HasOrderedParts { get; init; }
        private bool IsCommentary => Author.EndsWith(" · commentary", StringComparison.Ordinal);
        public bool IsThinking => !IsUser && Author.EndsWith(" · thinking", StringComparison.Ordinal);
        public bool IsActivity => !IsUser && Author.EndsWith(" · activity", StringComparison.Ordinal);
        public bool IsDetail => IsTool || IsThinking || IsActivity || IsChanges;
        public bool HasDetailLabel => IsThinking || IsActivity;
        public string DetailLabel => $"{AgentName} · {(IsThinking ? "Reasoning summary" : "Turn activity")}";
        public bool HasStatus => Status is not null;
        public bool HasText => !IsTool && !IsChanges && Text.Length > 0;
        internal bool ShownIn(TranscriptView view) => IsChanges || (IsCommentary ? view == TranscriptView.Verbose : view switch
        {
            TranscriptView.Focus => !IsNote && !IsDetail || IsHandoff,
            TranscriptView.Normal => !IsDetail,
            TranscriptView.Thinking => !IsTool,
            _ => !HasOrderedParts,
        });
        public string AccessibleName => $"{Author}: {Text}";
        // Layout from the Agent Relay prototype: your messages are bubbles on the right, agent replies are plain text under
        // the agent's name, and Relay's own notes are small muted lines; a handoff note is a centred pill.
        public bool IsNote => !IsUser && Author.StartsWith("Relay", StringComparison.Ordinal);
        // Only the per-turn "<agent> usage: …" and "reported model" lines; other notes that mention usage (both agents low) always show.
        public bool IsTurnStats => IsNote && (Text.Contains(" reported model ", StringComparison.Ordinal) ||
            Text.StartsWith("Codex usage: ", StringComparison.Ordinal) || Text.StartsWith("Claude usage: ", StringComparison.Ordinal));
        public bool IsHandoff => IsNote && Text.Contains(" → ", StringComparison.Ordinal);
        public bool IsAgent => !IsUser && !IsNote && !IsDetail;
        public string AgentName => Author.Split(" · ", 2)[0];
        /// <summary>The header name: the model that wrote the reply ("Claude Sonnet 5.5"), else just the agent.</summary>
        public string HeaderName => Model ?? AgentName;
        // The palette's agent colors; any other author keeps the neutral heading.
        public IBrush HeaderBrush => AgentName switch { "Claude" => ClaudeInk, "Codex" => CodexInk, _ => NeutralHeading };
        private static readonly IBrush NeutralHeading = new SolidColorBrush(Color.Parse("#D2CEC6"));
        public string? Model { get; init; }
        public string AgentDetail => !IsCommentary && Author.Split(" · ", 2) is [_, var detail] ? detail : AgentName switch
        {
            "Codex" => "OpenAI",
            "Claude" => "Anthropic",
            _ => "",
        };
        public FontFamily TextFont => IsTool ? ToolFont : MessageFont;
        public HorizontalAlignment Alignment => IsTool || IsChanges ? HorizontalAlignment.Stretch :
            IsUser ? HorizontalAlignment.Right : IsHandoff ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        public double Width => IsUser ? 600 : double.PositiveInfinity;
        public double TextSize => IsNote || IsDetail ? 12.5 : 14;
        public double TextLine => IsNote || IsDetail ? 18 : 21;
        public IBrush TextBrush => IsNote || IsDetail ? NoteBrush : IsUser ? UserBrush : AgentBrush;

        private static readonly IBrush NoteBrush = new SolidColorBrush(Color.Parse("#B0ACA4"));
        private static readonly IBrush AgentBrush = new SolidColorBrush(Color.Parse("#E0DCD5"));
        private static readonly IBrush UserBrush = new SolidColorBrush(Color.Parse("#F0EDE7"));
        private static readonly FontFamily ToolFont = new("Consolas");
        private static readonly FontFamily MessageFont = new("Segoe UI");
    }
}
