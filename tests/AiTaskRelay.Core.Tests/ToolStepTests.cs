using AiTaskRelay.Desktop;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class ToolStepTests
{
    [Fact]
    public void EditHunkNumbersLinesAndCountsChanges()
    {
        var step = ToolStep.Parse("Edit `C:\\repo\\src\\App.cs`\n@@ -10,2 +10,2 @@\n keep\n-old\n+new");
        step.Expanded = true;

        Assert.Equal(("Edited", "App.cs", "C:\\repo\\src\\App.cs"), (step.Verb, step.Target, step.FullTarget));
        Assert.Equal((1, 1), (step.Added, step.Removed));
        Assert.Equal([("10", ' '), ("11", '-'), ("11", '+')], step.ShownLines.Select(line => (line.Number, line.Change)));
    }

    [Fact]
    public void ReadKeepsTheFilesLineNumbersAndLinesStayUnbuiltUntilOpened()
    {
        var step = ToolStep.Parse("Read `C:\\repo\\README.md`\n     1→# Title\n     2→text");

        Assert.Empty(step.ShownLines);
        step.Expanded = true;
        Assert.Equal([("1", "# Title"), ("2", "text")], step.ShownLines.Select(line => (line.Number, line.Text)));
    }

    [Fact]
    public void ReadShowsItsLineRangeAndSearchItsMatchCount()
    {
        Assert.Equal("(1–140)", ToolStep.Parse("Read `a.cs`\n     1→x\n   140→y").Note);
        Assert.Equal("· 7 files", ToolStep.Parse("Grep `Switch`\nFound 7 files\na.cs").Note);
        Assert.Equal("· 2 matches", ToolStep.Parse("Glob `*.cs`\na.cs\nb.cs").Note);
        Assert.Equal("· 3 matches in 2 files", ToolStep.Parse("Grep `x`\nC:\\a.cs:4:x\nC:\\a.cs:9:x\nb.cs:2:x").Note);
        Assert.Equal("· no matches",ToolStep.Parse("Grep `zzz`\nNo matches found").Note);
    }

    [Fact]
    public void ChangedCardMergesEditsPerFileAndSkipsOtherSteps()
    {
        var joined = string.Join(ToolStep.Separator, "Read `C:\\a.cs`\n     1→x", "Edit `C:\\a.cs`\n-x\n+y", "Edit `C:\\A.cs`\n+z", "Write `C:\\b.cs`\n@@ -0,0 +1,1 @@\n+new");

        var files = ToolStep.Changed(joined);

        Assert.Equal([("a.cs", 2, 1), ("b.cs", 1, 0)], files.Select(file => (file.Target, file.Added, file.Removed)));
    }

    [Fact]
    public void ChangedCardSplitsACodexChangeIntoOneRowPerFileAndReadsTheBaseline()
    {
        var joined = ToolStep.TreePrefix + "abc" + ToolStep.Separator + "Edited 2 files · +2 −0\nC:\\a.md\n@@ -1 +1,2 @@\n+x\nC:\\b.md\n@@ -3 +3,2 @@\n+y";

        Assert.Equal("abc", ToolStep.Baseline(joined));
        Assert.Equal([("a.md", 1), ("b.md", 1)], ToolStep.Changed(joined).Select(file => (file.Target, file.Added)));
    }

    [Fact]
    public void CodexShellWrapperIsDroppedAndABlankDiffLineIsNotAFile()
    {
        var ran = ToolStep.Parse("Ran `\"C:\\\\Apps\\\\pwsh.exe\" -Command \"git diff -- .\\\\readme.md\"` · exit 0");
        Assert.Equal("git diff -- .\\readme.md · exit 0", ran.Target);

        var edit = ToolStep.Parse("Edited 1 file\nreadme.md\n@@ -1,3 +1,4 @@\n a\n\n+b\n c");
        Assert.Equal(["readme.md"], edit.Files);
        Assert.Equal("Edited 1 file", ToolStep.Summarize([edit]));
    }

    [Fact]
    public void GroupHeadingNamesEachKindLikeClaudeCode()
    {
        var steps = new[]
        {
            ToolStep.Parse("Grep `Switch`"), ToolStep.Parse("Read `a.cs`"), ToolStep.Parse("Read `b.cs`"),
            ToolStep.Parse("Edit `a.cs`\n-x\n+y"), ToolStep.Parse("Edit `a.cs`\n-z\n+w"), ToolStep.Parse("Bash `dotnet test`"),
        };

        Assert.Equal("Searched code, read 2 files, edited 1 file, ran a command", ToolStep.Summarize(steps));
    }
}
