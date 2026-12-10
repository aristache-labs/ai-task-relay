using System.Text.Json;
using AiTaskRelay.Codex;
using AiTaskRelay.Harness;
using AiTaskRelay.Platform.Windows;
using Xunit;

namespace AiTaskRelay.Core.Tests;

internal static class CodexFixtureLaunch
{
    internal const string Model = "gpt-6.1-sol";

    /// <summary>A fake App Server launch on a dedicated fixture profile, with a fixture permit bound to all of it.</summary>
    internal static CodexLaunch Create(FixtureScenario fixture, string scenario, Func<string, string?>? readParent = null)
    {
        var route = Route(fixture, "codex-profile", readParent);
        string[] arguments = [typeof(ContainmentFixture).Assembly.Location, "codex-fake", scenario, fixture.Worktree.Path];
        var permit = LaunchGate.AuthorizeFixture(AgentKind.Codex, ContainmentFixture.Dotnet, arguments, Model, "low",
            TestPermits.Settings(Model), route.Environment)!;
        return new(ContainmentFixture.Dotnet, arguments, Model, "low", permit, route);
    }

    internal static CodexRoute Route(FixtureScenario fixture, string profile, Func<string, string?>? readParent = null)
    {
        var home = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, profile)).FullName;
        return CodexRoute.Create(CodexRoute.SupportedVersion, home, Path.Combine(fixture.DirectoryPath, "default-home"),
            readParent ?? Environment.GetEnvironmentVariable).Route!;
    }
}

[CollectionDefinition(nameof(ProcessEnvironment), DisableParallelization = true)]
public sealed class ProcessEnvironment;

public sealed class CodexRouteTests
{
    // Synthetic values only. Tests assert that none of them reach the child, a refusal, or the reader.
    private const string Synthetic = "relay-synthetic-not-a-credential";
    private static readonly string[] ProviderVariables =
    [
        "OPENAI_API_KEY", "CODEX_API_KEY", "CODEX_ACCESS_TOKEN", "CODEX_HOME", "OPENAI_BASE_URL", "OPENAI_ORGANIZATION",
        "OPENAI_PROJECT", "CODEX_REFRESH_TOKEN_URL_OVERRIDE", "CODEX_OSS_BASE_URL", "HTTPS_PROXY",
    ];

    [Fact]
    public void ChildEnvironmentReadsOnlyAllowlistedNamesAndForcesTheProfile()
    {
        using var fixture = new FixtureScenario();
        var parent = ProviderVariables.ToDictionary(name => name, _ => Synthetic);
        parent["SystemRoot"] = @"C:\Windows";
        var requested = new List<string>();
        var route = CodexFixtureLaunch.Route(fixture, "codex-profile", name =>
        {
            requested.Add(name);
            return parent.GetValueOrDefault(name);
        });

        Assert.Equal(CodexRoute.InheritedVariables, requested);
        Assert.Empty(requested.Intersect(ProviderVariables, StringComparer.OrdinalIgnoreCase));
        Assert.DoesNotContain(route.Environment.Values, value => value.Contains(Synthetic, StringComparison.Ordinal));
        Assert.Equal(route.CodexHome, route.Environment["CODEX_HOME"]);
        Assert.Equal(@"C:\Windows", route.Environment["SystemRoot"]);
        Assert.Equal(2, route.Environment.Count);
    }

