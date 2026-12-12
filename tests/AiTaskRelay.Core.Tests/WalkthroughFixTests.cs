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
}
