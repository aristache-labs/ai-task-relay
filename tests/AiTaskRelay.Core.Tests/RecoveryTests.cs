using System.Security.Cryptography;
using AiTaskRelay.Core;
using AiTaskRelay.Harness;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class RecoveryTests
{
    [Fact]
    public void EncryptedReopenMarksInterruptedChecksAndWaitsForWriterExit()
    {
        using var fixture = new FixtureScenario();
        var protector = new TestKeyProtector();
        Directory.CreateDirectory(Path.GetDirectoryName(fixture.HistoryPath)!);
        var store = new EncryptedTaskStore(fixture.HistoryPath, protector);
        var writer = new SimulatedWriterLease();
        var initial = new TaskRecord("private fixture request");
        var before = new TaskCoordinator(fixture.Worktree, writer, store, initial);
        var first = new FakeAgentAdapter(AgentKind.Codex);
        Assert.True(before.Start(first));
        var run = Assert.Single(first.Runs);
        before.RecordCheck(run.Id, "observed pass", CheckStatus.Running);
        before.RecordCheck(run.Id, "observed pass", CheckStatus.Passed);
        before.RecordCheck(run.Id, "interrupted check", CheckStatus.Running);
        Assert.DoesNotContain(initial.Request, File.ReadAllText(fixture.HistoryPath));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(fixture.HistoryPath)!));

        var reopenedStore = new EncryptedTaskStore(fixture.HistoryPath, protector);
        var reopened = new TaskCoordinator(fixture.Worktree, writer, reopenedStore, new TaskRecord("unused"));
        Assert.Equal(initial.Request, reopened.Task.Request);
        Assert.Equal(TaskStage.Interrupted, reopened.Task.Stage);
        Assert.Equal(RunOutcome.Interrupted, reopened.Task.Outcome);
        Assert.Equal(CheckStatus.Passed, reopened.Task.Checks[0].Status);
        Assert.Equal(CheckStatus.Unverified, reopened.Task.Checks[1].Status);
        Assert.Null(reopened.Preview(AgentKind.Claude));
        writer.ConfirmExit(run.Id);
        Assert.NotNull(reopened.Preview(AgentKind.Claude));
        Assert.Equal(TaskStage.Interrupted, reopenedStore.Load()!.Stage);
    }

    [Fact]
    public void CheckpointFailurePreventsLaunchAndPreservesLastGoodCheckpoint()
    {
        using var fixture = new FixtureScenario();
        var protector = new TestKeyProtector();
        var directory = Directory.CreateDirectory(Path.GetDirectoryName(fixture.HistoryPath)!).FullName;
        var store = new EncryptedTaskStore(fixture.HistoryPath, protector);
        var initial = new TaskRecord("initial checkpoint");
        var writer = new SimulatedWriterLease();
        var relay = new TaskCoordinator(fixture.Worktree, writer, store, initial);
        var agent = new FakeAgentAdapter(AgentKind.Codex);
        var saved = File.ReadAllBytes(fixture.HistoryPath);
        protector.FailNextProtect = true;

        Assert.Throws<IOException>(() => relay.Start(agent));
        Assert.Equal(TaskStage.Ready, relay.Task.Stage);
        Assert.False(writer.IsHeld);
        Assert.Empty(agent.Runs);
        Assert.Equal(saved, File.ReadAllBytes(fixture.HistoryPath));
        Assert.Single(Directory.GetFiles(directory));
        Assert.True(relay.Start(agent));
        Assert.Single(agent.Runs);
    }

    [Fact]
    public void FailedFileReplacementRemovesTemporaryCheckpoint()
    {
        using var fixture = new FixtureScenario();
        Directory.CreateDirectory(fixture.HistoryPath);
        var store = new EncryptedTaskStore(fixture.HistoryPath, new TestKeyProtector());

        var error = Record.Exception(() => store.Save(new TaskRecord("checkpoint")));

        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(fixture.HistoryPath)!));
    }

    [Fact]
    public void NoSaveCreatesNoRelayHistoryAndDoesNotReopen()
    {
        using var fixture = new FixtureScenario();
        var writer = new SimulatedWriterLease();
        var relay = new TaskCoordinator(fixture.Worktree, writer, new MemoryTaskStore(), new TaskRecord("temporary request"));
        Assert.True(relay.Start(new FakeAgentAdapter(AgentKind.Codex)));
        var reopened = new TaskCoordinator(fixture.Worktree, writer, new MemoryTaskStore(), new TaskRecord("new task"));

        Assert.Equal("new task", reopened.Task.Request);
        Assert.Equal(TaskStage.Ready, reopened.Task.Stage);
        Assert.False(Directory.Exists(Path.GetDirectoryName(fixture.HistoryPath)));
    }

    private sealed class TestKeyProtector : IKeyProtector
    {
        private readonly byte[] _wrappingKey = RandomNumberGenerator.GetBytes(32);
        public bool FailNextProtect { get; set; }

        public byte[] Protect(byte[] key)
        {
            if (FailNextProtect)
            {
                FailNextProtect = false;
                throw new IOException("Simulated checkpoint key protection failure.");
            }

            var wrapped = new byte[28 + key.Length];
            RandomNumberGenerator.Fill(wrapped.AsSpan(0, 12));
            using var cipher = new AesGcm(_wrappingKey, 16);
            cipher.Encrypt(wrapped.AsSpan(0, 12), key, wrapped.AsSpan(28), wrapped.AsSpan(12, 16));
            return wrapped;
        }

        public byte[] Unprotect(byte[] protectedKey)
        {
            var key = new byte[protectedKey.Length - 28];
            using var cipher = new AesGcm(_wrappingKey, 16);
            cipher.Decrypt(protectedKey.AsSpan(0, 12), protectedKey.AsSpan(28), protectedKey.AsSpan(12, 16), key);
            return key;
        }
    }
}
