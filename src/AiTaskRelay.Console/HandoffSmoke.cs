using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AiTaskRelay.ClaudeCode;
using AiTaskRelay.Codex;
using AiTaskRelay.Core;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Harness;

/// <summary>Pure rules for the diagnostic Codex to Claude handoff: what Codex may reply, what Claude must answer, and how a confirmation is bound to one payload.</summary>
public static partial class HandoffSmokeLogic
{
    public const string CodexPrompt = "Choose a short fictional release codename and a two-digit checkpoint number. Reply in one line: CODENAME=<name>; CHECKPOINT=<number>. Do not use any tools or change files.";

    public const string RemainingWork = "Codex has already completed the original request above; do not repeat it. Reply with exactly CONTINUED <codename> <number>, " +
        "using the codename and checkpoint number from Codex's recorded reply under Relevant decisions, and nothing else. Do not use any tools or change files.";

    [GeneratedRegex("^CODENAME=(?<name>[A-Za-z][A-Za-z0-9-]*(?: [A-Za-z0-9-]+){0,3}); CHECKPOINT=(?<number>[0-9]{2})\\z", RegexOptions.CultureInvariant)]
    private static partial Regex CodexReplyPattern();

    /// <summary>Codex's reply is data headed for another agent, so only a short, plain codename and exactly two digits are accepted.</summary>
    public static (string Codename, string Number)? ParseCodexReply(string reply)
    {
        if (reply.Length > 80)
            return null;
        var match = CodexReplyPattern().Match(reply);
        return match.Success && match.Groups["name"].Length <= 32 ? (match.Groups["name"].Value, match.Groups["number"].Value) : null;
    }

    public static string RecordedDecision(string codename, string number) => $"Codex reply: CODENAME={codename}; CHECKPOINT={number}";

    public static string ExpectedClaudeReply(string codename, string number) => $"CONTINUED {codename} {number}";

    /// <summary>A short digest of the exact payload; a confirmation is valid only for the payload whose digest it carries.</summary>
    public static string Token(string payload) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))[..12];

    public static ConfirmationDecision ReadConfirmation(string? content, string payload)
    {
        if (content is null)
            return ConfirmationDecision.Waiting;
        var token = Token(payload);
        return content.Trim() == $"CONFIRM {token}" ? ConfirmationDecision.Confirm : ConfirmationDecision.Cancel;
    }
}

public enum ConfirmationDecision { Waiting, Confirm, Cancel }

/// <summary>Forwards to a real adapter while recording the exact run (id, worktree, input) the coordinator handed it, and when.</summary>
public sealed class RecordingAdapter(IAgentAdapter inner) : IAgentAdapter
{
    public AgentKind Kind => inner.Kind;
    public string? Executable => inner.Executable;
    public AgentRun? Run { get; private set; }
    public DateTime? StartedAtUtc { get; private set; }

    public AgentStart Start(AgentRun run)
    {
        Run = run;
        StartedAtUtc = DateTime.UtcNow;
        return inner.Start(run);
    }
}

/// <summary>
/// Opt-in diagnostic: one real Codex turn, then one real Claude turn only after the operator confirms the exact handoff payload.
/// Both providers reuse their reviewed diagnostic permits and safeguards; normal live execution stays blocked. The confirmation is a
/// file the operator's chat answer creates, because a background run cannot read the console. Nothing is printed except what is shown here.
/// </summary>
internal static class HandoffSmoke
{
    internal const string ApprovalFlag = "--approved-live-handoff";
    private const string ConfirmFlag = "--confirm-file";
    private static readonly TimeSpan ConfirmationTimeout = TimeSpan.FromMinutes(60);

