using System.ComponentModel;
using AiTaskRelay.Core;

namespace AiTaskRelay.Desktop;

/// <summary>
/// Sequential collaboration: after the implementer's turn changes files, Relay runs the approved checks itself (no model usage).
/// Only when they fail does the other agent start, with a fix job; at most <see cref="MaxFixRounds"/> rounds, then the operator
/// decides. A review by the other agent runs only on request, read-only.
/// </summary>
internal sealed partial class LiveChatSession
{
    internal const int MaxFixRounds = 2;

    /// <summary>On: each turn that changes files is followed by the approved checks.</summary>
    public bool Collaborate { get; set; }

    /// <summary>The approved check commands for this project, run in order.</summary>
    public IReadOnlyList<string> Checks { get; set; } = [];

    internal TimeSpan CheckTimeout { get; set; } = CheckRunner.DefaultTimeout;

    /// <summary>Runs one check; null runs it for real under the writer lease. Tests replace it.</summary>
    internal Func<string, CancellationToken, Task<CheckResult>>? RunCheck { get; set; }

    /// <summary>Names the project, not the task, so the linked worktrees of one repository share their approved checks.</summary>
    internal string ProjectKey()
    {
        if (PlainFolder)
            return _worktree.Path;
        try
        {
            var common = _worktree.Run("rev-parse", "--path-format=absolute", "--git-common-dir").Trim().TrimEnd('/', '\\');
            return Path.GetDirectoryName(Path.GetFullPath(common)) ?? _worktree.Path;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException) { return _worktree.Path; }
    }

    /// <summary>Removes recorded checks (all, or one command's) from the list. Refused while a check is running, so a result is not lost.</summary>
    internal bool ClearChecks(string? name = null)
    {
        lock (_gate)
        {
            if (_disposed || _relay is null || _checking is not null)
                return false;
            _relay.ClearChecks(name);
            _checkRuns.RemoveAll(run => name is null || run.Name == name);
            _version++;
            return true;
        }
    }

    private CancellationTokenSource? _checking;
    private bool _manualCheck;
    private readonly List<CheckRun> _checkRuns = [];
    private const int MaxCheckRuns = 50;

    /// <summary>Every check run of this chat so far (most recent last), with the result each one gave.</summary>
    internal IReadOnlyList<CheckRun> CheckRuns
    {
        get { lock (_gate) return [.. _checkRuns]; }
    }

    /// <summary>
    /// "Rerun checks" in the Changes panel: runs the approved checks now and records the results, but never starts a fix job.
    /// False while a turn or a check runs, before the chat's first turn, or with no approved checks.
    /// </summary>
    internal bool RerunChecks()
    {
        AgentKind kind;
        lock (_gate)
        {
            if (_disposed || _relay is null || _current is not null || _checking is not null || Checks.Count == 0)
                return false;
            kind = _relay.Task.Agent ?? _active;
            _checking = new CancellationTokenSource();
            _manualCheck = true;
            _version++;
        }
        _ = Task.Run(() => VerifyAsync(kind));
        return true;
    }
    private int _round;
    private (AgentKind Kind, PermissionMode Mode, bool Planning)? _review;

    /// <summary>Called under the gate when a turn ends. True when the checks should run next; they then count as busy.</summary>
    private bool AfterTurn(AgentKind kind, bool completed, bool changed)
    {
        if (_review is { } review && review.Kind == kind)
        {
            _modes[kind] = review.Mode;
            if (review.Planning)
                _planning.Add(kind);
            _review = null;
            return false;
        }
        if (!Collaborate || !completed || _disposed)
        {
            // A usage limit hands the same fix job on, so its round still counts.
            if (_relay?.Task.Outcome != RunOutcome.ConfirmedQuota)
                _round = 0;
            return false;
        }
        if (!changed)
        {
            if (_round > 0)
            {
                _relay!.AppendMessage(new TaskMessage("Relay", $"{kind} changed no files in fix round {_round}, so the checks were not run again. Over to you."));
                _offer = true;
            }
            _round = 0;
            return false;
        }
        if (Checks.Count == 0)
            return false;
        _checking = new CancellationTokenSource();
        return true;
    }

