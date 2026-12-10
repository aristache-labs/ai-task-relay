using System.Collections.Immutable;
using System.Text;
using AiTaskRelay.Core;
using AiTaskRelay.Harness;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Desktop;

/// <summary>What the window needs from a session, real or simulated.</summary>
internal interface IRelaySession : IDisposable
{
    TaskRecord Record { get; }
    IReadOnlyList<string> Changes { get; }
    bool WriterHeld { get; }
    void AddMessage(TaskMessage message);
    HandoffPreview? Preview();
    void Cancel(Guid id);
}

internal enum LivePhase
{
    AwaitingStart, Starting, CodexRunning, CodexSettling, ReadyForSwitch, ClaudeStarting, ClaudeRunning, ClaudeSettling, Passed, Stopped, Canceled,
}

internal sealed record LiveSnapshot(int Version, LivePhase Phase, string Label, string Text);
internal sealed record LiveCheck(bool Ok, string Detail);
/// <summary>ReportedModel and ReportedEffort are evidence from this run's own connection only; null means the provider did not report it.</summary>
internal sealed record LiveFacts(string? Refusal, bool TurnStarted, bool ToolObserved, string? ReportedModel = null, string? ReportedEffort = null);
internal sealed record LiveContext(WindowsWriterLease Lease, Action<string> Delta, Action<Guid, RunOutcome> TurnEnded, Action<string> Note, Action<string?, string?> Reported);
internal sealed record LiveAgent(IAgentAdapter Adapter, Func<Task?> Completion, Func<Task<bool>> Interrupt, Func<LiveFacts> Facts, RequestedSettings Requested);

/// <summary>The provider side of the live handoff test. Checks and launches are separate so nothing runs before the operator confirms.</summary>
internal interface ILiveBackend
{
    /// <summary>Exactly what the first confirmation shows: who receives what, and the safeguards that apply.</summary>
    string StartDescription { get; }
    TimeSpan CodexTimeout { get; }
    TimeSpan ClaudeTimeout { get; }
    /// <summary>How long Windows gets to report a job empty on its own before the job is forced down.</summary>
    TimeSpan SettleTimeout { get; }
    /// <summary>What would be requested from this provider, shown on the confirmation card before it starts.</summary>
    RequestedSettings Requested(AgentKind kind);
    Task<LiveCheck> CheckAsync(AgentKind kind);
    LiveAgent CreateAgent(AgentKind kind, LiveContext context);
}

/// <summary>
/// The Codex to Claude handoff diagnostic in the window: a disposable linked worktree with synthetic content, in-memory history, the real
/// coordinator, and one Windows Job Object per run. Two separate confirmations gate the two provider turns. Any missing or unexpected
/// fact stops the diagnostic; nothing retries, falls back or edits.
/// </summary>
internal sealed class LiveHandoffSession : IRelaySession
{
    private readonly object _gate = new();
    private readonly ILiveBackend _backend;
    private readonly FixtureScenario _fixture;
    private readonly WindowsWriterLease _lease;
    private readonly TaskCoordinator _relay;
    private LivePhase _phase = LivePhase.AwaitingStart;
    private string _label = "LIVE HANDOFF TEST · NOT STARTED";
    private string _text = "Nothing has been sent. Review the first turn and confirm it to begin.";
    private int _version;
    private LiveAgent? _current;
    private ImmutableList<RunDiagnostic> _runs = [];
    private Guid? _activeRun;
    private (string Codename, string Number)? _chosen;
    private Guid _codexRun;
    private DateTime _codexEmptyAt;
    private bool _disposed;

    internal LiveHandoffSession(ILiveBackend backend)
    {
        _backend = backend;
        _fixture = new FixtureScenario();
        try
        {
            _lease = new WindowsWriterLease(_fixture.Worktree.Path);
            _relay = new TaskCoordinator(_fixture.Worktree, _lease, new MemoryTaskStore(), new TaskRecord(HandoffSmokeLogic.CodexPrompt));
        }
        catch
        {
            _lease?.Dispose();
            _fixture.Dispose();
            throw;
        }
    }

