using AiTaskRelay.Desktop;
using AiTaskRelay.Harness;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;
using static AiTaskRelay.Core.Tests.LiveHandoffWindowTests;

namespace AiTaskRelay.Core.Tests;

public sealed class ComposerToolsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("relay-commands-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void DiscoversClaudeCommandsWithNamespacesAndProjectOverridingUser()
    {
        Write("home/.claude/commands/review.md", "---\ndescription: User review\n---\nUser body");
        Write("home/.claude/commands/frontend/lint.md", "# Lint the UI\nRun lint on $ARGUMENTS");
        Write("repo/.claude/commands/review.md", "---\ndescription: \"Project review\"\n---\nProject body");

        var found = SlashCommands.Discover(AgentKind.Claude, Path.Combine(_root, "repo"), Path.Combine(_root, "home"));

        Assert.Equal(["frontend:lint", "review"], found.Select(c => c.Name));
        Assert.Equal("Lint the UI", found[0].Description);
        Assert.Equal(("Project review", "Project body"), (found[1].Description, found[1].Body));
    }

    [Fact]
    public void CodexReadsOnlyItsPromptsFolderTopLevel()
    {
        Write("home/.codex/prompts/fix.md", "Fix it");
        Write("home/.codex/prompts/nested/skip.md", "no");
        Write("home/.claude/commands/claude-only.md", "no");

        var found = SlashCommands.Discover(AgentKind.Codex, null, Path.Combine(_root, "home"));

        Assert.Equal(["fix"], found.Select(c => c.Name));
    }

    [Fact]
    public void MissingFoldersFindNothing() =>
        Assert.Empty(SlashCommands.Discover(AgentKind.Claude, Path.Combine(_root, "none"), Path.Combine(_root, "none")));

    [Fact]
    public void ExpandsKnownCommandsAndLeavesOtherTextAlone()
    {
        SlashCommand[] commands = [new("lint", "", "Run lint on $ARGUMENTS"), new("plain", "", "Do the thing")];

        Assert.Equal("Run lint on src/app", SlashCommands.Expand("/lint src/app", commands));
        Assert.Equal("Do the thing\n\nextra words", SlashCommands.Expand("/PLAIN extra words", commands));
        Assert.Equal("Do the thing", SlashCommands.Expand("/plain", commands));
        Assert.Null(SlashCommands.Expand("/unknown x", commands));
        Assert.Null(SlashCommands.Expand("hello /lint", commands));
    }

    [Fact]
    public void RendersOnlyExistingAttachments()
    {
        var file = Write("a.txt", "x");
        var missing = Path.Combine(_root, "gone.txt");

        Assert.Equal($"Hi\n\nAttached:\n- {file}\n- {_root}", PromptAttachments.Render("Hi", [file, missing, _root, file]));
        Assert.Equal("Hi", PromptAttachments.Render("Hi", [missing]));
    }

    [Fact]
    public void SplitsSentMessagesBackIntoTextAndPaths()
    {
        var file = Write("b.txt", "x");

        var (text, paths) = PromptAttachments.Split(PromptAttachments.Render("Hi", [file]));
        Assert.Equal("Hi", text);
        Assert.Equal([file], paths);
        Assert.Equal("Plain\n\nAttached:\nnot a list", PromptAttachments.Split("Plain\n\nAttached:\nnot a list").Text);
        Assert.Empty(PromptAttachments.Split("Hi").Paths);
    }

    [Fact]
    public void UserLinesShowAttachmentsAsChipsAndHideTheList()
    {
        var line = new DemoWindow.ChatLine("You", "Look\n\nAttached:\n- C:\\x\\notes.txt", true);

        Assert.Equal("Look", Assert.Single(line.Blocks).Text);
        Assert.Equal("notes.txt", Assert.Single(line.AttachedFiles).Label);
        Assert.Empty(new DemoWindow.ChatLine("Claude", "Attached:\n- C:\\x", false).AttachedFiles);
    }

    [AvaloniaFact]
    public async Task PlusMenuSendsAttachmentsAndExpandedCommandsAndTogglesPlan()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new FixtureScenario();
        var backend = new FakeChatBackend();
        var window = new DemoWindow(backend, fixture.Worktree) { CommandsHome = Path.Combine(_root, "home") };
        Write("home/.codex/prompts/explain.md", "Explain $ARGUMENTS simply");
        Write("home/.claude/commands/claude-only.md", "no");
        var file = Write("notes.txt", "x");
        window.Show();
        try
        {
            var send = Get<Button>(window, "SendButton");
            await Until(() => send.IsEnabled);
            var chat = window.Chat!;
            var agent = chat.Snapshot.Active;

            var rows = window.BuildPlusMenu(chat).Items.OfType<MenuItem>().ToList();
            Assert.Equal(["Files…", "Folder…", "Plan mode", "Commands"], rows.Select(r => r.Header as string));
            var expectedCommand = agent == AgentKind.Codex ? "/explain" : "/claude-only";
            Assert.Equal([expectedCommand], rows[3].Items.OfType<MenuItem>().Select(i => i.Header as string));

            var before = chat.Mode(agent);
            window.TogglePlan(chat);
            await Until(() => chat.Planning(agent));
            // Codex's plan mode sits beside its permissions: the chip shows and the permission mode stays.
            Assert.Equal(agent == AgentKind.Codex ? before : PermissionMode.Plan, chat.Mode(agent));
            await Until(() => Get<Button>(window, "PlanChip").IsVisible == (agent == AgentKind.Codex));
            window.TogglePlan(chat);
            await Until(() => !chat.Planning(agent) && chat.Mode(agent) == before);

            window.AddAttachments([file, file]);
            Assert.True(Get<ItemsControl>(window, "AttachmentStrip").IsVisible);
            Get<TextBox>(window, "Composer").Text = agent == AgentKind.Codex ? "/explain the code" : "Look";
            Click(send);
            await Until(() => backend.Agents.Count == 1 && backend.Agents[0].Run is not null);

            var expectedText = agent == AgentKind.Codex ? "Explain the code simply" : "Look";
            Assert.Equal($"{expectedText}\n\nAttached:\n- {file}", backend.Agents[0].Run!.Input);
            await Until(() => window.Attachments.Count == 0);
            Assert.False(Get<ItemsControl>(window, "AttachmentStrip").IsVisible);
            backend.Agents[0].Finish();
        }
        finally
        {
            window.Close();
            backend.Cleanup();
        }
    }
}
