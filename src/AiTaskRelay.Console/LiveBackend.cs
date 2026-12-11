using AiTaskRelay.Core;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Desktop;

internal sealed record LiveCheck(bool Ok, string Detail);
/// <summary>ReportedModel and ReportedEffort are evidence from this run's own connection only; null means the provider did not report it.</summary>
internal sealed record LiveFacts(string? Refusal, bool TurnStarted, bool ToolObserved, string? ReportedModel = null, string? ReportedEffort = null);
internal sealed record LiveContext(WindowsWriterLease Lease, Action<string> Delta, Action<Guid, RunOutcome> TurnEnded, Action<string> Note, Action<string?, string?> Reported);
internal sealed record LiveAgent(IAgentAdapter Adapter, Func<Task?> Completion, Func<Task<bool>> Interrupt, Func<LiveFacts> Facts, RequestedSettings Requested);

/// <summary>The provider side of the live handoff test. Checks and launches are separate so nothing runs before the operator confirms.</summary>
internal interface ILiveBackend
{
    /// <summary>Exactly what the first confirmation shows: who receives what, and the safeguards that apply.</summary>
    string StartDescription { get; }
    TimeSpan CodexTimeout { get; }
    TimeSpan ClaudeTimeout { get; }
    /// <summary>How long Windows gets to report a job empty on its own before the job is forced down.</summary>
    TimeSpan SettleTimeout { get; }
    /// <summary>What would be requested from this provider, shown on the confirmation card before it starts.</summary>
    RequestedSettings Requested(AgentKind kind);
    Task<LiveCheck> CheckAsync(AgentKind kind);
    LiveAgent CreateAgent(AgentKind kind, LiveContext context);
}

