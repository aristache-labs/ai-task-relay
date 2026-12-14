namespace AiTaskRelay.ClaudeCode;

public static class ClaudeLaunchArguments
{
    private static readonly string[] Forbidden = ["--fallback-model", "--bare"];

    /// <summary>Never adds --fallback-model (silent substitution) or --bare (silently switches billing).</summary>
    public static IReadOnlyList<string> Build(string model, string effort, string? resumeSessionId = null)
    {
        List<string> arguments =
        [
            "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
            "--include-partial-messages", "--model", model, "--effort", effort,
        ];
        if (resumeSessionId is not null)
        {
            if (resumeSessionId.Length == 0 || resumeSessionId.StartsWith('-'))
                throw new ArgumentException("A resume session id is required.", nameof(resumeSessionId));
            arguments.AddRange(["--resume", resumeSessionId]);
        }

        return arguments;
    }

    /// <summary>
    /// The opt-in diagnostic turn: no built-in tools, no customizations (--safe-mode keeps managed policy), no MCP, no slash commands,
    /// nothing saved, and any permission prompt is denied instead of asked. No model or effort is forced.
    /// </summary>
    public static IReadOnlyList<string> BuildDiagnostic() =>
    [
        "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--include-partial-messages",
        "--safe-mode", "--tools", "", "--disable-slash-commands", "--strict-mcp-config", "--no-session-persistence",
        "--permission-prompts", "none",
    ];

    /// <summary>
    /// A Live chat turn: the chosen model, the effort unless the model has no effort control, manual permission mode with every prompt
    /// sent to Relay, and the provider session to resume, if any. No customization or MCP flags are added.
    /// </summary>
    public static IReadOnlyList<string> BuildChat(string model, string effort, string? resumeSessionId, Core.PermissionMode mode = Core.PermissionMode.Ask, bool fast = false)
    {
        List<string> arguments =
        [
            "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--include-partial-messages",
            // No user, project or local settings: their allow rules and hooks would answer prompts before Relay sees them.
            "--model", model, "--permission-mode", Core.PermissionModes.ClaudeFlag(mode), "--permission-prompts", "host", "--permission-prompt-tool", "stdio", "--setting-sources", "",
        ];
        if (effort != Core.ModelOption.NoEffortControl)
            arguments.AddRange(["--effort", effort]);
        if (fast)
            arguments.AddRange(["--settings", Core.LaunchGate.ClaudeFastSettings]);
        if (resumeSessionId is not null)
        {
            if (resumeSessionId.Length == 0 || resumeSessionId.StartsWith('-'))
                throw new ArgumentException("A resume session id is required.", nameof(resumeSessionId));
            arguments.AddRange(["--resume", resumeSessionId]);
        }

        return arguments;
    }

    public static bool HasForbidden(IEnumerable<string> arguments) => arguments.Any(argument =>
        Forbidden.Any(flag => argument == flag || argument.StartsWith(flag + "=", StringComparison.Ordinal)));
}