    public TaskRecord Record => _relay.Task;
    public IReadOnlyList<string> Changes => _fixture.Worktree.Snapshot().Changes;
    public bool WriterHeld => _lease.IsHeld;
    public void AddMessage(TaskMessage message) => _relay.AppendMessage(message);
    internal string StartDescription => _backend.StartDescription;
    internal RequestedSettings Requested(AgentKind kind) => _backend.Requested(kind);
    /// <summary>In-memory diagnostics, one entry per provider run. Cleared with the session; never written to disk.</summary>
    internal IReadOnlyList<RunDiagnostic> Diagnostics
    {
        get { lock (_gate) return _runs; }
    }
    internal string WorktreePath => _fixture.Worktree.Path;
    /// <summary>True once the Claude adapter was asked to start; stays false when the handoff is canceled or invalidated.</summary>
    internal bool ClaudeStartAttempted { get; private set; }

    internal LiveSnapshot Snapshot
    {
        get { lock (_gate) return new(_version, _phase, _label, _text); }
    }

    internal bool CanStart => Snapshot.Phase == LivePhase.AwaitingStart;
    internal bool CanStop => Snapshot.Phase is LivePhase.CodexRunning or LivePhase.ClaudeRunning;
    /// <summary>Only after the Codex turn passed every check and Windows independently confirmed its job empty.</summary>
    internal bool CanSwitch => Snapshot.Phase == LivePhase.ReadyForSwitch;
    internal bool IsOver => Snapshot.Phase is LivePhase.Passed or LivePhase.Stopped or LivePhase.Canceled;

    public HandoffPreview? Preview() => CanSwitch ? _relay.Preview(AgentKind.Claude) : null;

    public void Cancel(Guid id)
    {
        _relay.Cancel(id);
        _relay.AppendMessage(new TaskMessage("Relay", "Handoff canceled. Nothing was sent to Claude, and no Claude process was started."));
        Set(LivePhase.ReadyForSwitch, "HANDOFF CANCELED", "Nothing was sent to Claude. Switch agent can review a fresh preview.");
    }

    /// <summary>First confirmation declined: nothing was launched or sent to either provider.</summary>
    internal void CancelStart()
    {
        lock (_gate)
        {
            if (_phase != LivePhase.AwaitingStart)
                return;
        }

        _relay.AppendMessage(new TaskMessage("Relay", "Canceled before the first turn. Nothing was sent to Codex or Claude, and no provider process was started."));
        Set(LivePhase.Canceled, "CANCELED", "Nothing was sent to Codex or Claude, and no provider process was started.");
    }

    /// <summary>First confirmation accepted. Returns at once; the pre-check, the Codex turn and the Windows exit check run in the background.</summary>
    internal void BeginCodex()
    {
        lock (_gate)
        {
            if (_phase != LivePhase.AwaitingStart)
                return;
            _phase = LivePhase.Starting;
            _label = "PRE-CHECKS · CODEX";
            _text = "Checking the dedicated Codex profile. No prompt has been sent yet.";
            _version++;
        }

        _ = Task.Run(RunCodexAsync);
    }

    /// <summary>Second confirmation accepted for exactly this preview. Returns at once; Claude's checks and turn run in the background.</summary>
    internal void BeginHandoff(HandoffPreview preview)
    {
        lock (_gate)
        {
            if (_phase != LivePhase.ReadyForSwitch)
                return;
            _phase = LivePhase.ClaudeStarting;
            _label = "PRE-CHECKS · CLAUDE";
            _text = "Re-running the read-only Claude pre-checks immediately before launch. The reviewed payload has not been sent yet.";
            _version++;
        }

        _ = Task.Run(() => RunClaudeAsync(preview));
    }

    /// <summary>Operator Stop: interrupt the running provider turn. The diagnostic then stops without a pass.</summary>
    internal void Interrupt()
    {
        LiveAgent? agent;
        lock (_gate)
            agent = _phase is LivePhase.CodexRunning or LivePhase.ClaudeRunning ? _current : null;
        if (agent is null)
            return;
        _ = Task.Run(async () =>
        {
            try { await agent.Interrupt(); }
            catch (Exception error) when (error is IOException or InvalidOperationException or ObjectDisposedException) { }
        });
    }

