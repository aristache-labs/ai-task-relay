using System.Collections.ObjectModel;
using AiTaskRelay.Desktop;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Xunit;
using static AiTaskRelay.Core.Tests.LiveHandoffWindowTests;

namespace AiTaskRelay.Core.Tests;

public sealed class TranscriptLayoutTests
{
    [Fact]
    public void AFreshSessionGetsTheConversationBeforeTheNewMessage()
    {
        var task = new AiTaskRelay.Core.TaskRecord("Fix it")
        {
            Messages = [new("You", "Fix it", true), new("Claude", "Fixed a.cs", false), new("Relay", "Forked from Fix it", false)],
        };
        var prompt = AiTaskRelay.Core.Handoff.WithConversation(task, "Now b.cs");
        Assert.Contains("User: Fix it\nClaude: Fixed a.cs", prompt.ReplaceLineEndings("\n"));
        Assert.DoesNotContain("Forked from", prompt);
        Assert.EndsWith("Now b.cs", prompt);
    }

    [Fact]
    public void CommandsBecomeBlocksAndProseStaysTogether()
    {
        var blocks = MarkdownText.Blocks("I changed `README.md`.\nTo undo, run `git checkout -- README.md`.\nDone.\n```\ndotnet test\n```");
        Assert.Equal(
            [("I changed `README.md`.\nTo undo, run `git checkout -- README.md`.", false), ("git checkout -- README.md", true), ("Done.", false), ("dotnet test", true)],
            blocks.Select(block => (block.Text, block.IsCode)));
        Assert.False(MarkdownText.IsCommand("README.md"));
        Assert.False(MarkdownText.IsCommand("git"));
    }

