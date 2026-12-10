namespace AiTaskRelay.Core;

public enum AgentKind { Codex, Claude }

public enum AgentStart { Started, MissingCli }

public sealed record AgentRun(Guid Id, string WorktreePath, string Input);

public interface IAgentAdapter
{
    AgentKind Kind { get; }
    AgentStart Start(AgentRun run);
}
