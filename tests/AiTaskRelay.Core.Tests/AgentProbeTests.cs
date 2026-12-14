using System.Text.Json;
using System.Threading.Channels;
using AiTaskRelay.Desktop;
using Xunit;

namespace AiTaskRelay.Core.Tests;

/// <summary>A scripted provider: each line Relay writes is answered by the script; everything Relay wrote is recorded.</summary>
internal sealed class ScriptedConnection(Func<JsonElement, IEnumerable<object>> script) : IJsonLineConnection
{
    private readonly Channel<string> _out = Channel.CreateUnbounded<string>();
    public readonly List<JsonElement> Written = [];
    public bool Disposed { get; private set; }

    public Task WriteAsync(string line)
    {
        var frame = JsonDocument.Parse(line).RootElement.Clone();
        lock (Written)
            Written.Add(frame);
        foreach (var reply in script(frame))
            _out.Writer.TryWrite(reply as string ?? JsonSerializer.Serialize(reply));
        return Task.CompletedTask;
    }

    public void Push(object frame) => _out.Writer.TryWrite(JsonSerializer.Serialize(frame));

    public async Task<string?> ReadAsync(CancellationToken cancel)
    {
        try { return await _out.Reader.ReadAsync(cancel); }
        catch (ChannelClosedException) { return null; }
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        _out.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }

    public IEnumerable<string> Methods() { lock (Written) return Written.Select(frame => frame.TryGetProperty("method", out var m) ? m.GetString()! : "").ToList(); }
}

public sealed class AgentProbeTests : IDisposable
{
    private string SandboxStatus = "ready";
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("relay-probe-test-");
    private string Exe(string name)
    {
        var path = Path.Combine(_home.FullName, "bin", name + ".exe");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        return path;
    }

    public void Dispose()
    {
        try { _home.Delete(recursive: true); } catch (IOException) { }
    }

    private AgentProbe Probe(Func<IReadOnlyList<string>, ScriptedConnection> connection, string codexVersion = "codex-cli 0.167.0", string claudeAuth = """{"loggedIn":true,"authMethod":"claude.ai","subscriptionType":"team"}""",
        string? path = null) =>
        new((_, arguments, _) => Task.FromResult<IJsonLineConnection>(connection(arguments)),
            (_, arguments, _) => Task.FromResult(arguments switch
            {
                ["--version"] when codexVersion.StartsWith("codex", StringComparison.Ordinal) => (0, codexVersion),
                ["--version"] => (0, "2.1.345 (Claude Code)"),
                ["auth", "status"] => (0, claudeAuth),
                _ => (1, ""),
            }),
            name => name == "PATH" ? path ?? Path.Combine(_home.FullName, "bin") : null,
            Path.Combine(_home.FullName, "relay-codex"), _home.FullName);

    private IEnumerable<object> Codex(JsonElement frame, string? accountType = "chatgpt", Func<string?, object>? models = null)
    {
        if (!frame.TryGetProperty("id", out var id) || !frame.TryGetProperty("method", out var method))
            yield break;
        object result = method.GetString() switch
        {
            "initialize" => new { userAgent = "codex_cli_rs/0.167.0 (Windows)", codexHome = Path.Combine(_home.FullName, "relay-codex") },
            "account/read" => new { requiresOpenaiAuth = true, account = accountType is null ? null : new { type = accountType } },
            "windowsSandbox/readiness" => new { status = SandboxStatus },
            "account/rateLimits/read" => new { credits = new { hasCredits = false, unlimited = false, balance = "0" } },
            "model/list" => (models ?? (_ => new { data = new[] { new { model = "gpt-6.1-sol", supportedReasoningEfforts = new[] { new { reasoningEffort = "low" } } } } }))(
                frame.GetProperty("params").TryGetProperty("cursor", out var c) ? c.GetString() : null),
            _ => new { },
        };
        yield return new { id = id.GetInt32(), result };
    }

