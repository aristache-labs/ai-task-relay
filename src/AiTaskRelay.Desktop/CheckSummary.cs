using System.Text.RegularExpressions;

namespace AiTaskRelay.Desktop;

/// <summary>Reads what a check printed: how many tests ran (for the common runners) and, when it failed, the line that says why.</summary>
internal static partial class CheckSummary
{
    /// <summary>"532 tests" or "2 of 532 tests failed" from dotnet, pytest, jest or cargo output; null for anything else.</summary>
    internal static string? From(string output)
    {
        // shortcut: four runners, matched on their final summary line; anything else shows the exit detail only. Add a pattern per runner.
        var (total, failed) = (0, 0);
        foreach (Match match in Dotnet().Matches(output))
            (total, failed) = (total + Count(match, 4), failed + Count(match, 1));
        if (total == 0)
            foreach (Match match in Cargo().Matches(output))
                (total, failed) = (total + Count(match, 1) + Count(match, 2), failed + Count(match, 2));
        if (total == 0 && Jest().Match(output) is { Success: true } jest)
            (total, failed) = (Count(jest, 2), Count(jest, 1));
        if (total == 0 && Pytest().Match(output) is { Success: true } pytest)
        {
            failed = Number(pytest.Groups["s"].Value, Failed());
            total = failed + Number(pytest.Groups["s"].Value, Passed());
        }
        if (total == 0)
            return null;
        return failed > 0 ? $"{failed} of {total} tests failed" : $"{total} {(total == 1 ? "test" : "tests")}";
    }

    /// <summary>
    /// The line that most likely says why a check failed: the message under dotnet's "Error Message:", else the first error-looking
    /// line, else the last line printed.
    /// </summary>
    internal static string? Reason(string output)
    {
        var lines = output.Replace("\r\n", "\n").Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
        var message = lines.FindIndex(line => line == "Error Message:");
        var line = message >= 0 && message + 1 < lines.Count ? lines[message + 1] : lines.FirstOrDefault(line => Problem().IsMatch(line)) ?? lines.LastOrDefault();
        return line is null ? null : line.Length > 160 ? line[..160] + "…" : line;
    }

    /// <summary>The last <paramref name="count"/> lines of the output, for the card's expanded view.</summary>
    internal static string Tail(string output, int count)
    {
        var lines = output.Replace("\r\n", "\n").TrimEnd().Split('\n');
        return string.Join('\n', lines.Length <= count ? lines : lines[^count..]);
    }

    private static int Count(Match match, int group) => int.TryParse(match.Groups[group].Value, out var value) ? value : 0;

    private static int Number(string text, Regex pattern) => pattern.Match(text) is { Success: true } hit ? int.Parse(hit.Groups[1].Value) : 0;

    [GeneratedRegex(@"(?:Passed|Failed)!\s+-\s+Failed:\s+(\d+),\s+Passed:\s+(\d+),\s+Skipped:\s+(\d+),\s+Total:\s+(\d+)")]
    private static partial Regex Dotnet();

    [GeneratedRegex(@"test result: (?:ok|FAILED)\. (\d+) passed; (\d+) failed")]
    private static partial Regex Cargo();

    [GeneratedRegex(@"Tests:\s+(?:(\d+) failed, )?(?:\d+ skipped, )?(?:\d+ passed, )?(\d+) total")]
    private static partial Regex Jest();

    [GeneratedRegex(@"(?m)^=+ (?<s>.*\b(?:passed|failed)\b.*) in [\d.]+s")]
    private static partial Regex Pytest();

    [GeneratedRegex(@"(\d+) failed")]
    private static partial Regex Failed();

    [GeneratedRegex(@"(\d+) passed")]
    private static partial Regex Passed();

    // "FAILED" is matched in capitals only, so dotnet's "Failed!" summary line does not pass for a reason.
    [GeneratedRegex(@"\b(?i:error|exception|assert\w*|timed out)\b|\bFAILED\b")]
    private static partial Regex Problem();
}
