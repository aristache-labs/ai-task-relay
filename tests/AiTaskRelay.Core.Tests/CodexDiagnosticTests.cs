using System.Text.Json;
using AiTaskRelay.ClaudeCode;
using AiTaskRelay.Codex;
using AiTaskRelay.Harness;
using AiTaskRelay.Platform.Windows;
using Xunit;

namespace AiTaskRelay.Core.Tests;

/// <summary>Offline: the one-turn Codex diagnostic against a simulated App Server. It models the protocol; it is not the real server.</summary>
public sealed class CodexDiagnosticTests : IDisposable
{
    private const string Prompt = "Reply with exactly RELAY_CODEX_SMOKE_OK and nothing else. Do not use any tools.";
    private static readonly string[] AppServer = ["app-server", "--listen", "stdio://"];
    private readonly string _dir = Directory.CreateTempSubdirectory("relay-codex-diag-").FullName;
    private static readonly Dictionary<string, string> Env = new() { ["CODEX_HOME"] = @"C:\profile", ["SystemRoot"] = @"C:\Windows" };

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Exe
    {
        get
        {
            var path = Path.Combine(_dir, "codex.exe");
            File.WriteAllText(path, "");
            return path;
        }
    }

    private static LaunchPermit FakePermit(CodexRoute route, string[] arguments) =>
        new(AgentKind.Codex, false, ContainmentFixture.Dotnet, arguments, LaunchGate.CodexDiagnosticModel, LaunchGate.CodexDiagnosticEffort,
            new ProviderFacts("openai", "chatgpt", null, "read-only", "on-request"), false, route.Environment, true);

    private static (CodexAdapter Adapter, TaskCoordinator Relay, FixtureScenario Fixture, WindowsWriterLease Lease, List<string> Text) Start(string scenario)
    {
        var fixture = new FixtureScenario();
        var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var relay = new TaskCoordinator(fixture.Worktree, lease, new MemoryTaskStore(), new TaskRecord(Prompt));
        var route = CodexFixtureLaunch.Route(fixture, "codex-profile");
        string[] arguments = [typeof(ContainmentFixture).Assembly.Location, "codex-fake", scenario, fixture.Worktree.Path];
        var text = new List<string>();
        var adapter = new CodexAdapter(lease, new(ContainmentFixture.Dotnet, arguments, LaunchGate.CodexDiagnosticModel, LaunchGate.CodexDiagnosticEffort,
            FakePermit(route, arguments), route), (_, _) => Task.FromResult(false), text.Add, relay.ObserveTurnEnd);
        Assert.True(relay.Start(adapter));
        return (adapter, relay, fixture, lease, text);
    }

    [Theory]
    [InlineData("diag-ok", 1)]
    [InlineData("diag-split", 2)]
    public async Task OneTextTurnCompletesAndRelayReceivesTheExactMarkerWithNoToolOrWorkspaceChange(string scenario, int deltas)
    {
        var (adapter, relay, fixture, lease, text) = Start(scenario);
        using (fixture)
        using (lease)
        {
            await adapter.Completion!.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Null(adapter.Refusal);
            Assert.True(adapter.TurnStartSent);
            Assert.Equal(RunOutcome.Completed, relay.Task.Outcome);
            Assert.Equal(deltas, text.Count);
            Assert.Equal("RELAY_CODEX_SMOKE_OK", string.Concat(text));
            Assert.False(adapter.ToolInvocationObserved);
            // The only untracked file is the fake server's own turn-start marker, not a change made by a tool.
            Assert.Equal("?? turn-start.received", fixture.Worktree.Run("status", "--porcelain").Trim());
            await CodexRouteTests.Exit(relay, lease);
        }
    }

    [Fact]
    public async Task AReplyWithExtraTextIsReceivedAsIsSoTheExactMatchFails()
    {
        var (adapter, relay, fixture, lease, text) = Start("diag-wrong");
        using (fixture)
        using (lease)
        {
            await adapter.Completion!.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.NotEqual("RELAY_CODEX_SMOKE_OK", string.Concat(text));
            await CodexRouteTests.Exit(relay, lease);
        }
    }

