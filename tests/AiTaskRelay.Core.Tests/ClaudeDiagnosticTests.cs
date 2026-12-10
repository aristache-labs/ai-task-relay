using AiTaskRelay.ClaudeCode;
using AiTaskRelay.Harness;
using Xunit;

namespace AiTaskRelay.Core.Tests;

/// <summary>Offline: the diagnostic permit's gate and argument list. Nothing here launches a real provider.</summary>
public sealed class ClaudeDiagnosticTests : IDisposable
{
    private static readonly ClaudeDiagnosticEvidence Good = new(LaunchGate.ClaudeDiagnosticVersion, true, "claude.ai", false, false, false);
    private static readonly Dictionary<string, string> Env = new() { ["SystemRoot"] = "C:\\Windows", ["USERPROFILE"] = "C:\\Users\\x" };
    private readonly string _dir = Directory.CreateTempSubdirectory("relay-claude-diag-").FullName;
    private string Exe => Path.Combine(_dir, "claude.exe");

    public ClaudeDiagnosticTests() => File.WriteAllText(Exe, "");
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private LaunchPermit? Authorize(ClaudeDiagnosticEvidence? evidence = null, IReadOnlyList<string>? arguments = null,
        Dictionary<string, string>? env = null, string? executable = null) =>
        LaunchGate.AuthorizeClaudeDiagnostic(executable ?? Exe, arguments ?? ClaudeLaunchArguments.BuildDiagnostic(), env ?? Env, evidence ?? Good);

    [Fact]
    public void DiagnosticArgumentsIsolateTheSessionAndNeverUseForbiddenOrBypassFlags()
    {
        var args = ClaudeLaunchArguments.BuildDiagnostic();
        Assert.False(ClaudeLaunchArguments.HasForbidden(args));
        Assert.Contains("--safe-mode", args);
        Assert.Equal("", args[args.ToList().IndexOf("--tools") + 1]);
        Assert.Equal("none", args[args.ToList().IndexOf("--permission-prompts") + 1]);
        Assert.DoesNotContain(args, argument => argument.Contains("dangerously") || argument.Contains("bypass") || argument == "--permission-prompt-tool");
        Assert.DoesNotContain("--resume", args);
        Assert.DoesNotContain("--model", args);
    }

    [Fact]
    public void PermitIsCreatedOnlyFromCompleteEvidenceAndClaimsNoBilling()
    {
        var permit = Assert.IsType<LaunchPermit>(Authorize());
        Assert.True(permit.Diagnostic);
        Assert.False(permit.Fixture);
        Assert.Null(permit.Required.Billing);
        Assert.False(permit.Accepts(new ProviderFacts("anthropic", "claude.ai", "subscription", "none", "none")));
    }

    [Theory]
    [InlineData("2.1.330", true, "claude.ai", false, false, false)]
    [InlineData("2.1.345", false, "claude.ai", false, false, false)]
    [InlineData("2.1.345", true, "api_key", false, false, false)]
    [InlineData("2.1.345", true, "api_key_helper", false, false, false)]
    [InlineData("2.1.345", true, "third_party", false, false, false)]
    [InlineData("2.1.345", true, "none", false, false, false)]
    [InlineData("2.1.345", true, null, false, false, false)]
    [InlineData("2.1.345", true, "claude.ai", true, false, false)]
    [InlineData("2.1.345", true, "claude.ai", false, true, false)]
    [InlineData("2.1.345", true, "claude.ai", false, false, true)]
    public void AnyMissingOrContradictoryEvidenceRefusesThePermit(string version, bool loggedIn, string? method, bool endpoint, bool key, bool managed) =>
        Assert.Null(Authorize(new ClaudeDiagnosticEvidence(version, loggedIn, method, endpoint, key, managed)));

    [Theory]
    [InlineData("--bare")]
    [InlineData("--fallback-model=other")]
    [InlineData("--dangerously-skip-permissions")]
    [InlineData("--allow-dangerously-skip-permissions")]
    [InlineData("--permission-prompt-tool")]
    [InlineData("bypassPermissions")]
    public void ForbiddenFlagsRefuseThePermit(string flag) =>
        Assert.Null(Authorize(arguments: [.. ClaudeLaunchArguments.BuildDiagnostic(), flag]));

    [Fact]
    public void WithoutIsolationControlsThePermitIsRefused()
    {
        Assert.Null(Authorize(arguments: ["-p", "--tools", ""]));
        Assert.Null(Authorize(arguments: ["-p", "--safe-mode"]));
    }

    [Theory]
    [InlineData("ANTHROPIC_API_KEY")]
    [InlineData("ANTHROPIC_BASE_URL")]
    [InlineData("CLAUDE_CODE_OAUTH_TOKEN")]
    [InlineData("HTTPS_PROXY")]
    [InlineData("https_proxy")]
    [InlineData("AWS_BEARER_TOKEN_BEDROCK")]
    [InlineData("GOOGLE_CLOUD_PROJECT")]
    public void ProviderKeyEndpointOrProxyVariablesRefuseThePermitWithoutReadingValues(string name) =>
        Assert.Null(Authorize(env: new(Env) { [name] = "synthetic-not-real" }));

    [Fact]
    public void OnlyAClaudeExecutableOnAnAbsoluteNativePathIsAuthorized()
    {
        Assert.Null(Authorize(executable: Path.Combine(_dir, "claude.cmd")));
        Assert.Null(Authorize(executable: ContainmentFixture.Dotnet));
        Assert.Null(Authorize(executable: "claude.exe"));
        Assert.Null(Authorize(executable: Path.Combine(_dir, "missing", "claude.exe")));
    }

    [Fact]
    public void PermitIsSingleUseAndBoundToItsExactLaunchAndAgent()
    {
        var args = ClaudeLaunchArguments.BuildDiagnostic();
        var other = Authorize()!;
        Assert.False(other.TryConsume(AgentKind.Codex, Exe, args, Env, "default", "default"));
        Assert.False(other.TryConsume(AgentKind.Claude, Exe, [.. args, "--extra"], Env, "default", "default"));
        Assert.False(other.TryConsume(AgentKind.Claude, Exe, args, new Dictionary<string, string>(Env) { ["PATH"] = "x" }, "default", "default"));
        Assert.False(other.TryConsume(AgentKind.Claude, Exe, args, "default", "default"));
        var permit = Authorize()!;
        Assert.True(permit.TryConsume(AgentKind.Claude, Exe, args, Env, "default", "default"));
        Assert.False(permit.TryConsume(AgentKind.Claude, Exe, args, Env, "default", "default"));
    }

    [Fact]
    public void ADiagnosticPermitCannotLaunchCodexAndAFixturePermitCannotLaunchTheDiagnostic()
    {
        using var fixture = new FixtureScenario();
        using var lease = new AiTaskRelay.Platform.Windows.WindowsWriterLease(fixture.Worktree.Path);
        var run = new AgentRun(Guid.NewGuid(), fixture.Worktree.Path, "x");
        var claudeFixture = new ClaudeCodeAdapter(lease, new(Exe, ClaudeLaunchArguments.BuildDiagnostic(), "default", "default",
            TestPermits.Permit(AgentKind.Claude, "fixture-model")), (_, _) => Task.FromResult(false), _ => { }, (_, _) => { });
        Assert.Equal(AgentStart.Blocked, claudeFixture.Start(run));

        var diagnostic = Authorize()!;
        Assert.False(diagnostic.TryConsume(AgentKind.Codex, Exe, ClaudeLaunchArguments.BuildDiagnostic(), Env, "default", "default"));
    }
}
