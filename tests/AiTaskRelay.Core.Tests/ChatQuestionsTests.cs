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
    public void CodexOffersReadOnlyAndKeepsPlanOutOfItsPermissions()
    {
        Assert.Contains(PermissionMode.ReadOnly, PermissionModes.For(AgentKind.Codex));
        Assert.DoesNotContain(PermissionMode.Plan, PermissionModes.For(AgentKind.Codex));
        Assert.DoesNotContain(PermissionMode.ReadOnly, PermissionModes.For(AgentKind.Claude));
        Assert.Equal("Read only", PermissionModes.Label(AgentKind.Codex, PermissionMode.ReadOnly));
    }
}

public sealed class CodexAsyncQuestionTextTests
{
    [Fact]
    public void ReadsAsyncQuestionsAndWritesTheReply()
    {
        var questions = JsonSerializer.Deserialize<JsonElement>("""[{"title":"Which scope?","options":["Small","Large"]},{"title":"Why?"}]""");

        var parsed = ChatQuestions.FromCodexAsync(questions);

        Assert.Equal(["Small", "Large"], parsed[0].Options.Select(o => o.Label));
        Assert.Empty(parsed[1].Options);
        Assert.Equal("Which scope?\n→ Large\n\nWhy?\n→ Testing", ChatQuestions.AsText(parsed,
            new Dictionary<string, string[]> { ["q0"] = ["Large"], ["q1"] = ["Testing"] }));
    }
}

public sealed class MarkdownTableBlockTests
{
    [Fact]
    public void TablesBecomeTheirOwnBlockWithCells()
    {
        var blocks = AiTaskRelay.Desktop.MarkdownText.Blocks("Intro\n| Check | Result |\n|---|---|\n| Attach | **Passed** |\n| Ask | Sent |\nAfter");

        Assert.Equal([false, true, false], blocks.Select(b => b.IsTable));
        Assert.Equal(["Intro", "After"], blocks.Where(b => b.IsProse).Select(b => b.Text));
        Assert.Equal([["Check", "Result"], ["Attach", "Passed"], ["Ask", "Sent"]], blocks[1].Rows!.Select(r => r.ToArray()));
    }

    [Fact]
    public void PipesInsideCodeFencesStayCode() =>
        Assert.True(Assert.Single(AiTaskRelay.Desktop.MarkdownText.Blocks("```\n| a | b |\n|---|---|\n```")).IsCode);
}

public sealed class AsyncQuestionSessionTests
{
    private static ChatApproval Question(AgentKind kind) =>
        new(kind, "Answer questions", "", Questions: [new("q0", "", "Which scope?", [new("Small", ""), new("Large", "")])]);

    [Fact]
    public async Task AnOpenQuestionNeitherBlocksAnApprovalNorDisappearsWhenTheTurnEnds()
    {
        var (session, backend, fixture) = await LiveChatSessionTests.OpenAsync();
        using (fixture)
        using (session)
        {
            backend.AskedLater = Question;
            backend.AskApproval = true;
            Assert.True(session.Send("Plan it"));
            await LiveChatSessionTests.Until(() => session.Snapshot.Approval is { Questions: null });

            // The blocking edit approval is shown, not auto-declined because a question is open.
            session.DecideFromOperator(true);
            await LiveChatSessionTests.Until(() => backend.Agents[0].Approved == true);
            var asked = session.Snapshot.Approval;
            Assert.NotNull(asked?.Questions);

            backend.Agents[0].Finish();
            await LiveChatSessionTests.Until(() => !session.Snapshot.Busy);
            Assert.Same(asked, session.Snapshot.Approval); // still open after the turn

            (backend.AskedLater, backend.AskApproval) = (null, false); // the fake would ask again in the next turn
            asked!.Reply.Answers = new Dictionary<string, string[]> { ["q0"] = ["Large"] };
            session.DecideFromOperator(true);
            await LiveChatSessionTests.Until(() => backend.Agents.Count == 2 && backend.Agents[1].Run is not null);
            Assert.Equal("Which scope?\n→ Large", backend.Agents[1].Run!.Input);
            Assert.Null(session.Snapshot.Approval);
            backend.Agents[1].Finish();
        }
        backend.Cleanup();
    }

    [Fact]
    public void QuestionsWithTheSameTitleGetDistinctIds()
    {
        var questions = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>("""[{"title":"Why?"},{"title":"Why?"}]""");

        var parsed = ChatQuestions.FromCodexAsync(questions);

        Assert.Equal(["q0", "q1"], parsed.Select(q => q.Id));
        Assert.Equal("Why?\n→ A\n\nWhy?\n→ B", ChatQuestions.AsText(parsed, new Dictionary<string, string[]> { ["q0"] = ["A"], ["q1"] = ["B"] }));
    }
}

public sealed class PlanSwitchAndFileTests
{
    [Theory]
    [InlineData("## Codex Plan Mode smoke test\n\nBody", "codex-plan-mode-smoke-test")]
    [InlineData("Plan: \"+\" tools menu", "plan-tools-menu")]
    [InlineData("", "codex-plan")]
    public void PlanFilesAreNamedFromTheirFirstLine(string text, string slug) =>
        Assert.Equal(slug, LiveChatSession.PlanSlug(text, AgentKind.Codex));

    [Fact]
    public async Task CodexPlanIsASwitchBesideItsPermissionsAndEachPlanIsSavedAsAFile()
    {
        var folder = Directory.CreateTempSubdirectory("relay-plans-").FullName;
        var previous = LiveChatSession.PlansFolder;
        LiveChatSession.PlansFolder = folder;
        var (session, backend, fixture) = await LiveChatSessionTests.OpenAsync();
        try
        {
            using (fixture)
            using (session)
            {
                session.SetMode(AgentKind.Codex, PermissionMode.FullAccess);
                session.SetPlanning(AgentKind.Codex, true);
                Assert.True(session.Send("Plan it"));
                await LiveChatSessionTests.Until(() => backend.Agents.Count == 1);
                Assert.Equal((PermissionMode.FullAccess, true), (backend.Agents[0].Settings.Mode, backend.Agents[0].Settings.Plan));
                backend.Agents[0].Finish();
                await LiveChatSessionTests.Until(() => !session.Snapshot.Busy);

                // A Codex chat saved while Plan was a permission mode comes back as Read only with plan mode on.
                session.SetPlanning(AgentKind.Codex, false);
                session.SetMode(AgentKind.Codex, PermissionMode.Plan);
                Assert.Equal((PermissionMode.ReadOnly, true), (session.Mode(AgentKind.Codex), session.Planning(AgentKind.Codex)));

                session.SavePlan(AgentKind.Codex, "## Smoke test\n\n1. Run it");
                var file = session.Snapshot.PlanFile;
                Assert.NotNull(file);
                Assert.Equal(folder, Path.GetDirectoryName(file));
                Assert.EndsWith("-smoke-test.md", file);
                Assert.Equal("## Smoke test\n\n1. Run it", File.ReadAllText(file));
                Assert.Equal(file, session.Record.PlanFile); // saved with the chat, so it comes back when the chat is reopened
            }
            backend.Cleanup();
        }
        finally
        {
            LiveChatSession.PlansFolder = previous;
            Directory.Delete(folder, recursive: true);
        }
    }
}
