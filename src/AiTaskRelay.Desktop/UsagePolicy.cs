using AiTaskRelay.Core;

namespace AiTaskRelay.Desktop;

/// <summary>The least a plan window must have left before Relay sends another turn to that agent, in percent.</summary>
internal sealed record UsageReserve(double FiveHour = 5, double Weekly = 3);

/// <summary>
/// Decides whether an agent is too low on plan usage to start another turn. Need = the larger of the operator's reserve and
/// 1.5× what this agent's recent turns used, so a big context switches earlier than a small one. A window past its reset counts as fresh.
/// </summary>
internal static class UsagePolicy
{
    internal const double Margin = 1.5;
    internal const int RecentTurns = 5;

    internal static string? Low(AgentKind kind, IEnumerable<UsageWindow> windows, Func<bool, IReadOnlyList<double>> recentCosts,
        UsageReserve reserve, DateTimeOffset now)
    {
        foreach (var window in windows.OrderByDescending(window => window.Weekly))
        {
            if (window.ResetsAt is { } reset && reset <= now)
                continue;
            var costs = recentCosts(window.Weekly);
            var need = Math.Max(window.Weekly ? reserve.Weekly : reserve.FiveHour, costs.Count > 0 ? Margin * costs.Average() : 0);
            var left = 100 - window.UsedPercent;
            if (left < need)
                return $"{kind} {(window.Weekly ? "weekly" : "5-hour")} limit {left:0.#}% left, a turn needs about {need:0.#}%" +
                    (window.ResetsAt is { } at ? $" (resets {at.ToLocalTime():ddd HH:mm})" : "");
        }
        return null;
    }

    /// <summary>What one turn used per window: the rise in percent within the same reset period. A reset in between tells nothing.</summary>
    internal static IEnumerable<(bool Weekly, double Cost)> Costs(IEnumerable<UsageWindow> before, IEnumerable<UsageWindow> after) =>
        from now in after
        join then in before on now.Weekly equals then.Weekly
        where now.ResetsAt == then.ResetsAt && now.UsedPercent >= then.UsedPercent
        select (now.Weekly, now.UsedPercent - then.UsedPercent);
}
