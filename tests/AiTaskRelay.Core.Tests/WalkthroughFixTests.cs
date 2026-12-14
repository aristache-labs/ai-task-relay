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
    public async Task AnUnsavedReplyDoesNotReopenAfterTheSessionCloses()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new FixtureScenario();
        var root = Directory.CreateTempSubdirectory("relay-chats-");
        var repository = fixture.Worktree.Path;
        var backend = new FakeChatBackend();
        try
        {
            var saved = ChatHistory.Start(root.FullName, repository, fixture.Worktree);
            var unsaved = ChatHistory.Unsaved(root.FullName, repository);
            using (var session = new LiveChatSession(backend, fixture.Worktree, AgentKind.Codex,
                       unsaved.IsUnsaved ? null : unsaved.Store))
            {
                await session.ModelsAsync(AgentKind.Codex);
                Assert.True(session.Send("unsaved walkthrough message"));
                Assert.Single(backend.Agents).Finish();
                await LiveChatSessionTests.Until(() => !session.Snapshot.Busy);
                Assert.Contains(session.Record.Messages, message => message.Text == "Codex reply to: unsaved walkthrough message");
            }

            var reopened = ChatHistory.Open(root.FullName, repository);
            Assert.NotNull(reopened);
            Assert.Equal(saved.ChatId, reopened.Value.History.ChatId);
            using var restored = new LiveChatSession(backend, reopened.Value.Worktree, AgentKind.Codex, reopened.Value.History.Store);
            Assert.DoesNotContain(restored.Record.Messages, message => message.Text.Contains("unsaved walkthrough message"));
            Assert.DoesNotContain(ChatHistory.List(root.FullName, repository), chat => chat.ChatId == unsaved.ChatId);
            Assert.Null(ChatHistory.Open(root.FullName, repository, chatId: unsaved.ChatId));
        }
        finally
        {
            backend.Cleanup();
            root.Delete(recursive: true);
        }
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
            Assert.True(session.Send("add a greeting"));
            opened.Backend.Agents[0].Finish();
            await LiveChatSessionTests.Until(() => !session.Snapshot.Busy);

            var preview = session.Preview();
            Assert.NotNull(preview);
            Assert.Equal(AgentKind.Claude, preview.Receiver);
            var previewPair = session.Planned(preview.Receiver);
            Assert.Equal(new RequestedSettings("claude-haiku-5-5", "medium"), previewPair); // the tier picks the model, the composer the effort
            Assert.True(session.Confirm(preview));
            var receivingAgent = opened.Backend.Agents[1];
            Assert.Equal(previewPair, receivingAgent.Settings);
            Assert.Equal(preview.Text, receivingAgent.Run!.Input);
            receivingAgent.Finish();
            await LiveChatSessionTests.Until(() => !session.Snapshot.Busy);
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

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void AgentNamesTakeTheirPaletteColors()
    {
        static string Ink(DemoWindow.ChatLine line) => ((Avalonia.Media.ISolidColorBrush)line.HeaderBrush).Color.ToString();
        Assert.Equal("#ffd4926f", Ink(new DemoWindow.ChatLine("Claude", "hi", false)));
        Assert.Equal("#ff8fa3d6", Ink(new DemoWindow.ChatLine("Codex · changes", "x", false)));
        Assert.Equal("#ffd2cec6", Ink(new DemoWindow.ChatLine("Relay", "note", false)));
    }

    [Fact]
    public void DeletingAnotherProjectsChatsRemovesTheirWorktreesAndKeepsTheProject()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new FixtureScenario();
        var data = Directory.CreateTempSubdirectory("relay-data-").FullName;
        var chats = Path.Combine(data, "chats");
        var repository = fixture.Source.Path;
        var worktrees = new[] { GitWorktree.CreateLinked(repository, Path.Combine(data, "worktrees")), GitWorktree.CreateLinked(repository, Path.Combine(data, "worktrees")) };
        foreach (var worktree in worktrees)
            ChatHistory.Start(chats, repository, worktree, new PlainFolderTests.PlainKey()).Store.Save(new TaskRecord("task") { Agent = AgentKind.Codex });
        Assert.Contains(repository, ChatHistory.Projects(chats), StringComparer.OrdinalIgnoreCase);

        Assert.Empty(ChatHistory.DeleteProject(chats, repository, new PlainFolderTests.PlainKey()));

        Assert.Empty(ChatHistory.Projects(chats));
        Assert.All(worktrees, worktree => Assert.False(Directory.Exists(worktree.Path)));
        Assert.True(File.Exists(Path.Combine(repository, "README.md")) || Directory.Exists(repository));
        Directory.Delete(data, true);
    }
}
