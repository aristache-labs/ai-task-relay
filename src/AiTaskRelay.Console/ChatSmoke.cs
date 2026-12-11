using System.Text;
using AiTaskRelay.Core;
using AiTaskRelay.Desktop;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Harness;

/// <summary>
/// One real Live chat turn on a throwaway repository: status first (no prompt), then one fixed prompt with the chat permit.
/// Every approval request is denied, so the agent cannot run commands or change files. Prints requested and reported values.
/// </summary>
internal static class ChatSmoke
{
    internal const string Prompt = "This is a connectivity check from AI Task Relay. Do not run commands, use tools, or edit files. Reply with exactly: RELAY-CHAT-OK";
    private static readonly TimeSpan TurnTimeout = TimeSpan.FromMinutes(3);

    internal static async Task<int> RunAsync(AgentKind kind, string model, string effort, string? executable = null)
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
        var git = new GitWorktree(repo.FullName);
        git.Run("init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(repo.FullName, "README.md"), "Relay chat smoke fixture.\n");
        git.Run("add", "README.md");
        git.Run("-c", "user.name=relay", "-c", "user.email=relay@example.invalid", "commit", "-q", "-m", "fixture");

        using var lease = new WindowsWriterLease(repo.FullName);
        var runId = Guid.NewGuid();
        if (!lease.TryAcquire(runId))
            return Fail("Could not reserve the writer.");
        var reply = new StringBuilder();
        var ended = new TaskCompletionSource<RunOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var denied = 0;
        var context = new LiveChatContext(lease, delta => { lock (reply) reply.Append(delta); }, (_, outcome) => ended.TrySetResult(outcome),
            request =>
            {
                Interlocked.Increment(ref denied);
                Console.WriteLine($"Approval request denied: {request.Action}: {request.Detail}");
                return Task.FromResult(false);
            },
            note => Console.WriteLine("Note: " + note));

        LiveChatAgent agent;
        try { agent = backend.CreateAgent(kind, new RequestedSettings(model, effort), null, context); }
        catch (InvalidOperationException error)
        {
            lease.ReleaseWithoutStarting(runId);
            return Fail("Gate refused: " + error.Message);
        }

        Console.WriteLine($"\nSending to {kind}: {Prompt}\nRequested: {model} / {effort}");
        var started = agent.Adapter.Start(new AgentRun(runId, repo.FullName, Prompt));
        if (started != AgentStart.Started)
        {
            lease.ReleaseWithoutStarting(runId);
            return Fail($"Adapter did not start: {started}");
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

        var changes = git.Run("status", "--porcelain").Trim();
        Console.WriteLine($"\nOutcome: {(finished ? ended.Task.Result.ToString() : "timed out, interrupted")}");
        Console.WriteLine($"Reply: {reply.ToString().Trim()}");
        Console.WriteLine($"Requested: {model} / {effort}");
        Console.WriteLine($"Reported model: {LiveDiagnostics.Sanitize(agent.ReportedModel() ?? "") ?? "not reported"}; effective effort: not reported by the provider");
        Console.WriteLine($"Provider session for resume: {(agent.ProviderSession() is { Length: > 0 } ? "recorded" : "none")}");
        Console.WriteLine($"Approval requests denied: {denied}");
        Console.WriteLine($"Windows job empty: {empty}");
        Console.WriteLine($"Fixture repo changes: {(changes.Length == 0 ? "none" : changes)}");
        return finished && empty && changes.Length == 0 && reply.ToString().Contains("RELAY-CHAT-OK", StringComparison.Ordinal) ? 0 : 1;
    }

    private static int Fail(string message)
    {
        Console.WriteLine(message);
        return 1;
    }
}