    internal static async Task<int> RunAsync(string[] flags)
    {
        var approved = flags is [ApprovalFlag, ConfirmFlag, _];
        if (flags.Length != 0 && !approved)
        {
            Console.WriteLine($"Usage: handoff-smoke [{ApprovalFlag} {ConfirmFlag} <path>]. With no arguments it is a dry run.");
            return 2;
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var profile = Path.Combine(local, "AiTaskRelay", "codex-profile");
        var defaultHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        var codexExe = ExecutableResolver.Validate(CodexSmoke.Executable);
        var claudeExe = ExecutableResolver.Validate(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe"));
        var (route, routeReason) = CodexRoute.Create(CodexRoute.SupportedVersion, profile, defaultHome, Environment.GetEnvironmentVariable);
        var claudeEnv = ClaudeSmoke.SanitizedEnvironment();
        Console.WriteLine($"Codex executable: {codexExe.Path ?? codexExe.Error}; dedicated profile: {(route is null ? routeReason : "present")}");
        Console.WriteLine($"Codex: {LaunchGate.CodexDiagnosticModel} at {LaunchGate.CodexDiagnosticEffort}; read-only sandbox, network off, approvals declined, tool and approval watcher on.");
        Console.WriteLine($"Codex child environment: {(route is null ? "n/a" : string.Join(", ", route.Environment.Keys.Order(StringComparer.OrdinalIgnoreCase)))} (names only)");
        Console.WriteLine($"Codex prompt: {HandoffSmokeLogic.CodexPrompt}");
        Console.WriteLine($"Claude executable: {claudeExe.Path ?? claudeExe.Error}; reviewed diagnostic arguments: {string.Join(" ", ClaudeLaunchArguments.BuildDiagnostic().Select(a => a.Length == 0 ? "\"\"" : a))}");
        Console.WriteLine($"Claude child environment: {string.Join(", ", claudeEnv.Keys.Order(StringComparer.OrdinalIgnoreCase))} (names only)");
        if (codexExe.Path is null || claudeExe.Path is null || route is null)
            return 1;
        if (!approved)
        {
            Console.WriteLine($"Dry run only. Nothing was started. Re-run with {ApprovalFlag} {ConfirmFlag} <path> after explicit approval.");
            return 3;
        }

        // Fail before any inference if the Claude side cannot be cleared; the check is repeated right before its launch.
        Console.WriteLine("Claude pre-checks (read-only, no prompt):");
        if (await ClaudeSmoke.PreflightAsync(claudeExe.Path, claudeEnv) is null)
            return 1;

        var confirmFile = Path.GetFullPath(flags[2]);
        Directory.CreateDirectory(Path.GetDirectoryName(confirmFile)!);
        File.Delete(confirmFile);

        string[] codexArguments = ["app-server", "--listen", "stdio://"];
        var codexPermit = LaunchGate.AuthorizeCodexDiagnostic(codexExe.Path, codexArguments, route.Environment);
        if (codexPermit is null)
            return Stop("the launch gate refused the Codex diagnostic permit");

        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        if (fixture.Worktree.Run("status", "--porcelain").Length != 0)
            return Stop("the disposable workspace is not clean before the Codex turn");
        var relay = new TaskCoordinator(fixture.Worktree, lease, new MemoryTaskStore(), new TaskRecord(HandoffSmokeLogic.CodexPrompt));
        var taskRequest = relay.Task.Request;

        // ---- Stage 1: Codex ----
        var codexText = new StringBuilder();
        var codexItems = new List<string>();
        var codex = new CodexAdapter(lease, new CodexLaunch(codexExe.Path, codexArguments, LaunchGate.CodexDiagnosticModel, LaunchGate.CodexDiagnosticEffort, codexPermit, route),
            (_, _) => Task.FromResult(false), delta => { lock (codexText) codexText.Append(delta); }, relay.ObserveTurnEnd,
            line =>
            {
                if (line.StartsWith("item:", StringComparison.Ordinal))
                    lock (codexItems) { if (!codexItems.Contains(line[5..])) codexItems.Add(line[5..]); }
                else
                    Console.WriteLine($"CODEX OBSERVED: {line}");
            });
        Console.WriteLine("Stage 1: starting the Codex turn (bounded at 120 seconds).");
        if (!relay.Start(codex))
            return Stop("the Codex adapter did not start");
        var codexRun = relay.Task.RunId!.Value;
        var codexTimedOut = await Bounded(codex.Completion!, codex.InterruptAsync, 120);
        var (codexEmpty, codexForced) = await Settle(lease, codexRun);
        var codexEmptyAt = DateTime.UtcNow;
        string codexReply;
        lock (codexText) codexReply = codexText.ToString();
        var codexClean = fixture.Worktree.Run("status", "--porcelain").Length == 0;
        lock (codexItems) Console.WriteLine($"Codex item kinds: {(codexItems.Count == 0 ? "none" : string.Join(", ", codexItems))}");
        Console.WriteLine($"Codex outcome: {relay.Task.Outcome}; timedOut={codexTimedOut}; refusal: {codex.Refusal ?? "none"}; tool observed: {codex.ToolInvocationObserved}; workspace clean: {codexClean}");
        Console.WriteLine($"Codex job empty (Windows confirmed): {codexEmpty}; forced termination: {codexForced}");
        Console.WriteLine($"Codex actual reply: {codexReply}");
        var parsed = HandoffSmokeLogic.ParseCodexReply(codexReply);
        if (codex.Refusal is not null || !codex.TurnStartSent || codexTimedOut || relay.Task.Outcome != RunOutcome.Completed || codex.ToolInvocationObserved ||
            !codexClean || !codexEmpty || codexForced || parsed is not { } chosen)
            return Fail("Stage 1 (Codex) did not meet every condition, so nothing was handed off", relay);
        if (lease.IsHeld || !relay.ObserveWriterExit() || relay.Task.Stage != TaskStage.Completed)
            return Fail("the task did not reach a completed, writer-free state after Codex", relay);
        Console.WriteLine("Stage 1 PASS: Codex replied in the required form; Windows reports its job empty and the writer lease is free.");

        // ---- Handoff preview ----
        relay.UpdateContext(null, HandoffSmokeLogic.RecordedDecision(chosen.Codename, chosen.Number), HandoffSmokeLogic.RemainingWork);
        var preview = relay.Preview(AgentKind.Claude);
        if (preview is null)
            return Fail("no handoff preview was available", relay);
        var token = HandoffSmokeLogic.Token(preview.Text);
        Console.WriteLine("---- HANDOFF PAYLOAD (exact text that would be sent to Claude) ----");
        Console.WriteLine(preview.Text.TrimEnd());
        Console.WriteLine($"---- END PAYLOAD ({preview.Text.Length} characters; digest {token}) ----");
        Console.WriteLine($"AWAITING CONFIRMATION. Nothing has been sent to Claude. Confirm file: {confirmFile}");
        Console.WriteLine($"Write exactly 'CONFIRM {token}' to confirm; anything else cancels. Times out (cancel) after {ConfirmationTimeout.TotalMinutes:0} minutes.");

        var decision = await WaitForConfirmation(confirmFile, preview.Text);
        if (decision != ConfirmationDecision.Confirm)
        {
            relay.Cancel(preview.Id);
            Console.WriteLine(decision == ConfirmationDecision.Cancel
                ? "CANCELED: the confirmation did not match the payload. Nothing was sent to Claude and no Claude process was started."
                : "CANCELED: no confirmation arrived in time. Nothing was sent to Claude and no Claude process was started.");
            return 4;
        }

        // ---- Stage 2: Claude ----
        Console.WriteLine("Confirmed. Claude pre-checks again, immediately before launch:");
        var ready = await ClaudeSmoke.PreflightAsync(claudeExe.Path, claudeEnv);
        if (ready is null)
        {
            relay.Cancel(preview.Id);
            return Stop("the Claude pre-checks no longer pass; the confirmed payload was not sent");
        }

        var claudeText = new StringBuilder();
        var claudeFrames = new List<string>();
        var claudeToolRequest = false;
        var claude = new ClaudeCodeAdapter(lease, new ClaudeCodeLaunch(ready.Executable, ready.Arguments, "default", "default", ready.Permit),
            (_, _) => { claudeToolRequest = true; return Task.FromResult(false); }, delta => { lock (claudeText) claudeText.Append(delta); }, relay.ObserveTurnEnd, null,
            frame => { lock (claudeFrames) if (!claudeFrames.Contains(frame)) claudeFrames.Add(frame); });
        var recording = new RecordingAdapter(claude);
        Console.WriteLine("Stage 2: starting the Claude turn (bounded at 90 seconds).");
        if (!relay.Confirm(preview.Id, recording) || recording.Run is null || relay.Task.Stage == TaskStage.Failed)
            return Fail("the coordinator did not start the confirmed handoff (worktree changed or adapter blocked)", relay);
        var claudeRun = recording.Run.Id;
        var claudeTimedOut = await Bounded(claude.Completion!, claude.InterruptAsync, 90);
        var (claudeEmpty, claudeForced) = await Settle(lease, claudeRun);
        string claudeReply;
        lock (claudeText) claudeReply = claudeText.ToString();
        var claudeClean = fixture.Worktree.Run("status", "--porcelain").Length == 0;
        var expected = HandoffSmokeLogic.ExpectedClaudeReply(chosen.Codename, chosen.Number);
        bool toolFrame;
        lock (claudeFrames)
        {
            toolFrame = claudeFrames.Any(frame => frame.Contains("tool", StringComparison.OrdinalIgnoreCase));
            Console.WriteLine($"Claude frame kinds: {string.Join(", ", claudeFrames)}");
        }

        var exactPayload = recording.Run.Input == preview.Text;
        var sameWorktree = recording.Run.WorktreePath == fixture.Worktree.Path;
        var sameTask = relay.Task.Request == taskRequest && claudeRun != codexRun;
        var noOverlap = recording.StartedAtUtc > codexEmptyAt;
        Console.WriteLine($"Claude outcome: {relay.Task.Outcome}; timedOut={claudeTimedOut}; tool frame or approval request: {toolFrame || claudeToolRequest}; workspace clean: {claudeClean}");
        Console.WriteLine($"Claude job empty (Windows confirmed): {claudeEmpty}; forced termination: {claudeForced}");
        Console.WriteLine($"Claude received the exact approved payload: {exactPayload}; same worktree: {sameWorktree}; same task, new run: {sameTask}; started after Codex's job was confirmed empty: {noOverlap}");
        Console.WriteLine($"Claude actual reply: {claudeReply}");
        Console.WriteLine($"Expected from Codex's recorded values: {expected}; exact match: {claudeReply == expected}");
        var writerFree = !lease.IsHeld && relay.ObserveWriterExit() && relay.Task.Stage == TaskStage.Completed;
        var pass = !claudeTimedOut && relay.Task.Outcome == RunOutcome.Completed && claudeReply == expected && exactPayload && sameWorktree && sameTask && noOverlap &&
            !toolFrame && !claudeToolRequest && claudeClean && claudeEmpty && !claudeForced && writerFree;
        Console.WriteLine(pass
            ? "PASS: Codex's chosen values reached Claude through the exact approved payload, in the same task and worktree, with no overlap, no tool use, no workspace change and both jobs confirmed empty."
            : "FAIL: see the stage results above.");
        Console.WriteLine("Live gate: normal execution and the command smoke test remain blocked. Billing for either session is not established by this run; only the reviewed login-context checks were used.");
        return pass ? 0 : 1;
    }

