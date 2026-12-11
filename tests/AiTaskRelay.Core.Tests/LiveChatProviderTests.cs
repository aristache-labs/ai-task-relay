using AiTaskRelay.Desktop;
using Xunit;
using Xunit.Abstractions;

namespace AiTaskRelay.Core.Tests;

/// <summary>
/// Real provider turns through the Live chat session the window uses. Opt-in only: runs when RELAY_LIVE_CHAT_TEST=1, otherwise it
/// returns at once and contacts nothing. Uses a throwaway repository; approvals are answered by a fixed rule shown in the output.
/// </summary>
public sealed class LiveChatProviderTests(ITestOutputHelper output)
{
    private static readonly TimeSpan TurnTimeout = TimeSpan.FromMinutes(4);

    [Fact]
    public async Task StopThenEditThenHandoffToClaudeWhoReadsCodexsFile()
    {
        if (Environment.GetEnvironmentVariable("RELAY_LIVE_CHAT_TEST") != "1" || !OperatingSystem.IsWindows())
            return;
        var repo = Directory.CreateTempSubdirectory("relay-live-chat-");
        var git = new GitWorktree(repo.FullName);
        git.Run("init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(repo.FullName, "README.md"), "Relay live chat fixture.\n");
        git.Run("add", "README.md");
        git.Run("-c", "user.name=relay", "-c", "user.email=relay@example.invalid", "commit", "-q", "-m", "fixture");

        var backend = new RealLiveChatBackend();
        if (Environment.GetEnvironmentVariable("RELAY_CLAUDE_EXE") is { Length: > 0 } claudeExe)
            backend.SelectExecutable(AgentKind.Claude, claudeExe);
        using var session = new LiveChatSession(backend, git, AgentKind.Codex);
        await session.ModelsAsync(AgentKind.Codex);
        await session.ModelsAsync(AgentKind.Claude);
        session.Select(AgentKind.Codex, new("gpt-6.1-sol", "low"));
        session.Select(AgentKind.Claude, new("claude-haiku-5-5", "low"));
        using var answering = new CancellationTokenSource();
        var answers = AnswerApprovals(session, answering.Token);

        // 1. Stop while Codex is streaming a long reply.
        Assert.True(session.Send("Do not use tools. Write the numbers from 1 to 3000 separated by single spaces, nothing else."));
        await Until(() => session.Snapshot.Streaming.Length > 20 || !session.Snapshot.Busy, "Codex to start streaming");
        var streamedBeforeStop = session.Snapshot.Streaming.Length;
        session.Interrupt();
        await Until(() => !session.Snapshot.Busy, "Codex to stop");
        output.WriteLine($"1. Stop: streamed {streamedBeforeStop} chars, outcome {session.Record.Outcome}, writer held {session.WriterHeld}, status: {session.Snapshot.Status}");
        Assert.Equal(RunOutcome.Interrupted, session.Record.Outcome);
        Assert.False(session.WriterHeld);

        // 2. A follow-up Codex turn makes an edit (kept on its review card).
        Assert.True(session.Send("Forget the earlier numbers request; do not continue it. Create a file named handoff.txt containing exactly HANDOFF-7Q2 and nothing else. Do not run shell commands. Then reply DONE."));
        try { await Until(() => !session.Snapshot.Busy, "Codex's edit turn"); }
        catch (TimeoutException)
        {
            var stream = session.Snapshot.Streaming;
            output.WriteLine($"   still busy; streamed {stream.Length} chars, tail: {stream[Math.Max(0, stream.Length - 200)..]}");
            throw;
        }
        var content = File.Exists(Path.Combine(repo.FullName, "handoff.txt")) ? File.ReadAllText(Path.Combine(repo.FullName, "handoff.txt")).Trim() : null;
        output.WriteLine($"2. Codex edit: outcome {session.Record.Outcome}, handoff.txt = {content ?? "missing"}");
        Assert.Equal("HANDOFF-7Q2", content);

        // 3. Confirmed handoff to Claude; Claude works from the reviewed payload and the shared worktree.
        var preview = session.Preview() ?? throw new InvalidOperationException("No handoff preview: " + session.Snapshot.Status);
        output.WriteLine($"3. Handoff preview to {preview.Receiver}, {preview.Text.Length} chars");
        Assert.True(session.Confirm(preview));
        await Until(() => !session.Snapshot.Busy, "Claude's handoff turn");
        output.WriteLine($"   Claude handoff turn: outcome {session.Record.Outcome}, active {session.Snapshot.Active}");
        Assert.Equal(AgentKind.Claude, session.Snapshot.Active);
        Assert.False(session.WriterHeld);

        // 4. A Claude follow-up must read the file Codex wrote.
        Assert.True(session.Send("Read handoff.txt in the current directory and reply with exactly its contents, nothing else. Do not edit anything."));
        await Until(() => !session.Snapshot.Busy, "Claude's follow-up");
        var last = session.Record.Messages.Last(message => message.Author == "Claude").Text;
        output.WriteLine($"4. Claude follow-up: outcome {session.Record.Outcome}, reply: {last}");
        Assert.Contains("HANDOFF-7Q2", last);
        Assert.Equal("?? handoff.txt", git.Run("status", "--porcelain").Trim());

        answering.Cancel();
        await answers;
        foreach (var message in session.Record.Messages.Where(message => message.Author == "Relay"))
            output.WriteLine("   Relay: " + message.Text);
    }

    /// <summary>Keeps Codex reviews and allows file tools; shell commands and everything else are denied.</summary>
    private async Task AnswerApprovals(LiveChatSession session, CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            if (session.Snapshot.Approval is { } request)
            {
                // The repository is a throwaway temp folder; file tools are allowed, shell and everything else denied.
                var allow = request.Review || request.Action is "Read" or "Write" or "Edit" or "Glob" or "Grep" or "LS";
                output.WriteLine($"   approval {(allow ? "ALLOWED" : "denied")}: {request.Agent} {request.Action}: {request.Detail.ReplaceLineEndings(" ")}");
                session.Decide(allow);
            }

            try { await Task.Delay(200, cancel); } catch (OperationCanceledException) { }
        }
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TurnTimeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Timed out waiting for " + what);
            await Task.Delay(200);
        }
    }
}
