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
