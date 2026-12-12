using AiTaskRelay.Core;
using AiTaskRelay.Desktop;
using AiTaskRelay.Harness;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class WalkthroughFixTests
{
    [Fact]
    public void TurnSnapshotsLeaveOutPythonCaches()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new FixtureScenario();
        var path = fixture.Worktree.Path;
        Directory.CreateDirectory(Path.Combine(path, "__pycache__"));
        File.WriteAllText(Path.Combine(path, "__pycache__", "greet.cpython-313.pyc"), "bytecode");
        Directory.CreateDirectory(Path.Combine(path, "tests", ".pytest_cache"));
        File.WriteAllText(Path.Combine(path, "tests", ".pytest_cache", "README.md"), "cache");
        File.WriteAllText(Path.Combine(path, "greet.py"), "def greet(name): return f'Hello, {name}'");

        var tree = fixture.Worktree.SnapshotTree();
        var listed = fixture.Worktree.Run("ls-tree", "-r", "--name-only", tree);
        Assert.Contains("greet.py", listed);
        Assert.DoesNotContain("__pycache__", listed);
        Assert.DoesNotContain(".pytest_cache", listed);
    }

    [Fact]
    public void AnUnsavedChatWritesNothingAndIsNotListed()
    {
        var root = Directory.CreateTempSubdirectory("relay-chats-").FullName;
        var history = ChatHistory.Unsaved(root, @"C:\code\project");
        Assert.True(history.IsUnsaved);
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
        Assert.Empty(ChatHistory.List(root, @"C:\code\project"));
        Directory.Delete(root, true);
    }

    [Fact]
    public void AHandoffWithoutRecordedRemainingWorkStatesTheNextStep()
    {
        var task = new TaskRecord("add greet") { Agent = AgentKind.Codex };
        var text = Handoff.Build(task, new WorktreeSnapshot("x", []));
        Assert.Contains("Next step", text);
        Assert.Contains("continue from where Codex stopped", text);
        Assert.DoesNotContain("Next step", Handoff.Build(task with { RemainingWork = "write the test" }, new WorktreeSnapshot("x", [])));
    }

    [Fact]
    public void TheBothAgentsLowNoteIsNotHiddenAsATurnStat()
    {
        Assert.False(new DemoWindow.ChatLine("Relay", "Both agents are low on usage: Codex 5-hour limit 20% left; Claude 5-hour limit 60% left. Sending to Codex anyway.", false).IsTurnStats);
        Assert.True(new DemoWindow.ChatLine("Relay", "Codex usage: 1,200 input tokens", false).IsTurnStats);
        Assert.True(new DemoWindow.ChatLine("Relay", "Claude reported model claude-sonnet-5-5 for this turn.", false).IsTurnStats);
    }

    [Fact]
    public void HandoffFileListsLeaveOutPythonCaches()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new FixtureScenario();
        var path = fixture.Worktree.Path;
        Directory.CreateDirectory(Path.Combine(path, "tests", "__pycache__"));
        File.WriteAllText(Path.Combine(path, "tests", "__pycache__", "test_greet.cpython-313.pyc"), "bytecode");
        File.WriteAllText(Path.Combine(path, "greet.py"), "x");
        var changes = fixture.Worktree.Snapshot().Changes;
        Assert.Contains(changes, change => change.Contains("greet.py"));
        Assert.DoesNotContain(changes, change => change.Contains("__pycache__"));
    }

    [Fact]
    public async Task OnAutoThePlannedPairIsTheRoutedOne()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await LiveChatSessionTests.OpenAsync();
        try
        {
            var session = opened.Session;
            session.Select(AgentKind.Claude, new("claude-sonnet-5-5", "medium"));
            session.SetTier(AgentKind.Claude, RouteTier.Normal, new("claude-haiku-5-5", "low"));
            Assert.Equal("medium", session.Planned(AgentKind.Claude)!.Effort);
            session.Auto = true;
            Assert.Equal(("claude-haiku-5-5", "low"), (session.Planned(AgentKind.Claude)!.Model, session.Planned(AgentKind.Claude)!.Effort));
        }
        finally { LiveChatSessionTests.Close(opened); }
    }

    [Fact]
    public async Task BeforeTheFirstTurnTheChangesPanelShowsUncommittedFiles()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await LiveChatSessionTests.OpenAsync();
        try
        {
            File.WriteAllText(Path.Combine(opened.Fixture.Worktree.Path, "edited-outside.txt"), "made before any turn");
            var (_, start, patch) = opened.Session.ChatPatch();
            Assert.NotNull(start);
            Assert.Contains("edited-outside.txt", patch);
        }
        finally { LiveChatSessionTests.Close(opened); }
    }
}
