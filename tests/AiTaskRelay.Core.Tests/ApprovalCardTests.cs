using System.Text.Json;
using AiTaskRelay.Desktop;
using AiTaskRelay.Harness;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Xunit;
using static AiTaskRelay.Core.Tests.LiveHandoffWindowTests;

namespace AiTaskRelay.Core.Tests;

public sealed class ApprovalCardTests
{
    [Theory]
    [InlineData("""{"command":"git status","description":"Show changes"}""", "Bash", "Run a command · Show changes", "git status")]
    [InlineData("""{"file_path":"C:\\wt\\src\\app.py","content":"print(1)"}""", "Write", "Write src\\app.py", "print(1)")]
    [InlineData("""{"file_path":"C:\\other\\x.txt","old_string":"a","new_string":"b"}""", "Edit", "Edit C:\\other\\x.txt", "- a\n+ b")]
    [InlineData("""{"url":"https://example.com"}""", "WebFetch", "Open a web page", "https://example.com")]
    public void ClaudeRequestsReadAsTitleAndBody(string input, string tool, string action, string detail)
    {
        if (!OperatingSystem.IsWindows())
            return;
        Assert.Equal((action, detail), ClaudeApprovals.Describe(tool, JsonSerializer.Deserialize<JsonElement>(input), "C:\\wt"));
    }

    [Fact]
    public void LongBodiesAreClipped()
    {
        var content = string.Join('\n', Enumerable.Range(1, 40).Select(i => $"line {i}"));
        var (_, detail) = ClaudeApprovals.Describe("Write", JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(new { file_path = "a.txt", content })), null);
        Assert.EndsWith("… (40 lines in total)", detail);
        Assert.DoesNotContain("line 20", detail);
    }

    [AvaloniaFact]
    public async Task QuestionsAreAnsweredOneAtATime()
    {
        if (!OperatingSystem.IsWindows())
            return;
        ChatApproval? request = null;
        await WithApproval(kind => request = new ChatApproval(kind, "Answer questions", "", Questions:
        [
            new("goal", "Goal", "What should the plan cover?", [new("Just test", "Small change"), new("Port it", "Big change")]),
            new("style", "Detail", "Which style?", [new("Short", ""), new("Detailed", "")], MultiSelect: true),
        ]), async (window, agent) =>
        {
            var approve = Get<Button>(window, "ApproveButton");
            var questions = Get<Panel>(window, "ApprovalQuestions");
            var visible = () => questions.Children.OfType<StackPanel>().Single(panel => panel.IsVisible);
            Assert.Equal("Next", approve.Content);
            Assert.Equal("1/2", Get<TextBlock>(window, "QuestionCounter").Text);

            Click(approve); // nothing picked yet
            Assert.Null(agent.Approved);
            var first = visible().Children.OfType<ToggleButton>().ToList();
            first[0].IsChecked = true;
            first[1].IsChecked = true; // single choice: picking another clears the first
            Assert.False(first[0].IsChecked);
            Click(approve);
            Assert.Equal("Submit answers", approve.Content);
            Assert.True(Get<Button>(window, "BackQuestionButton").IsVisible);
            Assert.Equal("2/2", Get<TextBlock>(window, "QuestionCounter").Text);

            foreach (var option in visible().Children.OfType<ToggleButton>())
                option.IsChecked = true;
            Click(approve);
            await LiveChatSessionTests.Until(() => agent.Approved == true);
            Assert.Equal(["Port it"], request!.Reply.Answers["goal"]);
            Assert.Equal(["Short", "Detailed"], request.Reply.Answers["style"]);
        });
    }

    [AvaloniaFact]
    public async Task ApprovingAPlanPicksTheModeToContinueIn()
    {
        if (!OperatingSystem.IsWindows())
            return;
        ChatApproval? request = null;
        await WithApproval(_ => request = new ChatApproval(AgentKind.Claude, "Approve plan", "", Plan: "# Plan\n1. Do it"), async (window, agent) =>
        {
            Assert.Equal("Approve · auto mode", Get<Button>(window, "ApproveButton").Content);
            Assert.True(Get<Button>(window, "PlanAcceptEditsButton").IsVisible);
            Click(Get<Button>(window, "PlanAcceptEditsButton"));
            await LiveChatSessionTests.Until(() => agent.Approved == true);
            Assert.Equal(PermissionMode.AcceptEdits, request!.Reply.NextMode);
            Assert.Equal(PermissionMode.AcceptEdits, window.Chat!.Mode(AgentKind.Claude));
        });
    }

    [AvaloniaFact]
    public async Task TwoQuestionsWithTheSameTextSubmitWithoutThrowing()
    {
        if (!OperatingSystem.IsWindows())
            return;
        ChatApproval? request = null;
        await WithApproval(kind => request = new ChatApproval(kind, "Answer questions", "", Questions:
        [
            new("Why?", "", "Why?", [new("A", "")]),
            new("Why?", "", "Why?", [new("B", "")]),
        ]), async (window, agent) =>
        {
            var approve = Get<Button>(window, "ApproveButton");
            var questions = Get<Panel>(window, "ApprovalQuestions");
            foreach (var _ in Enumerable.Range(0, 2))
            {
                questions.Children.OfType<StackPanel>().Single(panel => panel.IsVisible).Children.OfType<ToggleButton>().First().IsChecked = true;
                Click(approve);
            }
            await LiveChatSessionTests.Until(() => agent.Approved == true);
            Assert.Equal(["B"], request!.Reply.Answers["Why?"]);
        });
    }

    private static async Task WithApproval(Func<AgentKind, ChatApproval> approval, Func<DemoWindow, FakeChatAgent, Task> check)
    {
        using var fixture = new FixtureScenario();
        var backend = new FakeChatBackend { AskApproval = true, Approval = approval };
        var window = new DemoWindow(backend, fixture.Worktree);
        window.Show();
        try
        {
            var send = Get<Button>(window, "SendButton");
            await LiveChatSessionTests.Until(() => send.IsEnabled);
            Get<TextBox>(window, "Composer").Text = "Plan it";
            Click(send);
            await LiveChatSessionTests.Until(() => Get<Border>(window, "ApprovalCard").IsVisible);
            await check(window, backend.Agents[0]);
            backend.Agents[0].Finish();
        }
        finally
        {
            window.Close();
            backend.Cleanup();
        }
    }
}