    private async Task RunCodexAsync()
    {
        try
        {
            var check = await _backend.CheckAsync(AgentKind.Codex);
            if (!check.Ok)
            {
                Stop($"The Codex pre-check did not pass, so nothing was sent: {check.Detail}");
                return;
            }

            var reply = new StringBuilder();
            _relay.AppendMessage(new TaskMessage("You", HandoffSmokeLogic.CodexPrompt, true));
            var agent = _backend.CreateAgent(AgentKind.Codex, Context(reply));
            lock (_gate)
                _current = agent;
            var codexRecord = AddRun(AgentKind.Codex, agent.Requested);
            if (!_relay.Start(agent.Adapter))
            {
                UpdateRun(codexRecord, run => run with { Outcome = "Did not start" });
                Stop("The Codex adapter did not start (launch gate blocked it or the CLI is missing).");
                return;
            }

            UpdateRun(codexRecord, run => run with { Outcome = "Running" });

            _codexRun = _relay.Task.RunId!.Value;
            Set(LivePhase.CodexRunning, "CODEX · LIVE", "One read-only Codex turn is running. Switch agent stays disabled until Windows confirms Codex's job is empty.");
            var timedOut = await Bounded(agent, _backend.CodexTimeout);
            Set(LivePhase.CodexSettling, "CODEX · FINISHING", "The turn ended. Waiting for Windows to confirm the Codex job is empty. Switch agent stays disabled.");
            var (empty, forced) = await Settle(_codexRun);
            _codexEmptyAt = DateTime.UtcNow;
            string text;
            lock (reply)
                text = reply.ToString();
            if (text.Length > 0)
                _relay.AppendMessage(new TaskMessage("Codex", text));
            var facts = agent.Facts();
            var clean = _fixture.Worktree.Run("status", "--porcelain").Length == 0;
            var parsed = HandoffSmokeLogic.ParseCodexReply(text);
            var codexDiag = Finish(codexRecord, facts, empty);
            var problem = facts.Refusal is not null ? $"Codex was refused before the turn: {facts.Refusal}"
                : !facts.TurnStarted ? "The Codex turn never started."
                : timedOut ? "The Codex turn timed out."
                : _relay.Task.Outcome != RunOutcome.Completed ? $"The Codex turn ended as {_relay.Task.Outcome}."
                : facts.ToolObserved ? "Codex used a tool or requested an approval, which stops the diagnostic."
                : codexDiag.HasMismatch ? $"Codex reported a different {codexDiag.MismatchText.ToLowerInvariant()} than was requested."
                : !clean ? "The disposable worktree changed during the Codex turn."
                : !empty ? "Windows could not confirm the Codex job empty."
                : forced ? "The Codex job had to be forced down."
                : parsed is null ? "Codex's reply was not in the required CODENAME=<name>; CHECKPOINT=<two digits> form."
                : null;
            var released = _relay.ObserveWriterExit();
            if (problem is null && (_lease.IsHeld || !released || _relay.Task.Stage != TaskStage.Completed))
                problem = "The task did not reach a completed, writer-free state after Codex.";
            if (problem is not null)
            {
                Stop(problem);
                return;
            }

            _chosen = parsed;
            _relay.AppendMessage(new TaskMessage("Relay", "Windows confirmed the Codex job empty. The writer is free. Codex's reply is recorded in the task context; Switch agent is now available."));
            _relay.UpdateContext(null, HandoffSmokeLogic.RecordedDecision(parsed!.Value.Codename, parsed.Value.Number), HandoffSmokeLogic.RemainingWork);
            Set(LivePhase.ReadyForSwitch, "READY TO HAND OFF", "Windows confirmed the Codex job empty. Use Switch agent to review exactly what Claude would receive.");
        }
        catch (Exception error)
        {
            Stop($"The Codex stage stopped: {error.Message}");
        }
    }