    [Theory]
    [InlineData("diag-credits", "hasCredits=false")]
    [InlineData("diag-unlimited", "unlimited=false")]
    [InlineData("diag-nocredits", "did not report a credit balance")]
    [InlineData("diag-managed", "does not permit the read-only sandbox")]
    [InlineData("diag-model", "not in the server's model list")]
    [InlineData("diag-sandbox", "effective sandbox is not read-only")]
    [InlineData("diag-network", "effective sandbox is not read-only")]
    [InlineData("diag-nonet", "effective sandbox is not read-only")]
    [InlineData("diag-approvalpolicy", "approval policy is not on-request")]
    [InlineData("diag-provider", "not the built-in openai provider")]
    public async Task AnyMissingOrContradictoryFactStopsBeforeTurnStart(string scenario, string reason)
    {
        var (adapter, relay, fixture, lease, _) = Start(scenario);
        using (fixture)
        using (lease)
        {
            await adapter.Completion!.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Contains(reason, adapter.Refusal);
            Assert.False(adapter.TurnStartSent);
            Assert.False(File.Exists(Path.Combine(fixture.Worktree.Path, "turn-start.received")));
            Assert.Equal(RunOutcome.ProviderFailure, relay.Task.Outcome);
            await CodexRouteTests.Exit(relay, lease);
        }
    }

    [Theory]
    [InlineData("diag-tool")]
    [InlineData("diag-approval")]
    public async Task AToolItemOrApprovalRequestIsDeclinedInterruptedAndFailsTheSmokeTest(string scenario)
    {
        var (adapter, relay, fixture, lease, text) = Start(scenario);
        using (fixture)
        using (lease)
        {
            await adapter.Completion!.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(adapter.ToolInvocationObserved);
            Assert.Equal(RunOutcome.Interrupted, relay.Task.Outcome);
            Assert.Empty(text);
            await CodexRouteTests.Exit(relay, lease);
        }
    }

