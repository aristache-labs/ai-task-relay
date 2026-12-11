using System.Text.Json;
using AiTaskRelay.Desktop;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class CodexEditReviewTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("relay-review-");
    private readonly GitWorktree _git;

    public CodexEditReviewTests()
    {
        _git = new GitWorktree(_dir.FullName);
        _git.Run("init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(_dir.FullName, "a.txt"), "original\n");
        _git.Run("add", "a.txt");
        _git.Run("-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-q", "-m", "init");
    }

    public void Dispose()
    {
        foreach (var file in _dir.EnumerateFiles("*", SearchOption.AllDirectories))
            file.Attributes = FileAttributes.Normal;
        try { _dir.Delete(recursive: true); } catch (IOException) { }
    }

    private JsonElement Item(params string[] paths) => JsonDocument.Parse(JsonSerializer.Serialize(new
    {
        type = "fileChange", status = "completed",
        changes = paths.Select(path => new { path = Path.Combine(_dir.FullName, path), diff = "", kind = new { type = "update" } }),
    })).RootElement;

    [Fact]
    public async Task RevertRestoresEditedFilesAndRemovesNewOnesButKeepsEarlierKeptChanges()
    {
        File.WriteAllText(Path.Combine(_dir.FullName, "notes.txt"), "mine, untracked\n");
        ChatApproval? asked = null;
        var answers = new Queue<bool>([true, false]);
        var review = new CodexEditReview(_git, request => { asked = request; return Task.FromResult(answers.Dequeue()); });

        File.WriteAllText(Path.Combine(_dir.FullName, "a.txt"), "kept edit\n");
        Assert.True(await review.ReviewAsync(Item("a.txt")));
        Assert.True(asked!.Review);
        Assert.Contains("a.txt", asked.Detail);

        File.WriteAllText(Path.Combine(_dir.FullName, "a.txt"), "rejected edit\n");
        File.WriteAllText(Path.Combine(_dir.FullName, "new.txt"), "rejected new file\n");
        File.WriteAllText(Path.Combine(_dir.FullName, "notes.txt"), "changed\n");
        Assert.False(await review.ReviewAsync(Item("a.txt", "new.txt", "notes.txt")));

        Assert.Equal("kept edit\n", File.ReadAllText(Path.Combine(_dir.FullName, "a.txt")));
        Assert.False(File.Exists(Path.Combine(_dir.FullName, "new.txt")));
        Assert.Equal("mine, untracked\n", File.ReadAllText(Path.Combine(_dir.FullName, "notes.txt")));
        Assert.Empty(_git.Run("diff", "--cached", "--name-only").Trim());
    }

    [Fact]
    public void RestoreRefusesAPathOutsideTheWorktree() =>
        Assert.Throws<ArgumentException>(() => _git.RestorePath(_git.SnapshotTree(), Path.Combine("..", "elsewhere.txt")));
}
