using System.Text;
using System.Text.Json;

namespace AiTaskRelay.ClaudeCode;

/// <summary>
/// One finished Claude tool call for the transcript: the title line (as <see cref="ClaudeCodeAdapter.Step"/>), then what it
/// read, ran or changed. Edits are unified-diff hunks ("@@ -a,b +c,d @@" then +/-/space lines) so the window can number them.
/// </summary>
internal static class ClaudeToolStep
{
    internal const int MaxLines = 400;

    internal static string Describe(JsonElement use, JsonElement? result, JsonElement? toolUseResult)
    {
        var body = Body(use, result, toolUseResult);
        return body.Length == 0 ? ClaudeCodeAdapter.Step(use) : ClaudeCodeAdapter.Step(use) + "\n" + Cap(body);
    }

    private static string Body(JsonElement use, JsonElement? result, JsonElement? toolUseResult)
    {
        var input = use.TryGetProperty("input", out var value) && value.ValueKind == JsonValueKind.Object ? value : default;
        var output = result is { } r ? ResultText(r) : "";
        var failed = result is { } failure && failure.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True;
        switch (Text(use, "name"))
        {
            case "Edit" or "MultiEdit" or "Write" when !failed:
                if (toolUseResult is { ValueKind: JsonValueKind.Object } structured && Patch(structured) is { Length: > 0 } patch)
                    return patch;
                return Fallback(use, input);
            case "Bash" when Text(input, "command") is { } command:
                return output.Length == 0 ? "$ " + command : $"$ {command}\n{output}";
            default:
                return output;
        }
    }

    private static string Patch(JsonElement structured)
    {
        if (!structured.TryGetProperty("structuredPatch", out var hunks) || hunks.ValueKind != JsonValueKind.Array)
            return "";
        var text = new StringBuilder();
        foreach (var hunk in hunks.EnumerateArray())
        {
            text.Append($"@@ -{Number(hunk, "oldStart")},{Number(hunk, "oldLines")} +{Number(hunk, "newStart")},{Number(hunk, "newLines")} @@\n");
            if (hunk.TryGetProperty("lines", out var lines) && lines.ValueKind == JsonValueKind.Array)
                foreach (var line in lines.EnumerateArray())
                    text.Append(line.GetString()).Append('\n');
        }
        return text.ToString().TrimEnd('\n');
    }

    // No structured patch (older CLI or an interrupted turn): show the requested change without line numbers.
    private static string Fallback(JsonElement use, JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object)
            return "";
        if (Text(use, "name") == "Write")
            return Text(input, "content") is { } content ? $"@@ -0,0 +1,{Lines(content).Length} @@\n" + Signed('+', content) : "";
        var edits = input.TryGetProperty("edits", out var many) && many.ValueKind == JsonValueKind.Array ? many.EnumerateArray().ToArray() : [input];
        return string.Join("\n", edits.Select(edit => Signed('-', Text(edit, "old_string") ?? "") + "\n" + Signed('+', Text(edit, "new_string") ?? "")));
    }

    private static string Signed(char sign, string text) => string.Join("\n", Lines(text).Select(line => sign + line));
    private static string[] Lines(string text) => text.TrimEnd('\n').Split('\n');

    private static string ResultText(JsonElement result)
    {
        if (!result.TryGetProperty("content", out var content))
            return "";
        if (content.ValueKind == JsonValueKind.String)
            return content.GetString()!.TrimEnd();
        return content.ValueKind != JsonValueKind.Array ? "" : string.Join("\n", content.EnumerateArray()
            .Select(part => Text(part, "type") == "text" ? Text(part, "text") : Text(part, "type") is { } kind ? $"[{kind}]" : null)
            .OfType<string>()).TrimEnd();
    }

    private static string Cap(string body)
    {
        var lines = body.Replace("\r\n", "\n").Split('\n');
        return lines.Length <= MaxLines ? string.Join("\n", lines)
            : string.Join("\n", lines.Take(MaxLines)) + $"\n… {lines.Length - MaxLines} more lines";
    }

    private static long Number(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt64() : 0;

    private static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
