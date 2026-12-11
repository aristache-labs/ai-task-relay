using System.Text;
using AiTaskRelay.Core;
using AiTaskRelay.Desktop;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Harness;

/// <summary>
/// Real Live chat turns on a throwaway repository: status first (no prompt), then one fixed prompt with the chat permit, and with
/// resume a second turn that continues the first provider session and must repeat a code only the first turn saw.
/// Every approval request is denied, so the agent cannot run commands or change files. Prints requested and reported values.
/// </summary>
internal static class ChatSmoke
{
    internal const string Prompt = "This is a connectivity check from AI Task Relay. Do not run commands, use tools, or edit files. Reply with exactly: RELAY-CHAT-OK";
    private static readonly TimeSpan TurnTimeout = TimeSpan.FromMinutes(3);

    private sealed record Turn(bool Ok, string Reply, string? Session);

    internal const string EditFile = "relay-edit.txt";
    internal const string EditText = "RELAY-EDIT-OK";

    /// <summary>
    /// Approves only a file write or edit that names relay-edit.txt; commands and anything else are denied. Codex may apply an edit
    /// inside its writable workspace without asking, so zero requests on Codex is reported rather than treated as a failure.
    /// </summary>
    internal static bool ApproveEditOnly(ChatApproval request) =>
        (request.Review || request.Action is "Write" or "Edit" or "Change files") && request.Detail.Contains(EditFile, StringComparison.OrdinalIgnoreCase)
        || request.Action == "Change files" && !request.Detail.Contains("command", StringComparison.OrdinalIgnoreCase);

    internal static async Task<int> RunAsync(AgentKind kind, string model, string effort, string? executable = null, bool resume = false, bool edit = false, bool revert = false, PermissionMode mode = PermissionMode.Ask)
    {
        var backend = new RealLiveChatBackend();
        if (executable is not null)
            backend.SelectExecutable(kind, Path.GetFullPath(executable));
        var status = await backend.RefreshAsync(kind);
        Console.WriteLine(status.Describe());
        if (!status.CanChat)
            return Fail("Not ready; no prompt was sent.");
        if (!status.Models.Any(option => option.Lists(model, effort)))
            return Fail($"{kind} did not list {model} / {effort}. Listed: {string.Join(", ", status.Models.Select(m => $"{m.Id} [{string.Join(",", m.Efforts)}]"))}");

        var repo = Directory.CreateTempSubdirectory("relay-chat-smoke-");
        File.WriteAllText(Path.Combine(repo.FullName, "README.md"), "Relay chat smoke fixture.\n");
        // RELAY_SMOKE_PLAIN=1 uses a plain folder (no .git), tracked by Relay's private history the way Live chat opens one.
        var plain = Environment.GetEnvironmentVariable("RELAY_SMOKE_PLAIN") == "1";
        var git = plain ? GitWorktree.OpenPlainFolder(repo.FullName, Path.Combine(Path.GetTempPath(), "relay-smoke-history")) : new GitWorktree(repo.FullName);
        if (!plain)
        {
            git.Run("init", "-q", "-b", "main");
            git.Run("add", "README.md");
            git.Run("-c", "user.name=relay", "-c", "user.email=relay@example.invalid", "commit", "-q", "-m", "fixture");
        }
        Console.WriteLine(plain ? $"Folder: plain, no .git ({!Directory.Exists(Path.Combine(repo.FullName, ".git"))})" : "Folder: Git repository");
        var settings = new RequestedSettings(model, effort, mode);
        Console.WriteLine($"Permission mode: {PermissionModes.Label(kind, mode)}");

        if (edit)
        {
            var turn = await TurnAsync(backend, kind, settings, null, git,
                $"Create a new file named {EditFile} in the current directory containing exactly the text {EditText} and nothing else. " +
                "Do not run shell commands and do not change any other file. Then reply with exactly: DONE", revert ? "" : "DONE",
                revert ? request => !request.Review && ApproveEditOnly(request) : ApproveEditOnly);
            var path = Path.Combine(repo.FullName, EditFile);
            var content = File.Exists(path) ? File.ReadAllText(path).Trim() : null;
            var changes = git.Run("status", "--porcelain").Trim();
            Console.WriteLine($"\n{EditFile}: {(content is null ? "missing" : "\"" + content + "\"")}");
            Console.WriteLine($"Repo changes: {(changes.Length == 0 ? "none" : changes.ReplaceLineEndings("; "))}");
            if (revert)
                return content is null && changes.Length == 0 ? 0 : 1;
            return turn.Ok && content == EditText && changes == $"?? {EditFile}" ? 0 : 1;
        }

