using AiTaskRelay.Core;
using AiTaskRelay.Harness;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Desktop;

internal sealed class DemoSession : IDisposable
{
    internal const string Request = "Update the tracked fixture, keep the staged edit, and finish the fixture check.";
    private readonly FixtureScenario _fixture = new();
    private readonly WindowsWriterLease _writer;
    private readonly TaskCoordinator _relay;
    private readonly byte[] _initialIndex;
    private readonly string _sourceIndex;
    private readonly string _sourceHead;
    private string? _staged;
    private string? _unstaged;
    private string? _untracked;

    internal DemoSession()
    {
        _writer = new WindowsWriterLease(_fixture.Worktree.Path);
        try
        {
            _relay = new TaskCoordinator(_fixture.Worktree, _writer, new MemoryTaskStore(), new TaskRecord(Request));
            _sourceIndex = _fixture.Source.Run("rev-parse", "--path-format=absolute", "--git-path", "index").TrimEnd('\r', '\n');
            _initialIndex = File.ReadAllBytes(_sourceIndex);
            _sourceHead = _fixture.Source.Run("rev-parse", "HEAD");
            if (!_relay.Start(Adapter(AgentKind.Codex)))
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
    internal void Remember(string message) => _relay.UpdateContext(message, null, "Rerun the interrupted fixture check.");
    internal void EndTurn() => _relay.ObserveTurnEnd(Record.RunId!.Value, RunOutcome.Interrupted);
    internal void RequestShutdown() => _writer.Terminate(Record.RunId!.Value);
    internal bool ConfirmShutdown() => _writer.ObserveExit(Record.RunId!.Value) && _relay.ObserveWriterExit();
    internal HandoffPreview? Preview() => _relay.Preview(Receiver);
    internal void Cancel(Guid id) => _relay.Cancel(id);
    internal bool Confirm(HandoffPreview preview) => _relay.Confirm(preview.Id, Adapter(preview.Receiver));

    private FakeAgentAdapter Adapter(AgentKind kind) => new(kind, onStart: run =>
    {
        var tracked = Path.Combine(run.WorktreePath, "tracked.txt");
        var notes = Path.Combine(run.WorktreePath, "notes.txt");
        if (_staged is null)
        {
            _staged = "fixture baseline\nstaged demo edit\n";
            _unstaged = _staged + "unstaged demo edit\n";
            _untracked = "Untracked fixture notes.\n";
            File.WriteAllText(tracked, _staged);
            _fixture.Worktree.Run("add", "--", "tracked.txt");
            File.WriteAllText(tracked, _unstaged);
            File.WriteAllText(notes, _untracked);
            _relay.UpdateContext(null, "Keep staged, unstaged, and untracked work in the same worktree.", "Rerun the interrupted fixture check.");
        }
        else if (_fixture.Worktree.Run("show", ":tracked.txt") != _staged ||
            File.ReadAllText(tracked) != _unstaged || File.ReadAllText(notes) != _untracked ||
            _fixture.Source.Run("status", "--porcelain") != "" ||
            _fixture.Source.Run("rev-parse", "HEAD") != _sourceHead ||
            !File.ReadAllBytes(_sourceIndex).SequenceEqual(_initialIndex))
        {
            throw new InvalidOperationException("The demo could not verify the handoff files and original index.");
        }

        var fixtureDirectory = Path.GetDirectoryName(_fixture.Source.Path)!;
        _writer.Launch(run.Id, ContainmentFixture.Dotnet, ContainmentFixture.Arguments("parent", fixtureDirectory), fixtureDirectory);
        _relay.RecordCheck(run.Id, "Fixture check", CheckStatus.Running);
    });

    public void Dispose()
    {
        // Ensure the fixture has stopped using the directory before attempting cleanup.
        if (RecordOrNull() is { } run && _writer.IsHeld)
        {
            _writer.Terminate(run);
            for (var attempt = 0; attempt < 100 && !_writer.ObserveExit(run); attempt++)
                Thread.Sleep(20);
        }
        var held = _writer.IsHeld;
        _writer.Dispose();
        if (!held)
            _fixture.Dispose();
    }

    private Guid? RecordOrNull() => _relay?.Task.RunId;
}
