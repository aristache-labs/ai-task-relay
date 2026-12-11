using AiTaskRelay.Core;

namespace AiTaskRelay.Desktop;

internal static class DemoModelOptions
{
    // Fixture choices for fake adapters. These lists make no claims about provider entitlements.
    private static readonly IReadOnlyList<ModelOption> Codex =
    [
        new("gpt-6.1-sol", ["low", "medium", "high"]),
        new("gpt-6.1-terra", ["low", "medium"]),
    ];

    private static readonly IReadOnlyList<ModelOption> Claude =
    [
        new("claude-haiku-5-5", ["low", "medium", "high"]),
        new("claude-sonnet-5-5", ["low", "medium", "high", "xhigh"]),
    ];

    internal static IReadOnlyList<ModelOption> For(AgentKind kind) => kind == AgentKind.Claude ? Claude : Codex;
}
