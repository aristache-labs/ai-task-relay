using AiTaskRelay.ClaudeCode;
using AiTaskRelay.Harness;
using AiTaskRelay.Platform.Windows;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class ClaudeOfflineTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectAroundApprovalPreservesChangesUntilWriterExits(bool approveBeforeEof)
    {
        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var relay = CreateCoordinator(fixture, lease);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scenario = approveBeforeEof ? "disconnect-after-approval" : "disconnect-pending";
        var adapter = new ClaudeCodeAdapter(lease, Launch(scenario), (_, _) =>
        {
            requested.SetResult();
            return decision.Task;
        }, _ => { }, relay.ObserveTurnEnd);
        var receiver = new FakeAgentAdapter(AgentKind.Codex);
        var root = fixture.Worktree.Path;
        var file = Path.Combine(root, "tracked.txt");

        Assert.True(relay.Start(adapter));
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(15));
        if (approveBeforeEof)
            decision.SetResult(true);
        else
            File.WriteAllText(Path.Combine(root, "disconnect.now"), "");
        await adapter.Completion!.WaitAsync(TimeSpan.FromSeconds(15));
        if (!approveBeforeEof)
        {
            Assert.False(decision.Task.IsCompleted);
            decision.SetResult(true);
        }
        Assert.False(await adapter.InterruptAsync());
        Assert.Equal(RunOutcome.Interrupted, relay.Task.Outcome);
        Assert.Equal(TaskStage.Stopping, relay.Task.Stage);

        var run = relay.Task.RunId!.Value;
        Assert.False(lease.ObserveExit(run));
        Assert.False(relay.ObserveWriterExit());
        Assert.Null(relay.Preview(receiver.Kind));
        Assert.False(relay.Start(receiver));
        Assert.Empty(receiver.Runs);

        File.WriteAllText(Path.Combine(root, "child.write"), "");
        // The child signals only after its write finished and the file closed, so reading cannot race it.
        var wrote = Path.Combine(root, "child.wrote");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!File.Exists(wrote))
            await Task.Delay(25, timeout.Token);
        File.Delete(wrote);

        // The edit landed while the child (and the job) was still alive.
        using var child = System.Diagnostics.Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(root, "child.pid"))));
        Assert.False(child.HasExited);
        Assert.False(lease.ObserveExit(run));
        var preserved = File.ReadAllText(file);
        Assert.Contains("uncommitted Claude fixture edit", preserved);
        Assert.Contains("child still writing", preserved);
        Assert.Null(relay.Preview(receiver.Kind));
        Assert.False(relay.Start(receiver));
        Assert.Empty(receiver.Runs);

        lease.Terminate(run);
        await VerifyExit(relay, lease);
        var preview = Assert.IsType<HandoffPreview>(relay.Preview(receiver.Kind));
        Assert.True(relay.Confirm(preview.Id, receiver));
        Assert.Equal(preview.Text, Assert.Single(receiver.Runs).Input);
        Assert.Equal(preserved, File.ReadAllText(file));
        Assert.Empty(fixture.Source.Run("status", "--porcelain"));
        lease.ReleaseWithoutStarting(relay.Task.RunId!.Value);
    }

    [Fact]
    public async Task EofWhileApprovalAwaitsWriterSuppressesReply()
    {
        using var send = new SemaphoreSlim(0, 1);
        var read = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = 0;
        var reply = ClaudeCodeAdapter.WriteUnlessReadReady(send, read.Task, () =>
        {
            writes++;
            return Task.CompletedTask;
        });

        Assert.False(reply.IsCompleted);
        read.SetResult(null);
        send.Release();

        Assert.False(await reply.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, writes);
        Assert.Equal(1, send.CurrentCount);
    }

    [Fact]
    public async Task StreamsAndWaitsForApprovalThenInterruptsWithoutReleasingWriter()
    {
        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var relay = CreateCoordinator(fixture, lease);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var approved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new List<string>();
        var adapter = new ClaudeCodeAdapter(lease, Launch("interactive"), (tool, _) =>
        {
            if (tool == "Edit")
                return Task.FromResult(false);
            Assert.Equal("Bash", tool);
            requested.SetResult();
            return decision.Task;
        }, delta =>
        {
            stream.Add(delta);
            if (delta == "fixture approved")
                approved.SetResult();
        }, relay.ObserveTurnEnd);

        Assert.True(relay.Start(adapter));
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.False(approved.Task.IsCompleted);
        Assert.Equal("fixture streaming", Assert.Single(stream));
        decision.SetResult(true);
        await approved.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(await adapter.InterruptAsync());
        Assert.False(await adapter.InterruptAsync());
        await adapter.Completion!.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(RunOutcome.Interrupted, relay.Task.Outcome);
        await VerifyExit(relay, lease);
    }

    [Theory]
    [InlineData("success", RunOutcome.Completed)]
    [InlineData("disconnect", RunOutcome.TransientFailure)]
    [InlineData("rate-limit", RunOutcome.TransientFailure)]
    [InlineData("overloaded", RunOutcome.TransientFailure)]
    [InlineData("quota", RunOutcome.ConfirmedQuota)]
    public async Task MapsDocumentedOfflineEvents(string scenario, RunOutcome expected)
    {
        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var relay = CreateCoordinator(fixture, lease);
        var adapter = new ClaudeCodeAdapter(lease, Launch(scenario), (_, _) => Task.FromResult(false), _ => { }, relay.ObserveTurnEnd);

        Assert.True(relay.Start(adapter));
        await adapter.Completion!.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(expected, relay.Task.Outcome);
        await VerifyExit(relay, lease);
    }

    private static TaskCoordinator CreateCoordinator(FixtureScenario fixture, WindowsWriterLease lease) =>
        new(fixture.Worktree, lease, new MemoryTaskStore(), new TaskRecord("Continue the fixture."));

    private static ClaudeCodeLaunch Launch(string scenario)
    {
        string[] arguments = [typeof(ContainmentFixture).Assembly.Location, "claude-fake", scenario];
        return new(ContainmentFixture.Dotnet, arguments, "fixture-model", "low",
            TestPermits.Permit(AgentKind.Claude, "fixture-model", arguments: arguments));
    }

    private static async Task VerifyExit(TaskCoordinator relay, WindowsWriterLease lease)
    {
        Assert.Equal(TaskStage.Stopping, relay.Task.Stage);
        Assert.False(relay.ObserveWriterExit());
        Assert.Null(relay.Preview(AgentKind.Codex));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!lease.ObserveExit(relay.Task.RunId!.Value))
            await Task.Delay(25, timeout.Token);
        Assert.True(relay.ObserveWriterExit());
    }
}
