namespace AiTaskRelay.Core;

public sealed class TaskCoordinator
{
    private readonly object _gate = new();
    private readonly GitWorktree _worktree;
    private readonly IWriterLease _writer;
    private readonly ITaskStore _store;
    private TaskRecord _task;
    private (HandoffPreview Preview, string Fingerprint)? _pending;

    public TaskCoordinator(GitWorktree worktree, IWriterLease writer, ITaskStore store, TaskRecord initial)
    {
        _worktree = worktree;
        _writer = writer;
        _store = store;
        var saved = _store.Load();
        _task = saved ?? initial;
        if (saved is null)
            Save(initial);
        else if (saved.Stage is TaskStage.Running or TaskStage.WaitingForApproval or TaskStage.Stopping)
            Save(saved.InterruptChecks() with { Stage = TaskStage.Interrupted, Outcome = saved.Outcome ?? RunOutcome.Interrupted });
    }

    public TaskRecord Task
    {
        get { lock (_gate) return _task; }
    }

    public bool Start(IAgentAdapter adapter)
    {
        lock (_gate)
            return _task.Stage == TaskStage.Ready && Launch(adapter, _task.Request);
    }

    /// <summary>A follow-up turn from the same agent after its previous run fully ended. A different agent must go through a confirmed handoff.</summary>
    public bool Continue(IAgentAdapter adapter, string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            throw new ArgumentException("A follow-up message is required.", nameof(input));
        lock (_gate)
            return !_writer.IsHeld && _task.Agent == adapter.Kind &&
                _task.Stage is TaskStage.Completed or TaskStage.ReadyForHandoff or TaskStage.Interrupted or TaskStage.Failed &&
                Launch(adapter, input);
    }

    public void RecordCheck(Guid runId, string name, CheckStatus status)
    {
        lock (_gate)
        {
            if (_task.RunId != runId || _task.Stage != TaskStage.Running)
                return;

            var checks = _task.Checks;
            if (status == CheckStatus.Running)
                Save(_task with { Checks = checks.Add(new TaskCheck(name, status)) });
            else
            {
                var match = checks.LastIndexOf(new TaskCheck(name, CheckStatus.Running));
                if (match >= 0)
                    Save(_task with { Checks = checks.SetItem(match, new TaskCheck(name, status)) });
            }
        }
    }

    /// <summary>A check Relay ran itself between agent turns, under its own run of the writer lease.</summary>
    public void AddCheck(string name, CheckStatus status)
    {
        lock (_gate)
            Save(_task with { Checks = _task.Checks.Add(new TaskCheck(name, status)) });
    }

    /// <summary>Drops recorded checks (all, or those of one command) from the task, for the Changes panel's Clear; nothing else changes.</summary>
    public void ClearChecks(string? name = null)
    {
        lock (_gate)
            Save(_task with { Checks = name is null ? [] : [.. _task.Checks.Where(check => check.Name != name)] });
    }

    public void UpdateContext(string? correction, string? decision, string remainingWork)
    {
        lock (_gate)
        {
            Save(_task with
            {
                Corrections = correction is null ? _task.Corrections : _task.Corrections.Add(correction),
                Decisions = decision is null ? _task.Decisions : _task.Decisions.Add(decision),
                RemainingWork = remainingWork,
            });
            _pending = null;
        }
    }

    /// <summary>The provider's own session id for this agent, kept with the task so a reopened chat resumes the same conversation.</summary>
    /// <summary>The agent's next turn starts a new provider session instead of resuming this one.</summary>
    public void ForgetProviderSession(AgentKind kind)
    {
        lock (_gate)
            if (_task.ProviderSessions.ContainsKey(kind))
                Save(_task with { ProviderSessions = _task.ProviderSessions.Remove(kind) });
    }

    public void SetProviderSession(AgentKind kind, string session)
    {
        lock (_gate)
            if (_task.ProviderSessions.GetValueOrDefault(kind) != session)
                Save(_task with { ProviderSessions = _task.ProviderSessions.SetItem(kind, session) });
    }

