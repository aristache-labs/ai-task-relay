namespace AiTaskRelay.Core;

/// <summary>One plan usage window as the provider reported it: the short (5-hour) or weekly limit, percent used, and when it resets.</summary>
public sealed record UsageWindow(bool Weekly, double UsedPercent, DateTimeOffset? ResetsAt);
