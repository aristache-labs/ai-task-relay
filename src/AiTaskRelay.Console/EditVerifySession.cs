using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using AiTaskRelay.Core;
using AiTaskRelay.Harness;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Desktop;

internal enum EditPhase
{
    AwaitingStart, ClaudeStarting, ClaudeRunning, ClaudeSettling, AwaitingWriteApproval, Writing, ReadyForSwitch, CodexStarting, CodexRunning, CodexSettling, Passed, Stopped, Canceled,
}

/// <summary>
/// The only proposal Relay accepts from Claude: <c>{"from":"pending","to":"ready"}</c>. Relay owns the file and the path; model output is never a path,
/// a patch or a command. Anything else (extra or duplicate fields, escapes, other values, text around the JSON) is rejected.
/// </summary>
internal static class EditProposal
{
    internal const string Expected = "{\"from\":\"pending\",\"to\":\"ready\"}";

    internal static bool IsValid(string reply)
    {
        var text = reply.Trim();
        if (text.Length is 0 or > 200 || text.Contains('\\'))
            return false;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(text, new System.Text.Json.JsonDocumentOptions { MaxDepth = 2 });
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                return false;
            var fields = document.RootElement.EnumerateObject().ToArray();
            return fields.Length == 2 && fields.Select(field => field.Name).Order(StringComparer.Ordinal).SequenceEqual(["from", "to"]) &&
                fields.All(field => field.Value.ValueKind == System.Text.Json.JsonValueKind.String) &&
                fields.Single(field => field.Name == "from").Value.GetString() == "pending" && fields.Single(field => field.Name == "to").Value.GetString() == "ready";
        }
        catch (System.Text.Json.JsonException) { return false; }
    }
}

/// <summary>
/// Diagnostic: Claude proposes one edit, Relay applies it after human approval, and Codex interprets a snapshot Relay read from disk.
/// Neither agent gets file tools. Relay verifies the file itself (the only change, unstaged, HEAD, index and the original checkout untouched).
/// The provider side is supplied by an <see cref="ILiveBackend"/>.
/// </summary>
internal sealed class EditVerifySession : IDisposable
{
    internal const string FileName = "fixture.txt";
    internal const string ClaudePrompt = "Propose one change to the fixture without using any tools: its status should go from pending to ready. Reply with exactly " + EditProposal.Expected + " and nothing else.";
    internal const string ProposedDiff = "-status=pending\n+status=ready";
    internal const string Decision = "Requested change: Claude proposed status=pending → status=ready, the operator approved it, and Relay applied it unstaged. This is the request, not the observed state.";

    private readonly object _gate = new();
    private readonly ILiveBackend _backend;
    private readonly bool _requireExactModelReport;
    private readonly FixtureScenario _fixture;
    private readonly WindowsWriterLease _lease;
    private readonly TaskCoordinator _relay;
    private readonly string _filePath;
    private readonly string _baseHead;
    private readonly string _baseIndex;
    private readonly string _baseSource;
    private readonly string _id = "RLY-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4));
    private string? _writeFingerprint;
    private HandoffPreview? _pendingPreview;
    private string? _expectedReply;
    private EditPhase _phase = EditPhase.AwaitingStart;
    private string _label = "EDIT AND VERIFY · NOT STARTED";
    private string _text = "Nothing has been sent.";
    private int _version;
    private ImmutableList<RunDiagnostic> _runs = [];
    private Guid? _activeRun;
    private LiveAgent? _current;
    private string? _diff;
    private string? _diffHash;
    private Guid _claudeRun;
    private DateTime _claudeEmptyAt;
    private bool _disposed;

    internal EditVerifySession(ILiveBackend backend, bool requireExactModelReport = false)
    {
        _backend = backend;
        _requireExactModelReport = requireExactModelReport;
        _fixture = new FixtureScenario();
        try
        {
            _filePath = Path.Combine(_fixture.Worktree.Path, FileName);
            // Seeding is part of the disposable fixture and happens before any provider runs.
            File.WriteAllText(_filePath, Seed("pending"));
            _fixture.Worktree.Run("add", FileName);
            _fixture.Worktree.Run("-c", "user.name=Relay Fixture", "-c", "user.email=relay@fixture.invalid", "commit", "-q", "-m", "seed fixture.txt");
            (_baseHead, _baseIndex) = (Head(), Index());
            _baseSource = _fixture.Source.Snapshot().Fingerprint;
            _lease = new WindowsWriterLease(_fixture.Worktree.Path);
            _relay = new TaskCoordinator(_fixture.Worktree, _lease, new MemoryTaskStore(), new TaskRecord(ClaudePrompt));
        }
        catch
        {
            _lease?.Dispose();
            _fixture.Dispose();
            throw;
        }
    }