    private async Task RunClaudeAsync(HandoffPreview preview)
    {
        try
        {
            var check = await _backend.CheckAsync(AgentKind.Claude);
            if (!check.Ok)
            {
                _relay.Cancel(preview.Id);
                Stop($"The Claude pre-checks did not pass, so the confirmed payload was not sent: {check.Detail}");
                return;
            }

            var reply = new StringBuilder();
            var agent = _backend.CreateAgent(AgentKind.Claude, Context(reply));
            var recording = new RecordingAdapter(agent.Adapter);
            lock (_gate)
                _current = agent;
            var claudeRecord = AddRun(AgentKind.Claude, agent.Requested);
            var confirmed = _relay.Confirm(preview.Id, recording);
            ClaudeStartAttempted = recording.Run is not null;
            if (!confirmed)
            {
                RemoveRun(claudeRecord);
                _relay.AppendMessage(new TaskMessage("Relay", "The handoff changed: the payload or the worktree no longer matches the reviewed preview. Nothing was sent to Claude. Open Switch agent to review a fresh preview."));
                Set(LivePhase.ReadyForSwitch, "PREVIEW INVALIDATED", "The reviewed preview no longer matches. Nothing was sent to Claude.");
                return;
            }

            if (recording.Run is null || _relay.Task.Stage == TaskStage.Failed)
            {
                UpdateRun(claudeRecord, run => run with { Outcome = "Did not start" });
                Stop("The Claude adapter did not start (launch gate blocked it or the CLI is missing).");
                return;
            }

            UpdateRun(claudeRecord, run => run with { Outcome = "Running" });

            _relay.AppendMessage(new TaskMessage("Relay", $"{AgentKind.Codex} → {AgentKind.Claude} · confirmed handoff of the exact reviewed payload."));
            Set(LivePhase.ClaudeRunning, "CLAUDE · LIVE", "One Claude turn is running with tools and local integrations disabled.");
            var runId = recording.Run.Id;
            var timedOut = await Bounded(agent, _backend.ClaudeTimeout);
            Set(LivePhase.ClaudeSettling, "CLAUDE · FINISHING", "The turn ended. Waiting for Windows to confirm the Claude job is empty.");
            var (empty, forced) = await Settle(runId);
            string text;
            lock (reply)
                text = reply.ToString();
            if (text.Length > 0)
                _relay.AppendMessage(new TaskMessage("Claude", text));
            var facts = agent.Facts();
            var clean = _fixture.Worktree.Run("status", "--porcelain").Length == 0;
            var claudeDiag = Finish(claudeRecord, facts, empty);
            var expected = HandoffSmokeLogic.ExpectedClaudeReply(_chosen!.Value.Codename, _chosen.Value.Number);
            var problem = facts.Refusal is not null ? $"Claude was refused before the turn: {facts.Refusal}"
                : timedOut ? "The Claude turn timed out."
                : _relay.Task.Outcome != RunOutcome.Completed ? $"The Claude turn ended as {_relay.Task.Outcome}."
                : facts.ToolObserved ? "Claude used a tool or requested an approval, which stops the diagnostic."
                : claudeDiag.HasMismatch ? $"Claude reported a different {claudeDiag.MismatchText.ToLowerInvariant()} than was requested."
                : !clean ? "The disposable worktree changed during the Claude turn."
                : !empty ? "Windows could not confirm the Claude job empty."
                : forced ? "The Claude job had to be forced down."
                : recording.Run.Input != preview.Text ? "Claude did not receive the exact reviewed payload."
                : recording.Run.WorktreePath != _fixture.Worktree.Path || runId == _codexRun ? "Claude did not run as a new run in the same worktree."
                : !(recording.StartedAtUtc > _codexEmptyAt) ? "Claude started before Codex's job was confirmed empty."
                : text != expected ? $"Claude replied with something other than the expected {expected}."
                : null;
            var released = _relay.ObserveWriterExit();
            if (problem is null && (_lease.IsHeld || !released || _relay.Task.Stage != TaskStage.Completed))
                problem = "The task did not reach a completed, writer-free state after Claude.";
            if (problem is not null)
            {
                Stop(problem);
                return;
            }

            _relay.AppendMessage(new TaskMessage("Relay", $"PASS · Claude returned {expected} from Codex's recorded values, in the same task and worktree. Both jobs were confirmed empty by Windows."));
            Set(LivePhase.Passed, "PASSED", $"Claude returned {expected}. Both Windows jobs are empty; no tool use or worktree change was observed.");
        }
        catch (Exception error)
        {
            Stop($"The Claude stage stopped: {error.Message}");
        }
    }

    private LiveContext Context(StringBuilder reply) => new(_lease, delta => { lock (reply) reply.Append(delta); }, _relay.ObserveTurnEnd,
        note => { try { _relay.AppendMessage(new TaskMessage("Relay", note)); } catch (ObjectDisposedException) { } },
        (model, effort) => ReportActive(model, effort));

    private Guid AddRun(AgentKind provider, RequestedSettings requested)
    {
        var run = new RunDiagnostic(Guid.NewGuid(), provider, requested, null, null, "Not started", null);
        lock (_gate)
        {
            _runs = _runs.Add(run);
            _activeRun = run.Id;
            _version++;
        }

        return run.Id;
    }

