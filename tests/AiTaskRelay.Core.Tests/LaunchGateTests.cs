using AiTaskRelay.ClaudeCode;
using AiTaskRelay.Codex;
using AiTaskRelay.Harness;
using AiTaskRelay.Platform.Windows;
using Xunit;

namespace AiTaskRelay.Core.Tests;

internal static class TestPermits
{
    internal static readonly ProviderFacts Facts = new("openai", "chatgpt", "subscription", "workspace-write", "on-request");

    internal static LaunchSettings Settings(string model = "fixture-model") => new(
        new Dictionary<string, IReadOnlySet<string>> { [model] = new HashSet<string> { "low", "high" } }, Facts);

    internal static readonly string[] DefaultArguments = [typeof(ContainmentFixture).Assembly.Location];

    internal static LaunchPermit Permit(AgentKind agent, string model, string effort = "low", IReadOnlyList<string>? arguments = null) =>
        LaunchGate.AuthorizeFixture(agent, ContainmentFixture.Dotnet, arguments ?? DefaultArguments, model, effort, Settings(model))!;
}

public sealed class LaunchGateTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("relay-gate").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Make(string name)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, "");
        return path;
    }

    [Theory]
    [InlineData("claude.cmd")]
    [InlineData("claude.bat")]
    [InlineData("claude.ps1")]
    public void RejectsShimsEvenWhenSelected(string name)
    {
        var shim = Make(name);
        Assert.Null(ExecutableResolver.Resolve([shim], shim).Path);
        Assert.Null(ExecutableResolver.Resolve([shim], null).Path);
    }

    [Fact]
    public void ResolvesSingleExeAndPrefersItOverShims()
    {
        var exe = Make("a.exe");
        Make("a.cmd");
        var found = ExecutableResolver.Discover("a", _dir);
        Assert.Equal(2, found.Count);
        Assert.Equal(exe, ExecutableResolver.Resolve(found, null).Path);
    }

    [Fact]
    public void AmbiguousNeedsSelectionAndMissingIsRejected()
    {
        var one = Make("one.exe");
        var two = Make("two.exe");
        var ambiguous = ExecutableResolver.Resolve([one, two], null);
        Assert.Null(ambiguous.Path);
        Assert.Contains("choose", ambiguous.Error);
        Assert.Equal(two, ExecutableResolver.Resolve([one, two], two).Path);
        Assert.Null(ExecutableResolver.Resolve([], null).Path);
        Assert.Null(ExecutableResolver.Resolve([], Path.Combine(_dir, "gone.exe")).Path);
        Assert.Null(ExecutableResolver.Resolve([], "claude.exe").Path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ModelAndEffortMustBeAllowedOnLaunchAndResume(bool resume)
    {
        var exe = Make("p.exe");
        LaunchRequest Request(string? model, string? effort) => new(AgentKind.Claude, resume, exe, model, effort, TestPermits.Facts);
        var settings = TestPermits.Settings();
        var allowed = LaunchGate.Authorize(Request("fixture-model", "high"), settings);
        Assert.Equal(("fixture-model", "high", resume, exe), (allowed.Permit!.Model, allowed.Permit.Effort, allowed.Permit.Resume, allowed.Permit.Executable));
        foreach (var (model, effort) in new (string?, string?)[]
                 { ("other-model", "low"), ("fixture-model", "max"), ("fixture-model", null), (null, "low"), ("", "") })
            Assert.Null(LaunchGate.Authorize(Request(model, effort), settings).Permit);
    }

    [Fact]
    public void UnknownOrUnexpectedProviderFactsBlock()
    {
        var exe = Make("p.exe");
        var settings = TestPermits.Settings();
        GateResult Run(ProviderFacts? facts) => LaunchGate.Authorize(new(AgentKind.Codex, false, exe, "fixture-model", "low", facts), settings);
        Assert.NotNull(Run(TestPermits.Facts).Permit);
        Assert.Null(Run(null).Permit);
        foreach (var facts in new[]
                 {
                     TestPermits.Facts with { Provider = null }, TestPermits.Facts with { Auth = "unknown" },
                     TestPermits.Facts with { Billing = "metered" }, TestPermits.Facts with { Sandbox = "danger-full-access" },
                     TestPermits.Facts with { Approval = "never" }, TestPermits.Facts with { Billing = "" },
                 })
            Assert.Null(Run(facts).Permit);
        // An unconfigured requirement blocks too; a plan label can never stand in for it.
        var unset = settings with { Required = TestPermits.Facts with { Billing = null } };
        Assert.Null(LaunchGate.Authorize(new(AgentKind.Codex, false, exe, "fixture-model", "low", TestPermits.Facts with { Billing = null }), unset).Permit);
    }

    [Fact]
    public void GateRejectsShimExecutable()
    {
        var shim = Make("codex.cmd");
        Assert.Null(LaunchGate.Authorize(new(AgentKind.Codex, false, shim, "fixture-model", "low", TestPermits.Facts), TestPermits.Settings()).Permit);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("session-1")]
    public void ClaudeArgumentsNeverContainFallbackOrBare(string? resume)
    {
        var args = ClaudeLaunchArguments.Build("fixture-model", "low", resume);
        Assert.DoesNotContain("--fallback-model", args);
        Assert.DoesNotContain("--bare", args);
        Assert.False(ClaudeLaunchArguments.HasForbidden(args));
        Assert.Equal(resume is not null, args.Contains("--resume"));
        Assert.Equal("fixture-model", args[args.ToList().IndexOf("--model") + 1]);
        Assert.Equal("low", args[args.ToList().IndexOf("--effort") + 1]);
        Assert.True(ClaudeLaunchArguments.HasForbidden([.. args, "--bare"]));
        Assert.True(ClaudeLaunchArguments.HasForbidden([.. args, "--fallback-model=other"]));
        Assert.Throws<ArgumentException>(() => ClaudeLaunchArguments.Build("m", "low", "--bare"));
    }

    [Theory]
    [InlineData("--bare")]
    [InlineData("--fallback-model")]
    public void AdaptersBlockForbiddenClaudeFlagsMismatchedPermitsAndShimsWithoutLaunching(string flag)
    {
        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var run = new AgentRun(Guid.NewGuid(), fixture.Worktree.Path, "x");
        ClaudeCodeAdapter Claude(ClaudeCodeLaunch launch) => new(lease, launch, (_, _) => Task.FromResult(false), _ => { }, (_, _) => { });
        var permit = TestPermits.Permit(AgentKind.Claude, "fixture-model");
        var good = new ClaudeCodeLaunch(ContainmentFixture.Dotnet, [flag], "fixture-model", "low", permit);
        Assert.Equal(AgentStart.Blocked, Claude(good).Start(run));
        // The permit is for another model, effort or agent: the launch is blocked, not rewritten.
        var args = ClaudeLaunchArguments.Build("fixture-model", "low");
        Assert.Equal(AgentStart.Blocked, Claude(good with { Arguments = args, Model = "other-model" }).Start(run));
        Assert.Equal(AgentStart.Blocked, Claude(good with { Arguments = args, Effort = "high" }).Start(run));
        Assert.Equal(AgentStart.Blocked, Claude(good with { Arguments = args, Executable = Path.Combine(_dir, "x.exe") }).Start(run));
        var codex = new CodexAdapter(lease, new(ContainmentFixture.Dotnet, [], "fixture-model", "low", permit),
            (_, _) => Task.FromResult(false), _ => { }, (_, _) => { });
        Assert.Equal(AgentStart.Blocked, codex.Start(run));
        Assert.Null(codex.Completion);
    }

    [Fact]
    public void BlockedStartFailsTheRunReleasesWriterAndRecordsExecutable()
    {
        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var relay = new TaskCoordinator(fixture.Worktree, lease, new MemoryTaskStore(), new TaskRecord("Go."));
        var blocked = new ClaudeCodeAdapter(lease, new(ContainmentFixture.Dotnet, ["--bare"], "fixture-model", "low",
            TestPermits.Permit(AgentKind.Claude, "fixture-model")), (_, _) => Task.FromResult(false), _ => { }, relay.ObserveTurnEnd);
        Assert.True(relay.Start(blocked));
        Assert.Equal(RunOutcome.Blocked, relay.Task.Outcome);
        Assert.Equal(TaskStage.Failed, relay.Task.Stage);
        Assert.False(lease.IsHeld);
        Assert.Equal(ContainmentFixture.Dotnet, relay.Task.Executable);
    }

    [Fact]
    public void PermitsAreSingleUseAndBoundToOneAgentLaunchAndNeverResume()
    {
        var permit = TestPermits.Permit(AgentKind.Codex, "fixture-model");
        var exe = ContainmentFixture.Dotnet;
        var args = TestPermits.DefaultArguments;
        Assert.False(permit.TryConsume(AgentKind.Claude, exe, args, "fixture-model", "low"));
        Assert.False(permit.TryConsume(AgentKind.Codex, exe, args, "fixture-model", "high"));
        Assert.True(permit.TryConsume(AgentKind.Codex, exe, args, "fixture-model", "low"));
        Assert.False(permit.TryConsume(AgentKind.Codex, exe, args, "fixture-model", "low"));
        Assert.False(LaunchGate.Authorize(new(AgentKind.Codex, true, exe, "fixture-model", "low", TestPermits.Facts), TestPermits.Settings())
            .Permit!.TryConsume(AgentKind.Codex, exe, args, "fixture-model", "low"));
    }

    [Fact]
    public void FixturePermitsCannotAuthorizeRealExecutables()
    {
        foreach (var name in new[] { "codex.exe", "claude.exe", "dotnet.cmd" })
            Assert.Null(LaunchGate.AuthorizeFixture(AgentKind.Codex, Make(name), TestPermits.DefaultArguments, "fixture-model", "low", TestPermits.Settings()));
        Assert.Null(LaunchGate.AuthorizeFixture(AgentKind.Codex, ContainmentFixture.Dotnet, TestPermits.DefaultArguments, "other", "low", TestPermits.Settings()));
        Assert.True(TestPermits.Permit(AgentKind.Codex, "fixture-model").Fixture);
        Assert.False(LaunchGate.Authorize(new(AgentKind.Codex, false, ContainmentFixture.Dotnet, "fixture-model", "low", TestPermits.Facts),
            TestPermits.Settings()).Permit!.Fixture);
    }

    [Fact]
    public void RealPermitNeedsEveryObservedFactIncludingBilling()
    {
        var real = LaunchGate.Authorize(new(AgentKind.Codex, false, ContainmentFixture.Dotnet, "fixture-model", "low", TestPermits.Facts),
            TestPermits.Settings()).Permit!;
        Assert.True(real.Accepts(TestPermits.Facts));
        Assert.False(real.Accepts(null));
        Assert.False(real.Accepts(TestPermits.Facts with { Billing = null }));
        Assert.False(real.Accepts(TestPermits.Facts with { Auth = "apiKey" }));
        Assert.False(real.Accepts(TestPermits.Facts with { Sandbox = null }));
        Assert.False(real.Accepts(TestPermits.Facts with { Approval = "never" }));
        var fixture = TestPermits.Permit(AgentKind.Codex, "fixture-model");
        Assert.True(fixture.Accepts(TestPermits.Facts with { Billing = null }));
        Assert.False(fixture.Accepts(TestPermits.Facts with { Provider = "other" }));
    }

    [Fact]
    public void RealClaudePermitIsBlockedBeforeLaunchBecauseFactsCannotBeVerifiedFirst()
    {
        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var real = LaunchGate.Authorize(new(AgentKind.Claude, false, ContainmentFixture.Dotnet, "fixture-model", "low", TestPermits.Facts),
            TestPermits.Settings()).Permit!;
        var adapter = new ClaudeCodeAdapter(lease, new(ContainmentFixture.Dotnet, ClaudeLaunchArguments.Build("fixture-model", "low"),
            "fixture-model", "low", real), (_, _) => Task.FromResult(false), _ => { }, (_, _) => { });
        Assert.Equal(AgentStart.Blocked, adapter.Start(new(Guid.NewGuid(), fixture.Worktree.Path, "x")));
        Assert.Null(adapter.Completion);
    }

    [Theory]
    [InlineData("metered")]
    public async Task CodexFixtureWithMismatchedAuthDoesNotStartATurn(string scenario)
    {
        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var relay = new TaskCoordinator(fixture.Worktree, lease, new MemoryTaskStore(), new TaskRecord("Go."));
        string[] arguments = [typeof(ContainmentFixture).Assembly.Location, "codex-fake", scenario, fixture.Worktree.Path];
        var mismatched = TestPermits.Permit(AgentKind.Codex, "gpt-6.1-sol", arguments: arguments);
        var codex = new CodexAdapter(lease, new(ContainmentFixture.Dotnet, arguments, "gpt-6.1-sol", "low", mismatched),
            (_, _) => Task.FromResult(true), _ => Assert.Fail("A turn ran."), relay.ObserveTurnEnd);
        Assert.True(relay.Start(codex));
        await codex.Completion!.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(RunOutcome.ProviderFailure, relay.Task.Outcome);
    }

    [Fact]
    public void ValidPermitCannotLaunchADifferentDllOrModifiedArguments()
    {
        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var dll = typeof(ContainmentFixture).Assembly.Location;
        var other = Path.Combine(_dir, "other.dll");
        File.Copy(dll, other);
        string[] approved = [dll, "claude-fake", "success"];
        var permit = TestPermits.Permit(AgentKind.Claude, "fixture-model", arguments: approved);
        var run = new AgentRun(Guid.NewGuid(), fixture.Worktree.Path, "x");
        ClaudeCodeAdapter Claude(params string[] arguments) => new(lease, new(ContainmentFixture.Dotnet, arguments, "fixture-model", "low", permit),
            (_, _) => Task.FromResult(false), _ => { }, (_, _) => { });
        foreach (var arguments in new[]
                 { new[] { other, "claude-fake", "success" }, [dll, "claude-fake", "quota"], [dll, "claude-fake", "success", "extra"], [dll, "claude-fake"] })
        {
            var adapter = Claude(arguments);
            Assert.Equal(AgentStart.Blocked, adapter.Start(run));
            Assert.Null(adapter.Completion);
        }

        // The refusals did not spend the permit; the approved list still matches exactly once.
        Assert.True(permit.TryConsume(AgentKind.Claude, ContainmentFixture.Dotnet, approved, "fixture-model", "low"));
        Assert.False(permit.TryConsume(AgentKind.Claude, ContainmentFixture.Dotnet, approved, "fixture-model", "low"));
        Assert.Equal(AgentStart.Blocked, Claude(approved).Start(run));
        Assert.Null(LaunchGate.AuthorizeFixture(AgentKind.Claude, ContainmentFixture.Dotnet, [Path.Combine(_dir, "missing.dll")], "fixture-model", "low", TestPermits.Settings()));
        Assert.Null(LaunchGate.AuthorizeFixture(AgentKind.Claude, ContainmentFixture.Dotnet, [], "fixture-model", "low", TestPermits.Settings()));
    }
}
