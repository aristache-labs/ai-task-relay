namespace AiTaskRelay.Core;

public sealed record ExecutableResolution(string? Path, string? Error);

/// <summary>Finds provider executables. Finding one never authorizes starting it (see <see cref="LaunchGate"/>).</summary>
public static class ExecutableResolver
{
    private static readonly string[] Extensions = [".exe", ".cmd", ".bat", ".ps1"];

    /// <summary>Lists every candidate for <paramref name="name"/> on a PATH-style string, shims included.</summary>
    public static IReadOnlyList<string> Discover(string name, string? pathVariable) =>
        [.. (pathVariable ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(directory => Path.IsPathRooted(directory))
            .SelectMany(directory => Extensions.Select(extension => Path.Combine(directory, name + extension)))
            .Where(File.Exists)
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Accepts one native .exe: the explicit selection, or the only native candidate.</summary>
    public static ExecutableResolution Resolve(IReadOnlyList<string> candidates, string? selected)
    {
        if (!string.IsNullOrWhiteSpace(selected))
            return Validate(selected);
        var native = candidates.Where(path => IsNative(path) && File.Exists(path))
            .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return native.Count switch
        {
            1 => new(native[0], null),
            > 1 => new(null, "More than one install was found; choose which executable to use."),
            _ when candidates.Count > 0 => new(null, "Only .cmd, .bat or script shims were found; a native .exe is required."),
            _ => new(null, "No executable was found."),
        };
    }

    public static ExecutableResolution Validate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
            return new(null, "The executable must be an absolute path.");
        if (!IsNative(path))
            return new(null, "Only a native .exe can be launched; .cmd, .bat and .ps1 shims are refused.");
        return File.Exists(path) ? new(Path.GetFullPath(path), null) : new(null, "The selected executable does not exist.");
    }

    private static bool IsNative(string path) => string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Effective values read from the provider itself. Never derived from a plan label or a model list.</summary>
public sealed record ProviderFacts(string? Provider, string? Auth, string? Billing, string? Sandbox, string? Approval);

public sealed record LaunchSettings(IReadOnlyDictionary<string, IReadOnlySet<string>> AllowedModels, ProviderFacts Required);

public sealed record LaunchRequest(
    AgentKind Agent, bool Resume, string? Executable, string? Model, string? Effort, ProviderFacts? Verified,
    IReadOnlyList<string>? Arguments = null, IReadOnlyDictionary<string, string>? Environment = null);

/// <summary>Proof that <see cref="LaunchGate"/> allowed exactly one launch. Only the gate can create one.</summary>
public sealed class LaunchPermit
{
    private int _used;

    internal LaunchPermit(AgentKind agent, bool resume, string executable, IReadOnlyList<string> arguments, string model,
        string effort, ProviderFacts required, bool fixture, IReadOnlyDictionary<string, string>? environment, bool diagnostic = false, bool chat = false)
    {
        (Agent, Resume, Executable, Arguments, Model, Effort, Required, Fixture, Diagnostic, Chat) =
            (agent, resume, executable, [.. arguments], model, effort, required, fixture, diagnostic, chat);
        Environment = environment is null ? null : new Dictionary<string, string>(environment, StringComparer.OrdinalIgnoreCase);
    }

    public AgentKind Agent { get; }
    public bool Resume { get; }
    public string Executable { get; }
    public IReadOnlyList<string> Arguments { get; }
    /// <summary>The child's complete environment (which carries the profile), or null when the launch inherits it.</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; }
    public string Model { get; }
    public string Effort { get; }
    public ProviderFacts Required { get; }
    /// <summary>True only for the offline harness executable; such a permit never authorizes a real provider.</summary>
    public bool Fixture { get; }
    /// <summary>True only for the opt-in one-turn Claude diagnostic. It claims no billing route; see <see cref="LaunchGate.AuthorizeClaudeDiagnostic"/>.</summary>
    public bool Diagnostic { get; }
    /// <summary>
    /// True only for a Live chat turn. It requires a signed-in profile and a model and effort the CLI listed; by the operator's decision
    /// it requires no billing evidence. It always runs with approvals for edits and commands.
    /// </summary>
    public bool Chat { get; }

    /// <summary>Single use. Fails for another agent, executable, argument list (which carries the fixture DLL), model or effort, and for resume (not implemented).</summary>
    public bool TryConsume(AgentKind agent, string executable, IReadOnlyList<string> arguments, string model, string effort) =>
        TryConsume(agent, executable, arguments, null, model, effort);

    /// <summary>As above, also bound to the exact child environment.</summary>
    public bool TryConsume(AgentKind agent, string executable, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment, string model, string effort) =>
        !Resume && Agent == agent && Executable == executable && Arguments.SequenceEqual(arguments) && SameEnvironment(environment) && Model == model && Effort == effort &&
        Interlocked.Exchange(ref _used, 1) == 0;

    private bool SameEnvironment(IReadOnlyDictionary<string, string>? environment) =>
        Environment is null ? environment is null : environment is not null && environment.Count == Environment.Count &&
            environment.All(pair => Environment.TryGetValue(pair.Key, out var value) && value == pair.Value);

    /// <summary>Every fact the provider reported must equal the required one. A fixture cannot observe billing.</summary>
    public bool Accepts(ProviderFacts? observed) => observed is not null &&
        Same(observed.Provider, Required.Provider) && Same(observed.Auth, Required.Auth) &&
        (Fixture || Chat || Same(observed.Billing, Required.Billing)) && Same(observed.Sandbox, Required.Sandbox) &&
        Same(observed.Approval, Required.Approval);

    private static bool Same(string? actual, string? expected) =>
        !string.IsNullOrWhiteSpace(actual) && actual != "unknown" && actual == expected;
}

public sealed record ClaudeDiagnosticEvidence(
    string Version, bool LoggedIn, string? AuthMethod, bool CustomEndpointOrProxy, bool ApiKeyIndicated, bool ManagedPolicyConflict);

public sealed record GateResult(LaunchPermit? Permit, string? Reason);

public static class LaunchGate
{
    /// <summary>Run on every launch and every resume. No fallback, substitution or effort change.</summary>
    public static GateResult Authorize(LaunchRequest request, LaunchSettings settings)
    {
        var executable = ExecutableResolver.Validate(request.Executable);
        if (executable.Path is null)
            return Block(executable.Error!);
        if (string.IsNullOrWhiteSpace(request.Model) || string.IsNullOrWhiteSpace(request.Effort) ||
            !settings.AllowedModels.TryGetValue(request.Model, out var efforts) || !efforts.Contains(request.Effort))
            return Block("The model and effort are not in the allowed settings.");
        if (request.Verified is not { } facts)
            return Block("Provider, authentication, billing route and sandbox settings are not verified.");
        var required = settings.Required;
        foreach (var (name, actual, expected) in new[]
        {
            ("provider", facts.Provider, required.Provider), ("authentication", facts.Auth, required.Auth),
            ("billing route", facts.Billing, required.Billing), ("sandbox", facts.Sandbox, required.Sandbox),
            ("approval policy", facts.Approval, required.Approval),
        })
        {
            if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(actual) || actual == "unknown")
                return Block($"The effective {name} is unknown.");
            if (actual != expected)
                return Block($"The effective {name} is not the required value.");
        }

        return new(new LaunchPermit(request.Agent, request.Resume, executable.Path, request.Arguments ?? [], request.Model, request.Effort, required, false, request.Environment), null);
    }

    /// <summary>Offline harness only: the executable must be dotnet.exe, so no real provider can be authorized this way.</summary>
    public static LaunchPermit? AuthorizeFixture(AgentKind agent, string executable, IReadOnlyList<string> arguments, string model, string effort,
        LaunchSettings settings, IReadOnlyDictionary<string, string>? environment = null) =>
        string.Equals(Path.GetFileName(executable), "dotnet.exe", StringComparison.OrdinalIgnoreCase) &&
        arguments.Count > 0 && Path.GetExtension(arguments[0]) == ".dll" && File.Exists(arguments[0]) &&
        ExecutableResolver.Validate(executable).Path == executable && settings.AllowedModels.TryGetValue(model, out var efforts) &&
        efforts.Contains(effort) ? new(agent, false, executable, arguments, model, effort, settings.Required, true, environment) : null;

    public const string ClaudeDiagnosticVersion = "2.1.345";
    private static readonly string[] ForbiddenDiagnosticFlags =
        ["--bare", "--fallback-model", "--dangerously-skip-permissions", "--allow-dangerously-skip-permissions", "--permission-prompt-tool"];

    /// <summary>
    /// One local diagnostic turn on the signed-in Claude.ai login. The evidence is a read-only auth status taken in the same sanitized
    /// context; it confirms the login context, not the exact session's billing, and this permit never claims otherwise.
    /// It authorizes only claude.exe 2.1.345 with an explicit isolation argument list and a provider-variable-free environment.
    /// </summary>
    public static LaunchPermit? AuthorizeClaudeDiagnostic(string executable, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environment, ClaudeDiagnosticEvidence evidence) =>
        string.Equals(Path.GetFileName(executable), "claude.exe", StringComparison.OrdinalIgnoreCase) &&
        ExecutableResolver.Validate(executable).Path == executable &&
        evidence is { Version: ClaudeDiagnosticVersion, LoggedIn: true, AuthMethod: "claude.ai", CustomEndpointOrProxy: false, ApiKeyIndicated: false, ManagedPolicyConflict: false } &&
        arguments.Contains("--safe-mode") && arguments.Contains("--tools") &&
        !arguments.Any(argument => ForbiddenDiagnosticFlags.Any(flag => argument == flag || argument.StartsWith(flag + "=", StringComparison.Ordinal))) &&
        !arguments.Contains("bypassPermissions") &&
        !environment.Keys.Any(name => name.StartsWith("ANTHROPIC_", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("CLAUDE_CODE_", StringComparison.OrdinalIgnoreCase) || name.Contains("PROXY", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("AWS_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("GOOGLE_", StringComparison.OrdinalIgnoreCase))
            ? new(AgentKind.Claude, false, executable, arguments, "default", "default", new ProviderFacts(null, null, null, null, null), false, environment, true)
            : null;

    public const string CodexDiagnosticModel = "gpt-6.1-sol";
    public const string CodexDiagnosticEffort = "low";
    private static readonly string[] CodexDiagnosticArguments = ["app-server", "--listen", "stdio://"];

    /// <summary>
    /// One local Codex text turn. Binds codex.exe, the exact App Server arguments, the dedicated profile's sanitized environment
    /// and the one model and effort. It claims no billing route: the adapter checks every other fact on the connection that would
    /// send turn/start, and this permit never opens regular live execution.
    /// </summary>
    public static LaunchPermit? AuthorizeCodexDiagnostic(string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment) =>
        string.Equals(Path.GetFileName(executable), "codex.exe", StringComparison.OrdinalIgnoreCase) &&
        ExecutableResolver.Validate(executable).Path == executable && arguments.SequenceEqual(CodexDiagnosticArguments) &&
        environment.TryGetValue("CODEX_HOME", out var home) && Path.IsPathFullyQualified(home) &&
        !environment.Keys.Any(name => !name.Equals("CODEX_HOME", StringComparison.OrdinalIgnoreCase) &&
            (name.StartsWith("OPENAI_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("CODEX_", StringComparison.OrdinalIgnoreCase) ||
             name.StartsWith("ANTHROPIC_", StringComparison.OrdinalIgnoreCase) || name.Contains("PROXY", StringComparison.OrdinalIgnoreCase)))
            ? new(AgentKind.Codex, false, executable, arguments, CodexDiagnosticModel, CodexDiagnosticEffort,
                new ProviderFacts("openai", "chatgpt", null, "read-only", "on-request"), false, environment, true)
            : null;

    /// <summary>The one --settings value a chat may pass: Claude Code's fast mode, nothing that could add rules, hooks or tools.</summary>
    public const string ClaudeFastSettings = "{\"fastMode\":true}";

    private static IReadOnlyList<string> WithoutFastSettings(IReadOnlyList<string> arguments)
    {
        var list = arguments.ToList();
        var at = list.IndexOf("--settings");
        if (at >= 0 && at + 1 < list.Count && list[at + 1] == ClaudeFastSettings)
            list.RemoveRange(at, 2);
        return list;
    }

    private static readonly string[] ForbiddenChatFlags =
    [
        "--bare", "--fallback-model", "--dangerously-skip-permissions", "--allow-dangerously-skip-permissions",
        "--add-dir", "--settings", "--mcp-config", "--plugin-dir",
    ];

    /// <summary>
    /// One Live chat turn (login-only gate, by the operator's decision). Requires: the native codex.exe or claude.exe, a signed-in profile,
    /// a model and effort the CLI itself listed, an environment without provider keys, endpoints or proxies, and for Claude the manual
    /// permission mode with prompts answered by Relay. Codex's sandbox and approval policy are checked again on the connection.
    /// </summary>
    public static GateResult AuthorizeChat(AgentKind agent, string executable, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environment, string model, string effort, IReadOnlyList<ModelOption> catalog, bool signedIn,
        PermissionMode mode = PermissionMode.Ask)
    {
        var expected = agent == AgentKind.Codex ? "codex.exe" : "claude.exe";
        if (!string.Equals(Path.GetFileName(executable), expected, StringComparison.OrdinalIgnoreCase) || ExecutableResolver.Validate(executable).Path != executable)
            return Block($"Only a native {expected} can run a chat turn.");
        if (!signedIn)
            return Block($"{agent} is not signed in.");
        if (!catalog.Any(option => option.Lists(model, effort)))
            return Block($"{agent} did not list {model} with effort {effort}. Refresh the models and choose again.");
        if (environment.Keys.Any(name => !name.Equals("CODEX_HOME", StringComparison.OrdinalIgnoreCase) && !name.Equals("CLAUDE_CONFIG_DIR", StringComparison.OrdinalIgnoreCase) &&
                (name.StartsWith("OPENAI_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("CODEX_", StringComparison.OrdinalIgnoreCase) ||
                 name.StartsWith("ANTHROPIC_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("CLAUDE_CODE_", StringComparison.OrdinalIgnoreCase) ||
                 name.StartsWith("AWS_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("GOOGLE_", StringComparison.OrdinalIgnoreCase) ||
                 name.Contains("PROXY", StringComparison.OrdinalIgnoreCase))))
            return Block("The child environment carries a provider key, endpoint or proxy variable.");
        if (agent == AgentKind.Codex && (!arguments.SequenceEqual(CodexDiagnosticArguments) || !environment.TryGetValue("CODEX_HOME", out var home) || !Path.IsPathFullyQualified(home)))
            return Block("Codex must run App Server over stdio on the Relay profile.");
        // Bypass is only ever the chosen mode itself; the separate skip-permission flags stay forbidden.
        if (agent == AgentKind.Claude && (!ContainsPair(arguments, "--permission-mode", PermissionModes.ClaudeFlag(mode)) ||
                !ContainsPair(arguments, "--permission-prompts", "host") || !ContainsPair(arguments, "--setting-sources", "") ||
                // Prompts come back to Relay on this connection; no other prompt tool may answer them.
                arguments.Count(argument => argument.StartsWith("--permission-prompt-tool", StringComparison.Ordinal)) != 1 ||
                !ContainsPair(arguments, "--permission-prompt-tool", "stdio") ||
                (mode != PermissionMode.FullAccess && arguments.Contains("bypassPermissions")) ||
                WithoutFastSettings(arguments).Any(argument => ForbiddenChatFlags.Any(flag => argument == flag || argument.StartsWith(flag + "=", StringComparison.Ordinal)))))
            return Block("Claude must run in the chosen permission mode, without the user's own settings, with Relay answering every prompt.");
        if (!PermissionModes.For(agent).Contains(mode))
            return Block($"{agent} does not offer that permission mode.");
        var (sandbox, approval) = PermissionModes.Codex(mode);
        var required = agent == AgentKind.Codex ? new ProviderFacts("openai", "chatgpt", null, sandbox, approval) : new ProviderFacts(null, null, null, null, null);
        return new(new LaunchPermit(agent, false, executable, arguments, model, effort, required, false, environment, chat: true), null);
    }

    private static bool ContainsPair(IReadOnlyList<string> arguments, string flag, string value)
    {
        var at = arguments.ToList().IndexOf(flag);
        return at >= 0 && at + 1 < arguments.Count && arguments[at + 1] == value;
    }

    private static GateResult Block(string reason) => new(null, reason);
}