    private async Task VerifyAsync(AgentKind kind)
    {
        CancellationToken stop;
        lock (_gate)
        {
            if (_checking is null)
                return;
            stop = _checking.Token;
        }
        var run = RunCheck ?? ((command, token) => CheckRunner.RunAsync(_lease, _worktree.Path, command, CheckTimeout, token));
        var failures = new List<FailedCheck>();
        var stopped = false;
        foreach (var command in Checks.ToArray())
        {
            lock (_gate)
            {
                _status = $"Running check: {command}";
                _activity = $"Running {command}";
                _activitySince = DateTime.UtcNow;
                _version++;
            }
            CheckResult result;
            try { result = await run(command, stop); }
            catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception or ObjectDisposedException)
            {
                result = new(CheckStatus.Unverified, $"could not run: {error.Message}", "", TimeSpan.Zero);
            }
            lock (_gate)
            {
                if (_disposed)
                    return;
                _relay!.AddCheck(command, result.Status);
                _checkRuns.Add(new CheckRun(command, result, DateTime.Now));
                if (_checkRuns.Count > MaxCheckRuns)
                    _checkRuns.RemoveAt(0);
                _relay.AppendMessage(new TaskMessage("Relay", Describe(command, result)));
                _version++;
            }
            if (result.Status == CheckStatus.Failed)
                failures.Add(new FailedCheck(command, result.Output));
            else if (result.Status == CheckStatus.Unverified)
            {
                stopped = true;
                break;
            }
        }
        lock (_gate)
            Finish(kind, failures, stopped);
    }

    private void Finish(AgentKind kind, List<FailedCheck> failures, bool stopped)
    {
        _checking?.Dispose();
        _checking = null;
        _version++;
        if (_disposed)
            return;
        // A manual rerun only reports: no fix job, and the last turn's routing stats keep that turn's own result.
        if (_manualCheck)
        {
            _manualCheck = false;
            _status = stopped ? "Checks stopped, not verified." : failures.Count == 0 ? "The checks passed." : "Checks failed. Send a follow-up or switch agent.";
            return;
        }
        Checked(stopped ? "stopped" : failures.Count == 0 ? "passed" : "failed", _round);
        if (stopped || failures.Count == 0)
        {
            _round = 0;
            _status = stopped ? "Checks stopped, not verified. Send a follow-up or switch agent." : $"{kind} finished and the checks passed.";
            return;
        }
        _status = "Checks failed. Send a follow-up or switch agent.";
        if (_round >= MaxFixRounds)
        {
            _relay!.AppendMessage(new TaskMessage("Relay", $"Checks still failing after {MaxFixRounds} fix rounds. Over to you."));
            _round = 0;
            _offer = true;
            _retry = (kind, Handoff.BuildFix(_relay.Task, failures, Patch(), MaxFixRounds + 1));
            return;
        }
        var receiver = Other(kind);
        if (Unavailable(receiver) is { } why)
        {
            _relay!.AppendMessage(new TaskMessage("Relay", $"Checks failed. {why}"));
            _round = 0;
            _offer = true;
            _retry = (kind, Handoff.BuildFix(_relay.Task, failures, Patch(), 1));
            return;
        }
        _round++;
        if (!StartJob(receiver, Handoff.BuildFix(_relay!.Task, failures, Patch(), _round), $"collaboration · fix round {_round}"))
        {
            _relay.AppendMessage(new TaskMessage("Relay", $"Checks failed, and Relay could not start {receiver} to fix them."));
            _round = 0;
        }
    }

    /// <summary>The other agent reviews the changes so far, read-only for that one turn, and reports findings. False when it cannot start.</summary>
    internal bool RequestReview()
    {
        lock (_gate)
        {
            if (_relay?.Task.Agent is not { } from || _current is not null || _checking is not null || _lease.IsHeld || _disposed)
                return false;
            var receiver = Other(from);
            if (Unavailable(receiver) is { } why)
            {
                _relay.AppendMessage(new TaskMessage("Relay", $"No review started. {why}"));
                _version++;
                return false;
            }
            var mode = Mode(receiver);
            var planning = _planning.Remove(receiver);
            _review = (receiver, mode, planning);
            // A review only reads; Codex's plan mode would also switch it into asking questions.
            _modes[receiver] = receiver == AgentKind.Codex ? PermissionMode.ReadOnly : PermissionMode.Plan;
            if (StartJob(receiver, Handoff.BuildReview(_relay.Task, Patch()), "collaboration · review"))
                return true;
            _modes[receiver] = mode;
            if (planning)
                _planning.Add(receiver);
            _review = null;
            return false;
        }
    }

    private string? Unavailable(AgentKind receiver)
    {
        if (!Preference(receiver).Enabled || Pick(receiver) is null)
            return $"{receiver} is not set up (enable it and pick a model), so nothing was handed over.";
        return LowUsage(receiver) is { } low ? $"{receiver} is low on usage ({low}), so nothing was handed over." : null;
    }

    /// <summary>Hands <paramref name="text"/> to <paramref name="receiver"/> through the normal preview and confirm path.</summary>
    private bool StartJob(AgentKind receiver, string text, string label)
    {
        _job = label.Contains("review") ? JobKind.Review : JobKind.Fix;
        _relay!.Share = Share;
        if (_relay.Preview(receiver) is not { } preview)
            return false;
        HandoffPreview? job;
        try { job = _relay.RevisePreview(preview.Id, text); }
        catch (ArgumentException) { job = null; }
        if (job is null)
        {
            _relay.Cancel(preview.Id);
            return false;
        }
        return Confirm(job, label);
    }

    private string Patch()
    {
        try { return ChatPatch().Patch; }
        catch (Exception error) when (error is IOException or InvalidOperationException) { return ""; }
    }

    private static string Describe(string command, CheckResult result)
    {
        var mark = result.Status == CheckStatus.Passed ? "✓" : result.Status == CheckStatus.Failed ? "✗" : "–";
        var line = $"{mark} Check {command}: {result.Detail} · {CheckRunner.Describe(result.Elapsed)}";
        if (result.Status != CheckStatus.Failed || string.IsNullOrWhiteSpace(result.Output))
            return line;
        var lines = result.Output.Replace("\r\n", "\n").TrimEnd().Split('\n');
        return line + "\n" + string.Join('\n', lines.Length <= 8 ? lines : lines[^8..]);
    }
}
