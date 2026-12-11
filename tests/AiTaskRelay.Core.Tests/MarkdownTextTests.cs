using AiTaskRelay.Desktop;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class MarkdownTextTests
{
    [Fact]
    public void BoldCodeAndHeadingsBecomeStyledPartsAndTheRestStaysPlain()
    {
        var parts = MarkdownText.Parse("## Test results\n- **updater_check** fails in `src-tauri`, 2 * 3 stays").Select(part => (part.Text, part.Bold, part.Code)).ToList();

        Assert.Equal(("Test results", true, false), parts[0]);
        Assert.Equal(("\n", false, false), parts[1]);
        Assert.Contains(("updater_check", true, false), parts);
        Assert.Contains(("src-tauri", false, true), parts);
        Assert.Equal("Test results\n- updater_check fails in src-tauri, 2 * 3 stays", string.Concat(parts.Select(part => part.Text)));
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void PlainPartsOfAFormattedMessageKeepTheInheritedTextColour()
    {
        var runs = MarkdownText.Runs(MarkdownText.Parse("Ran `cargo test` in the clone.")).ToList();

        Assert.Equal(3, runs.Count);
        Assert.False(runs[0].IsSet(Avalonia.Controls.Documents.TextElement.ForegroundProperty));
        Assert.True(runs[1].IsSet(Avalonia.Controls.Documents.TextElement.ForegroundProperty));
        Assert.False(runs[2].IsSet(Avalonia.Controls.Documents.TextElement.ForegroundProperty));
    }

    [Fact]
    public void LinksKeepTheirLabelAndTargetAndFileLinksDropTheLineSuffix()
    {
        var parts = MarkdownText.Parse("- [README.md](C:/x/README.md:16) done");

        Assert.Contains(("README.md", "C:/x/README.md:16"), parts.Select(part => (part.Text, part.Link)));
        var file = Path.GetTempFileName();
        try
        {
            Assert.Equal((file, (int?)16), (LinkActions.Resolve(file.Replace('\\', '/') + ":16:3").Path, LinkActions.Resolve(file + ":16:3").Line));
            LinkActions.BaseFolder = Path.GetDirectoryName(file);
            Assert.Equal(file, LinkActions.Resolve(Path.GetFileName(file)).Path);
            Assert.Equal("https://example.com/", LinkActions.Resolve("https://example.com").Url);
        }
        finally
        {
            LinkActions.BaseFolder = null;
            File.Delete(file);
        }
    }

    [Fact]
    public void TablesBecomeAlignedRowsWithABoldHeader()
    {
        var parts = MarkdownText.Parse("Results:\n| Test | Result |\n| :--- | :--- |\n| `no_mocks` | Pass |\n| updater_check | **Fail** |\nDone.");

        var table = parts.Where(part => part.Table).ToList();
        Assert.Equal(("Test          │ Result", true), (table[0].Text, table[0].Bold));
        Assert.Equal(
            "Test          │ Result\n──────────────┼───────\nno_mocks      │ Pass\nupdater_check │ Fail",
            string.Concat(table.Select(part => part.Text)));
        Assert.Equal("Done.", parts[^1].Text);
    }
}
