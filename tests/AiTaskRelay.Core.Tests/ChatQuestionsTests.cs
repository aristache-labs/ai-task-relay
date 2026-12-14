using System.Text.Json;
using AiTaskRelay.Desktop;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class ChatQuestionsTests
{
    [Fact]
    public void ReadsClaudeQuestionsAndAddsAnswersKeyedByQuestionText()
    {
        var input = JsonSerializer.Deserialize<JsonElement>("""
            {"questions":[{"question":"How should passwords be handled?","header":"Passwords","multiSelect":true,
              "options":[{"label":"Skip","description":"Send nothing"},{"label":"Mask","description":"Length only"}]}]}
            """);

        var question = Assert.Single(ChatQuestions.FromClaude(input));
        Assert.Equal(("How should passwords be handled?", "Passwords", true), (question.Id, question.Header, question.MultiSelect));
        Assert.Equal(["Skip", "Mask"], question.Options.Select(o => o.Label));

        var answered = ChatQuestions.WithClaudeAnswers(input, new Dictionary<string, string[]> { [question.Id] = ["Skip", "Mask"] });
        Assert.Equal("Skip, Mask", answered.GetProperty("answers").GetProperty("How should passwords be handled?").GetString());
        Assert.Equal(1, answered.GetProperty("questions").GetArrayLength());
    }

    [Fact]
    public void ReadsCodexQuestionsByIdAndClaudePlans()
    {
        var parameters = JsonSerializer.Deserialize<JsonElement>("""{"questions":[{"id":"q1","header":"H","question":"Which?","options":null}]}""");

        var question = Assert.Single(ChatQuestions.FromCodex(parameters));
        Assert.Equal(("q1", "Which?"), (question.Id, question.Question));
        Assert.Empty(question.Options);
        Assert.Equal("# Plan", ChatQuestions.ClaudePlan(JsonSerializer.Deserialize<JsonElement>("""{"plan":"# Plan"}""")));
        Assert.Null(ChatQuestions.ClaudePlan(JsonSerializer.Deserialize<JsonElement>("{}")));
    }

    [Fact]
    public void CodexOffersReadOnlyAndARealPlanMode()
    {
        Assert.Contains(PermissionMode.ReadOnly, PermissionModes.For(AgentKind.Codex));
        Assert.DoesNotContain(PermissionMode.ReadOnly, PermissionModes.For(AgentKind.Claude));
        Assert.Equal(("Read only", "Plan"), (PermissionModes.Label(AgentKind.Codex, PermissionMode.ReadOnly), PermissionModes.Label(AgentKind.Codex, PermissionMode.Plan)));
        Assert.Equal(PermissionModes.Codex(PermissionMode.ReadOnly), PermissionModes.Codex(PermissionMode.Plan));
    }
}
