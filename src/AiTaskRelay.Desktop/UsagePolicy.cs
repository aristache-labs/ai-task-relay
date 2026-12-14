using AiTaskRelay.Core;

namespace AiTaskRelay.Desktop;

/// <summary>The least a plan window must have left before Relay sends another turn to that agent, in percent.</summary>
internal sealed record UsageReserve(double FiveHour = 5, double Weekly = 3);

/// <summary>
/// Decides whether an agent is too low on plan usage to start another turn. Need = the larger of the operator's reserve and
/// 1.5× the median of this agent's recent turns (at most 10%), so a big context switches earlier than a small one. A window past its reset counts as fresh.
/// </summary>
internal static class UsagePolicy
{
    internal const double Margin = 1.5;
    internal const int RecentTurns = 5;
    /// <summary>The most one turn is ever assumed to need. The rise between turns also counts the account's use elsewhere
    /// (another Claude Code or Codex session), so a single reading can be far larger than the turn itself.</summary>
    internal const double MaxTurnCost = 10;

    /// <summary>1.5× the median recent turn, so one outlier does not decide, capped at <see cref="MaxTurnCost"/>.</summary>
    internal static double Estimate(IReadOnlyList<double> costs)
    {
        if (costs.Count == 0)
            return 0;
        var sorted = costs.Order().ToList();
        var median = sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
        return Math.Min(MaxTurnCost, Margin * median);
    }

    internal static string? Low(AgentKind kind, IEnumerable<UsageWindow> windows, Func<bool, IReadOnlyList<double>> recentCosts,
        UsageReserve reserve, DateTimeOffset now)
    {
        foreach (var window in windows.OrderByDescending(window => window.Weekly))
        {
            if (window.ResetsAt is { } reset && reset <= now)
                continue;
            var costs = recentCosts(window.Weekly);
            var kept = window.Weekly ? reserve.Weekly : reserve.FiveHour;
            var estimate = Estimate(costs);
            var left = 100 - window.UsedPercent;
            if (left <= Math.Max(kept, estimate))
                return $"{kind} {(window.Weekly ? "weekly" : "5-hour")} limit {left:0.#}% left, " +
                    (kept >= estimate ? $"at or below its {kept:0.#}% reserve" : $"a turn needs about {estimate:0.#}%") +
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