    [Fact]
    public void RouteRequiresTheVerifiedVersionAndADedicatedExistingProfile()
    {
        using var fixture = new FixtureScenario();
        var profile = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "p")).FullName;
        string? Read(string _) => null;
        Assert.NotNull(CodexRoute.Create("0.167.0", profile, Path.Combine(fixture.DirectoryPath, "d"), Read).Route);
        Assert.Null(CodexRoute.Create("0.166.0", profile, Path.Combine(fixture.DirectoryPath, "d"), Read).Route);
        Assert.Null(CodexRoute.Create("0.167.1", profile, Path.Combine(fixture.DirectoryPath, "d"), Read).Route);
        Assert.Null(CodexRoute.Create("0.167.0", profile + Path.DirectorySeparatorChar, profile, Read).Route);
        Assert.Null(CodexRoute.Create("0.167.0", Path.Combine(fixture.DirectoryPath, "missing"), "x", Read).Route);
        Assert.Null(CodexRoute.Create("0.167.0", "relative", "x", Read).Route);
    }

    [Theory]
    [InlineData("""{"requiresOpenaiAuth":true,"account":{"type":"chatgpt","planType":"plus"}}""", true)]
    [InlineData("""{"requiresOpenaiAuth":true,"account":{"type":"chatgpt"}}""", true)]
    [InlineData("""{"requiresOpenaiAuth":true,"account":{"type":"apiKey"}}""", false)]
    [InlineData("""{"requiresOpenaiAuth":true,"account":{"type":"amazonBedrock"}}""", false)]
    [InlineData("""{"requiresOpenaiAuth":true,"account":null}""", false)]
    [InlineData("""{"requiresOpenaiAuth":false,"account":{"type":"chatgpt"}}""", false)]
    [InlineData("""{"account":{"type":"chatgpt"}}""", false)]
    [InlineData("""{"requiresOpenaiAuth":true,"account":{"planType":"plus"}}""", false)]
    public void AccountMustBeAChatGptLoginAndAPlanLabelProvesNothing(string json, bool accepted) =>
        Assert.Equal(accepted, CodexRoute.CheckAccount(Parse(json)) is null);

    [Theory]
    [InlineData("""{"model_provider":"openai","forced_login_method":"chatgpt"}""", true)]
    [InlineData("""{"model_provider":null,"forced_login_method":"chatgpt","openai_base_url":null,"model_providers":{"corp":{}}}""", true)]
    [InlineData("""{"forced_login_method":"chatgpt"}""", true)]
    [InlineData("""{"model_provider":"corp","forced_login_method":"chatgpt"}""", false)]
    [InlineData("""{"model_provider":7,"forced_login_method":"chatgpt"}""", false)]
    [InlineData("""{"model_provider":"openai"}""", false)]
    [InlineData("""{"model_provider":"openai","forced_login_method":"api"}""", false)]
    [InlineData("""{"forced_login_method":"chatgpt","openai_base_url":"https://example.invalid"}""", false)]
    [InlineData("""{"forced_login_method":"chatgpt","chatgpt_base_url":"https://example.invalid"}""", false)]
    [InlineData("""{"forced_login_method":"chatgpt","chatgpt_base_url":null}""", false)]
    [InlineData("""{"forced_login_method":"chatgpt","profile":"work"}""", false)]
    [InlineData("""{"forced_login_method":"chatgpt","model_providers":{"openai":{}}}""", false)]
    [InlineData("""{"forced_login_method":"chatgpt","model_providers":[]}""", false)]
    public void ConfigMustUseTheBuiltInProviderForcedChatGptLoginAndNoEndpointOverride(string config, bool accepted)
    {
        // The inline JSON overrides a complete, valid base; a null value removes that key from the base.
        var merged = System.Text.Json.Nodes.JsonNode.Parse("""{"chatgpt_base_url":"https://chatgpt.com/backend-api/","sandbox_mode":"workspace-write","approval_policy":"on-request","sandbox_workspace_write":{"network_access":false}}""")!.AsObject();
        foreach (var (key, value) in System.Text.Json.Nodes.JsonNode.Parse(config)!.AsObject().ToList())
        {
            merged.Remove(key);
            merged[key] = value?.DeepClone();
        }

        Assert.Equal(accepted, CodexRoute.CheckConfig(Parse($$"""{"config":{{merged.ToJsonString()}}}""")) is null);
        Assert.NotNull(CodexRoute.CheckConfig(Parse("{}")));
    }

    [Theory]
    [InlineData("https://chatgpt.com/backend-api/", EndpointClass.Official)]
    [InlineData("https://chatgpt.com/backend-api", EndpointClass.Different)]
    [InlineData("http://chatgpt.com/backend-api/", EndpointClass.Different)]
    [InlineData("https://chatgpt.com:8443/backend-api/", EndpointClass.Different)]
    [InlineData("https://chatgpt.com/backend-api/codex", EndpointClass.Different)]
    [InlineData("https://chatgpt.com/backend-api/?x=1", EndpointClass.Different)]
    [InlineData("https://chatgpt.com/backend-api/#frag", EndpointClass.Different)]
    [InlineData("https://user:pw@chatgpt.com/backend-api/", EndpointClass.Different)]
    [InlineData("https://chatgpt.com.example.invalid/backend-api/", EndpointClass.Different)]
    [InlineData("https://chatgpt.co/backend-api/", EndpointClass.Different)]
    [InlineData("https://gov.chatgpt.com/backend-api/", EndpointClass.Different)]
    [InlineData("HTTPS://CHATGPT.COM/backend-api/", EndpointClass.Different)]
    [InlineData("https://chatgpt.com/backend-api/ ", EndpointClass.Different)]
    [InlineData("not a url", EndpointClass.Unverified)]
    [InlineData("", EndpointClass.Unverified)]
    public void BackendEndpointIsOfficialOnlyWhenItEqualsTheExactPackagedDefault(string url, EndpointClass expected) =>
        Assert.Equal(expected, CodexRoute.ClassifyBackendBaseUrl(JsonDocument.Parse(JsonSerializer.Serialize(url)).RootElement));

    [Fact]
    public void BackendEndpointThatIsNotATextValueIsUnverified()
    {
        Assert.Equal(EndpointClass.Unverified, CodexRoute.ClassifyBackendBaseUrl(null));
        Assert.Equal(EndpointClass.Unverified, CodexRoute.ClassifyBackendBaseUrl(Parse("null")));
        Assert.Equal(EndpointClass.Unverified, CodexRoute.ClassifyBackendBaseUrl(Parse("7")));
        Assert.Equal(EndpointClass.Unverified, CodexRoute.ClassifyBackendBaseUrl(Parse("""{"a":1}""")));
    }

    [Fact]
    public void ServerDefaultWithNoLayerOriginIsOfficialAndAnExplicitLayerIsReportedAsSuch()
    {
        const string config = """{"config":{"model_provider":"openai","forced_login_method":"chatgpt","chatgpt_base_url":"https://chatgpt.com/backend-api/","sandbox_mode":"workspace-write","approval_policy":"on-request","sandbox_workspace_write":{"network_access":false}}""";
        var defaulted = CodexRoute.EvaluateConfig(Parse(config + ",\"origins\":{}}"));
        Assert.All(defaulted, finding => Assert.Equal(FindingState.Observed, finding.State));
        Assert.Contains("packaged default", defaulted.Single(f => f.Name == "ChatGPT backend endpoint").Detail);
        var explicitLayer = CodexRoute.EvaluateConfig(Parse(config + ",\"origins\":{\"chatgpt_base_url\":{}}}"));
        Assert.Contains("configuration layer", explicitLayer.Single(f => f.Name == "ChatGPT backend endpoint").Detail);
    }

    [Fact]
    public void SeveralIndependentFailuresAreAllReportedAndNoDetailEchoesAValue()
    {
        var findings = CodexRoute.EvaluateConfig(Parse("""
            {"config":{"model_provider":"corp-secret-id","forced_login_method":"api","chatgpt_base_url":"http://chatgpt.com:8080/backend-api/?token=abc",
            "openai_base_url":"https://example.invalid/v1","sandbox_mode":"danger-full-access","approval_policy":"never",
            "sandbox_workspace_write":{"network_access":true}}}
            """));

        Assert.Equal(7, findings.Count);
        Assert.All(findings, finding => Assert.Equal(FindingState.Blocked, finding.State));
        var text = string.Join(' ', findings.Select(finding => finding.Detail));
        foreach (var leaked in new[] { "corp-secret-id", "example.invalid", "token=abc", "8080", "danger-full-access" })
            Assert.DoesNotContain(leaked, text, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingEvidenceIsUnavailableAndStillKeepsTheGateClosed()
    {
        var findings = CodexRoute.EvaluateConfig(Parse("""{"config":{}}"""));
        Assert.Equal(FindingState.Unavailable, findings.Single(f => f.Name == "ChatGPT backend endpoint").State);
        Assert.Equal(FindingState.Unavailable, findings.Single(f => f.Name == "sandbox").State);
        Assert.Equal(FindingState.Unavailable, findings.Single(f => f.Name == "approval policy").State);
        Assert.Equal(FindingState.Unavailable, findings.Single(f => f.Name == "command network access").State);
        Assert.Equal(FindingState.Unavailable, findings.Single(f => f.Name == "forced login method").State);
        Assert.NotNull(CodexRoute.CheckConfig(Parse("""{"config":{}}""")));
        Assert.Equal(FindingState.Unavailable, Assert.Single(CodexRoute.EvaluateConfig(Parse("{}"))).State);
    }

    [Theory]
    [InlineData("""{"sandbox_mode":"read-only"}""")]
    [InlineData("""{"sandbox_mode":"danger-full-access"}""")]
    [InlineData("""{"sandbox_mode":null}""")]
    [InlineData("""{"approval_policy":"never"}""")]
    [InlineData("""{"approval_policy":null}""")]
    [InlineData("""{"sandbox_workspace_write":{"network_access":true}}""")]
    [InlineData("""{"sandbox_workspace_write":{}}""")]
    [InlineData("""{"sandbox_workspace_write":null}""")]
    public void ConfigWithUnexpectedOrUnknownSandboxApprovalOrCommandNetworkBlocks(string overrides)
    {
        var merged = System.Text.Json.Nodes.JsonNode.Parse("""{"forced_login_method":"chatgpt","chatgpt_base_url":"https://chatgpt.com/backend-api/","sandbox_mode":"workspace-write","approval_policy":"on-request","sandbox_workspace_write":{"network_access":false}}""")!.AsObject();
        Assert.Null(CodexRoute.CheckConfig(Parse($$"""{"config":{{merged.ToJsonString()}}}""")));
        foreach (var (key, value) in System.Text.Json.Nodes.JsonNode.Parse(overrides)!.AsObject().ToList())
        {
            merged.Remove(key);
            merged[key] = value?.DeepClone();
        }

        Assert.NotNull(CodexRoute.CheckConfig(Parse($$"""{"config":{{merged.ToJsonString()}}}""")));
    }

    [Theory]
    [InlineData("""{"rateLimits":{"credits":{"hasCredits":false,"unlimited":false,"balance":"0"}}}""", "hasCredits=false; balance=0")]
    [InlineData("""{"rateLimits":{"credits":{"hasCredits":true,"balance":"12"}}}""", "hasCredits=true; balance=12; unlimited=not returned")]
    [InlineData("""{"rateLimits":{}}""", "did not return")]
    [InlineData("""{"rateLimits":{"credits":null}}""", "did not return")]
    [InlineData("""{}""", "did not return")]
    public void CreditsAreReportedOnlyWhenTheServerReturnsThemAndNeverAsAGuarantee(string json, string expected) =>
        Assert.Contains(expected, CodexRoute.DescribeCredits(Parse(json)));

    [Theory]
    [InlineData("""{"requirements":null}""", true)]
    [InlineData("""{"requirements":{"allowedLoginMethods":["chatgpt","api"],"allowedSandboxModes":["workspace-write"],"allowedApprovalPolicies":["on-request","never"],"modelProvider":"openai"}}""", true)]
    [InlineData("""{"requirements":{"allowedLoginMethods":["api"]}}""", false)]
    [InlineData("""{"requirements":{"allowedLoginMethods":[]}}""", false)]
    [InlineData("""{"requirements":{"modelProvider":"corp"}}""", false)]
    [InlineData("""{"requirements":{"modelProviders":{"openai":{"base_url":"https://example.invalid"}}}}""", false)]
    [InlineData("""{"requirements":{"chatgptBaseUrl":"https://example.invalid"}}""", false)]
    [InlineData("""{"requirements":{"allowedSandboxModes":["read-only"]}}""", false)]
    [InlineData("""{"requirements":{"allowedApprovalPolicies":["never"]}}""", false)]
    [InlineData("""{"requirements":{"allowedLoginMethods":"chatgpt"}}""", false)]
    [InlineData("""{"requirements":[]}""", false)]
    [InlineData("""{}""", false)]
    public void ManagedRequirementsArePreservedAndMayOnlyPermitTheRoute(string json, bool accepted) =>
        Assert.Equal(accepted, CodexRoute.CheckRequirements(Parse(json)) is null);

    [Fact]
    public void InitializeMustReportThisProfileAndThisVersion()
    {
        using var fixture = new FixtureScenario();
        var route = CodexFixtureLaunch.Route(fixture, "codex-profile");
        string Json(string? home, string agent) => JsonSerializer.Serialize(new { codexHome = home, userAgent = agent });
        var good = "codex_cli_rs/0.167.0 (Windows 10.0; x86_64)";
        Assert.Null(route.CheckInitialize(Parse(Json(route.CodexHome, good))));
        Assert.Null(route.CheckInitialize(Parse(Json(route.CodexHome.ToUpperInvariant() + Path.DirectorySeparatorChar, good))));
        Assert.NotNull(route.CheckInitialize(Parse(Json(Path.Combine(fixture.DirectoryPath, "other"), good))));
        Assert.NotNull(route.CheckInitialize(Parse(Json(null, good))));
        foreach (var agent in new[] { "codex_cli_rs/0.166.0", "codex_cli_rs/0.167.01", "codex_cli_rs/0.167.0.1", "0.167.0", "" })
            Assert.NotNull(route.CheckInitialize(Parse(Json(route.CodexHome, agent))));
    }

    [Theory]
    [InlineData("metered", "ChatGPT authentication route")]
    [InlineData("route-signed-out", "ChatGPT authentication route")]
    [InlineData("route-version", "0.167.0")]
    [InlineData("route-custom-provider", "custom model provider")]
    [InlineData("route-base-url", "openai_base_url")]
    [InlineData("route-provider-override", "built-in openai provider")]
    [InlineData("route-not-forced", "force ChatGPT login")]
    [InlineData("route-missing-config", "not reported")]
    [InlineData("route-sandbox", "sandbox mode")]
    [InlineData("route-approval", "approval policy")]
    [InlineData("route-network", "network access")]
    [InlineData("route-endpoint-different", "different from the official")]
    [InlineData("route-endpoint-malformed", "could not be verified")]
    [InlineData("route-endpoint-missing", "could not be verified")]
    [InlineData("route-multi", "different from the official")]
    [InlineData("route-managed-api", "permit ChatGPT login")]
    [InlineData("route-managed-sandbox", "workspace-write")]
    [InlineData("permissions", "sandbox")]
    public async Task FakeServerEvidenceThatIsMissingOrContradictoryBlocksBeforeTurnStart(string scenario, string reason)
    {
        var (codex, relay, fixture, lease) = Start(scenario);
        using (fixture)
        using (lease)
        {
            await codex.Completion!.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(RunOutcome.ProviderFailure, relay.Task.Outcome);
            Assert.Contains(reason, codex.Refusal);
            Assert.DoesNotContain("example.invalid", codex.Refusal);
            Assert.False(File.Exists(Path.Combine(fixture.Worktree.Path, "turn-start.received")));
            await Exit(relay, lease);
        }
    }

    [Fact]
    public async Task VerifiedRouteOnAFixturePermitReachesTurnStartWithManagedPolicyPreserved()
    {
        var (codex, relay, fixture, lease) = Start("route-managed-ok");
        using (fixture)
        using (lease)
        {
            await codex.Completion!.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Null(codex.Refusal);
            Assert.True(File.Exists(Path.Combine(fixture.Worktree.Path, "turn-start.received")));
            Assert.Equal(RunOutcome.ConfirmedQuota, relay.Task.Outcome);
            await Exit(relay, lease);
        }
    }

    [Fact]
    public async Task VerifiedRouteStillCannotOpenARealPermitBecauseBillingIsUnproven()
    {
        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var relay = new TaskCoordinator(fixture.Worktree, lease, new MemoryTaskStore(), new TaskRecord("Edit the fixture."));
        var launch = CodexFixtureLaunch.Create(fixture, "route-managed-ok");
        var real = LaunchGate.Authorize(new(AgentKind.Codex, false, launch.Executable, launch.Model, launch.Effort, TestPermits.Facts,
            launch.Arguments, launch.Route.Environment), TestPermits.Settings(launch.Model)).Permit!;
        Assert.False(real.Fixture);
        var codex = new CodexAdapter(lease, launch with { Permit = real }, (_, _) => Task.FromResult(false), _ => { }, relay.ObserveTurnEnd);
        Assert.True(relay.Start(codex));
        await codex.Completion!.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Contains("billing route", codex.Refusal);
        Assert.False(File.Exists(Path.Combine(fixture.Worktree.Path, "turn-start.received")));
        await Exit(relay, lease);
    }

    [Fact]
    public void PermitIsBoundToTheProfileAndEnvironment()
    {
        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var launch = CodexFixtureLaunch.Create(fixture, "route-managed-ok");
        var other = CodexFixtureLaunch.Route(fixture, "another-profile");
        var run = new AgentRun(Guid.NewGuid(), fixture.Worktree.Path, "x");
        CodexAdapter Adapter(CodexLaunch value) => new(lease, value, (_, _) => Task.FromResult(false), _ => { }, (_, _) => { });

        Assert.Equal(AgentStart.Blocked, Adapter(launch with { Route = other }).Start(run));
        var inherited = LaunchGate.AuthorizeFixture(AgentKind.Codex, launch.Executable, launch.Arguments, launch.Model, launch.Effort,
            TestPermits.Settings(launch.Model))!;
        Assert.Equal(AgentStart.Blocked, Adapter(launch with { Permit = inherited }).Start(run));
        Assert.True(launch.Permit.TryConsume(AgentKind.Codex, launch.Executable, launch.Arguments, launch.Route.Environment, launch.Model, launch.Effort));
        Assert.False(launch.Permit.TryConsume(AgentKind.Codex, launch.Executable, launch.Arguments, launch.Route.Environment, launch.Model, launch.Effort));
    }

    private static (CodexAdapter, TaskCoordinator, FixtureScenario, WindowsWriterLease) Start(string scenario)
    {
        var fixture = new FixtureScenario();
        var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var relay = new TaskCoordinator(fixture.Worktree, lease, new MemoryTaskStore(), new TaskRecord("Edit the fixture."));
        var codex = new CodexAdapter(lease, CodexFixtureLaunch.Create(fixture, scenario), (_, _) => Task.FromResult(false),
            _ => { }, relay.ObserveTurnEnd);
        Assert.True(relay.Start(codex));
        return (codex, relay, fixture, lease);
    }

    internal static async Task Exit(TaskCoordinator relay, WindowsWriterLease lease)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!lease.ObserveExit(relay.Task.RunId!.Value))
            await Task.Delay(25, timeout.Token);
        Assert.True(relay.ObserveWriterExit());
    }

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}

