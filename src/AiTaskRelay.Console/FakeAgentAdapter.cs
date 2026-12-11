using AiTaskRelay.Core;
using AiTaskRelay.Desktop;

namespace AiTaskRelay.Harness;

public sealed class FakeAgentAdapter(AgentKind kind, bool available = true, Action<AgentRun>? onStart = null)
    : IAgentAdapter
{
    private readonly List<AgentRun> _runs = [];
    public AgentKind Kind { get; } = kind;
    public IReadOnlyList<AgentRun> Runs => _runs;
    internal RequestedSettings? Requested { get; init; }

    public AgentStart Start(AgentRun run)
    {
        if (!available)
            return AgentStart.MissingCli;

        _runs.Add(run);
        onStart?.Invoke(run);
        return AgentStart.Started;
    }
}

public sealed class SimulatedWriterLease : IWriterLease
{
    private readonly object _gate = new();
    private Guid? _runId;

    public bool IsHeld
    {
        get { lock (_gate) return _runId.HasValue; }
    }

    public bool TryAcquire(Guid runId)
    {
        lock (_gate)
        {
            if (_runId.HasValue)
                return false;
            _runId = runId;
            return true;
        }
    }

    public void ConfirmExit(Guid runId)
    {
        lock (_gate)
        {
            if (_runId != runId)
                throw new InvalidOperationException("The simulated writer does not own the worktree.");
            _runId = null;
        }
    }

    public void ReleaseWithoutStarting(Guid runId) => ConfirmExit(runId);
}
