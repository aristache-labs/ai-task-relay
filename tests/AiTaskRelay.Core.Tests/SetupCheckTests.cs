using AiTaskRelay.Desktop;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class SetupCheckTests
{
    private static AgentStatus Status(AgentKind kind, string? exe = "x.exe", bool verified = true, SignInState signIn = SignInState.SignedIn,
        string? sandbox = "ready", params string[] candidates) =>
        new(kind, exe, candidates.Length > 0 ? candidates : exe is null ? [] : [exe], "1.0", verified, "p", signIn, "chatgpt", "info", [], null, null, null, sandbox);

    [Fact]
    public void ReadyMachineIsAllOk()
    {
        var items = SetupCheck.Build(true, Status(AgentKind.Codex), Status(AgentKind.Claude, sandbox: null));
        Assert.All(items, item => Assert.Equal(SetupState.Ok, item.State));
        Assert.Equal(["Git", "Codex CLI", "Claude Code", "Codex sign-in", "Codex Windows sandbox", "Claude sign-in"], items.Select(item => item.Name));
    }

    [Fact]
    public void EachProblemGetsItsOwnAction()
    {
        var items = SetupCheck.Build(false,
            Status(AgentKind.Codex, signIn: SignInState.SignedOut, sandbox: "notConfigured", verified: false),
            Status(AgentKind.Claude, exe: null, candidates: ["a\\claude.exe", "b\\claude.exe"]));

        Assert.Equal(SetupAction.InstallGit, items.Single(item => item.Name == "Git").Action);
        Assert.Equal(SetupState.Warning, items.Single(item => item.Name == "Codex CLI").State);
        Assert.Equal(SetupAction.SignInCodex, items.Single(item => item.Name == "Codex sign-in").Action);
        Assert.Equal(SetupAction.CodexSandbox, items.Single(item => item.Name == "Codex Windows sandbox").Action);
        var claude = items.Single(item => item.Name == "Claude Code");
        Assert.Equal(SetupAction.ChooseExecutable, claude.Action);
        Assert.Contains("b\\claude.exe", claude.Detail);
        Assert.DoesNotContain(items, item => item.Name == "Claude sign-in");
    }

    [Fact]
    public void MissingCliOffersTheOfficialInstaller()
    {
        var items = SetupCheck.Build(true, Status(AgentKind.Codex, exe: null), Status(AgentKind.Claude, exe: null));
        Assert.Equal(SetupCheck.CodexInstall, SetupCheck.InstallCommand(items.Single(item => item.Name == "Codex CLI").Action));
        Assert.Equal(SetupCheck.ClaudeInstall, SetupCheck.InstallCommand(items.Single(item => item.Name == "Claude Code").Action));
        Assert.Null(SetupCheck.InstallCommand(SetupAction.SignInCodex));
    }
}