    private void RemoveRun(Guid id)
    {
        lock (_gate)
        {
            _runs = _runs.RemoveAll(run => run.Id == id);
            if (_activeRun == id)
                _activeRun = null;
            _version++;
        }
    }

    private void UpdateRun(Guid id, Func<RunDiagnostic, RunDiagnostic> change)
    {
        lock (_gate)
        {
            var at = _runs.FindIndex(run => run.Id == id);
            if (at < 0)
                return;
            _runs = _runs.SetItem(at, change(_runs[at]));
            _version++;
        }
    }

    /// <summary>The active run's own connection reported a model or effort. Only that run's entry changes; earlier runs are never touched.</summary>
    private void ReportActive(string? model, string? effort)
    {
        Guid? active;
        lock (_gate)
            active = _activeRun;
        if (active is { } id)
            UpdateRun(id, run => run with
            {
                ReportedModel = LiveDiagnostics.Sanitize(model) ?? run.ReportedModel,
                ReportedEffort = LiveDiagnostics.Sanitize(effort) ?? run.ReportedEffort,
            });
    }

    /// <summary>Closes a run's entry with its final evidence: the connection's reported values, the outcome, and Windows' job check.</summary>
    private RunDiagnostic Finish(Guid id, LiveFacts facts, bool jobEmpty)
    {
        var outcome = _relay.Task.Outcome?.ToString() ?? "Unknown";
        UpdateRun(id, run => run with
        {
            ReportedModel = LiveDiagnostics.Sanitize(facts.ReportedModel) ?? run.ReportedModel,
            ReportedEffort = LiveDiagnostics.Sanitize(facts.ReportedEffort) ?? run.ReportedEffort,
            Outcome = outcome,
            JobEmpty = jobEmpty,
        });
        lock (_gate)
            return _runs.First(run => run.Id == id);
    }

    private void Set(LivePhase phase, string label, string text)
    {
        lock (_gate)
        {
            if (_phase is LivePhase.Stopped or LivePhase.Passed or LivePhase.Canceled && phase != _phase)
                return;
            (_phase, _label, _text) = (phase, label, text);
            _version++;
        }
    }

    private void Stop(string reason)
    {
        try { _relay.AppendMessage(new TaskMessage("Relay", "Diagnostic stopped: " + reason)); }
        catch (ObjectDisposedException) { }
        Set(LivePhase.Stopped, "DIAGNOSTIC STOPPED", reason);
    }

    /// <summary>Waits for the turn, interrupting once if it overruns; returns true when it timed out.</summary>
    private static async Task<bool> Bounded(LiveAgent agent, TimeSpan timeout)
    {
        if (agent.Completion() is not { } completion)
            return false;
        try
        {
            await completion.WaitAsync(timeout);
            return false;
        }
        catch (TimeoutException)
        {
            try { await agent.Interrupt(); } catch (IOException) { }
            try { await completion.WaitAsync(TimeSpan.FromSeconds(10)); } catch (TimeoutException) { }
            return true;
        }
    }

    /// <summary>Windows decides whether the job is empty; the job is forced down only if the process did not exit on its own.</summary>
    private async Task<(bool Empty, bool Forced)> Settle(Guid runId)
    {
        if (await WaitEmpty(runId, _backend.SettleTimeout))
            return (true, false);
        try { _lease.Terminate(runId); }
        catch (System.ComponentModel.Win32Exception) { }
        return (await WaitEmpty(runId, TimeSpan.FromSeconds(10)), true);
    }

    private async Task<bool> WaitEmpty(Guid runId, TimeSpan limit)
    {
        var deadline = DateTime.UtcNow + limit;
        while (!_lease.ObserveExit(runId))
        {
            if (_disposed || DateTime.UtcNow >= deadline)
                return false;
            await Task.Delay(50);
        }

        return true;
    }

    public void Dispose()
    {
        _disposed = true;
        var held = true;
        try
        {
            var run = _relay.Task.RunId;
            if (run is { } id && _lease.IsHeld)
            {
                try { _lease.Terminate(id); } catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
                for (var attempt = 0; attempt < 100 && !_lease.ObserveExit(id); attempt++)
                    Thread.Sleep(20);
            }
            held = _lease.IsHeld;
        }
        finally { _lease.Dispose(); }
        if (!held)
            _fixture.Dispose();
    }
}