    [Fact]
    public async Task TwoNativeInstallsNeedAnExplicitChoiceAndShimsAreRefused()
    {
        Exe("codex");
        var other = Path.Combine(_home.FullName, "other");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "codex.exe"), "");
        var probe = Probe(_ => throw new InvalidOperationException("must not connect"), path: Path.Combine(_home.FullName, "bin") + Path.PathSeparator + other);

        var status = await probe.StatusAsync(AgentKind.Codex, null);
        Assert.Null(status.Executable);
        Assert.Equal(2, status.Candidates.Count);
        Assert.Equal("Choose the Codex executable", status.NextAction);

        var shimDir = Path.Combine(_home.FullName, "shim");
        Directory.CreateDirectory(shimDir);
        File.WriteAllText(Path.Combine(shimDir, "claude.cmd"), "");
        var shimOnly = await Probe(_ => throw new InvalidOperationException(), path: shimDir).StatusAsync(AgentKind.Claude, null);
        Assert.Contains("native .exe", shimOnly.Blocker);
    }

    [Fact]
    public async Task CodexStatusReadsSignInBillingAndEveryCatalogPageWithoutStartingATurn()
    {
        Exe("codex");
        ScriptedConnection? connection = null;
        var probe = Probe(_ => connection = new ScriptedConnection(frame => Codex(frame, models: cursor => cursor is null
            ? new { data = new[] { new { model = "a", supportedReasoningEfforts = new[] { new { reasoningEffort = "low" } } } }, nextCursor = "2" }
            : new { data = new[] { new { model = "b", supportedReasoningEfforts = new[] { new { reasoningEffort = "high" } } } }, nextCursor = (string?)null })));

        var status = await probe.StatusAsync(AgentKind.Codex, null);

        Assert.Null(status.Blocker);
        Assert.True(status.CanChat);
        Assert.Equal(SignInState.SignedIn, status.SignIn);
        Assert.Equal(["a", "b"], status.Models.Select(model => model.Id));
        Assert.True(status.VersionVerified);
        Assert.DoesNotContain(connection!.Methods(), method => method.StartsWith("thread/") || method.StartsWith("turn/"));
        Assert.True(connection.Disposed);
    }

    [Fact]
    public async Task CodexSignedOutAndApiKeyAreDistinctBlockersAndANewerVersionOnlyWarns()
    {
        Exe("codex");
        var signedOut = await Probe(_ => new ScriptedConnection(frame => Codex(frame, accountType: null))).StatusAsync(AgentKind.Codex, null);
        Assert.Equal(SignInState.SignedOut, signedOut.SignIn);
        Assert.Equal("Sign in to Codex", signedOut.NextAction);
        Assert.Empty(signedOut.Models);

        var apiKey = await Probe(_ => new ScriptedConnection(frame => Codex(frame, accountType: "apiKey"))).StatusAsync(AgentKind.Codex, null);
        Assert.Equal(SignInState.WrongMethod, apiKey.SignIn);

        SandboxStatus = "notConfigured";
        var noSandbox = await Probe(_ => new ScriptedConnection(frame => Codex(frame))).StatusAsync(AgentKind.Codex, null);
        Assert.False(noSandbox.CanChat);
        Assert.Equal("Set up the Codex Windows sandbox", noSandbox.NextAction);
        SandboxStatus = "ready";

        var newer = await Probe(_ => new ScriptedConnection(frame => Codex(frame)), codexVersion: "codex-cli 0.177.0").StatusAsync(AgentKind.Codex, null);
        Assert.False(newer.VersionVerified);
        Assert.True(newer.CanChat);
        Assert.Equal("0.177.0 (chat preflight passed)", newer.VersionText);
        Assert.Contains(SetupCheck.Build(true, newer, newer), item => item.Name == "Codex CLI" && item.State == SetupState.Ok);
        // A self-updated Claude Code that passes the chat checks is also green, not "detected" in yellow.
        var claude = newer with { Agent = AgentKind.Claude };
        Assert.Contains(SetupCheck.Build(true, newer, claude), item => item.Name == "Claude Code" && item.State == SetupState.Ok);

        // An older install than the latest official release gets an Update button running its own updater; equal or unreadable does not.
        var outdated = SetupCheck.Build(true, newer, claude, latestCodex: "0.178.0").Single(item => item.Name == "Codex CLI");
        Assert.Equal((SetupState.Warning, SetupAction.UpdateCodex), (outdated.State, outdated.Action));
        Assert.Contains("0.178.0", outdated.Detail);
        Assert.Equal(SetupState.Ok, SetupCheck.Build(true, newer, claude, latestCodex: "0.177.0").Single(item => item.Name == "Codex CLI").State);
        Assert.Equal("& 'C:\\a b\\codex.exe' update", SetupCheck.UpdateCommand(SetupAction.UpdateCodex, "C:\\a b\\codex.exe"));
        var standalone = Directory.CreateTempSubdirectory("relay-codex-");
        File.WriteAllText(Path.Combine(standalone.FullName, "codex-package.json"), "{}");
        Assert.Equal(SetupCheck.CodexInstall, SetupCheck.UpdateCommand(SetupAction.UpdateCodex, Path.Combine(standalone.FullName, "bin", "codex.exe")));
        Assert.Equal(SetupCheck.CodexUpgrade, SetupCheck.UpdateCommand(SetupAction.UpdateCodex, @"C:\Users\x\AppData\Local\Microsoft\WinGet\Packages\OpenAI.Codex\codex.exe"));
        Assert.Equal("npm install --global @openai/codex@latest", SetupCheck.UpdateCommand(SetupAction.UpdateCodex, @"C:\Users\x\AppData\Roaming\npm\node_modules\@openai\codex\bin\codex.exe"));
        Assert.Equal("& 'C:\\c\\claude.exe' update", SetupCheck.UpdateCommand(SetupAction.UpdateClaude, "C:\\c\\claude.exe"));
        Assert.True(LatestVersions.IsOlder("2.1.345", "2.1.346"));
        Assert.True(LatestVersions.IsOlder("0.99.0", "0.177.1"));
        Assert.False(LatestVersions.IsOlder("2.1.346", "2.1.346"));
        Assert.False(LatestVersions.IsOlder("2.1.346", null));
        Assert.False(LatestVersions.IsOlder("unknown", "2.1.346"));
    }

    [Fact]
    public async Task CodexLoginCompletesOnlyForItsOwnIdAndVerifiesWithAFreshAccountRead()
    {
        var exe = Exe("codex");
        var reads = 0;
        ScriptedConnection? connection = null;
        connection = new ScriptedConnection(frame =>
        {
            var method = frame.TryGetProperty("method", out var m) ? m.GetString() : null;
            if (method == "account/login/start")
                return [new { id = frame.GetProperty("id").GetInt32(), result = new { type = "chatgpt", loginId = "L1", authUrl = "https://auth.example/start" } },
                    new { method = "account/login/completed", @params = new { loginId = "OTHER", success = true } },
                    new { method = "account/login/completed", @params = new { loginId = "L1", success = true } }];
            if (method == "account/read")
                reads++;
            return Codex(frame);
        });
        LoginAttempt? shown = null;

        var error = await Probe(_ => connection).CodexLoginAsync(exe, deviceCode: false, attempt => shown = attempt, CancellationToken.None);

        Assert.Null(error);
        Assert.Equal("https://auth.example/start", shown!.Url);
        Assert.Equal(1, reads);
        Assert.DoesNotContain(connection.Methods(), method => method == "account/login/cancel");
    }

    [Fact]
    public async Task CancellingCodexLoginSendsCancelForThatAttempt()
    {
        var exe = Exe("codex");
        var connection = new ScriptedConnection(frame =>
            frame.TryGetProperty("method", out var m) && m.GetString() == "account/login/start"
                ? [new { id = frame.GetProperty("id").GetInt32(), result = new { type = "chatgptDeviceCode", loginId = "L2", verificationUrl = "https://auth.example/device", userCode = "ABCD" } }]
                : Codex(frame));
        using var cancel = new CancellationTokenSource();

        var error = await Probe(_ => connection).CodexLoginAsync(exe, deviceCode: true, attempt =>
        {
            Assert.Equal("ABCD", attempt.UserCode);
            cancel.Cancel();
        }, cancel.Token);

        Assert.Equal("Sign-in cancelled.", error);
        var sent = connection.Written.Single(frame => frame.TryGetProperty("method", out var m) && m.GetString() == "account/login/cancel");
        Assert.Equal("L2", sent.GetProperty("params").GetProperty("loginId").GetString());
    }

    [Fact]
    public async Task ClaudeStatusReadsAuthAndModelsFromInitializeWithoutSendingAPrompt()
    {
        Exe("claude");
        var fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude-initialize-models.json"));
        ScriptedConnection? connection = null;
        IReadOnlyList<string>? arguments = null;
        var probe = Probe(args =>
        {
            arguments = args;
            return connection = new ScriptedConnection(frame => frame.GetProperty("request_id").GetString() switch
            {
                "initialize" => ["""{"type":"system","subtype":"noise"}""", fixture.ReplaceLineEndings("")],
                // As Claude Code 2.1.345 answers get_usage (trimmed): percent utilization and ISO reset times.
                "get_usage" => ["""{"type":"control_response","response":{"subtype":"success","request_id":"get_usage","response":{"rate_limits":{"five_hour":{"utilization":19,"utilization_precise":19,"resets_at":"2026-12-14T13:30:00.086060+00:00"},"seven_day":{"utilization":71,"utilization_precise":70.8,"resets_at":"2026-12-16T07:00:00.086082+00:00"},"seven_day_opus":null,"extra_usage":{"is_enabled":false}}}}}"""],
                _ => [],
            });
        });

        var status = await probe.StatusAsync(AgentKind.Claude, null);

        Assert.True(status.CanChat, status.Blocker);
        Assert.Equal("plan: team", status.Billing);
        Assert.Contains(status.Models, model => model.Id == "claude-sonnet-5-5");
        var limits = status.Limits!.OrderBy(window => window.Weekly).ToList();
        Assert.Equal(19, limits[0].UsedPercent);
        Assert.Equal(70.8, limits[1].UsedPercent, 3);
        Assert.Equal(DateTimeOffset.Parse("2026-12-16T07:00:00.086082+00:00"), limits[1].ResetsAt);
        Assert.Contains("--no-session-persistence", arguments!);
        Assert.Contains("--tools", arguments!);
        Assert.All(connection!.Written, frame => Assert.Equal("control_request", frame.GetProperty("type").GetString()));
    }

    [Fact]
    public async Task ClaudeWithoutGetUsageStillReportsModels()
    {
        Exe("claude");
        var fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude-initialize-models.json"));
        var probe = Probe(_ => new ScriptedConnection(frame => frame.GetProperty("request_id").GetString() == "initialize"
            ? [fixture.ReplaceLineEndings("")]
            : ["""{"type":"control_response","response":{"subtype":"error","request_id":"get_usage","error":"Unsupported control request subtype: get_usage"}}"""]));

        var status = await probe.StatusAsync(AgentKind.Claude, null);

        Assert.True(status.CanChat, status.Blocker);
        Assert.Null(status.Limits);
    }

    [Theory]
    [InlineData("""{"loggedIn":false}""", "SignedOut")]
    [InlineData("""{"loggedIn":true,"authMethod":"api-key"}""", "WrongMethod")]
    [InlineData("not json", "Unknown")]
    public void ClaudeAuthStatesAreDistinct(string output, string expected) =>
        Assert.Equal(expected, AgentProbe.ParseClaudeAuth(0, output).SignIn.ToString());
}
