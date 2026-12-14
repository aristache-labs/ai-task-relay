using AiTaskRelay.Core;
using AiTaskRelay.Desktop;
using Xunit;
using static AiTaskRelay.Core.Tests.LiveChatSessionTests;

namespace AiTaskRelay.Core.Tests;

public sealed class CollaborationSessionTests
{
    private static int _files;

    /// <summary>The agent edits a file in the worktree, then ends its turn.</summary>
    private static void Change(LiveChatSession session, FakeChatAgent agent)
    {
        File.WriteAllText(Path.Combine(session.WorktreePath, $"change-{Interlocked.Increment(ref _files)}.txt"), "changed");
        agent.Finish();
    }

    private static void Collaborate(LiveChatSession session, Func<string, CheckResult> result, List<string>? ran = null)
    {
        session.Collaborate = true;
        session.Checks = ["dotnet test"];
        session.RunCheck = (command, _) =>
        {
            lock (ran ?? [])
                ran?.Add(command);
            return Task.FromResult(result(command));
        };
    }

    private static CheckResult Passed => new(CheckStatus.Passed, "passed", "ok", TimeSpan.FromSeconds(2));
    private static CheckResult Failed => new(CheckStatus.Failed, "failed, exit 1", "error CS1002: boom-tail", TimeSpan.FromSeconds(3));

