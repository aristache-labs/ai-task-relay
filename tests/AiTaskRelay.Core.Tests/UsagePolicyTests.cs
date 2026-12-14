using System.Text.Json;
using AiTaskRelay.ClaudeCode;
using AiTaskRelay.Codex;
using AiTaskRelay.Core;
using AiTaskRelay.Desktop;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class UsagePolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
    private static IReadOnlyList<double> None(bool weekly) => [];

    [Theory]
    [InlineData(94, false, false)]
    [InlineData(95, false, true)]
    [InlineData(96, false, true)]
    [InlineData(96, true, false)]
    [InlineData(98, true, true)]
    public void ReserveAppliesPerWindow(double used, bool weekly, bool low) =>
        Assert.Equal(low, UsagePolicy.Low(AgentKind.Codex, [new(weekly, used, Now.AddHours(1))], None, new(), Now) is not null);

    [Fact]
    public void BigRecentTurnsRaiseTheThreshold()
    {
        UsageWindow[] windows = [new(false, 94, null)];
        Assert.Null(UsagePolicy.Low(AgentKind.Claude, windows, None, new(), Now));
        var reason = UsagePolicy.Low(AgentKind.Claude, windows, _ => [4, 6], new(), Now);
        Assert.Equal("Claude 5-hour limit 6% left, a turn needs about 7.5%", reason);
        Assert.Equal("Codex 5-hour limit 58% left, at or below its 95% reserve",
            UsagePolicy.Low(AgentKind.Codex, [new(false, 42, null)], _ => [], new(95, 3), Now));
    }

    [Fact]
    public void AWindowPastItsResetCountsAsFresh() =>
        Assert.Null(UsagePolicy.Low(AgentKind.Codex, [new(true, 100, Now.AddMinutes(-1))], None, new(), Now));

    [Fact]
    public void CostsIgnoreAResetInBetween()
    {
        var reset = Now.AddHours(2);
        var costs = UsagePolicy.Costs([new(false, 40, reset), new(true, 10, reset)],
            [new(false, 44, reset), new(true, 5, reset.AddDays(7))]).ToList();
        Assert.Equal([(false, 4.0)], costs);
    }

    [Fact]
    public void CodexWindowsReadUsedPercentAndLength()
    {
        using var json = JsonDocument.Parse("""{"rateLimits":{"primary":{"usedPercent":24,"windowDurationMins":300,"resetsAt":1800000000},"secondary":{"usedPercent":61,"windowDurationMins":10080}}}""");
        var windows = CodexRoute.Windows(json.RootElement);
        Assert.Equal([new(false, 24, DateTimeOffset.FromUnixTimeSeconds(1800000000)), new(true, 61, null)], windows);
    }

    [Theory]
    [InlineData("""{"status":"rejected","rateLimitType":"five_hour"}""", false, 100.0)]
    [InlineData("""{"status":"allowed_warning","rateLimitType":"seven_day","utilization":0.92}""", true, 92.0)]
    public void ClaudeWindowsReadRejectionsAndUtilization(string info, bool weekly, double used)
    {
        using var json = JsonDocument.Parse(info);
        var window = ClaudeCodeAdapter.Window(json.RootElement)!;
        Assert.Equal(weekly, window.Weekly);
        Assert.Equal(used, window.UsedPercent, 3);
    }

    [Fact]
    public void ClaudeWindowWithoutUtilizationIsUnknown()
    {
        using var json = JsonDocument.Parse("""{"status":"allowed","rateLimitType":"five_hour"}""");
        Assert.Null(ClaudeCodeAdapter.Window(json.RootElement));
    }

    [Fact]
    public void ClaudeUnifiedWindowsGiveBothLimitsOnEveryTurn()
    {
        // As Claude Code 2.1.345 sends it on an ordinary allowed turn.
        using var json = JsonDocument.Parse("""{"status":"allowed","resetsAt":1797011400,"rateLimitType":"five_hour","unifiedWindows":{"five_hour":{"utilization":0.19,"resetsAt":1797011400,"status":"allowed"},"seven_day":{"utilization":0.39,"resetsAt":1797404400,"status":"allowed"}}}""");
        var windows = ClaudeCodeAdapter.Windows(json.RootElement).OrderBy(window => window.Weekly).ToList();
        Assert.Equal(2, windows.Count);
        Assert.Equal(19, windows[0].UsedPercent, 3);
        Assert.True(windows[1].Weekly);
        Assert.Equal(39, windows[1].UsedPercent, 3);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1797404400), windows[1].ResetsAt);
    }

    [Fact]
    public void ClaudeOnPaidExtraUsageCountsAsALimitReached()
    {
        using var json = JsonDocument.Parse("""{"status":"allowed","rateLimitType":"overage","isUsingOverage":true,"unifiedWindows":{"five_hour":{"utilization":0.98,"resetsAt":1797011400,"status":"allowed"},"seven_day":{"utilization":0.40,"resetsAt":1797404400,"status":"allowed"}}}""");
        var windows = ClaudeCodeAdapter.Windows(json.RootElement).OrderBy(window => window.Weekly).ToList();
        Assert.Equal(100, windows[0].UsedPercent);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1797011400), windows[0].ResetsAt);
        Assert.Equal(40, windows[1].UsedPercent, 3);
        Assert.NotNull(UsagePolicy.Low(AgentKind.Claude, windows, _ => [], new(), Now));
    }

    [Fact]
    public void ClaudeNotOnExtraUsageIsUnchanged()
    {
        using var json = JsonDocument.Parse("""{"status":"allowed","rateLimitType":"five_hour","isUsingOverage":false,"unifiedWindows":{"five_hour":{"utilization":0.5,"status":"allowed"}}}""");
        Assert.Equal(50, Assert.Single(ClaudeCodeAdapter.Windows(json.RootElement)).UsedPercent, 3);
    }

    [Fact]
    public void UseElsewhereOnTheAccountDoesNotInflateTheEstimate()
    {
        // 21% used, and the rise since the last turn was 66% because another session used the same account.
        Assert.Null(UsagePolicy.Low(AgentKind.Claude, [new(false, 21, null)], _ => [66], new(), Now));
        Assert.Equal(10, UsagePolicy.Estimate([66]));
        Assert.Equal(3, UsagePolicy.Estimate([1, 2, 60]));
    }

    [Fact]
    public void OldSettingsWithOneReserveStillLoad()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("relay-settings-").FullName, "settings.json");
        File.WriteAllText(path, """{"View":0,"ShowTurnStats":false,"Share":[true],"Agents":{},"AutoSwitch":true,"FiveHourReserve":70,"WeeklyReserve":4}""");
        var settings = ChatSettings.Load(path)!;
        Assert.Null(settings.Reserves);
        Assert.Equal(70, settings.FiveHourReserve);

        (settings with { Reserves = new() { [AgentKind.Claude] = new(60, 2) } }).Save(path);
        Assert.Equal(new UsageReserve(60, 2), ChatSettings.Load(path)!.Reserves![AgentKind.Claude]);
    }
}
