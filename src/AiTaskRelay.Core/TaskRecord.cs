using System.Collections.Immutable;

namespace AiTaskRelay.Core;

public enum TaskStage
{
    Ready, Running, WaitingForApproval, Stopping, ReadyForHandoff, Completed, Failed, Interrupted,
}

public enum RunOutcome
{
    Completed, Interrupted, ConfirmedQuota, TransientFailure, MissingCli, ProviderFailure, Blocked,
}

public enum CheckStatus
{
    Running, Passed, Failed, Unverified,
}

public sealed record TaskCheck(string Name, CheckStatus Status);
public sealed record TaskMessage(string Author, string Text, bool IsUser = false)
{
    public bool HasOrderedParts { get; init; }
    /// <summary>The model that wrote an agent reply, as its name is shown in the transcript header; null when unknown.</summary>
    public string? Model { get; init; }
    /// <summary>When the message joined the record (UTC); null for messages saved before this was recorded.</summary>
    public DateTime? At { get; init; }

    public TaskMessage Stamped() => At is null ? this with { At = DateTime.UtcNow } : this;
}

public sealed record TaskRecord(string Request)
{
    public TaskStage Stage { get; init; }
    public AgentKind? Agent { get; init; }
    public Guid? RunId { get; init; }
    public string? Executable { get; init; }
    public RunOutcome? Outcome { get; init; }
    public ImmutableArray<string> Corrections { get; init; } = [];
    public ImmutableArray<string> Decisions { get; init; } = [];
    public string RemainingWork { get; init; } = "";
    public ImmutableArray<TaskCheck> Checks { get; init; } = [];
    public ImmutableArray<TaskMessage> Messages { get; init; } = [];
    public string? FixtureDirectory { get; init; }
    /// <summary>Each agent's provider session id (Codex thread, Claude session), so a saved chat can resume it.</summary>
    public ImmutableDictionary<AgentKind, string> ProviderSessions { get; init; } = ImmutableDictionary<AgentKind, string>.Empty;
    /// <summary>The chat's latest plan (.md), so the Plan panel comes back when the chat is reopened.</summary>
    public string? PlanFile { get; init; }

    internal TaskRecord InterruptChecks() => this with
    {
        Checks = [.. Checks.Select(check => check.Status == CheckStatus.Running
            ? check with { Status = CheckStatus.Unverified }
            : check)],
    };
}
