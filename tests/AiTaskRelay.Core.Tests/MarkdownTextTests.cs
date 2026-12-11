using AiTaskRelay.Desktop;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class MarkdownTextTests
{
    [Fact]
    public void BoldCodeAndHeadingsBecomeStyledPartsAndTheRestStaysPlain()
    {
        var parts = MarkdownText.Parse("## Test results\n- **updater_check** fails in `src-tauri`, 2 * 3 stays");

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
}
