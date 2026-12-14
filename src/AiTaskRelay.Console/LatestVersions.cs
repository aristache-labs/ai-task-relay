using System.Net.Http.Json;
using System.Text.Json;
using AiTaskRelay.Core;

namespace AiTaskRelay.Desktop;

/// <summary>
/// The newest official release of each agent CLI, read from its npm package's "latest" tag. Read at most once per
/// <see cref="CacheFor"/>; a failed or slow read gives null, and Setup then just does not offer an update.
/// </summary>
internal static class LatestVersions
{
    internal static readonly TimeSpan CacheFor = TimeSpan.FromHours(12);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly Dictionary<AgentKind, (DateTimeOffset At, string Version)> Cache = [];

    internal static string Package(AgentKind kind) => kind == AgentKind.Codex ? "@openai/codex" : "@anthropic-ai/claude-code";

    internal static async Task<string?> GetAsync(AgentKind kind)
    {
        lock (Cache)
            if (Cache.TryGetValue(kind, out var cached) && DateTimeOffset.UtcNow - cached.At < CacheFor)
                return cached.Version;
        try
        {
            var latest = await Http.GetFromJsonAsync<JsonElement>($"https://registry.npmjs.org/{Package(kind)}/latest");
            if (!latest.TryGetProperty("version", out var value) || value.GetString() is not { Length: > 0 } version || Parse(version) is null)
                return null;
            lock (Cache)
                Cache[kind] = (DateTimeOffset.UtcNow, version);
            return version;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>True only when both parse and the installed one is lower; anything unreadable is never called outdated.</summary>
    internal static bool IsOlder(string? installed, string? latest) =>
        Parse(installed) is { } have && Parse(latest) is { } newest && have < newest;

    /// <summary>"2.1.346", "codex-cli 0.177.1" or "1.2.3-beta" → its leading dotted number.</summary>
    internal static Version? Parse(string? text)
    {
        if (text is null)
            return null;
        var match = System.Text.RegularExpressions.Regex.Match(text, @"\d+(\.\d+){1,3}");
        return match.Success && Version.TryParse(match.Value, out var version) ? version : null;
    }
}
