using System.Security.Cryptography;
using AiTaskRelay.Core;
using AiTaskRelay.Harness;
using AiTaskRelay.Platform.Windows;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class RecoveryTests
{
    [Fact]
    public async Task ReopenedEncryptedTaskWaitsForTheExistingWindowsWriter()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var fixture = new FixtureScenario();
        Directory.CreateDirectory(Path.GetDirectoryName(fixture.HistoryPath)!);
        using var outgoing = new WindowsWriterLease(fixture.Worktree.Path);
        var run = Guid.NewGuid();
        Assert.True(outgoing.TryAcquire(run));
        outgoing.Launch(run, ContainmentFixture.Dotnet, ContainmentFixture.Arguments("parent", fixture.DirectoryPath), fixture.DirectoryPath);
        var store = new EncryptedTaskStore(fixture.HistoryPath, new CurrentUserKeyProtector(), keepRecovery: true);
        store.Save(new TaskRecord("Keep the demo changes")
        {
            Agent = AgentKind.Codex,
            RunId = run,
            Stage = TaskStage.Running,
            Checks = [new("Fixture check", CheckStatus.Running)],
        });

        using var reopenedWriter = new WindowsWriterLease(fixture.Worktree.Path);
        var reopened = new TaskCoordinator(fixture.Worktree, reopenedWriter, store, new TaskRecord("unused"));
        var receiver = new FakeAgentAdapter(AgentKind.Claude);
        Assert.Equal(TaskStage.Interrupted, reopened.Task.Stage);
        Assert.Equal(CheckStatus.Unverified, Assert.Single(reopened.Task.Checks).Status);
        Assert.True(reopenedWriter.IsHeld);
        Assert.Null(reopened.Preview(receiver.Kind));
        Assert.False(reopened.Start(receiver));
        Assert.Empty(receiver.Runs);

        outgoing.Terminate(run);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!outgoing.ObserveExit(run))
            await Task.Delay(25, timeout.Token);
        var preview = Assert.IsType<HandoffPreview>(reopened.Preview(receiver.Kind));
        Assert.Empty(receiver.Runs);
        Assert.True(reopened.Confirm(preview.Id, receiver));
        Assert.Equal(preview.Text, Assert.Single(receiver.Runs).Input);
        reopenedWriter.ReleaseWithoutStarting(reopened.Task.RunId!.Value);
    }

    [Fact]
    public void DpapiRecoveryRejectsPartialWritesAndDeletionShadowsRecoveryCopies()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var fixture = new FixtureScenario();
        var path = fixture.HistoryPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var store = new EncryptedTaskStore(path, new CurrentUserKeyProtector(), keepRecovery: true);
        var lastValid = new TaskRecord("private fixture request")
        {
            Messages = [new("You", "First private message", true)],
            FixtureDirectory = fixture.DirectoryPath,
            Stage = TaskStage.Running,
            Checks = [new("Fixture check", CheckStatus.Running)],
        };
        store.Save(lastValid);
        var interruptedDraft = lastValid with { Messages = lastValid.Messages.Add(new("You", "Second private message", true)) };
        store.Save(interruptedDraft);
        Assert.All(new[] { path, path + ".previous" }, file =>
        {
            Assert.DoesNotContain("private", File.ReadAllText(file));
            Assert.DoesNotContain(fixture.DirectoryPath, File.ReadAllText(file));
        });

        var partial = path + ".partial.tmp";
        File.WriteAllText(partial, "{\"Nonce\":");
        Assert.Equal(2, store.Load()!.Messages.Length);
        File.WriteAllText(path, "{\"Nonce\":");

        var reopenedStore = new EncryptedTaskStore(path, new CurrentUserKeyProtector(), keepRecovery: true);
        var reopened = new TaskCoordinator(fixture.Worktree, new SimulatedWriterLease(), reopenedStore, new TaskRecord("unused"));
        Assert.Equal("First private message", Assert.Single(reopened.Task.Messages).Text);
        Assert.Equal(TaskStage.Interrupted, reopened.Task.Stage);
        Assert.Equal(CheckStatus.Unverified, Assert.Single(reopened.Task.Checks).Status);
        var previous = File.ReadAllBytes(path + ".previous");
        reopenedStore.Delete();
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".previous"));
        Assert.False(File.Exists(partial));
        Assert.True(File.Exists(Path.Combine(fixture.Worktree.Path, "tracked.txt")));

        // A recovery copy left behind by an interrupted deletion must stay invisible.
        File.WriteAllBytes(path + ".previous", previous);
        Assert.Null(reopenedStore.Load());
        Assert.Throws<InvalidOperationException>(() => reopenedStore.Save(lastValid));
        reopenedStore.StartAfterDeletion(new TaskRecord("Explicit new task"));
        Assert.Equal("Explicit new task", reopenedStore.Load()!.Request);
        Assert.False(File.Exists(path + ".previous"));
    }

    [Fact]
    public void InterruptedDeleteHidesLockedRecoveryCopyAndRejectsLateSave()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var fixture = new FixtureScenario();
        var path = fixture.HistoryPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var store = new EncryptedTaskStore(path, new CurrentUserKeyProtector(), keepRecovery: true);
        var old = new TaskRecord("old conversation");
        store.Save(old);
        store.Save(old with { RemainingWork = "later checkpoint" });
        var temporary = path + ".stale.tmp";
        File.WriteAllBytes(temporary, File.ReadAllBytes(path));
        using (var locked = new FileStream(path + ".previous", FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Throws<IOException>(store.Delete);
            Assert.True(store.IsDeleted);
            Assert.True(File.Exists(path + ".previous"));
            Assert.True(File.Exists(temporary));
            Assert.Null(store.Load());
            Assert.Throws<InvalidOperationException>(() => store.Save(old));
        }

        var reopened = new EncryptedTaskStore(path, new CurrentUserKeyProtector(), keepRecovery: true);
        Assert.Null(reopened.Load());
        reopened.Delete();
        Assert.False(File.Exists(path + ".previous"));
        Assert.False(File.Exists(temporary));
        Assert.Null(reopened.Load());
    }

    [Fact]
    public void FailedDpapiCheckpointRecoveryDoesNotReplaceFilesOrStartFresh()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var fixture = new FixtureScenario();
        var path = fixture.HistoryPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "corrupt current");
        File.WriteAllText(path + ".previous", "corrupt backup");
        var store = new EncryptedTaskStore(path, new CurrentUserKeyProtector(), keepRecovery: true);

        Assert.Throws<System.Text.Json.JsonException>(() =>
            new TaskCoordinator(fixture.Worktree, new SimulatedWriterLease(), store, new TaskRecord("do not start this")));
        Assert.Equal("corrupt current", File.ReadAllText(path));
        Assert.Equal("corrupt backup", File.ReadAllText(path + ".previous"));
    }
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