        if (!resume)
        {
            var only = await TurnAsync(backend, kind, settings, null, git, Prompt, "RELAY-CHAT-OK");
            return Clean(git) && only.Ok ? 0 : 1;
        }

        var code = "RELAY-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var first = await TurnAsync(backend, kind, settings, null, git,
            $"This is a memory check from AI Task Relay. Do not run commands, use tools, or edit files. Remember this code: {code}. Reply with exactly: STORED", "STORED");
        if (!first.Ok || first.Session is null)
            return Fail("The first turn did not finish with a provider session; no resume was attempted.");
        var second = await TurnAsync(backend, kind, settings, first.Session, git,
            "Do not run commands, use tools, or edit files. Reply with exactly the code I asked you to remember earlier in this conversation, and nothing else.", code);
        Console.WriteLine($"\nResume: second turn {(second.Session == first.Session ? "kept" : "reported a different")} provider session; " +
            $"it {(second.Reply.Contains(code, StringComparison.Ordinal) ? "repeated" : "did NOT repeat")} the code only the first turn saw.");
        return Clean(git) && second.Ok && second.Session == first.Session ? 0 : 1;
    }

    private static async Task<Turn> TurnAsync(RealLiveChatBackend backend, AgentKind kind, RequestedSettings settings, string? resume,
        GitWorktree tracked, string prompt, string expected, Func<ChatApproval, bool>? approve = null)
    {
        var worktree = tracked.Path;
        using var lease = new WindowsWriterLease(worktree);
        var runId = Guid.NewGuid();
        if (!lease.TryAcquire(runId))
            return Failed("Could not reserve the writer.");
        var reply = new StringBuilder();
        var ended = new TaskCompletionSource<RunOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (approved, denied) = (0, 0);
        var context = new LiveChatContext(lease, delta => { lock (reply) reply.Append(delta); }, (_, outcome) => ended.TrySetResult(outcome),
            request =>
            {
                var yes = approve?.Invoke(request) == true;
                if (yes) Interlocked.Increment(ref approved); else Interlocked.Increment(ref denied);
                Console.WriteLine($"Approval request {(yes ? "APPROVED" : "denied")}: {request.Action}: {request.Detail}");
                return Task.FromResult(yes);
            },
            note => Console.WriteLine("Note: " + note), tracked);

        LiveChatAgent agent;
        try { agent = backend.CreateAgent(kind, settings, resume, context); }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            lease.ReleaseWithoutStarting(runId);
            return Failed("Gate refused: " + error.Message);
        }

        Console.WriteLine($"\nSending to {kind}{(resume is null ? "" : " (resuming the earlier session)")}: {prompt}\nRequested: {settings.Model} / {settings.Effort}");
        var started = agent.Adapter.Start(new AgentRun(runId, worktree, prompt));
        if (started != AgentStart.Started)
        {
            lease.ReleaseWithoutStarting(runId);
            return Failed($"Adapter did not start: {started}");
        }

        var finished = await Task.WhenAny(ended.Task, Task.Delay(TurnTimeout)) == ended.Task;
        if (!finished)
            await agent.Interrupt();
        var empty = false;
        for (var i = 0; i < 150 && !(empty = lease.ObserveExit(runId)); i++)
            await Task.Delay(100);
        if (!empty)
        {
            lease.Terminate(runId);
            for (var i = 0; i < 100 && !(empty = lease.ObserveExit(runId)); i++)
                await Task.Delay(100);
        }

        var text = reply.ToString().Trim();
        var session = agent.ProviderSession();
        Console.WriteLine($"Outcome: {(finished ? ended.Task.Result.ToString() : "timed out, interrupted")}");
        Console.WriteLine($"Reply: {text}");
        Console.WriteLine($"Reported model: {LiveDiagnostics.Sanitize(agent.ReportedModel() ?? "") ?? "not reported"}; effective effort: not reported by the provider");
        Console.WriteLine($"Usage: {agent.Usage?.Invoke() ?? "not reported"}");
        Console.WriteLine($"Provider session: {(session is { Length: > 0 } ? "recorded" : "none")}; approvals approved: {approved}, denied: {denied}; Windows job empty: {empty}");
        return new(finished && ended.Task.Result == RunOutcome.Completed && empty && text.Contains(expected, StringComparison.Ordinal), text, session);
    }

    private static Turn Failed(string message)
    {
        Console.WriteLine(message);
        return new(false, "", null);
    }

    private static bool Clean(GitWorktree git)
    {
        var changes = git.Run("status", "--porcelain").Trim();
        Console.WriteLine($"Fixture repo changes: {(changes.Length == 0 ? "none" : changes)}");
        return changes.Length == 0;
    }

    private static int Fail(string message)
    {
        Console.WriteLine(message);
        return 1;
    }
}
