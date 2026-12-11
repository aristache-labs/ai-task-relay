using System.Text.RegularExpressions;
using AiTaskRelay.Core;
using AiTaskRelay.Desktop;
using AiTaskRelay.Harness;
using Xunit;

namespace AiTaskRelay.Core.Tests;

/// <summary>Scripted providers for the propose, approve, apply and verify diagnostic. They run a real process in the real Windows Job Object; neither gets a file tool, and no provider is launched.</summary>
internal sealed class EditBackend : ILiveBackend
{
    public readonly List<string> Checks = [];
    public readonly List<EditAgent> Agents = [];
    public RequestedSettings ClaudeRequested = new("claude-fake-1", "low");
    public RequestedSettings CodexRequested = new("gpt-6.1-sol", "low");
    public string ClaudeReply = EditProposal.Expected;
    public Action<string>? ClaudeAction;
    public Action<string>? CodexAction;
    public string? CodexReply;
    public string StartDescription => "scripted";
    public TimeSpan CodexTimeout => TimeSpan.FromSeconds(30);
    public TimeSpan ClaudeTimeout => TimeSpan.FromSeconds(30);
    public TimeSpan SettleTimeout => TimeSpan.FromSeconds(60);
    public RequestedSettings Requested(AgentKind kind) => kind == AgentKind.Claude ? ClaudeRequested : CodexRequested;
    public EditAgent? Started(AgentKind kind) { lock (Agents) return Agents.FirstOrDefault(agent => agent.Kind == kind && agent.Run is not null); }
    public int Created(AgentKind kind) { lock (Agents) return Agents.Count(agent => agent.Kind == kind); }

    public Task<LiveCheck> CheckAsync(AgentKind kind)
    {
        lock (Checks)
            Checks.Add(kind.ToString());
        return Task.FromResult(new LiveCheck(true, "scripted"));
    }

    public LiveAgent CreateAgent(AgentKind kind, LiveContext context)
    {
        var agent = new EditAgent(kind, context, this, Directory.CreateTempSubdirectory("relay-edit-ui-").FullName);
        lock (Agents)
            Agents.Add(agent);
        return new(agent, () => agent.Completion, () => Task.FromResult(true), () => new(null, agent.Run is not null, false, Requested(kind).Model), Requested(kind));
    }
}

internal sealed class EditAgent(AgentKind kind, LiveContext context, EditBackend backend, string directory) : IAgentAdapter
{
    public AgentKind Kind { get; } = kind;
    public AgentRun? Run { get; private set; }
    public Task? Completion { get; private set; }

    public AgentStart Start(AgentRun run)
    {
        Run = run;
        context.Lease.Launch(run.Id, ContainmentFixture.Dotnet, ContainmentFixture.Arguments("parent", directory), directory);
        context.Reported(backend.Requested(Kind).Model, null);
        Completion = Task.Run(() =>
        {
            if (Kind == AgentKind.Claude)
            {
                backend.ClaudeAction?.Invoke(run.WorktreePath);
                context.Delta(backend.ClaudeReply);
            }
            else
            {
                backend.CodexAction?.Invoke(run.WorktreePath);
                // Codex has no file access: it can only interpret the snapshot in its payload.
                var seen = Regex.Match(run.Input, @"status=(\w+); id=(RLY-[0-9A-F]{8})");
                context.Delta(backend.CodexReply ?? $"OBSERVED status={seen.Groups[1].Value}; id={seen.Groups[2].Value}");
            }

            context.TurnEnded(run.Id, RunOutcome.Completed);
        });
        return AgentStart.Started;
    }

    public void EndJob() => context.Lease.Terminate(Run!.Id);
}