    internal EditPhase Phase { get { lock (_gate) return _phase; } }
    internal string Label { get { lock (_gate) return _label; } }
    internal string Text { get { lock (_gate) return _text; } }
    /// <summary>The exact lines Relay will change, shown before anything is written. Null unless a write is awaiting approval.</summary>
    internal string? PendingDiff { get { lock (_gate) return _phase == EditPhase.AwaitingWriteApproval ? ProposedDiff : null; } }
    /// <summary>The synthetic identifier seeded locally into the fixture. It is never part of any Claude prompt.</summary>
    internal string FixtureId => _id;
    private string Seed(string status) => $"id={_id}\nstatus={status}\n";
    internal IReadOnlyList<RunDiagnostic> Diagnostics { get { lock (_gate) return _runs; } }
    /// <summary>The exact diff of Claude's edit, shown to the operator with the handoff payload. Null until Claude's turn verified.</summary>
    internal string? ReviewedDiff { get { lock (_gate) return _diff; } }
    internal string WorktreePath => _fixture.Worktree.Path;
    internal TaskRecord Record => _relay.Task;
    internal RequestedSettings Requested(AgentKind kind) => _backend.Requested(kind);
    internal bool CanSwitch => Phase == EditPhase.ReadyForSwitch;
    internal bool CodexStartAttempted { get; private set; }

    /// <summary>First confirmation. Both turns' requested model and effort must be exact before anything runs; a provider default blocks the whole diagnostic.</summary>
    internal void BeginClaude()
    {
        lock (_gate)
        {
            if (_phase != EditPhase.AwaitingStart)
                return;
            _phase = EditPhase.ClaudeStarting;
            (_label, _text) = ("PRE-CHECKS · CLAUDE", "Nothing has been sent yet.");
            _version++;
        }

        _ = Task.Run(RunClaudeAsync);
    }

    internal void CancelStart()
    {
        lock (_gate)
        {
            if (_phase != EditPhase.AwaitingStart)
                return;
        }

        Set(EditPhase.Canceled, "CANCELED", "Nothing was sent to Claude or Codex, and no provider process was started.");
    }

    /// <summary>The operator's answer to the shown diff. Cancel leaves the file untouched and ends the diagnostic; Allow revalidates, then Relay writes.</summary>
    internal void DecideWrite(bool allow)
    {
        lock (_gate)
        {
            if (_phase != EditPhase.AwaitingWriteApproval)
                return;
            (_phase, _label, _text) = allow ? (EditPhase.Writing, "WRITING", "Relay is revalidating the worktree before it writes.")
                : (EditPhase.Canceled, "WRITE CANCELED", "The file was not changed and Codex was not started.");
            _version++;
        }

        if (allow)
            _ = Task.Run(ApplyWrite);
    }

    internal HandoffPreview? Preview()
    {
        if (!CanSwitch)
            return null;
        // A preview is only offered while Relay can still prove the worktree holds exactly Claude's one reviewed edit.
        var broken = Verify(out var diffHash, out _);
        if (broken is not null || diffHash != _diffHash)
        {
            Stop(broken ?? "The diff no longer matches Claude's reviewed edit.");
            return null;
        }

        lock (_gate)
            return _pendingPreview = _relay.Preview(AgentKind.Codex);
    }

    internal void CancelPreview(Guid id)
    {
        _relay.Cancel(id);
        Set(EditPhase.ReadyForSwitch, "HANDOFF CANCELED", "Nothing was sent to Codex, and no Codex process was started.");
    }

    internal void StopHandoff(HandoffPreview preview)
    {
        _relay.Cancel(preview.Id);
        Stop("Snapshot approval denied or expired. Nothing was sent to Codex.");
    }

    internal void BeginHandoff(HandoffPreview preview)
    {
        lock (_gate)
        {
            if (_phase != EditPhase.ReadyForSwitch)
                return;
            if (_pendingPreview != preview)
            {
                Stop("The approved payload differs from the active preview.");
                return;
            }

            _pendingPreview = null;
            _phase = EditPhase.CodexStarting;
            (_label, _text) = ("PRE-CHECKS · CODEX", "The reviewed payload has not been sent yet.");
            _version++;
        }

        _ = Task.Run(() => RunCodexAsync(preview));
    }

