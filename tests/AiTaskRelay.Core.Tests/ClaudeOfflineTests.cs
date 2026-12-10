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

    // Simulated protocol behavior: the fake CLI models control_cancel_request; live CLI behavior is unverified.
    [Fact]
    public async Task MatchingCancellationInvalidatesTheApprovalAndALateDecisionSendsNothing()
    {
        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var relay = CreateCoordinator(fixture, lease);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deltas = new List<string>();
        var calls = 0;
        var adapter = new ClaudeCodeAdapter(lease, Launch("cancel"), (_, _) =>
        {
            if (Interlocked.Increment(ref calls) != 1)
                return Task.FromResult(true);
            requested.SetResult();
            return late.Task;
        }, deltas.Add, relay.ObserveTurnEnd, cancelled.SetResult);

        Assert.True(relay.Start(adapter));
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("cancelled", await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(15)));

        // Cancelling one approval neither ends the turn nor releases the writer.
        Assert.True(lease.IsHeld);
        Assert.NotEqual(TaskStage.Stopping, relay.Task.Stage);
        Assert.False(adapter.Completion!.IsCompleted);

        // The operator answers after the cancellation; the fake fails if any reply for "cancelled" is sent.
        late.SetResult(true);
        File.WriteAllText(Path.Combine(fixture.Worktree.Path, "decided.now"), "");
        await adapter.Completion.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(RunOutcome.Completed, relay.Task.Outcome);
        Assert.Equal(2, calls);
        Assert.Equal(new[] { "fixture streaming", "after cancel" }, deltas);
        await VerifyExit(relay, lease);
    }

    // Simulated protocol behavior. The operator's Allow is complete and the writer is held while a matching cancellation
    // arrives; the cancellation must win. A reply that has already started sending cannot be recalled, and is not claimed.
    [Fact]
    public async Task AllowCompletedWhileTheWriterIsHeldLosesToAMatchingCancellation()
    {
        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var relay = CreateCoordinator(fixture, lease);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allow = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var cancellations = 0;
        var adapter = new ClaudeCodeAdapter(lease, Launch("cancel-race"), (_, _) =>
        {
            if (Interlocked.Increment(ref calls) != 1)
                return Task.FromResult(true);
            requested.SetResult();
            return allow.Task;
        }, _ => { }, relay.ObserveTurnEnd, id =>
        {
            Interlocked.Increment(ref cancellations);
            cancelled.TrySetResult(id);
        });

        Assert.True(relay.Start(adapter));
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(15));

        await adapter.WriterGate.WaitAsync();
        var released = false;
        try
        {
            allow.SetResult(true);
            File.WriteAllText(Path.Combine(fixture.Worktree.Path, "arm.now"), "");
            // Condition wait, not a fixed sleep: the fixture has flushed the cancellation while the writer is still held.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!File.Exists(Path.Combine(fixture.Worktree.Path, "cancel.sent")))
                await Task.Delay(10, timeout.Token);
            adapter.WriterGate.Release();
            released = true;
        }
        finally
        {
            if (!released)
                adapter.WriterGate.Release();
        }

        Assert.Equal("raced", await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.True(lease.IsHeld);
        Assert.False(adapter.Completion!.IsCompleted);

        // A fresh approval on the same connection still works; the fake fails if any reply for "raced" came first.
        File.WriteAllText(Path.Combine(fixture.Worktree.Path, "decided.now"), "");
        await adapter.Completion.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(RunOutcome.Completed, relay.Task.Outcome);
        Assert.Equal((2, 1), (calls, cancellations));
        await VerifyExit(relay, lease);
    }

    [Fact]
    public async Task CancellationForAnUnrelatedRequestKeepsThePendingApproval()
    {
        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var relay = CreateCoordinator(fixture, lease);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var afterCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellations = 0;
        var adapter = new ClaudeCodeAdapter(lease, Launch("cancel-unrelated"), (_, _) =>
        {
            requested.SetResult();
            return decision.Task;
        }, delta =>
        {
            if (delta == "after unrelated cancel")
                afterCancel.SetResult();
        }, relay.ObserveTurnEnd, _ => cancellations++);

        Assert.True(relay.Start(adapter));
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(15));
        // Frames are handled in order, so this delta proves the unrelated cancellation was already processed.
        await afterCancel.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(0, cancellations);
        Assert.False(adapter.Completion!.IsCompleted);

        decision.SetResult(true);
        await adapter.Completion.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(RunOutcome.Completed, relay.Task.Outcome);
        await VerifyExit(relay, lease);
    }

    [Fact]
    public async Task StaleCancellationForAnAnsweredRequestDoesNotAffectTheNextApproval()
    {
        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var relay = CreateCoordinator(fixture, lease);
        var cancellations = 0;
        var calls = 0;
        var adapter = new ClaudeCodeAdapter(lease, Launch("cancel-stale"), (_, _) =>
        {
            calls++;
            return Task.FromResult(true);
        }, _ => { }, relay.ObserveTurnEnd, _ => cancellations++);

        Assert.True(relay.Start(adapter));
        await adapter.Completion!.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(RunOutcome.Completed, relay.Task.Outcome);
        Assert.Equal((2, 0), (calls, cancellations));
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
