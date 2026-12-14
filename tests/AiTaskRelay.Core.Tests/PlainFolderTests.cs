using System.Collections.Immutable;
using AiTaskRelay.Desktop;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class PlainFolderTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("relay-plain-");

    [Fact]
    public void PlainFolderGetsNoGitAndReportsOnlyChangesMadeAfterOpening()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root.FullName, "project")).FullName;
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "before\n");
        Directory.CreateDirectory(Path.Combine(folder, "node_modules"));
        File.WriteAllText(Path.Combine(folder, "node_modules", "big.js"), "x");

        var tracked = GitWorktree.OpenPlainFolder(folder, Path.Combine(_root.FullName, "history"));

        Assert.False(Directory.Exists(Path.Combine(folder, ".git")));
        Assert.False(GitWorktree.IsRepository(folder));
        Assert.Empty(tracked.Snapshot().Changes);
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "after\n");
        File.WriteAllText(Path.Combine(folder, "new.txt"), "new\n");
        File.WriteAllText(Path.Combine(folder, "node_modules", "big.js"), "changed");
        Assert.Equal(new[] { " M notes.txt", "?? new.txt" }, tracked.Snapshot().Changes.Order());
    }

    [Fact]
    public void ANestedRepositoryIsFingerprintedInsteadOfStoppingTheChat()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root.FullName, "with-nested")).FullName;
        var tracked = GitWorktree.OpenPlainFolder(folder, Path.Combine(_root.FullName, "history-nested"));
        var nested = Directory.CreateDirectory(Path.Combine(folder, "lib")).FullName;
        new GitWorktree(nested).Run("init", "-q");
        File.WriteAllText(Path.Combine(nested, "a.txt"), "a\n");

        var before = tracked.Snapshot();
        File.WriteAllText(Path.Combine(nested, "b.txt"), "b\n");
        var after = tracked.Snapshot();

        Assert.Contains("?? lib/", before.Changes);
        Assert.NotEqual(before.Fingerprint, after.Fingerprint);
    }

    internal sealed class PlainKey : IKeyProtector
    {
        public byte[] Protect(byte[] key) => [.. key];
        public byte[] Unprotect(byte[] protectedKey) => [.. protectedKey];
    }

    [Fact]
    public void TheProjectsListHasEveryProjectWithChatsWhoseFolderStillExists()
    {
        var chats = Path.Combine(_root.FullName, "chats-projects");
        var first = Directory.CreateDirectory(Path.Combine(_root.FullName, "first")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(_root.FullName, "second")).FullName;
        ChatHistory.Start(chats, first, GitWorktree.OpenPlainFolder(first, Path.Combine(_root.FullName, "h1")), new PlainKey());
        ChatHistory.Start(chats, second, GitWorktree.OpenPlainFolder(second, Path.Combine(_root.FullName, "h2")), new PlainKey());

        Assert.Equal([first, second], ChatHistory.Projects(chats).Order(StringComparer.Ordinal));
        Directory.Delete(second, recursive: true);
        Assert.Equal([first], ChatHistory.Projects(chats));
    }

    [Fact]
    public void ASavedChatReopensInItsWorktreeAndDeletingStartsAnEmptyOne()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root.FullName, "saved")).FullName;
        var chats = Path.Combine(_root.FullName, "chats");
        var worktree = GitWorktree.OpenPlainFolder(folder, Path.Combine(_root.FullName, "history-saved"));
        var history = ChatHistory.Start(chats, folder, worktree, new PlainKey());
        history.Store.Save(new TaskRecord("hi")
        {
            Agent = AgentKind.Claude, Stage = TaskStage.Completed, Messages = [new TaskMessage("You", "hi", true)],
            ProviderSessions = ImmutableDictionary<AgentKind, string>.Empty.Add(AgentKind.Claude, "session-1"),
        });

        var other = ChatHistory.Start(chats, folder, worktree, new PlainKey());
        other.Store.Save(new TaskRecord("second") { Messages = [new TaskMessage("You", "second", true)] });
        Assert.Equal(["second", "hi"], ChatHistory.List(chats, folder, new PlainKey()).Select(entry => entry.Title).Order().Reverse());
        Assert.Equal(other.ChatId, ChatHistory.Open(chats, folder, new PlainKey())!.Value.History.ChatId);

        var (reopened, again) = ChatHistory.Open(chats, folder, new PlainKey(), history.ChatId)!.Value;
        using (var session = new LiveChatSession(new FakeChatBackend(), again, AgentKind.Codex, reopened.Store))
        {
            Assert.Equal(worktree.Path, again.Path);
            Assert.Equal(AgentKind.Claude, session.Snapshot.Active);
            Assert.Equal("hi", Assert.Single(session.Record.Messages).Text);

            var fresh = reopened.DeleteAndStartOver(again);
            Assert.True(session.StartOver(fresh.Store));
            Assert.Empty(session.Record.Messages);
            Assert.Null(fresh.Store.Load());
            Assert.Null(reopened.Store.Load());
        }
        Assert.Equal(ChatHistory.Open(chats, folder, new PlainKey())!.Value.History.ChatId, ChatHistory.Open(chats, folder, new PlainKey())!.Value.History.ChatId);
    }

    [Fact]
    public void UndoThenRedoRestoresTheTurnAndAChangedFileBlocksRedo()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root.FullName, "undo")).FullName;
        var notes = Path.Combine(folder, "notes.txt");
        File.WriteAllText(notes, "before\n");
        var tracked = GitWorktree.OpenPlainFolder(folder, Path.Combine(_root.FullName, "history-undo"));
        var before = tracked.SnapshotTree();
        File.WriteAllText(notes, "turn\n");
        var turn = tracked.SnapshotTree();

        tracked.RestorePath(before, notes);
        var undone = tracked.SnapshotTree();
        Assert.Equal("before\n", File.ReadAllText(notes));
        Assert.Equal(tracked.PathEntry(undone, notes), tracked.PathEntry(tracked.SnapshotTree(), notes));

        File.WriteAllText(notes, "edited after undo\n");
        Assert.NotEqual(tracked.PathEntry(undone, notes), tracked.PathEntry(tracked.SnapshotTree(), notes));
        File.WriteAllText(notes, "before\n");
        tracked.RestorePath(turn, notes);
        Assert.Equal("turn\n", File.ReadAllText(notes));
    }

    [Fact]
    public void AChangeMadeByACommandStillMakesAChangedFilesRow()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root.FullName, "diff")).FullName;
        File.WriteAllText(Path.Combine(folder, "README.md"), "a\nb\nc\n");
        var tracked = GitWorktree.OpenPlainFolder(folder, Path.Combine(_root.FullName, "history-diff"));
        var before = tracked.SnapshotTree();
        File.WriteAllText(Path.Combine(folder, "README.md"), "a\nline 2\nc\n");
        File.WriteAllText(Path.Combine(folder, "new.txt"), "x\n");

        var rows = ToolStep.Changed(string.Join(ToolStep.Separator, ToolStep.FromPatch(folder, tracked.DiffTrees(before, tracked.SnapshotTree()))));

        Assert.Equal([("README.md", 1, 1), ("new.txt", 1, 0)], rows.Select(row => (row.Target, row.Added, row.Removed)).OrderBy(row => row.Target, StringComparer.Ordinal));
    }

    [Fact]
    public void RepeatedChecksCollapseToOneCardWithTheLatestResultAndARunCount()
    {
        var rows = DemoWindow.GroupChecks(
        [
            new("dotnet test", CheckStatus.Failed), new("git status", CheckStatus.Passed),
            new("dotnet test", CheckStatus.Passed), new("dotnet test", CheckStatus.Passed),
        ]);

        Assert.Equal(["git status", "dotnet test"], rows.Select(row => row.Name)); // ordered by each check's latest run
        Assert.Equal((CheckStatus.Passed, 3), (rows[1].Status, rows[1].Runs));
        Assert.Equal((CheckStatus.Passed, 1), (rows[0].Status, rows[0].Runs));
        Assert.True(rows[1].Repeated);
        Assert.False(rows[0].Repeated);
    }

    [Fact]
    public void NewAndDeletedBinaryFilesKeepTheirPathsInTheChangesPanel()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root.FullName, "binary")).FullName;
        File.WriteAllBytes(Path.Combine(folder, "old.bin"), [0, 1, 2, 0]);
        var tracked = GitWorktree.OpenPlainFolder(folder, Path.Combine(_root.FullName, "history-binary"));
        var start = tracked.SnapshotTree();
        File.WriteAllBytes(Path.Combine(folder, "new.png"), [0x89, 0, 0, 1]);
        File.Delete(Path.Combine(folder, "old.bin"));

        var paths = ToolStep.FromPatch(folder, tracked.DiffTrees(start, tracked.SnapshotTree())).Select(step => step.Split('\n', 2)[0]).ToList();

        Assert.Equal([$"Edit `{Path.Combine(folder, "new.png")}`", $"Edit `{Path.Combine(folder, "old.bin")}`"], paths.Order());
    }

    [Fact]
    public void TheChangesPanelShowsOnlyTheChatsChangesWithFoldsAndBothLineNumbers()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root.FullName, "panel")).FullName;
        File.WriteAllText(Path.Combine(folder, "README.md"), string.Concat(Enumerable.Range(1, 20).Select(n => $"line {n}\n")));
        File.WriteAllText(Path.Combine(folder, "before.txt"), "edited before the chat\n");
        var tracked = GitWorktree.OpenPlainFolder(folder, Path.Combine(_root.FullName, "history-panel"));
        File.WriteAllText(Path.Combine(folder, "before.txt"), "changed before the chat started\n");
        var start = tracked.SnapshotTree();
        File.WriteAllText(Path.Combine(folder, "README.md"), File.ReadAllText(Path.Combine(folder, "README.md")).Replace("line 10\n", "ten\n"));
        File.WriteAllText(Path.Combine(folder, "new.txt"), "x\n");

        var steps = ToolStep.FromPatch(folder, tracked.DiffTrees(start, tracked.SnapshotTree(), int.MaxValue / 2));
        var readme = steps.Single(step => step.Contains("README.md", StringComparison.Ordinal)).Split('\n', 2);
        var file = new PanelFile(Path.Combine(folder, "README.md"), "README.md", readme[1]) { Expanded = true };
        var rows = file.Rows;
        file.Unfold(rows[0]);

        Assert.Equal(2, steps.Count);
        Assert.DoesNotContain(steps, step => step.Contains("before.txt", StringComparison.Ordinal));
        Assert.Equal((1, 1), (file.Added, file.Removed));
        Assert.Equal([6, 7], rows.Where(row => row.IsFold).Select(row => row.Folded!.Count));
        Assert.Contains(rows, row => row is { Old: "10", New: "", Line.Change: '-' });
        Assert.Contains(rows, row => row is { Old: "", New: "10", Line.Change: '+' });
        Assert.Contains(rows, row => row is { Old: "13", New: "13" });
        Assert.Equal(rows.Count + 5, file.Rows.Count);

        tracked.RestorePath(start, "README.md");
        tracked.RestorePath(start, "new.txt");
        Assert.Contains("line 10\n", File.ReadAllText(Path.Combine(folder, "README.md")));
        Assert.False(File.Exists(Path.Combine(folder, "new.txt")));
    }

    [Fact]
    public void ReopeningMakesTheCurrentStateTheNewBaseline()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root.FullName, "project")).FullName;
        var history = Path.Combine(_root.FullName, "history");
        GitWorktree.OpenPlainFolder(folder, history);
        File.WriteAllText(Path.Combine(folder, "a.txt"), "a\n");

        var reopened = GitWorktree.OpenPlainFolder(folder, history);

        Assert.Empty(reopened.Snapshot().Changes);
    }

    [Fact]
    public async Task CodexRevertRestoresAPlainFolderFile()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root.FullName, "project")).FullName;
        File.WriteAllText(Path.Combine(folder, "keep.txt"), "original\n");
        var tracked = GitWorktree.OpenPlainFolder(folder, Path.Combine(_root.FullName, "history"));
        var review = new CodexEditReview(tracked, _ => Task.FromResult(false));
        File.WriteAllText(Path.Combine(folder, "keep.txt"), "changed by agent\n");
        File.WriteAllText(Path.Combine(folder, "added.txt"), "added\n");
        var item = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            type = "fileChange", status = "completed",
            changes = new object[]
            {
                new { path = Path.Combine(folder, "keep.txt"), kind = new { type = "update" } },
                new { path = Path.Combine(folder, "added.txt"), kind = new { type = "add" } },
            },
        });

        Assert.False(await review.ReviewAsync(item));

        Assert.Equal("original\n", File.ReadAllText(Path.Combine(folder, "keep.txt")));
        Assert.False(File.Exists(Path.Combine(folder, "added.txt")));
        Assert.Empty(tracked.Snapshot().Changes);
    }

    public void Dispose()
    {
        foreach (var file in _root.EnumerateFiles("*", SearchOption.AllDirectories))
            file.Attributes = FileAttributes.Normal;
        _root.Delete(true);
    }
}
