using AiTaskRelay.Codex;
using AiTaskRelay.Harness;
using AiTaskRelay.Platform.Windows;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class CodexPreflightTests
{
    [Fact]
    public async Task TerminalInterruptAndUncertainExitKeepRealWriterLease()
    {
        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var coordinator = new TaskCoordinator(fixture.Worktree, lease, new MemoryTaskStore(), new TaskRecord("Edit the fixture."));
        var delta = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var approvals = new List<string>();
        var deltas = new List<string>();
        var approvalRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operatorDecision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var codex = new CodexAdapter(lease, Launch(fixture, "interactive"),
            (method, _) =>
            {
                approvals.Add(method);
                if (method != "item/commandExecution/requestApproval")
                    return Task.FromResult(false);
                approvalRequested.SetResult();
                return operatorDecision.Task;
            },
            value => { deltas.Add(value); if (value == "fixture running") delta.SetResult(value); }, coordinator.ObserveTurnEnd);
        Assert.True(coordinator.Start(codex));
        var run = coordinator.Task.RunId!.Value;
        await approvalRequested.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.False(File.Exists(Path.Combine(fixture.Worktree.Path, "child.pid")));
        Assert.False(delta.Task.IsCompleted);
        operatorDecision.SetResult(true);
        Assert.Equal("fixture running", await delta.Task.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal(new[] { "before response", "fixture running" }, deltas);
        Assert.True(await codex.InterruptAsync());
        await Until(() => coordinator.Task.Stage == TaskStage.Stopping);
        Assert.Equal(RunOutcome.Interrupted, coordinator.Task.Outcome);
        Assert.Equal(2, approvals.Count);

        var receiver = new FakeAgentAdapter(AgentKind.Claude);
        Assert.False(lease.ObserveExit(run));
        Assert.False(coordinator.ObserveWriterExit());
        Assert.Null(coordinator.Preview(receiver.Kind));
        Assert.False(coordinator.Start(receiver));
        Assert.Empty(receiver.Runs);

        var path = Path.Combine(fixture.Worktree.Path, "tracked.txt");
        File.WriteAllText(Path.Combine(fixture.Worktree.Path, "child.write"), "");
        // The child signals after its write finished and the file closed. Polling tracked.txt instead holds it open
        // for reading and can make the child's append fail, which kills the child.
        var wrote = Path.Combine(fixture.Worktree.Path, "child.wrote");
        await Until(() => File.Exists(wrote));
        Assert.Contains("child still writing", File.ReadAllText(path));
        Assert.Null(coordinator.Preview(receiver.Kind));
        var preserved = File.ReadAllText(path);
        lease.Terminate(run);
        await Until(() => lease.ObserveExit(run));
        await codex.Completion!.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(coordinator.ObserveWriterExit());
        var preview = Assert.IsType<HandoffPreview>(coordinator.Preview(receiver.Kind));
        Assert.True(coordinator.Confirm(preview.Id, receiver));
        Assert.Equal(preview.Text, Assert.Single(receiver.Runs).Input);
        Assert.Equal(preserved, File.ReadAllText(path));
        Assert.Empty(fixture.Source.Run("status", "--porcelain"));
        lease.ReleaseWithoutStarting(coordinator.Task.RunId!.Value);
    }

    [Theory]
    [InlineData("quota", RunOutcome.ConfirmedQuota)]
    [InlineData("transient", RunOutcome.TransientFailure)]
    [InlineData("disconnect", RunOutcome.TransientFailure)]
    [InlineData("metered", RunOutcome.ProviderFailure)]
    [InlineData("permissions", RunOutcome.ProviderFailure)]
    public async Task ClassifiesOfflineOutcomesAndBlocksUnapprovedBilling(string scenario, RunOutcome expected)
    {
        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var coordinator = new TaskCoordinator(fixture.Worktree, lease, new MemoryTaskStore(), new TaskRecord("Edit the fixture."));
        var codex = new CodexAdapter(lease, Launch(fixture, scenario), (_, _) => Task.FromResult(false), _ => { }, coordinator.ObserveTurnEnd);
        Assert.True(coordinator.Start(codex));
        await codex.Completion!.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(expected, coordinator.Task.Outcome);
        Assert.Equal(TaskStage.Stopping, coordinator.Task.Stage);
        Assert.Null(coordinator.Preview(AgentKind.Claude));
        var run = coordinator.Task.RunId!.Value;
        await Until(() => lease.ObserveExit(run));
        Assert.True(coordinator.ObserveWriterExit());
    }

    private static CodexLaunch Launch(FixtureScenario fixture, string scenario) => CodexFixtureLaunch.Create(fixture, scenario);

    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!condition())
            await Task.Delay(25, timeout.Token);
    }
}

