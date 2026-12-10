using System.Collections.ObjectModel;
using AiTaskRelay.Core;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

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
    private DemoSession? _session;
    private DemoHistory? _history;
    private readonly string _historyDirectory;
    private bool _noSave;
    private bool _writerHeld;
    private TaskRecord? _record;
    private HandoffPreview? _preview;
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

    public DemoWindow(bool noSave, string? historyDirectory = null)
    {
        _noSave = noSave;
        _historyDirectory = historyDirectory ?? DemoHistory.DefaultDirectory;
        InitializeComponent();
        ChatList.ItemsSource = _chat;
        ActivityLabel.Text = "STARTING DEMO";
        ActivityText.Text = "Preparing the disposable Git worktree…";
        _stream.Tick += (_, _) => RenderStream();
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
            _chat.Add(new ChatLine(index % 2 == 0 ? "Codex · simulated" : "Claude · simulated",
                $"Fixture history {index + 1:N0}. Keep the staged edit and review the current check.", false));
    }

    private async Task InitializeDemo(bool createAfterDeletion)
    {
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

    private void Stop(object? sender, RoutedEventArgs args) => EndRun(disconnected: false);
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
            var session = _session!;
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
        PreviewTitle.Text = $"Continue with {preview.Receiver}";
        PreviewText.Text = preview.Text;
        PreviewCard.IsVisible = true;
        ConfirmButton.Focus();
    });

    private void Confirm(object? sender, RoutedEventArgs args) => RunAction(async () =>
    {
        if (_preview is not { } preview)
            return;
        var previous = _record!.Agent;
        var confirmed = await Task.Run(() => _session!.Confirm(preview));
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
        RunAction(async () =>
        {
            await Add("You", text, true);
            Composer.Text = "";
            Composer.Focus();
        });
    }

    private void ToggleChanges(object? sender, RoutedEventArgs args) => ChangesPanel.IsVisible = !ChangesPanel.IsVisible;
    private void Approve(object? sender, RoutedEventArgs args) => DecideApproval("Approved for the simulated run.");
    private void Deny(object? sender, RoutedEventArgs args) => DecideApproval("Denied for the simulated run.");

    private void DecideApproval(string message)
    {
        if (!ApprovalCard.IsVisible || !_streaming)
            return;
        ApprovalCard.IsVisible = false;
        RunAction(() => Add("Relay", message));
    }

    private void ClearPreview()
    {
        _preview = null;
        PreviewCard.IsVisible = false;
    }

    private async Task Refresh()
    {
        (_record, _changes, _writerHeld) = await Task.Run(() => (_session!.Record, _session.Changes, _session.WriterHeld));
        ActiveAgent.Text = $"●  {_record.Agent} active";
        RailAgent.Text = $"{_record.Agent} · simulated";
        CheckRows.Text = string.Join(Environment.NewLine, _record.Checks.TakeLast(4).Select(check => $"{check.Name}  ·  {check.Status}"));
        FileRows.Text = string.Join(Environment.NewLine, _changes);
        ChangeSummary.Text = "MM  Staged and unstaged changes\n??   Untracked file";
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
        _chat.Add(line);
        ChatList.ScrollIntoView(line);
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
        SendButton.IsEnabled = enabled && _preview is null;
        StopButton.IsEnabled = enabled && _streaming;
        DisconnectButton.IsEnabled = enabled && _streaming;
        SwitchButton.IsEnabled = enabled && !_writerHeld &&
            _record?.Stage is TaskStage.ReadyForHandoff or TaskStage.Interrupted && _preview is null;
        ConfirmButton.IsEnabled = enabled && _preview is not null;
        CancelPreviewButton.IsEnabled = enabled && _preview is not null;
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

    public sealed record ChatLine(string Author, string Text, bool IsUser)
    {
        public string AccessibleName => $"{Author}: {Text}";
        public HorizontalAlignment Alignment =>IsUser ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        public IBrush Accent => IsUser ? Brushes.LightSteelBlue : Brushes.MediumAquamarine;
    }
}
