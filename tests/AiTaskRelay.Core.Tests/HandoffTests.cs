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
}
