using AiTaskRelay.Core;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Desktop;

/// <summary>An edit or command the agent asked to run. Shown to the operator; nothing runs until they approve.</summary>
/// <param name="Review">True for a change already made that the operator keeps or reverts; false for a request made before acting.</param>
internal sealed record ChatApproval(AgentKind Agent, string Action, string Detail, bool Review = false);

internal sealed record LiveChatContext(
    WindowsWriterLease Lease, Action<string> Delta, Action<Guid, RunOutcome> TurnEnded, Func<ChatApproval, Task<bool>> Approve, Action<string> Note,
    GitWorktree? Worktree = null);

/// <summary>One provider turn. ProviderSession is the id the next turn of the same provider resumes; ReportedModel comes only from this turn's connection.</summary>
internal sealed record LiveChatAgent(
    IAgentAdapter Adapter, Func<Task?> Completion, Func<Task<bool>> Interrupt, Func<string?> ProviderSession, Func<string?> ReportedModel);

/// <summary>The provider side of Live chat. Listing models may start a short read-only provider connection; turns start only from a Send or a confirmed handoff.</summary>
internal interface ILiveChatBackend
{
    TimeSpan SettleTimeout { get; }
    Task<IReadOnlyList<ModelOption>> ModelsAsync(AgentKind kind);
    LiveChatAgent CreateAgent(AgentKind kind, RequestedSettings settings, string? resumeSession, LiveChatContext context);
    /// <summary>The last status read for this provider, for Settings → Agents; null when the backend has none (fakes).</summary>
    AgentStatus? Status(AgentKind kind) => null;
}

/// <summary>Settings → Agents: the operator's preferred model and the highest effort the picker offers. Enabled=false hides the agent from Switch.</summary>
internal sealed record AgentPreference(string? PreferredModel, string MaxEffort, bool Enabled = true)
{
    /// <summary>Known effort names from lowest to highest; an effort not listed here is never filtered out.</summary>
    internal static readonly IReadOnlyList<string> EffortRank = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];
    internal static AgentPreference Unrestricted => new(null, "max");

    internal bool Allows(string effort)
    {
        var rank = Rank(effort);
        return rank < 0 || Rank(MaxEffort) < 0 || rank <= Rank(MaxEffort);
    }

    /// <summary>The models the picker offers: the provider's list, each limited to efforts at or below the maximum. Models left with none are dropped.</summary>
    internal IReadOnlyList<ModelOption> Filter(IReadOnlyList<ModelOption> catalog) =>
        catalog.Select(model => model with { Efforts = model.Efforts.Where(Allows).ToList() }).Where(model => model.Efforts.Count > 0).ToList();

    /// <summary>
    /// The preferred model when the provider lists it, else the provider's default model, else the first one. Its effort is the
    /// provider's default effort when that fits the cap, else the lowest allowed one.
    /// </summary>
    internal RequestedSettings? Initial(IReadOnlyList<ModelOption> catalog)
    {
        var offered = Filter(catalog);
        var model = offered.FirstOrDefault(option => option.Id == PreferredModel) ?? offered.FirstOrDefault(option => option.IsDefault) ?? offered.FirstOrDefault();
        if (model is null)
            return null;
        return new(model.Id, model.DefaultEffort is { } effort && model.Efforts.Contains(effort) ? effort : model.Efforts[0]);
    }

    private static int Rank(string effort) => EffortRank.ToList().IndexOf(effort.ToLowerInvariant());
}
