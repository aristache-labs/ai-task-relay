using System.Text;
using AiTaskRelay.Codex;
using AiTaskRelay.Core;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Harness;

/// <summary>
/// Opt-in, single-use, one-turn Codex text diagnostic through the real adapter and Windows Job Object on the dedicated ChatGPT profile.
/// Normal live execution and the command smoke test stay blocked. Raw server output, account details and configuration values are never printed.
/// Codex App Server 0.167.0 exposes no verified switch that removes every tool; the safeguards here narrow the session and detect tool use.
/// </summary>
internal static class CodexSmoke
{
    internal const string ApprovalFlag = "--approved-live-codex-turn";
    private const string Prompt = "Reply with exactly RELAY_CODEX_SMOKE_OK and nothing else. Do not use any tools.";
    private const string Marker = "RELAY_CODEX_SMOKE_OK";
    internal const string Executable = @"C:\Users\adrian.cristache\AppData\Local\Programs\OpenAI\Codex\bin\codex.exe";

    internal static async Task<int> RunAsync(bool approved)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var profile = Path.Combine(local, "AiTaskRelay", "codex-profile");
        var defaultHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        var executable = ExecutableResolver.Validate(Executable);
        var (route, routeReason) = CodexRoute.Create(CodexRoute.SupportedVersion, profile, defaultHome, Environment.GetEnvironmentVariable);
        Console.WriteLine($"Executable: {executable.Path ?? executable.Error}");
        Console.WriteLine($"Dedicated profile: {profile} ({(route is null ? routeReason : "present")})");
        Console.WriteLine($"Child environment: {(route is null ? "n/a" : string.Join(", ", route.Environment.Keys.Order(StringComparer.OrdinalIgnoreCase)))} (names only)");
        Console.WriteLine($"Model and effort: {LaunchGate.CodexDiagnosticModel} at {LaunchGate.CodexDiagnosticEffort}. Session: read-only sandbox, network disabled, on-request approvals (all declined).");
        if (executable.Path is null || route is null)
            return 1;
        string[] arguments = ["app-server", "--listen", "stdio://"];
        var permit = LaunchGate.AuthorizeCodexDiagnostic(executable.Path, arguments, route.Environment);
        if (permit is null)
            return Stop("the launch gate refused the diagnostic permit");
        if (!approved)
        {
            Console.WriteLine($"Dry run only. Nothing was started. Re-run with {ApprovalFlag} after explicit approval.");
            return 3;
        }

        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var before = fixture.Worktree.Run("status", "--porcelain");
        if (before.Length != 0)
            return Stop("the disposable workspace is not clean before the turn");
        var relay = new TaskCoordinator(fixture.Worktree, lease, new MemoryTaskStore(), new TaskRecord(Prompt));
        var text = new StringBuilder();
        var items = new List<string>();
        var adapter = new CodexAdapter(lease, new CodexLaunch(executable.Path, arguments, LaunchGate.CodexDiagnosticModel, LaunchGate.CodexDiagnosticEffort, permit, route),
            (_, _) => Task.FromResult(false), delta => { lock (text) text.Append(delta); }, relay.ObserveTurnEnd,
            line =>
            {
                if (line.StartsWith("item:", StringComparison.Ordinal))
                    lock (items) { if (!items.Contains(line[5..])) items.Add(line[5..]); }
                else
                    Console.WriteLine($"OBSERVED: {line}");
            });

        Console.WriteLine("Starting the one diagnostic turn (bounded at 120 seconds).");
        if (!relay.Start(adapter))
            return Stop("the adapter did not start (blocked or missing CLI)");
        var runId = relay.Task.RunId!.Value;
        var timedOut = false;
        try
        {
            await adapter.Completion!.WaitAsync(TimeSpan.FromSeconds(120));
        }
        catch (TimeoutException)
        {
            timedOut = true;
            try { await adapter.InterruptAsync(); } catch (IOException) { }
            try { await adapter.Completion!.WaitAsync(TimeSpan.FromSeconds(10)); } catch (TimeoutException) { }
        }

        // Windows, not the adapter, decides whether the job is empty. Force the job only if App Server did not exit on its own.
        var empty = await WaitEmpty(lease, runId, 15);
        var forced = false;
        if (!empty)
        {
            forced = true;
            lease.Terminate(runId);
            empty = await WaitEmpty(lease, runId, 10);
        }

        var after = fixture.Worktree.Run("status", "--porcelain");
        string received;
        lock (text) received = text.ToString();
        lock (items) Console.WriteLine($"Item kinds seen: {(items.Count == 0 ? "none" : string.Join(", ", items))}");
        Console.WriteLine($"Refusal before turn/start: {adapter.Refusal ?? "none"}; turn/start sent: {adapter.TurnStartSent}");
        Console.WriteLine($"Outcome: {relay.Task.Outcome}; timedOut={timedOut}; tool invocation observed: {adapter.ToolInvocationObserved}; workspace changed: {after.Length != 0}");
        Console.WriteLine($"Job empty (Windows confirmed): {empty}; forced termination: {forced}");
        Console.WriteLine($"Relay received text length {received.Length}; exact marker: {received == Marker}; contains marker: {received.Contains(Marker, StringComparison.Ordinal)}");
        var pass = adapter.Refusal is null && adapter.TurnStartSent && !timedOut && relay.Task.Outcome == RunOutcome.Completed && received == Marker &&
            !adapter.ToolInvocationObserved && after.Length == 0 && empty;
        Console.WriteLine(pass ? "PASS: Relay received the marker, no tool or workspace change was observed, and Windows confirmed the job empty." : "FAIL: see above.");
        Console.WriteLine("Live gate: normal execution and the command smoke test remain blocked. This does not prove that every tool was unavailable, or anything about spending beyond the server's own credit report.");
        return pass ? 0 : 1;
    }

    internal static async Task<bool> WaitEmpty(WindowsWriterLease lease, Guid runId, int seconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!lease.ObserveExit(runId))
        {
            if (DateTime.UtcNow >= deadline)
                return false;
            await Task.Delay(50);
        }

        return true;
    }

    private static int Stop(string reason)
    {
        Console.WriteLine($"STOPPED before turn/start: {reason}. Live gate: CLOSED.");
        return 1;
    }
}
