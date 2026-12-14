using System.Text.Json;
using AiTaskRelay.ClaudeCode;
using AiTaskRelay.Codex;
using AiTaskRelay.Core;
using AiTaskRelay.Harness;

namespace AiTaskRelay.Desktop;

/// <summary>Runs a CLI to completion and returns its exit code and standard output.</summary>
internal delegate Task<(int Exit, string Output)> RunTool(string executable, string[] arguments, Dictionary<string, string> environment);

/// <summary>
/// Status, sign-in and model discovery for both providers, independent of chat. Every probe runs in a scratch Job Object, sends no prompt,
/// creates no task and never touches a task's writer. Tokens and authorization codes stay with the official CLIs.
/// </summary>
internal sealed class AgentProbe(ConnectProbe connect, RunTool run, Func<string, string?> readEnvironment, string relayCodexHome, string userHome)
{
    internal static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(45);
    private static readonly string[] CodexArguments = ["app-server", "--listen", "stdio://"];

    internal static AgentProbe Default()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new(JobConnection.Start, ClaudeSmoke.Tool, Environment.GetEnvironmentVariable,
            Path.Combine(local, "AiTaskRelay", "codex-profile"), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    }

    internal IReadOnlyList<string> Candidates(AgentKind kind)
    {
        var name = kind == AgentKind.Codex ? "codex" : "claude";
        var known = kind == AgentKind.Codex
            ? Path.Combine(userHome, "AppData", "Local", "Programs", "OpenAI", "Codex", "bin", "codex.exe")
            : Path.Combine(userHome, ".local", "bin", "claude.exe");
        return [.. ExecutableResolver.Discover(name, readEnvironment("PATH")).Append(known).Where(File.Exists)
            .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    internal Task<AgentStatus> StatusAsync(AgentKind kind, string? selected, CancellationToken cancel = default) =>
        kind == AgentKind.Codex ? CodexStatusAsync(selected, cancel) : ClaudeStatusAsync(selected, cancel);

    // ---- Codex: the dedicated Relay CODEX_HOME, App Server initialize + account/read + model/list.

    private async Task<AgentStatus> CodexStatusAsync(string? selected, CancellationToken cancel)
    {
        var candidates = Candidates(AgentKind.Codex);
        var empty = new AgentStatus(AgentKind.Codex, null, candidates, null, false, relayCodexHome, SignInState.Unknown, null, "unknown", [], null, null, null);
        var resolved = ExecutableResolver.Resolve(candidates, selected);
        if (resolved.Path is not { } executable)
            return empty with { Blocker = resolved.Error, NextAction = candidates.Count > 1 ? "Choose the Codex executable" : "Install the Codex CLI" };
        var (route, version, reason) = await CodexRouteAsync(executable);
        var status = empty with { Executable = executable, Version = version, VersionVerified = version == CodexRoute.SupportedVersion };
        if (route is null)
            return status with { Blocker = reason, NextAction = "Check the Codex install" };

        try
        {
            await using var connection = await connect(executable, CodexArguments, route.Environment);
            var client = new AppServerClient(connection);
            var init = await client.RequestAsync("initialize", new { clientInfo = new { name = "ai_task_relay", version = "0.1.0" } }, cancel);
            if (route.CheckInitialize(init) is { } wrongProfile)
                return status with { Blocker = wrongProfile, NextAction = "Check the Codex install" };
            await client.NotifyAsync("initialized");
            var account = await client.RequestAsync("account/read", new { refreshToken = false }, cancel);
            var signIn = CodexSignIn(account, out var method);
            status = status with { SignIn = signIn, AuthMethod = method };
            if (signIn != SignInState.SignedIn)
                return status with
                {
                    Blocker = signIn == SignInState.WrongMethod ? "Codex is signed in with an API key, not a ChatGPT account." : "Codex is not signed in.",
                    NextAction = "Sign in to Codex",
                };
            try
            {
                var limits = await client.RequestAsync("account/rateLimits/read", new { }, cancel);
                status = status with { Billing = (CodexRoute.DescribeLimits(limits) is { } used ? used + ". " : "") + CodexRoute.DescribeCredits(limits),
                    Limits = CodexRoute.Windows(limits) };
            }
            catch (ProviderRequestException) { status = status with { Billing = "not reported" }; }
            // Without its Windows sandbox, Codex runs a workspace-write thread as read-only, and the chat gate refuses it.
            string sandbox;
            try { sandbox = (await client.RequestAsync("windowsSandbox/readiness", new { }, cancel)).GetProperty("status").GetString() ?? "unknown"; }
            catch (Exception error) when (error is ProviderRequestException or KeyNotFoundException or InvalidOperationException) { sandbox = "unknown"; }
            status = status with { WindowsSandbox = sandbox };
            var models = await CodexCatalog.ListAsync(cursor =>
                client.RequestAsync("model/list", cursor is null ? new { limit = 100 } : (object)new { limit = 100, cursor }, cancel));
            if (models.Count == 0)
                return status with { Models = models, Blocker = "Codex reported no models.", NextAction = "Refresh models" };
            return sandbox == "ready" ? status with { Models = models }
                : status with
                {
                    Models = models, Blocker = $"Codex's Windows sandbox is {sandbox}; Codex would run chat read-only, so Relay will not start it.",
                    NextAction = "Set up the Codex Windows sandbox",
                };
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or JsonException or ProviderRequestException or TimeoutException or OperationCanceledException)
        {
            return status with { CatalogError = error.Message, Blocker = "Codex did not answer: " + error.Message, NextAction = "Retry" };
        }
    }

    private async Task<(CodexRoute? Route, string? Version, string? Reason)> CodexRouteAsync(string executable)
    {
        var (exit, output) = await run(executable, ["--version"], Inherited());
        var version = exit == 0 && output.Trim().Split(' ') is [_, var number] ? number : null;
        if (version is null)
            return (null, null, "codex --version did not report a version.");
        Directory.CreateDirectory(relayCodexHome);
        var (route, reason) = CodexRoute.Create(version, relayCodexHome, Path.Combine(userHome, ".codex"), readEnvironment, allowUnverifiedVersion: true);
        return (route, version, reason);
    }

    /// <summary>The Relay-profile route a chat turn launches with; null with the reason when it cannot be built.</summary>
    internal async Task<(CodexRoute? Route, string? Reason)> CodexChatRouteAsync(string executable)
    {
        var (route, _, reason) = await CodexRouteAsync(executable);
        return (route, reason);
    }

    private Dictionary<string, string> Inherited() => CodexRoute.InheritedVariables
        .Select(name => (name, value: readEnvironment(name))).Where(pair => !string.IsNullOrEmpty(pair.value))
        .ToDictionary(pair => pair.name, pair => pair.value!, StringComparer.OrdinalIgnoreCase);

    private static SignInState CodexSignIn(JsonElement account, out string? method)
    {
        method = account.TryGetProperty("account", out var value) && value.ValueKind == JsonValueKind.Object &&
            value.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String ? type.GetString() : null;
        return method switch
        {
            null => SignInState.SignedOut,
            CodexRoute.ChatGptAuth => SignInState.SignedIn,
            _ => SignInState.WrongMethod,
        };
    }

    /// <summary>
    /// Browser (or device-code) sign-in through App Server on the Relay profile. <paramref name="show"/> receives the URL to open. Returns
    /// null when a fresh account/read confirms a ChatGPT sign-in, otherwise why not. Cancelling sends account/login/cancel for this id.
    /// </summary>
    internal async Task<string?> CodexLoginAsync(string executable, bool deviceCode, Action<LoginAttempt> show, CancellationToken cancel)
    {
        var (route, _, reason) = await CodexRouteAsync(executable);
        if (route is null)
            return reason;
        await using var connection = await connect(executable, CodexArguments, route.Environment);
        var client = new AppServerClient(connection);
        await client.RequestAsync("initialize", new { clientInfo = new { name = "ai_task_relay", version = "0.1.0" } }, CancellationToken.None);
        await client.NotifyAsync("initialized");
        var started = await client.RequestAsync("account/login/start", new { type = deviceCode ? "chatgptDeviceCode" : "chatgpt" }, CancellationToken.None);
        var loginId = Text(started, "loginId") ?? throw new InvalidOperationException("Codex did not return a login id.");
        var url = Text(started, deviceCode ? "verificationUrl" : "authUrl") ?? throw new InvalidOperationException("Codex did not return a sign-in URL.");
        show(new(loginId, url, deviceCode ? Text(started, "userCode") : null));
        try
        {
            // Only the completion for this attempt counts; a stale or foreign completion is ignored.
            var done = await client.WaitNotificationAsync("account/login/completed",
                parameters => Text(parameters, "loginId") == loginId, cancel);
            if (!done.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True)
                return "Codex sign-in did not complete: " + (Text(done, "error") ?? "no reason given");
        }
        catch (OperationCanceledException)
        {
            try { await client.RequestAsync("account/login/cancel", new { loginId }, CancellationToken.None); }
            catch (Exception error) when (error is IOException or ProviderRequestException or InvalidOperationException) { }
            return "Sign-in cancelled.";
        }

        var account = await client.RequestAsync("account/read", new { refreshToken = false }, CancellationToken.None);
        return CodexSignIn(account, out _) == SignInState.SignedIn ? null : "Codex reported the sign-in, but account/read does not show a ChatGPT account.";
    }

    /// <summary>
    /// Sets up Codex's Windows sandbox for the Relay profile ("elevated" asks Windows for admin rights; "unelevated" does not).
    /// Returns null when Codex reports success and readiness is then "ready", otherwise why not.
    /// </summary>
    internal async Task<string?> CodexSandboxSetupAsync(string executable, bool elevated, CancellationToken cancel)
    {
        var (route, _, reason) = await CodexRouteAsync(executable);
        if (route is null)
            return reason;
        await using var connection = await connect(executable, CodexArguments, route.Environment);
        var client = new AppServerClient(connection);
        await client.RequestAsync("initialize", new { clientInfo = new { name = "ai_task_relay", version = "0.1.0" } }, cancel);
        await client.NotifyAsync("initialized");
        var mode = elevated ? "elevated" : "unelevated";
        var started = await client.RequestAsync("windowsSandbox/setupStart", new { mode }, cancel);
        if (!started.TryGetProperty("started", out var flag) || flag.ValueKind != JsonValueKind.True)
            return "Codex did not start the sandbox setup.";
        var done = await client.WaitNotificationAsync("windowsSandbox/setupCompleted", parameters => Text(parameters, "mode") == mode, cancel);
        if (!done.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True)
            return "Sandbox setup failed: " + (Text(done, "error") ?? "no reason given");
        var ready = await client.RequestAsync("windowsSandbox/readiness", new { }, cancel);
        return Text(ready, "status") == "ready" ? null : $"Setup finished, but Codex reports the sandbox as {Text(ready, "status") ?? "unknown"}.";
    }

    internal bool GitFound() => ExecutableResolver.Discover("git", readEnvironment("PATH")).Any();

    // ---- Claude: the user's own official profile, `auth status`, and the model list from `initialize` (no prompt).

    private async Task<AgentStatus> ClaudeStatusAsync(string? selected, CancellationToken cancel)
    {
        var candidates = Candidates(AgentKind.Claude);
        var profile = readEnvironment("CLAUDE_CONFIG_DIR") is { Length: > 0 } configured ? configured : Path.Combine(userHome, ".claude");
        var status = new AgentStatus(AgentKind.Claude, null, candidates, null, false, profile, SignInState.Unknown, null, "unknown", [], null, null, null);
        var resolved = ExecutableResolver.Resolve(candidates, selected);
        if (resolved.Path is not { } executable)
            return status with { Blocker = resolved.Error, NextAction = candidates.Count > 1 ? "Choose the Claude executable" : "Install Claude Code" };
        var environment = ClaudeSmoke.SanitizedEnvironment();
        var (versionExit, versionOutput) = await run(executable, ["--version"], environment);
        var version = versionExit == 0 && versionOutput.Trim().Split(' ') is [var number, ..] ? number : null;
        status = status with { Executable = executable, Version = version, VersionVerified = version == LaunchGate.ClaudeDiagnosticVersion };

        var (authExit, authOutput) = await run(executable, ["auth", "status"], environment);
        var (signIn, method, plan) = ParseClaudeAuth(authExit, authOutput);
        status = status with { SignIn = signIn, AuthMethod = method, Billing = plan is null ? "not reported" : $"plan: {plan}" };
        if (signIn != SignInState.SignedIn)
            return status with
            {
                Blocker = signIn == SignInState.WrongMethod ? $"Claude is signed in with {method}, not a Claude account." : "Claude is not signed in.",
                NextAction = "Sign in to Claude in a terminal",
            };

        try
        {
            var (models, limits) = await ClaudeModelsAsync(executable, environment, cancel);
            return status with { Models = models, Limits = limits, Blocker = models.Count == 0 ? "Claude reported no models." : null, NextAction = models.Count == 0 ? "Refresh models" : null };
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or JsonException or TimeoutException or OperationCanceledException)
        {
            return status with { CatalogError = error.Message, Blocker = "Claude's model list could not be read: " + error.Message, NextAction = "Retry" };
        }
    }

    /// <summary>Reads the parts of <c>claude auth status</c> Relay needs. Nothing else from that output is kept.</summary>
    internal static (SignInState SignIn, string? Method, string? Plan) ParseClaudeAuth(int exit, string output)
    {
        try
        {
            using var document = JsonDocument.Parse(output);
            var root = document.RootElement;
            var loggedIn = root.TryGetProperty("loggedIn", out var flag) && flag.ValueKind == JsonValueKind.True;
            var method = Text(root, "authMethod");
            var plan = Text(root, "subscriptionType");
            return (!loggedIn ? SignInState.SignedOut : method == "claude.ai" ? SignInState.SignedIn : SignInState.WrongMethod, method, plan);
        }
        catch (JsonException)
        {
            return (exit == 0 ? SignInState.Unknown : SignInState.SignedOut, null, null);
        }
    }

    /// <summary>Models from initialize, then plan usage from get_usage so it is known before Claude's first turn. No prompt is sent.</summary>
    private async Task<(IReadOnlyList<ModelOption> Models, IReadOnlyList<UsageWindow>? Limits)> ClaudeModelsAsync(
        string executable, Dictionary<string, string> environment, CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(ProbeTimeout);
        await using var connection = await connect(executable, ClaudeLaunchArguments.BuildDiagnostic(), environment);
        await connection.WriteAsync(JsonSerializer.Serialize(new { type = "control_request", request_id = "initialize", request = new { subtype = "initialize" } }));
        IReadOnlyList<ModelOption>? models = null;
        while (await connection.ReadAsync(timeout.Token) is { } line)
        {
            using var document = JsonDocument.Parse(line);
            var frame = document.RootElement;
            if (Text(frame, "type") != "control_response" || !frame.TryGetProperty("response", out var response))
                continue;
            var id = Text(response, "request_id");
            if (id == "initialize")
            {
                if (Text(response, "subtype") != "success" || !response.TryGetProperty("response", out var body))
                    throw new InvalidOperationException("Claude refused the initialize request.");
                models = ClaudeCatalog.Parse(body);
                await connection.WriteAsync(JsonSerializer.Serialize(new { type = "control_request", request_id = "get_usage", request = new { subtype = "get_usage" } }));
            }
            // get_usage is optional: an older Claude Code answers "Unsupported", and usage then stays unknown until the first turn.
            else if (id == "get_usage" && models is not null)
                return (models, Text(response, "subtype") == "success" && response.TryGetProperty("response", out var usage) &&
                    usage.TryGetProperty("rate_limits", out var limits) && ClaudeCodeAdapter.StartupWindows(limits) is { Count: > 0 } windows ? windows : null);
        }

        return models is not null ? (models, null) : throw new IOException("Claude closed the connection before answering initialize.");
    }

    /// <summary>Opens the official sign-in in a terminal window. Relay never sees the credentials; Refresh re-checks afterwards.</summary>
    internal static System.Diagnostics.ProcessStartInfo ClaudeSignIn(string executable)
    {
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false };
        foreach (var argument in new[] { "/c", "start", "Claude sign-in", executable, "auth", "login" })
            start.ArgumentList.Add(argument);
        return start;
    }

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

internal sealed class ProviderRequestException(string message) : Exception(message);

/// <summary>Minimal JSON-RPC client for App Server probes. Server-initiated requests are declined; notifications are kept for waits.</summary>
internal sealed class AppServerClient(IJsonLineConnection connection)
{
    private readonly List<JsonElement> _notifications = [];
    private int _next = 100;

    internal Task NotifyAsync(string method) => connection.WriteAsync(JsonSerializer.Serialize(new { method }));

    internal async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken cancel)
    {
        var id = _next++;
        await connection.WriteAsync(JsonSerializer.Serialize(new { id, method, @params = parameters }));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(AgentProbe.ProbeTimeout);
        while (true)
        {
            var frame = await Next(timeout.Token);
            if (frame.TryGetProperty("id", out var observed) && observed.ValueKind == JsonValueKind.Number && observed.GetInt32() == id &&
                !frame.TryGetProperty("method", out _))
                return frame.TryGetProperty("result", out var result) ? result
                    : throw new ProviderRequestException($"{method} was rejected" + (frame.TryGetProperty("error", out var error) && error.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String ? ": " + text.GetString() : "."));
        }
    }

    internal async Task<JsonElement> WaitNotificationAsync(string method, Func<JsonElement, bool> match, CancellationToken cancel)
    {
        while (true)
        {
            lock (_notifications)
            {
                var found = _notifications.FindIndex(frame => Method(frame) == method && frame.TryGetProperty("params", out var p) && match(p));
                if (found >= 0)
                {
                    var hit = _notifications[found].GetProperty("params");
                    _notifications.RemoveAt(found);
                    return hit;
                }
            }

            await Next(cancel);
        }
    }

    /// <summary>Reads one frame. Notifications are stored; server requests are declined so the probe never approves anything.</summary>
    private async Task<JsonElement> Next(CancellationToken cancel)
    {
        var line = await connection.ReadAsync(cancel) ?? throw new IOException("Codex closed the connection.");
        JsonElement frame;
        using (var document = JsonDocument.Parse(line))
            frame = document.RootElement.Clone();
        if (Method(frame) is not null)
        {
            if (frame.TryGetProperty("id", out var requestId))
                await connection.WriteAsync(JsonSerializer.Serialize(new { id = requestId, error = new { code = -32601, message = "Not supported during a probe" } }));
            else
                lock (_notifications)
                    _notifications.Add(frame);
        }

        return frame;
    }

    private static string? Method(JsonElement frame) =>
        frame.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String ? method.GetString() : null;
}
