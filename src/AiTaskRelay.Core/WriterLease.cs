namespace AiTaskRelay.Core;

// One implementation instance coordinates one worktree, including across coordinator reopen.
public interface IWriterLease
{
    bool IsHeld { get; }
    bool TryAcquire(Guid runId);
    void ReleaseWithoutStarting(Guid runId);
}
