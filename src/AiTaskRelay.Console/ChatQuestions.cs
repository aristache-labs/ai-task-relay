using System.Text.Json;
using System.Text.Json.Nodes;
using AiTaskRelay.Core;

namespace AiTaskRelay.Desktop;

internal sealed record ChatOption(string Label, string Description);

/// <summary>One question an agent asks while planning. Id is what the answer is keyed by when it goes back to the agent.</summary>
internal sealed record ChatQuestion(string Id, string Header, string Question, IReadOnlyList<ChatOption> Options, bool MultiSelect = false);

/// <summary>The operator's answers to a question card, written by the window before it approves. Keyed by <see cref="ChatQuestion.Id"/>.</summary>
internal sealed class ChatReply
{
    public IReadOnlyDictionary<string, string[]> Answers { get; set; } = new Dictionary<string, string[]>();

    /// <summary>For an approved plan: the mode to continue in.</summary>
    public PermissionMode? NextMode { get; set; }
}

/// <summary>Reads Claude's AskUserQuestion / ExitPlanMode input and Codex's request_user_input params, and builds the replies they expect.</summary>
internal static class ChatQuestions
{
    public const string ClaudeAsk = "AskUserQuestion";
    public const string ClaudeExitPlan = "ExitPlanMode";

    /// <summary>Claude keys answers by the question text; a multi-select answer is the labels joined by ", ".</summary>
    public static IReadOnlyList<ChatQuestion> FromClaude(JsonElement input) =>
        input.TryGetProperty("questions", out var list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Select(q => new ChatQuestion(Text(q, "question"), Text(q, "header"), Text(q, "question"), Options(q),
                q.TryGetProperty("multiSelect", out var multi) && multi.ValueKind == JsonValueKind.True))]
            : [];

    public static IReadOnlyList<ChatQuestion> FromCodex(JsonElement parameters) =>
        parameters.TryGetProperty("questions", out var list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Select(q => new ChatQuestion(Text(q, "id"), Text(q, "header"), Text(q, "question"), Options(q)))]
            : [];

    /// <summary>request_user_input_async questions: a title and plain option labels.</summary>
    public static IReadOnlyList<ChatQuestion> FromCodexAsync(JsonElement questions) =>
        questions.ValueKind == JsonValueKind.Array
            // Ids are positions: two questions may share a title.
            ? [.. questions.EnumerateArray().Select((q, index) => new ChatQuestion($"q{index}", "", Text(q, "title"),
                q.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Array
                    ? [.. options.EnumerateArray().Where(o => o.ValueKind == JsonValueKind.String).Select(o => new ChatOption(o.GetString()!, ""))]
                    : []))]
            : [];

    /// <summary>The answers as the message Codex gets: each question followed by the chosen answers.</summary>
    public static string AsText(IReadOnlyList<ChatQuestion> questions, IReadOnlyDictionary<string, string[]> answers) =>
        string.Join("\n\n", questions.Where(q => answers.ContainsKey(q.Id)).Select(q => $"{q.Question}\n→ {string.Join(", ", answers[q.Id])}"));

    public static string? ClaudePlan(JsonElement input) => input.TryGetProperty("plan", out var plan) && plan.ValueKind == JsonValueKind.String ? plan.GetString() : null;

    /// <summary>The AskUserQuestion input with the operator's answers added, as Claude Code expects it back.</summary>
    public static JsonElement WithClaudeAnswers(JsonElement input, IReadOnlyDictionary<string, string[]> answers)
    {
        if (JsonNode.Parse(input.GetRawText()) is not JsonObject updated)
            return input;
        var map = new JsonObject();
        foreach (var (question, chosen) in answers)
            map[question] = string.Join(", ", chosen);
        updated["answers"] = map;
        return JsonSerializer.Deserialize<JsonElement>(updated.ToJsonString());
    }

    private static List<ChatOption> Options(JsonElement question) =>
        question.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Array
            ? [.. options.EnumerateArray().Select(o => new ChatOption(Text(o, "label"), Text(o, "description")))]
            : [];

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
}