public sealed class EditVerifyTests
{
    private static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!ready())
            await Task.Delay(25, timeout.Token);
    }

    private static string Git(string worktree, params string[] arguments) => new GitWorktree(worktree).Run(arguments);
    private static string File1(EditVerifySession session) => Path.Combine(session.WorktreePath, "fixture.txt");
    private static string Seed(EditVerifySession session, string status) => $"id={session.FixtureId}\nstatus={status}\n";

    /// <summary>Claude's turn runs to the point Windows reports its job empty; the shown diff is then awaiting approval.</summary>
    private static async Task ReachApprovalAsync(EditVerifySession session, EditBackend backend)
    {
        session.BeginClaude();
        await Until(() => session.Phase == EditPhase.ClaudeSettling);
        Assert.Null(session.PendingDiff); // the turn ended, but Windows has not confirmed the job empty
        backend.Started(AgentKind.Claude)!.EndJob();
        await Until(() => session.Phase == EditPhase.AwaitingWriteApproval);
    }

    private static async Task<HandoffPreview> ReachReviewAsync(EditVerifySession session, EditBackend backend)
    {
        await ReachApprovalAsync(session, backend);
        session.DecideWrite(true);
        await Until(() => session.CanSwitch);
        return session.Preview()!;
    }

    [Fact]
    public async Task ProposedEditIsAppliedByRelayAfterApprovalAndCodexInterpretsASnapshotReadFromDisk()
    {
        var backend = new EditBackend();
        using var session = new EditVerifySession(backend);
        var tree = session.WorktreePath;
        var source = Path.Combine(Directory.GetParent(tree)!.FullName, "source");
        var (head, sourceHead, sourceStatus) = (Git(tree, "rev-parse", "HEAD"), Git(source, "rev-parse", "HEAD"), Git(source, "status", "--porcelain"));

        await ReachApprovalAsync(session, backend);
        // Claude finished and Windows confirmed its job empty; nothing has been written and Codex has not been touched.
        Assert.Equal("-status=pending\n+status=ready", session.PendingDiff);
        Assert.Equal(Seed(session, "pending"), File.ReadAllText(File1(session)));
        Assert.Empty(Git(tree, "status", "--porcelain"));
        Assert.Equal(0, backend.Created(AgentKind.Codex));
        var claudeInput = backend.Started(AgentKind.Claude)!.Run!.Input;
        Assert.DoesNotContain(session.FixtureId, claudeInput); // the identifier is never sent to Claude
        Assert.Contains(EditProposal.Expected, claudeInput);

        session.DecideWrite(true);
        await Until(() => session.CanSwitch);
        Assert.Equal(Seed(session, "ready"), File.ReadAllText(File1(session)));
        Assert.Equal(" M fixture.txt\0", Git(tree, "status", "--porcelain=v1", "-z", "--untracked-files=all"));
        Assert.Empty(Git(tree, "diff", "--cached", "--name-only"));
        Assert.Contains("-status=pending", session.ReviewedDiff);
        Assert.Contains("+status=ready", session.ReviewedDiff);

        var preview = session.Preview()!;
        // The requested change and the observed state are labeled separately, and the id appears only in the observed snapshot read from disk.
        Assert.Contains("Requested change: Claude proposed status=pending → status=ready", preview.Text);
        Assert.Contains($"Observed state (read from fixture.txt on disk by Relay after the write; you cannot read files): status=ready; id={session.FixtureId}", preview.Text);
        Assert.Single(Regex.Matches(preview.Text, Regex.Escape(session.FixtureId)));
        Assert.Equal(0, backend.Created(AgentKind.Codex));

        session.BeginHandoff(preview);
        await Until(() => backend.Started(AgentKind.Codex) is not null);
        var (claude, codex) = (backend.Started(AgentKind.Claude)!, backend.Started(AgentKind.Codex)!);
        Assert.Equal(preview.Text, codex.Run!.Input);
        Assert.Equal(claude.Run!.WorktreePath, codex.Run.WorktreePath);
        Assert.NotEqual(claude.Run.Id, codex.Run.Id);
        await Until(() => session.Phase == EditPhase.CodexSettling);
        codex.EndJob();
        await Until(() => session.Phase == EditPhase.Passed);

        Assert.Contains($"OBSERVED status=ready; id={session.FixtureId}", session.Text);
        Assert.Equal(Seed(session, "ready"), File.ReadAllText(File1(session)));
        Assert.Equal(" M fixture.txt\0", Git(tree, "status", "--porcelain=v1", "-z", "--untracked-files=all"));
        Assert.Equal(head, Git(tree, "rev-parse", "HEAD"));
        Assert.Empty(Git(tree, "diff", "--cached", "--name-only"));
        Assert.Equal((sourceHead, sourceStatus), (Git(source, "rev-parse", "HEAD"), Git(source, "status", "--porcelain")));
        Assert.Equal(["Claude", "Codex"], backend.Checks);
        Assert.Equal([AgentKind.Claude, AgentKind.Codex], session.Diagnostics.Select(run => run.Provider));
        Assert.All(session.Diagnostics, run => Assert.True(run.JobEmpty));
        Assert.All(session.Diagnostics, run => Assert.False(run.HasMismatch));
        Assert.Equal(new("claude-fake-1", "low"), session.Diagnostics[0].Requested);
        Assert.Equal(new("gpt-6.1-sol", "low"), session.Diagnostics[1].Requested);
    }

    [Theory]
    [InlineData("{\"from\":\"pending\",\"to\":\"ready\"}", true)]
    [InlineData("  {\"from\":\"pending\",\"to\":\"ready\"}\n", true)]
    [InlineData("{\"to\":\"ready\",\"from\":\"pending\"}", true)]
    [InlineData("", false)]
    [InlineData("not json", false)]
    [InlineData("{\"from\":\"pending\",\"to\":\"ready\"} thanks", false)]
    [InlineData("```json\n{\"from\":\"pending\",\"to\":\"ready\"}\n```", false)]
    [InlineData("[{\"from\":\"pending\",\"to\":\"ready\"}]", false)]
    [InlineData("{\"from\":\"pending\",\"to\":\"ready\",\"path\":\"fixture.txt\"}", false)]
    [InlineData("{\"from\":\"pending\",\"to\":\"ready\",\"command\":\"rm -rf .\"}", false)]
    [InlineData("{\"from\":\"pending\"}", false)]
    [InlineData("{\"from\":\"pending\",\"from\":\"pending\"}", false)]
    [InlineData("{\"from\":\"pending\",\"to\":\"done\"}", false)]
    [InlineData("{\"from\":\"ready\",\"to\":\"pending\"}", false)]
    [InlineData("{\"from\":\"Pending\",\"to\":\"ready\"}", false)]
    [InlineData("{\"from\":1,\"to\":\"ready\"}", false)]
    [InlineData("{\"from\":\"pend\\u0069ng\",\"to\":\"ready\"}", false)]
    [InlineData("{\"from\":\"pending\",\"to\":{\"x\":\"ready\"}}", false)]
    public void OnlyTheExactSingleProposalIsAccepted(string reply, bool valid) => Assert.Equal(valid, EditProposal.IsValid(reply));

    [Fact]
    public async Task AMalformedProposalIsRejectedAfterWindowsConfirmsTheJobAndNothingIsWritten()
    {
        var backend = new EditBackend { ClaudeReply = "{\"from\":\"pending\",\"to\":\"ready\",\"path\":\"..\\\\x\"}" };
        using var session = new EditVerifySession(backend);
        session.BeginClaude();
        await Until(() => session.Phase == EditPhase.ClaudeSettling);
        backend.Started(AgentKind.Claude)!.EndJob();
        await Until(() => session.Phase == EditPhase.Stopped);
        Assert.Contains("not the single permitted proposal", session.Text);
        Assert.DoesNotContain("..", session.Text); // model output is never echoed
        Assert.Null(session.PendingDiff);
        Assert.Equal(Seed(session, "pending"), File.ReadAllText(File1(session)));
        Assert.Empty(Git(session.WorktreePath, "status", "--porcelain"));
        Assert.Equal(0, backend.Created(AgentKind.Codex));
        Assert.Equal(["Claude"], backend.Checks);
    }

    [Fact]
    public async Task CancelBeforeTheWriteLeavesTheFileUntouchedAndNeverStartsCodex()
    {
        var backend = new EditBackend();
        using (var early = new EditVerifySession(backend))
        {
            early.CancelStart();
            Assert.Equal(EditPhase.Canceled, early.Phase);
            Assert.Empty(backend.Checks);
            Assert.Empty(backend.Agents);
        }

        using var session = new EditVerifySession(backend);
        await ReachApprovalAsync(session, backend);
        session.DecideWrite(false);
        Assert.Equal(EditPhase.Canceled, session.Phase);
        Assert.Equal("WRITE CANCELED", session.Label);
        Assert.Null(session.PendingDiff);
        Assert.Equal(Seed(session, "pending"), File.ReadAllText(File1(session)));
        Assert.Empty(Git(session.WorktreePath, "status", "--porcelain"));
        Assert.Equal(0, backend.Created(AgentKind.Codex));
        Assert.Null(session.Preview());
        session.DecideWrite(true); // a late approval after cancel does nothing
        await Task.Delay(300);
        Assert.Equal(Seed(session, "pending"), File.ReadAllText(File1(session)));
    }

    [Theory]
    [InlineData("append")]
    [InlineData("untracked")]
    [InlineData("stage")]
    [InlineData("replace")]
    public async Task AStalePreviewBeforeTheWriteWritesNothing(string change)
    {
        var backend = new EditBackend();
        using var session = new EditVerifySession(backend);
        await ReachApprovalAsync(session, backend);
        var tree = session.WorktreePath;
        switch (change)
        {
            case "append": File.AppendAllText(File1(session), "extra\n"); break;
            case "untracked": File.WriteAllText(Path.Combine(tree, "other.txt"), "x\n"); break;
            case "stage": File.AppendAllText(File1(session), "x\n"); Git(tree, "add", "fixture.txt"); File.WriteAllText(File1(session), Seed(session, "pending")); break;
            default: File.WriteAllText(File1(session), "id=RLY-00000000\nstatus=pending\n"); break;
        }

        session.DecideWrite(true);
        await Until(() => session.Phase == EditPhase.Stopped);
        Assert.Contains("stale", session.Text);
        Assert.Contains("Nothing was written", session.Text);
        Assert.DoesNotContain("status=ready", File.ReadAllText(File1(session)));
        Assert.Equal(0, backend.Created(AgentKind.Codex));
    }

    [Fact]
    public async Task ALinkedFixtureIsRefusedBeforeTheWrite()
    {
        var backend = new EditBackend();
        using var session = new EditVerifySession(backend);
        await ReachApprovalAsync(session, backend);
        var target = Path.Combine(Path.GetTempPath(), "relay-link-target-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(target, Seed(session, "pending"));
        try
        {
            File.Delete(File1(session));
            try { File.CreateSymbolicLink(File1(session), target); }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException)
            {
                // Creating a symbolic link needs developer mode or elevation; without it this machine cannot build the case.
                return;
            }

            session.DecideWrite(true);
            await Until(() => session.Phase == EditPhase.Stopped);
            Assert.Contains("stale", session.Text);
            Assert.Equal(Seed(session, "pending"), File.ReadAllText(target));
        }
        finally { File.Delete(target); }
    }

    [Theory]
    [InlineData("modify")]
    [InlineData("untracked")]
    [InlineData("commit")]
    public async Task ClaudeTouchingAnythingBeforeTheProposalIsReviewedStopsTheRun(string action)
    {
        var backend = new EditBackend();
        backend.ClaudeAction = tree =>
        {
            if (action == "modify")
                File.AppendAllText(Path.Combine(tree, "fixture.txt"), "x\n");
            else if (action == "untracked")
                File.WriteAllText(Path.Combine(tree, "extra.txt"), "x\n");
            else
            {
                File.AppendAllText(Path.Combine(tree, "fixture.txt"), "x\n");
                Git(tree, "add", "fixture.txt");
                Git(tree, "-c", "user.name=x", "-c", "user.email=x@x.invalid", "commit", "-q", "-m", "claude");
            }
        };
        using var session = new EditVerifySession(backend);
        session.BeginClaude();
        await Until(() => session.Phase == EditPhase.ClaudeSettling);
        backend.Started(AgentKind.Claude)!.EndJob();
        await Until(() => session.Phase == EditPhase.Stopped);
        Assert.Null(session.PendingDiff);
        Assert.Equal(0, backend.Created(AgentKind.Codex));
    }

    [Fact]
    public async Task CancelingAtTheHandoffStartsNoCodexProcess()
    {
        var backend = new EditBackend();
        using var session = new EditVerifySession(backend);
        var preview = await ReachReviewAsync(session, backend);
        session.CancelPreview(preview.Id);
        Assert.Equal("HANDOFF CANCELED", session.Label);
        Assert.Equal(0, backend.Created(AgentKind.Codex));
        Assert.Equal(["Claude"], backend.Checks);
        Assert.Equal(preview.Text, session.Preview()!.Text); // an unchanged worktree still yields the identical payload
    }

    [Theory]
    [InlineData("append")]
    [InlineData("stage")]
    public async Task AChangeAfterTheHandoffPreviewInvalidatesItAndSendsNothingToCodex(string change)
    {
        var backend = new EditBackend();
        using var session = new EditVerifySession(backend);
        var preview = await ReachReviewAsync(session, backend);
        if (change == "append")
            File.AppendAllText(File1(session), "extra\n");
        else
            Git(session.WorktreePath, "add", "fixture.txt");

        session.BeginHandoff(preview);
        await Until(() => session.Label == "PREVIEW INVALIDATED");
        Assert.False(session.CodexStartAttempted);
        Assert.Null(backend.Started(AgentKind.Codex));
        Assert.Null(session.Preview()); // no fresh preview over a worktree Relay can no longer prove
        Assert.Equal(EditPhase.Stopped, session.Phase);
    }

    [Theory]
    [InlineData("modify", "changed the worktree")]
    [InlineData("stage", "changed the worktree")]
    [InlineData("wrong", "something other than")]
    public async Task CodexMustLeaveTheCheckoutUnchangedAndReturnTheObservedSnapshot(string action, string reason)
    {
        var backend = new EditBackend();
        if (action == "modify")
            backend.CodexAction = tree => File.AppendAllText(Path.Combine(tree, "fixture.txt"), "more\n");
        else if (action == "stage")
            backend.CodexAction = tree => Git(tree, "add", "fixture.txt");
        else
            backend.CodexReply = "OBSERVED status=pending; id=RLY-00000000";
        using var session = new EditVerifySession(backend);
        var preview = await ReachReviewAsync(session, backend);
        session.BeginHandoff(preview);
        await Until(() => session.Phase == EditPhase.CodexSettling);
        backend.Started(AgentKind.Codex)!.EndJob();
        await Until(() => session.Phase == EditPhase.Stopped);
        Assert.Contains(reason, session.Text);
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public async Task AProviderDefaultModelOrEffortBlocksTheWholeDiagnosticBeforeAnythingRuns(string provider)
    {
        var backend = new EditBackend();
        if (provider == "claude")
            backend.ClaudeRequested = new(RequestedSettings.ProviderDefault, RequestedSettings.ProviderDefault);
        else
            backend.CodexRequested = new("gpt-6.1-sol", RequestedSettings.ProviderDefault);
        using var session = new EditVerifySession(backend);
        session.BeginClaude();
        await Until(() => session.Phase == EditPhase.Stopped);
        Assert.Contains("cannot be pinned", session.Text);
        Assert.Contains("Nothing was started", session.Text);
        Assert.Empty(backend.Checks);
        Assert.Empty(backend.Agents);
    }
}