public sealed class CodexPlanModeTests
{
    [Fact]
    public async Task PlanAsksForPlanModeAndSendsTheOperatorsAnswers()
    {
        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var coordinator = new TaskCoordinator(fixture.Worktree, lease, new MemoryTaskStore(), new TaskRecord("Edit the fixture."));
        var deltas = new List<string>();
        string? asked = null, planned = null;
        var codex = new CodexAdapter(lease, CodexFixtureLaunch.Create(fixture, "plan") with { Plan = true }, (_, _) => Task.FromResult(false),
            deltas.Add, coordinator.ObserveTurnEnd)
        {
            PlanReady = plan => planned = plan,
            AskUser = parameters =>
            {
                asked = parameters.GetProperty("questions")[0].GetProperty("question").GetString();
                return Task.FromResult<IReadOnlyDictionary<string, string[]>?>(new Dictionary<string, string[]> { ["passwords"] = ["Skip"] });
            },
        };

        Assert.True(coordinator.Start(codex));
        await codex.Completion!.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal("Skip or mask?", asked);
        Assert.Equal(["answered Skip", "\n\n", "# Plan\n1. Test it"], deltas);
        Assert.Equal("# Plan\n1. Test it", planned);
        Assert.Equal(RunOutcome.Completed, coordinator.Task.Outcome);
    }
}

public sealed class CodexAsyncQuestionTests
{
    [Fact]
    public async Task AsyncQuestionsAreShownAndTheAnswerIsSteeredIntoTheTurn()
    {
        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var coordinator = new TaskCoordinator(fixture.Worktree, lease, new MemoryTaskStore(), new TaskRecord("Edit the fixture."));
        var deltas = new List<string>();
        var codex = new CodexAdapter(lease, CodexFixtureLaunch.Create(fixture, "plan-async") with { Plan = true }, (_, _) => Task.FromResult(false),
            value => { lock (deltas) deltas.Add(value); }, coordinator.ObserveTurnEnd)
        {
            AnswerLater = questions => Task.FromResult<string?>(questions[0].GetProperty("title").GetString() + " → Small"),
        };

        Assert.True(coordinator.Start(codex));
        await codex.Completion!.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(["Which scope?\n- Small\n- Large", "\n\n", "steered: Which scope? → Small"], deltas);
        Assert.Equal(RunOutcome.Completed, coordinator.Task.Outcome);
    }
}

public sealed class CodexLateAnswerTests
{
    [Fact]
    public async Task AnAnswerAfterTheTurnEndedIsHandedBackNotDropped()
    {
        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var coordinator = new TaskCoordinator(fixture.Worktree, lease, new MemoryTaskStore(), new TaskRecord("Edit the fixture."));
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var unsent = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var codex = new CodexAdapter(lease, CodexFixtureLaunch.Create(fixture, "plan-async-late") with { Plan = true }, (_, _) => Task.FromResult(false),
            _ => { }, coordinator.ObserveTurnEnd)
        {
            AnswerLater = _ => answer.Task,
            Unsteered = text => unsent.TrySetResult(text),
        };

        Assert.True(coordinator.Start(codex));
        await codex.Completion!.WaitAsync(TimeSpan.FromSeconds(15));
        answer.SetResult("Which scope?\n→ Small");

        Assert.Equal("Which scope?\n→ Small", await unsent.Task.WaitAsync(TimeSpan.FromSeconds(15)));
    }
}