    [Fact]
    public async Task WithCollaborateOffNoChecksRun()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            var ran = new List<string>();
            Collaborate(session, _ => Passed, ran);
            session.Collaborate = false;
            Assert.True(session.Send("add a page"));
            Change(session, backend.Agents[0]);
            await Until(() => !session.Snapshot.Busy);
            Assert.Empty(ran);
            Assert.Empty(session.Record.Checks);
        }
        finally { Close(opened); }
    }

    [Fact]
    public async Task RerunChecksRecordsTheResultsButNeverStartsAFixJob()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            var ran = new List<string>();
            Collaborate(session, _ => Failed, ran);
            Assert.False(session.RerunChecks()); // nothing has run yet: there is no task to attach results to
            Assert.True(session.Send("add a page"));
            session.Collaborate = false; // so the turn itself runs no checks
            Change(session, backend.Agents[0]);
            await Until(() => !session.Snapshot.Busy);
            Assert.Empty(ran);

            Assert.True(session.RerunChecks());
            await Until(() => !session.Snapshot.Busy);

            Assert.Equal(["dotnet test"], ran);
            Assert.Equal(CheckStatus.Failed, session.Record.Checks.Last().Status);
            Assert.Single(backend.Agents); // no fix job went to the other agent
            Assert.Equal("Checks failed. Send a follow-up or switch agent.", session.Snapshot.Status);
        }
        finally { Close(opened); }
    }

    [Fact]
    public async Task ClearChecksDropsRecordedChecksAndTheirDetailButNotWhileOneRuns()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            var gate = new TaskCompletionSource();
            var hold = false;
            Collaborate(session, _ => Passed);
            session.Checks = ["dotnet test", "git status"];
            var inner = session.RunCheck!;
            session.RunCheck = async (command, stop) => { if (hold) await gate.Task; return await inner(command, stop); };
            Assert.True(session.Send("add a page"));
            session.Collaborate = false;
            Change(session, backend.Agents[0]);
            await Until(() => !session.Snapshot.Busy);

            Assert.True(session.RerunChecks());
            await Until(() => !session.Snapshot.Busy);
            Assert.Equal(2, session.Record.Checks.Length);

            Assert.True(session.ClearChecks("git status"));
            Assert.Equal(["dotnet test"], session.Record.Checks.Select(check => check.Name));
            Assert.Equal(["dotnet test"], session.CheckRuns.Select(run => run.Name));

            hold = true;
            Assert.True(session.RerunChecks());
            Assert.False(session.ClearChecks()); // a check is running: refused, nothing lost
            gate.SetResult();
            await Until(() => !session.Snapshot.Busy);

            Assert.True(session.ClearChecks());
            Assert.Empty(session.Record.Checks);
            Assert.Empty(session.CheckRuns);
        }
        finally { Close(opened); }
    }

    [Fact]
    public async Task PassingChecksEndTheMessageWithoutASecondAgent()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            Collaborate(session, _ => Passed);
            Assert.True(session.Send("add a page"));
            Change(session, backend.Agents[0]);
            await Until(() => !session.Snapshot.Busy && session.Record.Checks.Length > 0);
            Assert.Single(backend.Agents);
            Assert.Equal(new TaskCheck("dotnet test", CheckStatus.Passed), session.Record.Checks.Single());
            Assert.Contains(session.Record.Messages, message => message.Text.StartsWith("✓ Check dotnet test"));
        }
        finally { Close(opened); }
    }

    [Fact]
    public async Task ATurnThatChangesNothingRunsNoChecks()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            var ran = new List<string>();
            Collaborate(session, _ => Passed, ran);
            Assert.True(session.Send("explain the code"));
            backend.Agents[0].Finish();
            await Until(() => !session.Snapshot.Busy);
            Assert.Empty(ran);
        }
        finally { Close(opened); }
    }

    [Fact]
    public async Task FailingChecksHandTheOtherAgentAFixJobThenReRun()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            var calls = 0;
            Collaborate(session, _ => Interlocked.Increment(ref calls) == 1 ? Failed : Passed);
            Assert.True(session.Send("add a page"));
            Change(session, backend.Agents[0]);
            await Until(() => backend.Agents.Count == 2 && backend.Agents[1].Run is not null);

            var fixer = backend.Agents[1];
            Assert.Equal(AgentKind.Claude, fixer.Kind);
            Assert.Contains("boom-tail", fixer.Run!.Input);
            Assert.Contains("Do not redo the task", fixer.Run.Input);
            Assert.DoesNotContain("Codex reply to", fixer.Run.Input);
            Assert.Contains(session.Record.Messages, message => message.Text.Contains("collaboration · fix round 1"));

            Change(session, fixer);
            await Until(() => !session.Snapshot.Busy && session.Record.Checks.Length == 2);
            Assert.Equal(2, backend.Agents.Count);
            Assert.Equal([CheckStatus.Failed, CheckStatus.Passed], session.Record.Checks.Select(check => check.Status));
        }
        finally { Close(opened); }
    }

    [Fact]
    public async Task ChecksStillFailingAfterTwoFixRoundsComeBackToTheOperator()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            Collaborate(session, _ => Failed);
            Assert.True(session.Send("add a page"));
            for (var turn = 0; turn < 3; turn++)
            {
                await Until(() => backend.Agents.Count == turn + 1 && backend.Agents[turn].Run is not null);
                Change(session, backend.Agents[turn]);
            }
            await Until(() => !session.Snapshot.Busy && session.Record.Messages.Any(message => message.Text.Contains("still failing after 2 fix rounds")));
            Assert.Equal(3, backend.Agents.Count);
            Assert.Equal([AgentKind.Codex, AgentKind.Claude, AgentKind.Codex], backend.Agents.Select(agent => agent.Kind));
        }
        finally { Close(opened); }
    }

    [Fact]
    public async Task StoppingDuringACheckRecordsItUnverifiedAndStartsNoOne()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            var started = new TaskCompletionSource();
            session.Collaborate = true;
            session.Checks = ["dotnet test"];
            session.RunCheck = async (_, stop) =>
            {
                started.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, stop); }
                catch (OperationCanceledException) { }
                return new CheckResult(CheckStatus.Unverified, "stopped, not verified", "", TimeSpan.FromSeconds(1));
            };
            Assert.True(session.Send("add a page"));
            Change(session, backend.Agents[0]);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(session.Snapshot.Busy);
            Assert.False(session.Send("not while checks run"));

            session.Interrupt();
            await Until(() => !session.Snapshot.Busy);
            Assert.Equal(CheckStatus.Unverified, session.Record.Checks.Single().Status);
            Assert.Single(backend.Agents);
        }
        finally { Close(opened); }
    }

    [Fact]
    public async Task AReceiverThatIsNotSetUpStartsNoFix()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            session.SetPreference(AgentKind.Claude, session.Preference(AgentKind.Claude) with { Enabled = false });
            Collaborate(session, _ => Failed);
            Assert.True(session.Send("add a page"));
            Change(session, backend.Agents[0]);
            await Until(() => !session.Snapshot.Busy && session.Record.Checks.Length > 0);
            Assert.Single(backend.Agents);
            Assert.Contains(session.Record.Messages, message => message.Text.Contains("Claude is not set up"));
        }
        finally { Close(opened); }
    }

    [Fact]
    public async Task OnAutoAnUnavailableFixerStillOffersRetryWithStrong()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            session.SetPreference(AgentKind.Claude, session.Preference(AgentKind.Claude) with { Enabled = false });
            session.Select(AgentKind.Codex, new("gpt-6.1-sol", "medium"));
            session.Auto = true;
            Collaborate(session, _ => Failed);
            Assert.True(session.Send("add a page"));
            Change(session, backend.Agents[0]);
            await Until(() => !session.Snapshot.Busy && session.Record.Checks.Length > 0);
            Assert.Equal("Retry with gpt-6.1-sol / xhigh", session.Escalation());
            Assert.True(session.Escalate());
            Assert.Equal("xhigh", backend.Agents[1].Settings.Effort);
            Assert.Contains("boom-tail", backend.Agents[1].Run!.Input);
        }
        finally { Close(opened); }
    }

    [Fact]
    public async Task RequestedReviewRunsReadOnlyAndRestoresTheMode()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            Assert.False(session.RequestReview());
            Assert.True(session.Send("add a page"));
            Change(session, backend.Agents[0]);
            await Until(() => !session.Snapshot.Busy);
            var before = session.Mode(AgentKind.Claude);

            Assert.True(session.RequestReview());
            var reviewer = backend.Agents[1];
            Assert.Equal(PermissionMode.Plan, reviewer.Settings.Mode);
            Assert.Contains("Do not edit files", reviewer.Run!.Input);
            reviewer.Finish();
            await Until(() => !session.Snapshot.Busy);
            Assert.Equal(before, session.Mode(AgentKind.Claude));
            Assert.Equal(2, backend.Agents.Count);
        }
        finally { Close(opened); }
    }
}