    private async Task RunClaudeAsync()
    {
        try
        {
            foreach (var kind in new[] { AgentKind.Claude, AgentKind.Codex })
            {
                var requested = _backend.Requested(kind);
                if (!requested.ModelExplicit || !requested.EffortExplicit)
                {
                    Stop($"The exact model and effort for {kind} cannot be pinned ({requested.Describe(kind)}). Nothing was started or sent.");
                    return;
                }
            }

            var check = await _backend.CheckAsync(AgentKind.Claude);
            if (!check.Ok)
            {
                Stop($"The Claude pre-check did not pass, so nothing was sent: {check.Detail}");
                return;
            }

            var reply = new StringBuilder();
            var agent = _backend.CreateAgent(AgentKind.Claude, Context(reply));
            if (agent.Requested != _backend.Requested(AgentKind.Claude))
            {
                Stop("The Claude adapter settings differ from the approved launch plan.");
                return;
            }

            lock (_gate)
                _current = agent;
            var record = AddRun(AgentKind.Claude, agent.Requested);
            if (!_relay.Start(agent.Adapter))
            {
                UpdateRun(record, run => run with { Outcome = "Did not start" });
                Stop("The Claude adapter did not start.");
                return;
            }

            UpdateRun(record, run => run with { Outcome = "Running" });
            _claudeRun = _relay.Task.RunId!.Value;
            Set(EditPhase.ClaudeRunning, "CLAUDE · LIVE", "Claude is proposing a change. It has no tools and cannot touch the file.");
            var timedOut = await Bounded(agent, _backend.ClaudeTimeout);
            Set(EditPhase.ClaudeSettling, "CLAUDE · FINISHING", "The turn ended. Waiting for Windows to confirm the Claude job is empty.");
            var (empty, forced) = await Settle(_claudeRun);
            _claudeEmptyAt = DateTime.UtcNow;
            string text;
            lock (reply)
                text = reply.ToString();
            var facts = agent.Facts();
            var diag = Finish(record, facts, empty);
            var problem = facts.Refusal is not null ? $"Claude was refused before the turn: {facts.Refusal}"
                : timedOut ? "The Claude turn timed out."
                : _relay.Task.Outcome != RunOutcome.Completed ? $"The Claude turn ended as {_relay.Task.Outcome}."
                : facts.ToolObserved ? "Claude used a tool, which stops the diagnostic."
                : (_requireExactModelReport && diag.ReportedModel != agent.Requested.Model) || diag.HasMismatch ? $"Claude did not report the exact requested model or reported a settings mismatch."
                : !empty ? "Windows could not confirm the Claude job empty."
                : forced ? "The Claude job had to be forced down."
                : !EditProposal.IsValid(text) ? "Claude's reply is not the single permitted proposal, so nothing was written."
                : UntouchedProblem();
            var released = _relay.ObserveWriterExit();
            if (problem is null && (_lease.IsHeld || !released || _relay.Task.Stage != TaskStage.Completed))
                problem = "The task did not reach a completed, writer-free state after Claude.";
            if (problem is not null)
            {
                Stop(problem);
                return;
            }

            _writeFingerprint = _fixture.Worktree.Snapshot().Fingerprint;
            Set(EditPhase.AwaitingWriteApproval, "APPROVE WRITE", "Relay will change exactly the lines shown. Cancel leaves the file untouched.");
        }
        catch (Exception error)
        {
            Stop($"The Claude stage stopped: {error.Message}");
        }
    }

    /// <summary>The operator approved the shown diff: revalidate everything, write the one change, then verify it from disk before offering the handoff.</summary>
    private void ApplyWrite()
    {
        try
        {
            var changed = UntouchedProblem();
            if (changed is not null || _fixture.Worktree.Snapshot().Fingerprint != _writeFingerprint)
            {
                Stop("The worktree changed after the diff was shown, so this preview is stale. Nothing was written. " + changed);
                return;
            }

            File.WriteAllText(_filePath, Seed("ready"));
            if (Verify(out var diffHash, out var diff) is { } broken)
            {
                Stop("After the write: " + broken);
                return;
            }

            // The handoff is built from a separate read of the file on disk, not from Claude's proposal.
            if (ReadObserved() is not { } observed)
            {
                Stop("Relay could not read the expected id and status back from fixture.txt.");
                return;
            }

            lock (_gate)
                (_diff, _diffHash, _expectedReply) = (diff, diffHash, $"OBSERVED status={observed.Status}; id={observed.Id}");
            _relay.UpdateContext(null, Decision,
                ObservedSnapshot(observed.Status, observed.Id));
            Set(EditPhase.ReadyForSwitch, "READY TO HAND OFF", "Relay wrote the one change and verified it on disk. Review the diff and the exact payload.");
        }
        catch (Exception error)
        {
            Stop($"The write stage stopped: {error.Message}");
        }
    }