[Collection(nameof(ProcessEnvironment))]
public sealed class CodexRouteEnvironmentTests
{
    [Fact]
    public async Task SyntheticProviderKeysAndOverridesInRelaysEnvironmentNeverReachTheChild()
    {
        const string synthetic = "relay-synthetic-not-a-credential";
        string[] names = ["OPENAI_API_KEY", "CODEX_API_KEY", "CODEX_ACCESS_TOKEN", "OPENAI_BASE_URL", "CODEX_OSS_BASE_URL"];
        var saved = names.Append("CODEX_HOME").ToDictionary(name => name, Environment.GetEnvironmentVariable);
        using var fixture = new FixtureScenario();
        try
        {
            foreach (var name in names)
                Environment.SetEnvironmentVariable(name, synthetic);
            Environment.SetEnvironmentVariable("CODEX_HOME", Path.Combine(fixture.DirectoryPath, "default-home"));

            using var lease = new WindowsWriterLease(fixture.Worktree.Path);
            var relay = new TaskCoordinator(fixture.Worktree, lease, new MemoryTaskStore(), new TaskRecord("Edit the fixture."));
            var launch = CodexFixtureLaunch.Create(fixture, "route-managed-ok");
            Assert.DoesNotContain(launch.Route.Environment.Values, value => value.Contains(synthetic, StringComparison.Ordinal));
            var codex = new CodexAdapter(lease, launch, (_, _) => Task.FromResult(false), _ => { }, relay.ObserveTurnEnd);
            Assert.True(relay.Start(codex));
            await codex.Completion!.WaitAsync(TimeSpan.FromSeconds(15));

            // The fake reports apiKey if any credential variable reached it, and its own CODEX_HOME in initialize.
            Assert.Null(codex.Refusal);
            Assert.True(File.Exists(Path.Combine(fixture.Worktree.Path, "turn-start.received")));
            await CodexRouteTests.Exit(relay, lease);
        }
        finally
        {
            foreach (var (name, value) in saved)
                Environment.SetEnvironmentVariable(name, value);
        }
    }
}
