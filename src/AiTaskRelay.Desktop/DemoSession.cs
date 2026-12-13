using AiTaskRelay.Core;
using AiTaskRelay.Harness;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Desktop;

internal sealed class DemoSession : IRelaySession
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
    private readonly object _selectionGate = new();
    private readonly Dictionary<AgentKind, RequestedSettings> _selections = [];
    private (HandoffPreview Preview, RequestedSettings Settings)? _pendingSelection;
    internal FakeAgentAdapter? ActiveAdapter { get; private set; }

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
            if (restored is null && !StartDemo())
                throw new InvalidOperationException("The initial demo run could not start.");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public TaskRecord Record => _relay.Task;
    internal AgentKind Receiver => Record.Agent == AgentKind.Codex ? AgentKind.Claude : AgentKind.Codex;
    public IReadOnlyList<string> Changes => _fixture.Worktree.Snapshot().Changes;
    public bool WriterHeld => _writer.IsHeld;
    public void AddMessage(TaskMessage message) => _relay.AppendMessage(message, includeAsCorrection: message.IsUser);
    internal void EndTurn() => _relay.ObserveTurnEnd(Record.RunId!.Value, RunOutcome.Interrupted);
    internal void RequestShutdown() => _writer.Terminate(Record.RunId!.Value);
    internal bool ConfirmShutdown()
    {
        if (_ownedRun is not { } run || !_writer.ObserveExit(run))
            return false;
        _ownedRun = null;
        return _relay.ObserveWriterExit();
    }
    internal RequestedSettings Selection(AgentKind kind)
    {
        lock (_selectionGate)
        {
            var first = DemoModelOptions.For(kind)[0];
            return _selections.TryGetValue(kind, out var settings) ? settings : new(first.Id, first.Efforts[0]);
        }
    }

    internal void Select(AgentKind kind, RequestedSettings settings)
    {
        if (!DemoModelOptions.For(kind).Any(model => model.Id == settings.Model && model.Efforts.Contains(settings.Effort)))
            throw new ArgumentException("Choose a supported Demo model and effort.", nameof(settings));

        lock (_selectionGate)
        {
            if (Selection(kind) == settings)
                return;
            _selections[kind] = settings;
            if (_pendingSelection is { } pending && pending.Preview.Receiver == kind)
                Cancel(pending.Preview.Id);
        }
    }

    public HandoffShare Share { get => _relay.Share; set => _relay.Share = value; }

    public HandoffPreview? Preview()
    {
        lock (_selectionGate)
        {
            var receiver = Receiver;
            var preview = _relay.Preview(receiver);
            _pendingSelection = preview is null ? null : (preview, Selection(receiver));
            return preview;
        }
    }

    public void Cancel(Guid id)
    {
        lock (_selectionGate)
        {
            _relay.Cancel(id);
            if (_pendingSelection?.Preview.Id == id)
                _pendingSelection = null;
        }
    }

    internal bool Confirm(HandoffPreview preview)
    {
        lock (_selectionGate)
        {
            if (_pendingSelection is not { } pending || pending.Preview != preview)
                return false;
            _pendingSelection = null;
            var adapter = Adapter(preview.Receiver, pending.Settings);
            if (!_relay.Confirm(preview.Id, adapter))
                return false;
            ActiveAdapter = adapter;
            return true;
        }
    }

    private bool StartDemo()
    {
        var adapter = Adapter(AgentKind.Codex, Selection(AgentKind.Codex));
        if (!_relay.Start(adapter))
            return false;
        ActiveAdapter = adapter;
        return true;
    }

    private FakeAgentAdapter Adapter(AgentKind kind, RequestedSettings settings) => new(kind, onStart: run =>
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
        var (executable, arguments) = ContainmentFixture.Launcher("parent", fixtureDirectory);
        _writer.Launch(run.Id, executable, arguments, fixtureDirectory);
        _relay.RecordCheck(run.Id, "Fixture check", CheckStatus.Running);
    }) { Requested = settings };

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
