using AiTaskRelay.ClaudeCode;
using AiTaskRelay.Desktop;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class ChatPermitTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("relay-permit-");
    private static readonly IReadOnlyList<ModelOption> Catalog =
        [new("claude-sonnet-5-5", ["low", "high"]), new("claude-haiku-4-5", [ModelOption.NoEffortControl])];

    public void Dispose()
    {
        // Git object files are read-only; clear that so the temp folder can go.
        foreach (var file in _dir.EnumerateFiles("*", SearchOption.AllDirectories))
            file.Attributes = FileAttributes.Normal;
        try { _dir.Delete(recursive: true); } catch (IOException) { }
    }

    private string Exe(string name)
    {
        var path = Path.Combine(_dir.FullName, name);
        File.WriteAllText(path, "");
        return path;
    }

    private GateResult Claude(IReadOnlyList<string> arguments, string model = "claude-sonnet-5-5", string effort = "low",
        Dictionary<string, string>? environment = null, bool signedIn = true) =>
        LaunchGate.AuthorizeChat(AgentKind.Claude, Exe("claude.exe"), arguments, environment ?? new() { ["PATH"] = "x" }, model, effort, Catalog, signedIn);

    [Fact]
    public void ChatPermitNeedsSignInAListedPairManualPromptsAndACleanEnvironment()
    {
        var good = ClaudeLaunchArguments.BuildChat("claude-sonnet-5-5", "low", null);
        var granted = Claude(good).Permit!;
        Assert.True(granted.Chat);
        Assert.True(granted.TryConsume(AgentKind.Claude, granted.Executable, good, granted.Environment, "claude-sonnet-5-5", "low"));

        Assert.Contains("not signed in", Claude(good, signedIn: false).Reason);
        Assert.Contains("did not list", Claude(good, effort: "max").Reason);
        Assert.Contains("did not list", Claude(good, model: "claude-opus-5-5").Reason);
        Assert.Contains("provider key", Claude(good, environment: new() { ["ANTHROPIC_API_KEY"] = "k" }).Reason);
        Assert.Contains("manual permission", Claude([.. good, "--dangerously-skip-permissions"]).Reason);
        Assert.Contains("manual permission", Claude(["-p", "--model", "claude-sonnet-5-5"]).Reason);
        Assert.Contains("native claude.exe", LaunchGate.AuthorizeChat(AgentKind.Claude, Exe("claude.cmd"), good, new Dictionary<string, string>(), "claude-sonnet-5-5", "low", Catalog, true).Reason);
    }

    [Fact]
    public void ChatPermitAcceptsMissingBillingButStillChecksSandboxAndApproval()
    {
        var home = Directory.CreateDirectory(Path.Combine(_dir.FullName, "home")).FullName;
        var codex = LaunchGate.AuthorizeChat(AgentKind.Codex, Exe("codex.exe"), ["app-server", "--listen", "stdio://"],
            new Dictionary<string, string> { ["CODEX_HOME"] = home }, "gpt-6.1-sol", "low", [new("gpt-6.1-sol", ["low"])], true).Permit!;
        Assert.True(codex.Accepts(new ProviderFacts("openai", "chatgpt", null, "workspace-write", "on-request")));
        Assert.False(codex.Accepts(new ProviderFacts("openai", "chatgpt", null, "danger-full-access", "on-request")));
        Assert.False(codex.Accepts(new ProviderFacts("openai", "chatgpt", null, "workspace-write", "never")));
    }

    [Fact]
    public void ClaudeChatArgumentsOmitEffortForProviderDefaultAndResumeTheGivenSession()
    {
        var plain = ClaudeLaunchArguments.BuildChat("claude-haiku-4-5", ModelOption.NoEffortControl, null);
        Assert.DoesNotContain("--effort", plain);
        Assert.DoesNotContain("--resume", plain);
        Assert.DoesNotContain("--no-session-persistence", plain);

        var resumed = ClaudeLaunchArguments.BuildChat("claude-sonnet-5-5", "high", "abc-123");
        Assert.Equal(["--effort", "high", "--resume", "abc-123"], resumed.Skip(resumed.ToList().IndexOf("--effort")));
        Assert.Throws<ArgumentException>(() => ClaudeLaunchArguments.BuildChat("m", "low", "--evil"));
    }

    [Fact]
    public void LiveChatFlagNeedsAnExistingFolderAndStandsAlone()
    {
        var ok = LaunchOptions.Parse(["--live-chat", _dir.FullName]);
        Assert.Null(ok.Error);
        Assert.Equal(_dir.FullName, ok.LiveChatRepository);
        Assert.True(ok.NoSave);
        Assert.NotNull(LaunchOptions.Parse(["--live-chat"]).Error);
        Assert.NotNull(LaunchOptions.Parse(["--live-chat", Path.Combine(_dir.FullName, "missing")]).Error);
        Assert.NotNull(LaunchOptions.Parse(["--live-chat", _dir.FullName, "--stress"]).Error);
    }

    [Fact]
    public void LinkedWorktreeLeavesTheRepositoryCheckoutUntouched()
    {
        var repo = Directory.CreateDirectory(Path.Combine(_dir.FullName, "repo")).FullName;
        var git = new GitWorktree(repo);
        git.Run("init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a");
        git.Run("add", "a.txt");
        git.Run("-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-q", "-m", "init");
        var head = git.Run("rev-parse", "HEAD");

        var linked = GitWorktree.CreateLinked(repo, Path.Combine(_dir.FullName, "worktrees"));

        Assert.True(File.Exists(Path.Combine(linked.Path, "a.txt")));
        Assert.StartsWith("relay/", linked.Run("branch", "--show-current").Trim());
        Assert.Equal("main", git.Run("branch", "--show-current").Trim());
        Assert.Equal(head, git.Run("rev-parse", "HEAD"));
        Assert.Empty(git.Run("status", "--porcelain").Trim());
        git.Run("worktree", "remove", "--force", linked.Path);
    }
}
