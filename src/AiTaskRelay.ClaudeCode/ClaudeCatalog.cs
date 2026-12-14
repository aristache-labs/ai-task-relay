using System.Text.Json;
using AiTaskRelay.Core;

namespace AiTaskRelay.ClaudeCode;

/// <summary>
/// Reads the model list Claude Code returns to the <c>initialize</c> control request, before any prompt. Rows are keyed by the resolved
/// model id, which is what the session's init frame reports, so the launch check compares like with like. The "default" alias marks the
/// provider default; it is not listed twice.
/// </summary>
public static partial class ClaudeCatalog
{
    // shortcut: Claude Code does not report fast-mode support per model; this is the docs' list (code.claude.com/docs/en/fast-mode, Dec 2026). Update it when the docs change.
    [System.Text.RegularExpressions.GeneratedRegex(@"^claude-(fable-5-2|opus-5-5|opus-5)(\[|-\d{8}|$)")]
    private static partial System.Text.RegularExpressions.Regex FastModels();

    public static IReadOnlyList<ModelOption> Parse(JsonElement initializeResponse)
    {
        if (!initializeResponse.TryGetProperty("models", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("The initialize response has no model list.");
        string? defaultModel = null;
        List<ModelOption> models = [];
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || (Text(row, "resolvedModel") ?? Text(row, "value")) is not { Length: > 0 } id)
                continue;
            if (Text(row, "value") == "default")
            {
                defaultModel ??= id;
                continue;
            }

            if (models.Any(model => model.Id == id))
                continue;
            models.Add(new(id, Efforts(row), Text(row, "displayName"), FastTier: FastModels().IsMatch(id) ? ModelOption.ClaudeFast : null));
        }

        return defaultModel is null ? models : models.Select(model => model.Id == defaultModel ? model with { IsDefault = true } : model).ToList();
    }

    /// <summary>Efforts the CLI listed; a model the CLI marks without effort control gets only the provider default, and no effort flag.</summary>
    private static IReadOnlyList<string> Efforts(JsonElement row)
    {
        var supports = row.TryGetProperty("supportsEffort", out var flag) && flag.ValueKind == JsonValueKind.True;
        if (!supports)
            return [ModelOption.NoEffortControl];
        return row.TryGetProperty("supportedEffortLevels", out var levels) && levels.ValueKind == JsonValueKind.Array
            ? levels.EnumerateArray().Where(level => level.ValueKind == JsonValueKind.String).Select(level => level.GetString()!)
                .Where(level => level.Length > 0).Distinct().ToList()
            : [];
    }

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
