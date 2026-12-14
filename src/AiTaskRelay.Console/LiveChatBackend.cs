using AiTaskRelay.Core;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Desktop;

/// <summary>An edit or command the agent asked to run. Shown to the operator; nothing runs until they approve.</summary>
/// <param name="Review">True for a change already made that the operator keeps or reverts; false for a request made before acting.</param>
/// <param name="Questions">Questions to answer instead of a yes/no; the answers go back through <see cref="Reply"/>.</param>
/// <param name="Plan">A plan to approve (markdown), shown instead of the raw request.</param>
internal sealed record ChatApproval(AgentKind Agent, string Action, string Detail, bool Review = false,
    IReadOnlyList<ChatQuestion>? Questions = null, string? Plan = null)
{
    public ChatReply Reply { get; } = new();
}

internal sealed record LiveChatContext(
    WindowsWriterLease Lease, Action<string> Delta, Action<Guid, RunOutcome> TurnEnded, Func<ChatApproval, Task<bool>> Approve, Action<string> Note,
    GitWorktree? Worktree = null, Action<string, string>? Activity = null,
    Func<ChatApproval, Task<bool>>? AskLater = null, Action<string>? Unsent = null, Action<string>? Plan = null);

/// <summary>One provider turn. ProviderSession is the id the next turn of the same provider resumes; ReportedModel comes only from this turn's connection.</summary>
internal sealed record LiveChatAgent(
    IAgentAdapter Adapter, Func<Task?> Completion, Func<Task<bool>> Interrupt, Func<string?> ProviderSession, Func<string?> ReportedModel,
    Func<string?>? Usage = null, Func<IReadOnlyList<UsageWindow>>? Limits = null);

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
/// <param name="Levels">The reasoning levels the picker shows. Null means the default: every level except max and ultra, which use limits faster.</param>
internal sealed record AgentPreference(string? PreferredModel, IReadOnlySet<string>? Levels = null, bool Enabled = true)
{
    /// <summary>Hidden until the operator turns them on, as the providers' own apps do.</summary>
    internal static readonly IReadOnlySet<string> OffByDefault = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "max", "ultra" };

    internal static AgentPreference Unrestricted => new(PreferredModel: null);

    internal bool Allows(string effort) => Levels?.Contains(effort) ?? !OffByDefault.Contains(effort);

    /// <summary>The models the picker offers: the provider's list, each limited to the shown levels. Models left with none are dropped.</summary>
    internal IReadOnlyList<ModelOption> Filter(IReadOnlyList<ModelOption> catalog) =>
        catalog.Select(model => model with { Efforts = model.Efforts.Where(Allows).ToList() }).Where(model => model.Efforts.Count > 0).ToList();

    /// <summary>
    /// The preferred model when the provider lists it, else the provider's default model, else the first one. Its effort is the
    /// provider's default effort when it is shown, else the lowest shown one.
    /// </summary>
    internal RequestedSettings? Initial(IReadOnlyList<ModelOption> catalog)
    {
        var offered = Filter(catalog);
        var model = offered.FirstOrDefault(option => option.Id == PreferredModel) ?? offered.FirstOrDefault(option => option.IsDefault) ?? offered.FirstOrDefault();
        if (model is null)
            return null;
        return new(model.Id, model.DefaultEffort is { } effort && model.Efforts.Contains(effort) ? effort : model.Efforts[0]);
    }

    /// <summary>A reasoning level's name as the providers' apps show it; the id itself is what Relay sends.</summary>
    internal static string Label(string effort) => effort.ToLowerInvariant() switch
    {
        "none" => "None", "minimal" => "Minimal", "low" => "Low", "medium" => "Medium", "high" => "High",
        "xhigh" => "Extra high", "max" => "Max", "ultra" => "Ultra", _ => effort,
    };
}