    /// <summary>Everything that must hold before the write: the seeded file exactly as Relay created it, a real file in this worktree, nothing else changed anywhere.</summary>
    private string? UntouchedProblem()
    {
        var info = new FileInfo(_filePath);
        if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0 || !info.Exists || info.DirectoryName != _fixture.Worktree.Path)
            return "fixture.txt is not a plain file in the disposable worktree.";
        if (File.ReadAllText(_filePath) != Seed("pending"))
            return "fixture.txt no longer holds its original content.";
        if (Head() != _baseHead || Index() != _baseIndex || _fixture.Worktree.Run("status", "--porcelain=v1", "-z", "--untracked-files=all", "--no-renames").Length != 0)
            return "The worktree changed.";
        return _fixture.Source.Snapshot().Fingerprint != _baseSource ? "The original checkout changed." : null;
    }

    /// <summary>The state Relay reads from disk after the write. Only a file with the seeded id and exactly status=ready yields a snapshot.</summary>
    internal static string ObservedSnapshot(string status, string id) =>
        $"Observed state (read from fixture.txt on disk by Relay after the write; you cannot read files): status={status}; id={id}. " +
        "Reply with exactly OBSERVED status=<status>; id=<id> using only that observed state. Do not use any tools or change anything.";

    private (string Status, string Id)? ReadObserved()
    {
        var lines = File.ReadAllText(_filePath).Split('\n');
        return lines is [var id, "status=ready", ""] && id == "id=" + _id ? ("ready", _id) : null;
    }

    private async Task RunCodexAsync(HandoffPreview preview)
    {
        try
        {
            var check = await _backend.CheckAsync(AgentKind.Codex);
            if (!check.Ok)
            {
                _relay.Cancel(preview.Id);
                Stop($"The Codex pre-check did not pass, so the confirmed payload was not sent: {check.Detail}");
                return;
            }

            var reply = new StringBuilder();
            var agent = _backend.CreateAgent(AgentKind.Codex, Context(reply));
            if (agent.Requested != _backend.Requested(AgentKind.Codex))
            {
                _relay.Cancel(preview.Id);
                Stop("The Codex adapter settings differ from the approved launch plan.");
                return;
            }

            var recording = new RecordingAdapter(agent.Adapter);
            lock (_gate)
                _current = agent;
            var record = AddRun(AgentKind.Codex, agent.Requested);
            if (_requireExactModelReport && (Verify(out var currentDiffHash, out _) is not null || currentDiffHash != _diffHash))
            {
                _relay.Cancel(preview.Id);
                Stop("The checkout changed after snapshot approval. Nothing was sent to Codex.");
                return;
            }

            var confirmed = _relay.Confirm(preview.Id, recording);
            CodexStartAttempted = recording.Run is not null;
            if (!confirmed)
            {
                RemoveRun(record);
                Set(EditPhase.Stopped, "PREVIEW INVALIDATED", "The reviewed payload or worktree changed. Nothing was sent to Codex.");
                return;
            }

            if (recording.Run is null || _relay.Task.Stage == TaskStage.Failed)
            {
                UpdateRun(record, run => run with { Outcome = "Did not start" });
                Stop("The Codex adapter did not start.");
                return;
            }

            UpdateRun(record, run => run with { Outcome = "Running" });
            var runId = recording.Run.Id;
            Set(EditPhase.CodexRunning, "CODEX · LIVE", "Codex is interpreting the snapshot Relay read from fixture.txt.");
            var timedOut = await Bounded(agent, _backend.CodexTimeout);
            Set(EditPhase.CodexSettling, "CODEX · FINISHING", "The turn ended. Waiting for Windows to confirm the Codex job is empty.");
            var (empty, forced) = await Settle(runId);
            string text;
            lock (reply)
                text = reply.ToString();
            var facts = agent.Facts();
            var diag = Finish(record, facts, empty);
            var verify = Verify(out var diffHash, out var diff);
            var expected = _expectedReply!;
            var problem = facts.Refusal is not null ? $"Codex was refused before the turn: {facts.Refusal}"
                : !facts.TurnStarted ? "The Codex turn never started."
                : timedOut ? "The Codex turn timed out."
                : _relay.Task.Outcome != RunOutcome.Completed ? $"The Codex turn ended as {_relay.Task.Outcome}."
                : facts.ToolObserved ? "Codex used a tool or requested an approval, which stops the diagnostic."
                : diag.HasMismatch ? $"Codex did not report the exact requested model or reported a settings mismatch."
                : !empty ? "Windows could not confirm the Codex job empty."
                : forced ? "The Codex job had to be forced down."
                : verify is not null ? "Codex's turn changed the worktree: " + verify
                : diffHash != _diffHash ? "The diff changed during Codex's turn."
                : recording.Run.Input != preview.Text ? "Codex did not receive the exact reviewed payload."
                : recording.Run.WorktreePath != _fixture.Worktree.Path || runId == _claudeRun ? "Codex did not run as a new run in the same worktree."
                : !(recording.StartedAtUtc > _claudeEmptyAt) ? "Codex started before Claude's job was confirmed empty."
                : text != expected ? $"Codex replied with something other than the expected {expected}."
                : null;
            var released = _relay.ObserveWriterExit();
            if (problem is null && (_lease.IsHeld || !released || _relay.Task.Stage != TaskStage.Completed))
                problem = "The task did not reach a completed, writer-free state after Codex.";
            if (problem is not null)
            {
                Stop(problem);
                return;
            }

            Set(EditPhase.Passed, "PASSED", $"Relay read fixture.txt from disk and Codex interpreted the snapshot as {expected}. The diff, index, HEAD and original checkout are unchanged; both jobs are empty.");
        }
        catch (Exception error)
        {
            Stop($"The Codex stage stopped: {error.Message}");
        }
    }

    /// <summary>One check of everything Relay can prove itself. Returns null when the worktree holds exactly Claude's one unstaged edit.</summary>
    private string? Verify(out string diffHash, out string diff)
    {
        diff = _fixture.Worktree.Run("diff", "--no-color", "--no-ext-diff", "--no-textconv", "--", FileName);
        diffHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(diff)))[..12];
        if (Head() != _baseHead || Index() != _baseIndex)
            return "HEAD or the index changed: something was staged or committed.";
        if (_fixture.Worktree.Run("status", "--porcelain=v1", "-z", "--untracked-files=all", "--no-renames") != " M " + FileName + "\0")
            return "fixture.txt is not the only change.";
        if (File.ReadAllText(_filePath) != Seed("ready"))
            return "fixture.txt does not contain exactly the seeded id and status=ready.";
        var changed = diff.Split('\n').Where(line => (line.StartsWith('+') && !line.StartsWith("+++")) || (line.StartsWith('-') && !line.StartsWith("---"))).ToArray();
        if (!changed.SequenceEqual(ProposedDiff.Split('\n')))
            return "The diff is not exactly the one reviewed line.";
        if (_fixture.Source.Snapshot().Fingerprint != _baseSource)
            return "The original checkout changed.";
        return null;
    }

    private string Head() => _fixture.Worktree.Run("rev-parse", "HEAD");
    private string Index() => _fixture.Worktree.Run("ls-files", "--stage", "-z");

    private LiveContext Context(StringBuilder reply) => new(_lease, delta => { lock (reply) reply.Append(delta); }, _relay.ObserveTurnEnd, _ => { },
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
            _runs = _runs.RemoveAll(run => run.Id == id);
    }

    private void UpdateRun(Guid id, Func<RunDiagnostic, RunDiagnostic> change)
    {
        lock (_gate)
        {
            var at = _runs.FindIndex(run => run.Id == id);
            if (at >= 0)
                _runs = _runs.SetItem(at, change(_runs[at]));
        }
    }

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

    private void Set(EditPhase phase, string label, string text)
    {
        lock (_gate)
        {
            if (_phase is EditPhase.Stopped or EditPhase.Passed or EditPhase.Canceled && phase != _phase)
                return;
            (_phase, _label, _text) = (phase, label, text);
            _version++;
        }
    }

    private void Stop(string reason)
    {
        Set(EditPhase.Stopped, "DIAGNOSTIC STOPPED", reason);
    }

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