    [Theory]
    [InlineData(false, "0", false, null)]
    [InlineData(false, "0.00", false, null)]
    [InlineData(true, "0", false, "hasCredits=false")]
    [InlineData(false, "1.25", false, "zero credit balance")]
    [InlineData(false, "0", true, "unlimited=false")]
    [InlineData(false, "not a number", false, "zero credit balance")]
    public void OnlyAServerReportedZeroBalanceWithNoCreditsAndNotUnlimitedPasses(bool has, string balance, bool unlimited, string? reason)
    {
        var json = JsonSerializer.Serialize(new { rateLimits = new { credits = new { hasCredits = has, unlimited, balance } } });
        using var document = JsonDocument.Parse(json);
        var result = CodexRoute.CheckZeroCredits(document.RootElement);
        if (reason is null)
            Assert.Null(result);
        else
            Assert.Contains(reason, result);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"rateLimits":{}}""")]
    [InlineData("""{"rateLimits":{"credits":null}}""")]
    [InlineData("""{"rateLimits":{"credits":{"balance":"0"}}}""")]
    [InlineData("""{"rateLimits":{"credits":{"hasCredits":false,"unlimited":false}}}""")]
    [InlineData("""{"rateLimits":{"credits":{"hasCredits":false,"unlimited":false,"balance":0}}}""")]
    public void MissingOrMalformedCreditEvidenceBlocks(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.NotNull(CodexRoute.CheckZeroCredits(document.RootElement));
    }

    [Fact]
    public void ReadOnlyIsAcceptedInTheConfigOnlyForTheDiagnosticAndManagedPolicyMustPermitIt()
    {
        using var config = JsonDocument.Parse("""{"config":{"sandbox_mode":"read-only"}}""");
        Assert.Contains(CodexRoute.EvaluateConfig(config.RootElement, diagnostic: true), f => f is { Name: "sandbox", State: FindingState.Observed });
        Assert.Contains(CodexRoute.EvaluateConfig(config.RootElement), f => f is { Name: "sandbox", State: FindingState.Blocked });
        using var danger = JsonDocument.Parse("""{"config":{"sandbox_mode":"danger-full-access"}}""");
        Assert.Contains(CodexRoute.EvaluateConfig(danger.RootElement, diagnostic: true), f => f is { Name: "sandbox", State: FindingState.Blocked });

        using var onlyWrite = JsonDocument.Parse("""{"requirements":{"allowedSandboxModes":["workspace-write"]}}""");
        Assert.Null(CodexRoute.CheckRequirements(onlyWrite.RootElement));
        Assert.Contains("read-only", CodexRoute.CheckRequirements(onlyWrite.RootElement, "read-only"));
    }

    [Fact]
    public void ThePermitIsCreatedOnlyForTheExactCodexLaunchAndClaimsNoBilling()
    {
        var permit = Assert.IsType<LaunchPermit>(LaunchGate.AuthorizeCodexDiagnostic(Exe, AppServer, Env));
        Assert.True(permit.Diagnostic);
        Assert.False(permit.Fixture);
        Assert.Null(permit.Required.Billing);
        Assert.False(permit.Accepts(new ProviderFacts("openai", "chatgpt", "subscription", "read-only", "on-request")));
        Assert.Null(LaunchGate.AuthorizeCodexDiagnostic(Path.Combine(_dir, "codex.cmd"), AppServer, Env));
        Assert.Null(LaunchGate.AuthorizeCodexDiagnostic(ContainmentFixture.Dotnet, AppServer, Env));
        Assert.Null(LaunchGate.AuthorizeCodexDiagnostic(Exe, ["app-server"], Env));
        Assert.Null(LaunchGate.AuthorizeCodexDiagnostic(Exe, [.. AppServer, "--extra"], Env));
        Assert.Null(LaunchGate.AuthorizeCodexDiagnostic(Exe, AppServer, new Dictionary<string, string> { ["SystemRoot"] = "x" }));
        Assert.Null(LaunchGate.AuthorizeCodexDiagnostic(Exe, AppServer, new Dictionary<string, string> { ["CODEX_HOME"] = "relative" }));
    }

    [Theory]
    [InlineData("OPENAI_API_KEY")]
    [InlineData("CODEX_API_KEY")]
    [InlineData("CODEX_ACCESS_TOKEN")]
    [InlineData("OPENAI_BASE_URL")]
    [InlineData("CODEX_REFRESH_TOKEN_URL_OVERRIDE")]
    [InlineData("HTTPS_PROXY")]
    [InlineData("ANTHROPIC_API_KEY")]
    public void ProviderKeyEndpointOrProxyVariablesRefuseThePermitWithoutReadingValues(string name) =>
        Assert.Null(LaunchGate.AuthorizeCodexDiagnostic(Exe, AppServer, new Dictionary<string, string>(Env) { [name] = "synthetic-not-real" }));

    [Fact]
    public void ThePermitIsSingleUseBoundToItsLaunchAndCannotStartClaudeOrSkipTheRegularGate()
    {
        var exe = Exe;
        var permit = LaunchGate.AuthorizeCodexDiagnostic(exe, AppServer, Env)!;
        Assert.False(permit.TryConsume(AgentKind.Claude, exe, AppServer, Env, LaunchGate.CodexDiagnosticModel, "low"));
        Assert.False(permit.TryConsume(AgentKind.Codex, exe, AppServer, Env, "gpt-other", "low"));
        Assert.False(permit.TryConsume(AgentKind.Codex, exe, AppServer, Env, LaunchGate.CodexDiagnosticModel, "high"));
        Assert.False(permit.TryConsume(AgentKind.Codex, exe, AppServer, new Dictionary<string, string>(Env) { ["PATH"] = "x" }, LaunchGate.CodexDiagnosticModel, "low"));
        Assert.True(permit.TryConsume(AgentKind.Codex, exe, AppServer, Env, LaunchGate.CodexDiagnosticModel, "low"));
        Assert.False(permit.TryConsume(AgentKind.Codex, exe, AppServer, Env, LaunchGate.CodexDiagnosticModel, "low"));

        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var claude = new ClaudeCodeAdapter(lease, new(exe, ClaudeLaunchArguments.BuildDiagnostic(), "default", "default",
            LaunchGate.AuthorizeCodexDiagnostic(exe, AppServer, Env)!), (_, _) => Task.FromResult(false), _ => { }, (_, _) => { });
        Assert.Equal(AgentStart.Blocked, claude.Start(new AgentRun(Guid.NewGuid(), fixture.Worktree.Path, "x")));
    }
}