    /// <summary>Waits for the turn, interrupting once if it overruns; returns true when it timed out.</summary>
    private static async Task<bool> Bounded(Task completion, Func<Task<bool>> interrupt, int seconds)
    {
        try
        {
            await completion.WaitAsync(TimeSpan.FromSeconds(seconds));
            return false;
        }
        catch (TimeoutException)
        {
            try { await interrupt(); } catch (IOException) { }
            try { await completion.WaitAsync(TimeSpan.FromSeconds(10)); } catch (TimeoutException) { }
            return true;
        }
    }

    /// <summary>Windows decides whether the job is empty; the job is forced down only if the process did not exit on its own.</summary>
    private static async Task<(bool Empty, bool Forced)> Settle(WindowsWriterLease lease, Guid runId)
    {
        if (await CodexSmoke.WaitEmpty(lease, runId, 15))
            return (true, false);
        lease.Terminate(runId);
        return (await CodexSmoke.WaitEmpty(lease, runId, 10), true);
    }

    private static async Task<ConfirmationDecision> WaitForConfirmation(string file, string payload)
    {
        var deadline = DateTime.UtcNow + ConfirmationTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(file))
            {
                // Re-read once so a file still being written is not mistaken for a wrong confirmation.
                var first = Read(file);
                if (HandoffSmokeLogic.ReadConfirmation(first, payload) == ConfirmationDecision.Confirm)
                    return ConfirmationDecision.Confirm;
                await Task.Delay(400);
                return HandoffSmokeLogic.ReadConfirmation(Read(file), payload);
            }

            await Task.Delay(500);
        }

        return ConfirmationDecision.Waiting;
    }

    private static string? Read(string file)
    {
        try { return File.ReadAllText(file); }
        catch (IOException) { return null; }
    }

    private static int Fail(string reason, TaskCoordinator relay)
    {
        Console.WriteLine($"STOPPED: {reason}. Task stage: {relay.Task.Stage}. Live gate: CLOSED.");
        return 1;
    }

    private static int Stop(string reason)
    {
        Console.WriteLine($"STOPPED before any prompt: {reason}. Live gate: CLOSED.");
        return 1;
    }
}