    public void SetPlanFile(string path)
    {
        lock (_gate)
            if (_task.PlanFile != path)
                Save(_task with { PlanFile = path });
    }

    public void AppendMessage(TaskMessage message, bool includeAsCorrection = false)
    {
        lock (_gate)
        {
            Save(_task with
            {
                Messages = _task.Messages.Add(message.Stamped()),
                Corrections = includeAsCorrection ? _task.Corrections.Add(message.Text) : _task.Corrections,
            });
            _pending = null;
        }
    }

    public void ObserveTurnEnd(Guid runId, RunOutcome outcome)
    {
        lock (_gate)
        {
            if (_task.RunId != runId || _task.Stage is not (TaskStage.Running or TaskStage.WaitingForApproval))
                return;

            Save(_task.InterruptChecks() with { Stage = TaskStage.Stopping, Outcome = outcome });
        }
    }

    public bool ObserveWriterExit()
    {
        lock (_gate)
        {
            if (_writer.IsHeld || _task.Stage != TaskStage.Stopping)
                return false;

            var stage = _task.Outcome switch
            {
                RunOutcome.Completed => TaskStage.Completed,
                RunOutcome.ConfirmedQuota or RunOutcome.Interrupted => TaskStage.ReadyForHandoff,
                _ => TaskStage.Failed,
            };
            Save(_task with { Stage = stage });
            return true;
        }
    }

    /// <summary>What the next preview shares. A preview already shown keeps what it had; change this and preview again.</summary>
    public HandoffShare Share { get; set; } = new();

    public HandoffPreview? Preview(AgentKind receiver)
    {
        lock (_gate)
        {
            if (_writer.IsHeld || _task.Agent is null || _task.Agent == receiver ||
                _task.Stage is not (TaskStage.ReadyForHandoff or TaskStage.Completed or TaskStage.Failed or TaskStage.Interrupted))
                return null;

            var snapshot = _worktree.Snapshot();
            var preview = new HandoffPreview(Guid.NewGuid(), receiver, Handoff.Build(_task, snapshot, Share));
            _pending = (preview, snapshot.Fingerprint);
            return preview;
        }
    }

    public HandoffPreview? RevisePreview(Guid id, string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > Handoff.MaximumLength)
            throw new ArgumentException($"A handoff must contain between 1 and {Handoff.MaximumLength} characters.", nameof(text));

        lock (_gate)
        {
            if (_pending is not { } pending || pending.Preview.Id != id)
                return null;

            var preview = new HandoffPreview(Guid.NewGuid(), pending.Preview.Receiver, text);
            _pending = (preview, pending.Fingerprint);
            return preview;
        }
    }

    public void Cancel(Guid id)
    {
        lock (_gate)
        {
            if (_pending?.Preview.Id == id)
                _pending = null;
        }
    }

    public bool Confirm(Guid id, IAgentAdapter receiver)
    {
        lock (_gate)
        {
            if (_pending is not { } pending || pending.Preview.Id != id ||
                pending.Preview.Receiver != receiver.Kind || _writer.IsHeld)
                return false;

            _pending = null;
            return _worktree.Snapshot().Fingerprint == pending.Fingerprint &&
                Launch(receiver, pending.Preview.Text);
        }
    }

    private bool Launch(IAgentAdapter adapter, string input)
    {
        var runId = Guid.NewGuid();
        if (!_writer.TryAcquire(runId))
            return false;

        try
        {
            Save(_task with { Stage = TaskStage.Running, Agent = adapter.Kind, RunId = runId, Executable = adapter.Executable, Outcome = null });
        }
        catch
        {
            _writer.ReleaseWithoutStarting(runId);
            throw;
        }

        var started = adapter.Start(new AgentRun(runId, _worktree.Path, input));
        if (started != AgentStart.Started)
        {
            _writer.ReleaseWithoutStarting(runId);
            Save(_task with
            {
                Stage = TaskStage.Failed,
                Outcome = started == AgentStart.Blocked ? RunOutcome.Blocked : RunOutcome.MissingCli,
            });
        }

        return true;
    }

    private void Save(TaskRecord task)
    {
        _store.Save(task);
        _task = task;
    }
}
