namespace AiTaskRelay.Core;

public enum AgentKind { Codex, Claude }

public enum AgentStart { Started, MissingCli, Blocked }

public sealed record AgentRun(Guid Id, string WorktreePath, string Input);

public interface IAgentAdapter
{
    AgentKind Kind { get; }
    /// <summary>The resolved executable this adapter will launch, recorded with each run.</summary>
    string? Executable => null;
    AgentStart Start(AgentRun run);
}
