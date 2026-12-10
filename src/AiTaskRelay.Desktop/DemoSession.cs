using AiTaskRelay.Core;
using AiTaskRelay.Harness;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Desktop;

internal sealed class DemoSession : IDisposable
{
    internal const string Request = "Update the tracked fixture, keep the staged edit, and finish the fixture check.";
    private readonly FixtureScenario _fixture;
    private readonly WindowsWriterLease _writer;
    private readonly TaskCoordinator _relay;
    private readonly byte[] _initialIndex;
    private readonly string _sourceIndex;
    private readonly string _sourceHead;
    private readonly bool _keepFixture;
    private bool _seedChanges;
    private Guid? _ownedRun;

    internal DemoSession(ITaskStore store, TaskRecord? restored)
    {
        _keepFixture = store is DemoHistory;
        _seedChanges = restored is null;
        _fixture = restored is null ? new FixtureScenario() :
            FixtureScenario.Reopen(restored.FixtureDirectory ?? throw new IOException("Saved history has no fixture location."));
        _writer = new WindowsWriterLease(_fixture.Worktree.Path);
        try
        {
            var initial = new TaskRecord(Request)
            {
                FixtureDirectory = _fixture.DirectoryPath,
                Messages =
                [
                    new("You", Request, true),
                    new("Codex · simulated", "I opened the linked task worktree. I’ll prepare the staged, unstaged, and untracked edits and start the fixture check."),
                ],
            };
            if (restored is null && store is DemoHistory { IsDeleted: true } history)
                history.StartAfterDeletion(initial);
            _relay = new TaskCoordinator(_fixture.Worktree, _writer, store, initial);
            _sourceIndex = _fixture.Source.Run("rev-parse", "--path-format=absolute", "--git-path", "index").TrimEnd('\r', '\n');
            _initialIndex = File.ReadAllBytes(_sourceIndex);
            _sourceHead = _fixture.Source.Run("rev-parse", "HEAD");
            if (restored is null && !_relay.Start(Adapter(AgentKind.Codex)))
                throw new InvalidOperationException("The initial demo run could not start.");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal TaskRecord Record => _relay.Task;
    internal AgentKind Receiver => Record.Agent == AgentKind.Codex ? AgentKind.Claude : AgentKind.Codex;
    internal IReadOnlyList<string> Changes => _fixture.Worktree.Snapshot().Changes;
    internal bool WriterHeld => _writer.IsHeld;
    internal void AddMessage(TaskMessage message) => _relay.AppendMessage(message, includeAsCorrection: message.IsUser);
    internal void EndTurn() => _relay.ObserveTurnEnd(Record.RunId!.Value, RunOutcome.Interrupted);
    internal void RequestShutdown() => _writer.Terminate(Record.RunId!.Value);
    internal bool ConfirmShutdown()
    {
        if (_ownedRun is not { } run || !_writer.ObserveExit(run))
            return false;
        _ownedRun = null;
        return _relay.ObserveWriterExit();
    }
    internal HandoffPreview? Preview() => _relay.Preview(Receiver);
    internal void Cancel(Guid id) => _relay.Cancel(id);
    internal bool Confirm(HandoffPreview preview) => _relay.Confirm(preview.Id, Adapter(preview.Receiver));

    private FakeAgentAdapter Adapter(AgentKind kind) => new(kind, onStart: run =>
    {
        var tracked = Path.Combine(run.WorktreePath, "tracked.txt");
        var notes = Path.Combine(run.WorktreePath, "notes.txt");
        if (_seedChanges)
        {
            const string staged = "fixture baseline\nstaged demo edit\n";
            File.WriteAllText(tracked, staged);
            _fixture.Worktree.Run("add", "--", "tracked.txt");
            File.WriteAllText(tracked, staged + "unstaged demo edit\n");
            File.WriteAllText(notes, "Untracked fixture notes.\n");
            _relay.UpdateContext(null, "Keep staged, unstaged, and untracked work in the same worktree.", "Rerun the interrupted fixture check.");
            _seedChanges = false;
        }
        else if (_fixture.Source.Run("status", "--porcelain") != "" ||
            _fixture.Source.Run("rev-parse", "HEAD") != _sourceHead ||
            !File.ReadAllBytes(_sourceIndex).SequenceEqual(_initialIndex))
        {
            throw new InvalidOperationException("The demo could not verify the handoff files and original index.");
        }

        var fixtureDirectory = _fixture.DirectoryPath;
        // PID markers belong to the previous run and live outside the Git worktree.
        foreach (var role in new[] { "parent", "child", "grandchild" })
            File.Delete(Path.Combine(fixtureDirectory, role + ".pid"));
        _ownedRun = run.Id;
        _writer.Launch(run.Id, ContainmentFixture.Dotnet, ContainmentFixture.Arguments("parent", fixtureDirectory), fixtureDirectory);
        _relay.RecordCheck(run.Id, "Fixture check", CheckStatus.Running);
    });

    public void Dispose()
    {
        // Ensure the fixture has stopped using the directory before attempting cleanup.
        var held = true;
        try
        {
            if (_ownedRun is { } run && _writer.IsHeld)
            {
                _writer.Terminate(run);
                for (var attempt = 0; attempt < 100 && !_writer.ObserveExit(run); attempt++)
                    Thread.Sleep(20);
            }
            held = _writer.IsHeld;
        }
        finally { _writer.Dispose(); }
        if (!held && !_keepFixture)
            _fixture.Dispose();
    }
}
