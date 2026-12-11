using System.Text.Json;
using AiTaskRelay.Core;

namespace AiTaskRelay.Codex;

/// <summary>Reads App Server <c>model/list</c>: every page, without hidden rows. The same parser serves the picker and pre-launch validation.</summary>
public static class CodexCatalog
{
    internal const int MaximumPages = 20;

    /// <summary>One page: its visible models and the cursor for the next page, if any. Malformed rows are skipped, never guessed.</summary>
    public static (IReadOnlyList<ModelOption> Models, string? NextCursor) ParsePage(JsonElement page)
    {
        if (!page.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("The model list response has no data array.");
        List<ModelOption> models = [];
        foreach (var row in data.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || Text(row, "model") is not { Length: > 0 } id ||
                (row.TryGetProperty("hidden", out var hidden) && hidden.ValueKind == JsonValueKind.True))
                continue;
            var efforts = row.TryGetProperty("supportedReasoningEfforts", out var listed) && listed.ValueKind == JsonValueKind.Array
                ? listed.EnumerateArray().Select(option => option.ValueKind == JsonValueKind.Object ? Text(option, "reasoningEffort") : null)
                    .OfType<string>().Where(effort => effort.Length > 0).Distinct().ToList()
                : [];
            if (efforts.Count == 0)
                continue;
            models.Add(new(id, efforts, Text(row, "displayName"), Text(row, "defaultReasoningEffort"),
                row.TryGetProperty("isDefault", out var isDefault) && isDefault.ValueKind == JsonValueKind.True));
        }

        return (models, page.TryGetProperty("nextCursor", out var cursor) && cursor.ValueKind == JsonValueKind.String ? cursor.GetString() : null);
    }

    /// <summary>Follows <c>nextCursor</c> until the last page. <paramref name="request"/> sends one <c>model/list</c> with the given cursor.</summary>
    public static async Task<IReadOnlyList<ModelOption>> ListAsync(Func<string?, Task<JsonElement>> request)
    {
        List<ModelOption> all = [];
        string? cursor = null;
        for (var page = 0; page < MaximumPages; page++)
        {
            var (models, next) = ParsePage(await request(cursor));
            all.AddRange(models.Where(model => all.All(seen => seen.Id != model.Id)));
            if (next is null)
                return all;
            if (next == cursor)
                throw new InvalidOperationException("The model list repeated its cursor.");
            cursor = next;
        }

        throw new InvalidOperationException($"The model list did not end within {MaximumPages} pages.");
    }

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
