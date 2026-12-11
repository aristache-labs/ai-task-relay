using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class GitRepositoryCheckTests
{
    [Fact]
    public void PlainFolderIsNotARepositoryAndAnInitialisedOneIs()
    {
        var folder = Directory.CreateTempSubdirectory("relay-repo-check-");
        try
        {
            Assert.False(GitWorktree.IsRepository(folder.FullName));
            new GitWorktree(folder.FullName).Run("init", "-q");
            Assert.True(GitWorktree.IsRepository(folder.FullName));
        }
        finally
        {
            foreach (var file in folder.EnumerateFiles("*", SearchOption.AllDirectories))
                file.Attributes = FileAttributes.Normal;
            folder.Delete(true);
        }
    }
}