    [Fact]
    public void CodeNamingAProjectFileIsALink()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "README.md"), "");
            Assert.Equal("README.md", LinkActions.ProjectFile("README.md", folder));
            Assert.Null(LinkActions.ProjectFile("missing.md", folder));
            Assert.Null(LinkActions.ProjectFile("git status", folder));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void AChatLinkOpensThatChatInsteadOfAFile()
    {
        string? opened = null;
        var before = LinkActions.OpenChat;
        LinkActions.OpenChat = id => opened = id;
        try { LinkActions.Open("relay-chat:0123456789abcdef0123456789abcdef"); }
        finally { LinkActions.OpenChat = before; }
        Assert.Equal("0123456789abcdef0123456789abcdef", opened);
        Assert.Contains(MarkdownText.Parse("Forked from [Fix it](relay-chat:ab)"), part => part.Link == "relay-chat:ab");
    }

    [Fact]
    public void ForksAreListedUnderTheChatTheyCameFrom()
    {
        var now = DateTime.UtcNow;
        var nested = ChatEntry.Nest([new("b", "B (fork)", now, "a"), new("c", "C", now), new("a", "A", now), new("d", "D (fork)", now, "gone")]);
        Assert.Equal(["c", "a", "b", "d"], nested.Select(entry => entry.ChatId));
        Assert.Equal([0, 0, 1, 0], nested.Select(entry => entry.Depth));
    }

    [Fact]
    public void CopyTakesTheWholeReplySinceYourLastMessage()
    {
        var last = new DemoWindow.ChatLine("Codex", "Done.", false);
        List<DemoWindow.ChatLine> lines =
        [
            new("Codex", "Earlier reply", false), new("You", "Check it", true), new("Claude", "Claude's part", false),
            new("Relay", "Claude → Codex · confirmed handoff", false),
            new("Codex · commentary", "Looking.", false), new("Codex · tool", "Read a.cs", false), last,
        ];
        Assert.Equal("Looking.\n\nDone.", DemoWindow.ResponseText(lines, last));
    }

    [Theory]
    [InlineData(30, "just now")]
    [InlineData(60, "1 minute ago")]
    [InlineData(59 * 60, "59 minutes ago")]
    [InlineData(3600, "1 hour ago")]
    [InlineData(5 * 3600, "5 hours ago")]
    [InlineData(86400, "1 day ago")]
    [InlineData(3 * 86400, "3 days ago")]
    public void RelativeTimeNamesTheLargestWholeUnit(int seconds, string expected)
    {
        var now = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(expected, DemoWindow.RelativeTime(now.AddSeconds(-seconds), now));
    }

    [Fact]
    public void OversizedWindowFitsTheDestinationWorkArea()
    {
        var target = new PixelRect(-1024, 30, 1024, 730);
        Assert.Equal(target, DemoWindow.FitWindowToWorkArea(new PixelRect(-1120, -20, 1440, 900), target));

        var wide = new PixelRect(-720, 140, 1200, 500);
        Assert.Equal(new PixelRect(-1024, 140, 1024, 500), DemoWindow.FitWindowToWorkArea(wide, target));

        var alreadyFits = new PixelRect(-760, 120, 790, 620);
        Assert.Equal(alreadyFits, DemoWindow.FitWindowToWorkArea(alreadyFits, target));
    }

    [AvaloniaFact]
    public async Task TheTerminalIsARealShellThatKeepsStateAcrossCommands()
    {
        var window = new DemoWindow(noSave: true) { Width = 1400, Height = 800 };
        window.Show();
        try
        {
            Click(Get<Button>(window, "TerminalToggle"));
            var screen = Get<TerminalView>(window, "TerminalScreen");
            Assert.True(Get<Grid>(window, "SidePanels").IsVisible);
            Assert.False(Get<Border>(window, "ChangesPanel").IsVisible);
            // One long-running shell: a variable set by one command is still there for the next, which a process per command loses.
            screen.Type("$relay = 6 * 7\r");
            screen.Type("cd $env:SystemRoot\r");
            screen.Type("Write-Output \"relay-$relay-$(Get-Location)\"\r");
            await Until(() => screen.ScreenText.Contains($"relay-42-{Environment.GetEnvironmentVariable("SystemRoot")}", StringComparison.OrdinalIgnoreCase));
            // Ctrl+C reaches the shell as an interrupt: a long sleep stops and the prompt takes the next command.
            screen.Type("Start-Sleep 60\r");
            await Until(() => screen.ScreenText.Contains("Start-Sleep 60", StringComparison.Ordinal));
            await Task.Delay(1500); // let the prompt hand the line to PowerShell, as a person pressing Ctrl+C later would
            screen.Type("\x03");
            await Until(() => screen.ScreenText.Contains("Start-Sleep 60\nPS ", StringComparison.Ordinal)); // a new prompt
            screen.Type("'after' + '-interrupt'\r");
            await Until(() => screen.ScreenText.Contains("\nafter-interrupt\n", StringComparison.Ordinal));
            Assert.Contains("\nPS windows> ", screen.ScreenText, StringComparison.OrdinalIgnoreCase); // the prompt shows only the folder's name
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task CompactWorkspaceKeepsItsComposerWidthWhenTheDrawerOpens()
    {
        var window = new DemoWindow(noSave: true) { Width = 1024, Height = 720 };
        window.Show();
        try
        {
            var sidebar = Get<StackPanel>(window, "RailCompact");
            var drawer = Get<Border>(window, "ChangesPanel");
            var composer = Get<TextBox>(window, "Composer");
            await Until(() => sidebar.IsVisible && composer.Bounds.Width > 0);
            var width = composer.Bounds.Width;
            Assert.False(drawer.IsVisible);
            Click(Get<Button>(window, "ChangesToggle"));
            await Until(() => Get<Grid>(window, "SidePanels").Bounds.Width == 340);
            Assert.Equal(width, composer.Bounds.Width);
            Click(Get<Button>(window, "CloseChangesButton"));
            Assert.False(drawer.IsVisible);

            Click(Get<Button>(window, "SidebarToggle"));
            Assert.False(sidebar.IsVisible);
            Get<TextBox>(window, "TaskSearch").Text = "missing task";
            await Until(() => !Get<Button>(window, "RailTask").IsVisible);
            Get<TextBox>(window, "TaskSearch").Text = "fixture";
            await Until(() => Get<Button>(window, "RailTask").IsVisible);
        }
        finally
        {
            var closed = false;
            window.Closed += (_, _) => closed = true;
            window.Close();
            await Until(() => closed);
        }
    }

    [AvaloniaFact]
    public async Task MessagesOfVeryDifferentHeightsNeverOverlap()
    {
        var window = new DemoWindow(noSave: true, historyDirectory: Directory.CreateTempSubdirectory("relay-layout-").FullName);
        window.Show();
        try
        {
            var chat = Get<ListBox>(window, "ChatList");
            var lines = new ObservableCollection<DemoWindow.ChatLine>();
            chat.ItemsSource = lines;
            var paragraph = string.Join("\n\n", Enumerable.Repeat("A long reply line that wraps across the bubble width several times over and over again.", 12));
            for (var index = 0; index < 40; index++)
            {
                lines.Add(new DemoWindow.ChatLine(index % 3 == 0 ? "You" : "Codex", index % 4 == 1 ? paragraph : "Short " + index, index % 3 == 0));
                chat.ScrollIntoView(lines[^1]);
                await Task.Delay(10);
            }

            var viewer = chat.GetVisualDescendants().OfType<ScrollViewer>().First();
            foreach (var (width, offset) in new[] { (1600.0, 0.0), (900, 900), (1600, 2500), (700, 4000), (1400, 1e6), (800, 1e6), (1600, 3000) })
            {
                window.Width = width;
                await Task.Delay(60);
                viewer.Offset = new Vector(0, offset);
                await Task.Delay(60);
                var items = chat.GetVisualDescendants().OfType<ListBoxItem>().Where(item => item.IsVisible)
                    .Select(item => item.Bounds).OrderBy(bounds => bounds.Top).ToList();
                for (var index = 1; index < items.Count; index++)
                    Assert.True(items[index].Top >= items[index - 1].Bottom - 0.5,
                        $"At width {width}, offset {offset}: item {index} starts at {items[index].Top} but the previous one ends at {items[index - 1].Bottom}");
            }
        }
        finally { window.Close(); }
    }

    [Fact]
    public void ACollapsedChatHidesItsForksAndCountsThem()
    {
        var now = DateTime.UtcNow;
        var nested = ChatEntry.Nest([new("a", "A", now), new("b", "B (fork)", now, "a"), new("c", "C (fork)", now, "b")], new HashSet<string> { "a" });
        var only = Assert.Single(nested);
        Assert.Equal(("a", 1, false), (only.ChatId, only.Forks, only.Expanded));
        Assert.Equal("Show 1 nested chat", only.ChevronTip);
        Assert.Equal(3, ChatEntry.Nest([new("a", "A", now), new("b", "B (fork)", now, "a"), new("c", "C (fork)", now, "b")]).Count);
    }
}
