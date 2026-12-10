namespace AiTaskRelay.Desktop;

public sealed record LaunchOptions(bool NoSave, bool Stress, string? HistoryDirectory, string? Error)
{
    private const string HistoryFlag = "--history-dir";

    public static LaunchOptions Parse(IReadOnlyList<string> args)
    {
        var stress = args.Contains("--stress");
        var noSave = stress || args.Contains("--no-save");
        var at = args.ToList().IndexOf(HistoryFlag);
        if (at < 0)
            return new(noSave, stress, null, null);

        // The flag never falls back to the default history, so every bad value is a startup error.
        var value = at + 1 < args.Count ? args[at + 1] : null;
        if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal))
            return Fail($"{HistoryFlag} needs a folder path, for example {HistoryFlag} C:\\Temp\\relay-history.");
        try
        {
            var full = Path.GetFullPath(value);
            return File.Exists(full)
                ? Fail($"{HistoryFlag} points at a file, not a folder: {full}")
                : new(noSave, stress, full, null);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Fail($"{HistoryFlag} is not a valid path: {error.Message}");
        }

        LaunchOptions Fail(string message) => new(noSave, stress, null, message);
    }
}
