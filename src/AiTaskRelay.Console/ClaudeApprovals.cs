using System.Text.Json;

namespace AiTaskRelay.Desktop;

/// <summary>Turns a Claude tool request into a title and a readable body for the approval card, instead of the raw JSON input.</summary>
internal static class ClaudeApprovals
{
    private const int Lines = 14;
    private const int Limit = 1200;

    public static (string Action, string Detail) Describe(string tool, JsonElement input, string? worktree)
    {
        if (input.ValueKind != JsonValueKind.Object)
            return (tool, "");
        string? Get(string name) => input.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var path = Get("file_path") ?? Get("notebook_path") ?? Get("path");
        var shown = path is null ? null : Relative(path, worktree);
        return tool switch
        {
            "Bash" or "PowerShell" => (Get("description") is { Length: > 0 } what ? $"Run a command · {what}" : "Run a command", Clip(Get("command") ?? "")),
            "Write" => ($"Write {shown}", Clip(Get("content") ?? "")),
            "Edit" => ($"Edit {shown}", Clip(Diff(Get("old_string"), Get("new_string")))),
            "MultiEdit" when input.TryGetProperty("edits", out var edits) && edits.ValueKind == JsonValueKind.Array =>
                ($"Edit {shown} ({edits.GetArrayLength()} changes)", Clip(string.Join("\n⋯\n", edits.EnumerateArray().Select(edit =>
                    Diff(edit.TryGetProperty("old_string", out var o) ? o.GetString() : null, edit.TryGetProperty("new_string", out var n) ? n.GetString() : null))))),
            "NotebookEdit" => ($"Edit notebook {shown}", Clip(Get("new_source") ?? "")),
            "Read" => ($"Read {shown}", ""),
            "Glob" or "Grep" => ($"Search files · {Get("pattern")}", shown ?? ""),
            "WebFetch" => ("Open a web page", Get("url") ?? ""),
            "WebSearch" => ("Search the web", Get("query") ?? ""),
            _ => (tool, Clip(JsonSerializer.Serialize(input, new JsonSerializerOptions { WriteIndented = true }))),
        };
    }

    private static string Relative(string path, string? worktree) =>
        worktree is not null && Path.IsPathFullyQualified(path) && Path.GetRelativePath(worktree, path) is var relative &&
        !relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathFullyQualified(relative) ? relative : path;

    private static string Diff(string? before, string? after) =>
        string.Join('\n', (before ?? "").Split('\n').Select(line => "- " + line).Concat((after ?? "").Split('\n').Select(line => "+ " + line)));

    private static string Clip(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var kept = string.Join('\n', lines.Take(Lines));
        if (kept.Length > Limit)
            kept = kept[..Limit];
        return kept.Length < text.Length ? kept + $"\n… ({lines.Length} lines in total)" : kept;
    }
}
