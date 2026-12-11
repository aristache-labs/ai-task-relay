using AiTaskRelay.Core;
using AiTaskRelay.Harness;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class HandoffTests
{
    [Theory]
    [InlineData(AgentKind.Codex, AgentKind.Claude)]
    [InlineData(AgentKind.Claude, AgentKind.Codex)]
    public async Task ManualHandoffPreservesFilesAndRequiresFreshConfirmation(AgentKind from, AgentKind to)
    {
        using var fixture = new FixtureScenario();
        await fixture.RunHandoffAsync(from, to, _ => { });
    }

    [Fact]
    public void MissingCliFailsWithoutLeavingAWriter()
    {
        using var fixture = new FixtureScenario();
        var writer = new SimulatedWriterLease();
        var relay = new TaskCoordinator(fixture.Worktree, writer, new MemoryTaskStore(), new TaskRecord("test"));
        var agent = new FakeAgentAdapter(AgentKind.Codex, available: false);

        Assert.True(relay.Start(agent));

        Assert.Equal(TaskStage.Failed, relay.Task.Stage);
        Assert.Equal(RunOutcome.MissingCli, relay.Task.Outcome);
        Assert.Empty(agent.Runs);
        Assert.False(writer.IsHeld);
    }

    [Fact]
    public void FollowUpTurnNeedsTheSameAgentAndAFreeWriter()
    {
        using var fixture = new FixtureScenario();
        var writer = new SimulatedWriterLease();
        var relay = new TaskCoordinator(fixture.Worktree, writer, new MemoryTaskStore(), new TaskRecord("first"));
        var codex = new FakeAgentAdapter(AgentKind.Codex);
        Assert.False(relay.Continue(codex, "too early"));
        Assert.True(relay.Start(codex));
        var first = Assert.Single(codex.Runs);
        Assert.False(relay.Continue(codex, "writer still held"));

        relay.ObserveTurnEnd(first.Id, RunOutcome.Completed);
        writer.ConfirmExit(first.Id);
        Assert.True(relay.ObserveWriterExit());

        Assert.False(relay.Continue(new FakeAgentAdapter(AgentKind.Claude), "other agent needs a handoff"));
        Assert.True(relay.Continue(codex, "second"));
        Assert.Equal("second", codex.Runs[^1].Input);
        Assert.Equal(TaskStage.Running, relay.Task.Stage);
        Assert.NotEqual(first.Id, relay.Task.RunId);
    }

    [Theory]
    [InlineData(RunOutcome.ConfirmedQuota, TaskStage.ReadyForHandoff)]
    [InlineData(RunOutcome.TransientFailure, TaskStage.Failed)]
    public void FailureClassificationSurvivesWriterExit(RunOutcome outcome, TaskStage expectedStage)
    {
        using var fixture = new FixtureScenario();
        var writer = new SimulatedWriterLease();
        var relay = new TaskCoordinator(fixture.Worktree, writer, new MemoryTaskStore(), new TaskRecord("test"));
        var agent = new FakeAgentAdapter(AgentKind.Claude);
        Assert.True(relay.Start(agent));
        var run = Assert.Single(agent.Runs);

        relay.ObserveTurnEnd(run.Id, outcome);
        Assert.Equal(TaskStage.Stopping, relay.Task.Stage);
        writer.ConfirmExit(run.Id);

        Assert.True(relay.ObserveWriterExit());
        Assert.Equal(expectedStage, relay.Task.Stage);
        Assert.Equal(outcome, relay.Task.Outcome);
        Assert.Equal(AgentKind.Claude, relay.Task.Agent);
    }

    [Fact]
    public void PreviewIsBoundedAndIgnoresUnmatchedAndLateCheckResults()
    {
        using var fixture = new FixtureScenario();
        var writer = new SimulatedWriterLease();
        var relay = new TaskCoordinator(fixture.Worktree, writer, new MemoryTaskStore(), new TaskRecord(new string('r', 25_000)));
        var agent = new FakeAgentAdapter(AgentKind.Codex);
        Assert.True(relay.Start(agent));
        var run = Assert.Single(agent.Runs);
        relay.RecordCheck(run.Id, "unobserved", CheckStatus.Passed);
        relay.RecordCheck(run.Id, "interrupted", CheckStatus.Running);
        relay.ObserveTurnEnd(run.Id, RunOutcome.Interrupted);
        relay.RecordCheck(run.Id, "interrupted", CheckStatus.Passed);
        writer.ConfirmExit(run.Id);
        Assert.True(relay.ObserveWriterExit());

        var preview = Assert.IsType<HandoffPreview>(relay.Preview(AgentKind.Claude));
        Assert.InRange(preview.Text.Length, 1, 12_000);
        Assert.DoesNotContain("unobserved", preview.Text);
        Assert.Contains("Unverified: interrupted", preview.Text);
        Assert.Throws<ArgumentException>(() => relay.RevisePreview(preview.Id, new string('x', 12_001)));
    }

    [Fact]
    public void HandoffLeadsWithTheLatestRequestAndSaysAStoppedTurnIsNotToBeResumed()
    {
        using var fixture = new FixtureScenario();
        var writer = new SimulatedWriterLease();
        var relay = new TaskCoordinator(fixture.Worktree, writer, new MemoryTaskStore(), new TaskRecord("Count to 3000"));
        var codex = new FakeAgentAdapter(AgentKind.Codex);
        relay.AppendMessage(new TaskMessage("You", "Count to 3000", IsUser: true));
        Assert.True(relay.Start(codex));
        var first = codex.Runs[^1];
        relay.ObserveTurnEnd(first.Id, RunOutcome.Interrupted);
        writer.ConfirmExit(first.Id);
        Assert.True(relay.ObserveWriterExit());
        relay.AppendMessage(new TaskMessage("You", "Create handoff.txt", IsUser: true));
        Assert.True(relay.Continue(codex, "Create handoff.txt"));
        var second = codex.Runs[^1];
        relay.ObserveTurnEnd(second.Id, RunOutcome.Interrupted);
        writer.ConfirmExit(second.Id);
        Assert.True(relay.ObserveWriterExit());

        var text = Assert.IsType<HandoffPreview>(relay.Preview(AgentKind.Claude)).Text;

        Assert.True(text.IndexOf("Latest user request (work on this)\nCreate handoff.txt".ReplaceLineEndings(), StringComparison.Ordinal) >= 0, text);
        Assert.True(text.IndexOf("Create handoff.txt", StringComparison.Ordinal) < text.IndexOf("Count to 3000", StringComparison.Ordinal));
        Assert.Contains("Original request (background)", text);
        Assert.Contains("stopped by the user", text);
    }

    [Fact]
    public void HandoffCarriesThePreviousAgentsLastReplyAndLeavesOutEmptySections()
    {
        using var fixture = new FixtureScenario();
        var writer = new SimulatedWriterLease();
        var relay = new TaskCoordinator(fixture.Worktree, writer, new MemoryTaskStore(), new TaskRecord("Check the project"));
        var codex = new FakeAgentAdapter(AgentKind.Codex);
        relay.AppendMessage(new TaskMessage("You", "Check the project", IsUser: true));
        Assert.True(relay.Start(codex));
        var run = codex.Runs[^1];
        relay.AppendMessage(new TaskMessage("Codex", "Early note."));
        relay.AppendMessage(new TaskMessage("Codex", "Findings: the lib tests crash with 0xc0000139."));
        relay.AppendMessage(new TaskMessage("Relay", "Codex usage: 10 tokens."));
        relay.ObserveTurnEnd(run.Id, RunOutcome.Completed);
        writer.ConfirmExit(run.Id);
        Assert.True(relay.ObserveWriterExit());

        var text = Assert.IsType<HandoffPreview>(relay.Preview(AgentKind.Claude)).Text;

        Assert.Contains("Codex's last reply (findings so far; build on it, do not redo it)", text);
        Assert.Contains("Findings: the lib tests crash with 0xc0000139.", text);
        Assert.DoesNotContain("Early note.", text);
        Assert.DoesNotContain("Codex usage", text);
        Assert.DoesNotContain("Latest corrections", text);
        Assert.DoesNotContain("Relevant decisions", text);
    }

    [Theory]
    [InlineData(" M lumabar-clone/docs/design.md", "modified: lumabar-clone/docs/design.md")]
    [InlineData("?? notes.txt", "new: notes.txt")]
    [InlineData(" D old.txt", "deleted: old.txt")]
    [InlineData("R  a.txt -> b.txt", "renamed: a.txt -> b.txt")]
    [InlineData("?? \"has space.txt\"", "new: has space.txt")]
    public void ChangedFilesReadAsPlainWords(string status, string expected) => Assert.Equal(expected, Handoff.Describe(status));

    [Fact]
    public void ShareChoicesLeaveOutWhatTheOperatorUnticksAndAddTheTranscriptOnlyWhenAsked()
    {
        using var fixture = new FixtureScenario();
        var writer = new SimulatedWriterLease();
        var relay = new TaskCoordinator(fixture.Worktree, writer, new MemoryTaskStore(), new TaskRecord("Check the project"));
        var codex = new FakeAgentAdapter(AgentKind.Codex);
        relay.AppendMessage(new TaskMessage("You", "Check the project", IsUser: true));
        Assert.True(relay.Start(codex));
        var run = codex.Runs[^1];
        relay.AppendMessage(new TaskMessage("Codex", "Findings: README is stale."));
        relay.ObserveTurnEnd(run.Id, RunOutcome.Completed);
        writer.ConfirmExit(run.Id);
        Assert.True(relay.ObserveWriterExit());

        var standard = Assert.IsType<HandoffPreview>(relay.Preview(AgentKind.Claude)).Text;
        Assert.Contains("Findings: README is stale.", standard);
        Assert.DoesNotContain("Conversation transcript", standard);

        relay.Share = new HandoffShare(Findings: false, Files: false, Transcript: true);
        var chosen = Assert.IsType<HandoffPreview>(relay.Preview(AgentKind.Claude)).Text;
        Assert.DoesNotContain("last reply", chosen);
        Assert.DoesNotContain("Changed files", chosen);
        Assert.Contains("Conversation transcript (oldest first)", chosen);
        Assert.Contains("User: Check the project", chosen);
        Assert.Contains("Codex: Findings: README is stale.", chosen);
    }
}
