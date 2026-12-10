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

    public static bool HasForbidden(IEnumerable<string> arguments) => arguments.Any(argument =>
        Forbidden.Any(flag => argument == flag || argument.StartsWith(flag + "=", StringComparison.Ordinal)));
}
