using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiTaskRelay.Codex;

/// <summary>
/// Version-scoped launch policy for the ChatGPT authentication route of Codex App Server 0.167.0.
/// It proves only the authentication route and the absence of an API-key fallback on one connection.
/// It says nothing about paid credits or extra usage; the billing gate stays separate and closed.
/// </summary>
public sealed partial class CodexRoute
{
    public const string SupportedVersion = "0.167.0";
    public const string ChatGptAuth = "chatgpt";
    public const string OpenAiProvider = "openai";

    /// <summary>
    /// The only variables copied from Relay's environment, by name. Provider keys (OPENAI_API_KEY, CODEX_API_KEY,
    /// CODEX_ACCESS_TOKEN), endpoint and header overrides (CODEX_*_URL_OVERRIDE, CODEX_OSS_*, OPENAI_ORGANIZATION,
    /// OPENAI_PROJECT), proxies and CODEX_HOME itself are never read. CODEX_HOME is set to the dedicated profile.
    /// </summary>
    public static readonly IReadOnlyList<string> InheritedVariables =
    [
        "SystemRoot", "SystemDrive", "windir", "ComSpec", "PATHEXT", "PATH", "TEMP", "TMP",
        "USERPROFILE", "LOCALAPPDATA", "APPDATA", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS", "OS",
    ];

    private CodexRoute(string codexHome, IReadOnlyDictionary<string, string> environment) =>
        (CodexHome, Environment) = (codexHome, environment);

    public string Version => SupportedVersion;
    public string CodexHome { get; }
    public IReadOnlyDictionary<string, string> Environment { get; }

    /// <summary>
    /// Builds the child environment for a dedicated profile. <paramref name="readParent"/> is called only for
    /// <see cref="InheritedVariables"/>, so no other value of Relay's environment is ever read.
    /// </summary>
    public static (CodexRoute? Route, string? Reason) Create(
        string installedVersion, string profileDirectory, string defaultCodexHome, Func<string, string?> readParent)
    {
        if (installedVersion != SupportedVersion)
            return (null, $"Codex {installedVersion} is not the verified version {SupportedVersion}.");
        if (!Path.IsPathFullyQualified(profileDirectory) || !Directory.Exists(profileDirectory))
            return (null, "The dedicated Codex profile directory does not exist.");
        var home = Normalize(profileDirectory);
        if (string.Equals(home, Normalize(defaultCodexHome), StringComparison.OrdinalIgnoreCase))
            return (null, "The default Codex home is not a dedicated profile.");

        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in InheritedVariables)
            if (readParent(name) is { Length: > 0 } value)
                environment[name] = value;
        environment["CODEX_HOME"] = home;
        return (new CodexRoute(home, environment), null);
    }

    /// <summary>initialize: the connection must belong to this profile and this exact version.</summary>
    public string? CheckInitialize(JsonElement result)
    {
        if (Text(result, "codexHome") is not { } home || !string.Equals(Normalize(home), CodexHome, StringComparison.OrdinalIgnoreCase))
            return "The server is not running on the dedicated Codex profile.";
        // shortcut: userAgent format was read from v1.rs field names only; confirm the format on the live binary.
        return Text(result, "userAgent") is { } agent && VersionToken().IsMatch(agent)
            ? null : $"The server did not report Codex {SupportedVersion}.";
    }

    /// <summary>account/read: this process's own auth manager must hold a ChatGPT login. planType is never read.</summary>
    public static string? CheckAccount(JsonElement result) =>
        Property(result, "requiresOpenaiAuth") is { ValueKind: JsonValueKind.True } &&
        Property(result, "account") is { ValueKind: JsonValueKind.Object } account && Text(account, "type") == ChatGptAuth
            ? null : "The connection is not signed in through the ChatGPT authentication route.";

    /// <summary>config/read (effective, with the worktree as cwd): built-in provider, forced ChatGPT login, no endpoint override.</summary>
    public static string? CheckConfig(JsonElement result)
    {
        if (Property(result, "config") is not { ValueKind: JsonValueKind.Object } config)
            return "The effective configuration was not reported.";
        if (Text(config, "model_provider") is { } provider && provider != OpenAiProvider)
            return "A custom model provider is configured.";
        if (Property(config, "model_provider") is { ValueKind: not (JsonValueKind.String or JsonValueKind.Null) })
            return "The model provider is not reported as text.";
        if (Text(config, "forced_login_method") != ChatGptAuth)
            return "The profile does not force ChatGPT login.";
        // Unset or unknown values block: Relay does not assume provider defaults for sandbox, approval or command network.
        if (Text(config, "sandbox_mode") != "workspace-write")
            return "The effective sandbox mode is not workspace-write.";
        if (Text(config, "approval_policy") != "on-request")
            return "The effective approval policy is not on-request.";
        if (Property(config, "sandbox_workspace_write") is not { } workspaceWrite ||
            Property(workspaceWrite, "network_access") is not { ValueKind: JsonValueKind.False })
            return "Command network access is not reported as disabled.";
        foreach (var key in new[] { "openai_base_url", "chatgpt_base_url", "profile" })
            if (Property(config, key) is { ValueKind: not JsonValueKind.Null })
                return $"The configuration sets {key}.";
        return Property(config, "model_providers") is { } providers && Overrides(providers)
            ? "The configuration overrides the built-in openai provider." : null;
    }

    /// <summary>
    /// account/rateLimits/read: what the server itself returned about credits, for display only. It is never a
    /// spending guarantee, and absence is reported as absence. Auto-reload is not part of this response.
    /// </summary>
    public static string DescribeCredits(JsonElement result)
    {
        var credits = Property(result, "rateLimits") is { } snapshot ? Property(snapshot, "credits") : null;
        if (credits is not { ValueKind: JsonValueKind.Object } value)
            return "The server did not return a credit balance.";
        var has = Property(value, "hasCredits") is { ValueKind: JsonValueKind.True or JsonValueKind.False } flag
            ? flag.GetRawText() : "not returned";
        var balance = Text(value, "balance") ?? "not returned";
        var unlimited = Property(value, "unlimited") is { ValueKind: JsonValueKind.True or JsonValueKind.False } open
            ? open.GetRawText() : "not returned";
        return $"Server-reported credits: hasCredits={has}; balance={balance}; unlimited={unlimited}.";
    }

    /// <summary>configRequirements/read: managed policy must permit, not contradict, the route and Relay's settings.</summary>
    public static string? CheckRequirements(JsonElement result)
    {
        if (Property(result, "requirements") is not { } requirements)
            return "Managed requirements were not reported.";
        if (requirements.ValueKind == JsonValueKind.Null)
            return null;
        if (requirements.ValueKind != JsonValueKind.Object)
            return "Managed requirements are malformed.";
        if (!Permits(requirements, "allowedLoginMethods", ChatGptAuth))
            return "Managed policy does not permit ChatGPT login.";
        if (Property(requirements, "modelProvider") is { ValueKind: not JsonValueKind.Null } provider &&
            !(provider.ValueKind == JsonValueKind.String && provider.GetString() == OpenAiProvider))
            return "Managed policy requires another model provider.";
        if (Property(requirements, "modelProviders") is { } providers && Overrides(providers))
            return "Managed policy redefines the openai provider.";
        if (Property(requirements, "chatgptBaseUrl") is { ValueKind: not JsonValueKind.Null })
            return "Managed policy sets a ChatGPT base URL that this policy has not verified.";
        if (!Permits(requirements, "allowedSandboxModes", "workspace-write"))
            return "Managed policy does not permit the workspace-write sandbox.";
        return Permits(requirements, "allowedApprovalPolicies", "on-request")
            ? null : "Managed policy does not permit the on-request approval policy.";
    }

    private static bool Overrides(JsonElement providers) => providers.ValueKind switch
    {
        JsonValueKind.Null => false,
        JsonValueKind.Object => providers.TryGetProperty(OpenAiProvider, out _),
        _ => true,
    };

    /// <summary>Absent or null means unrestricted; a list must contain the value.</summary>
    private static bool Permits(JsonElement requirements, string field, string value) => Property(requirements, field) switch
    {
        null or { ValueKind: JsonValueKind.Null } => true,
        { ValueKind: JsonValueKind.Array } list => list.EnumerateArray()
            .Any(item => item.ValueKind == JsonValueKind.String && item.GetString() == value),
        _ => false,
    };

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static JsonElement? Property(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : null;

    private static string? Text(JsonElement element, string key) =>
        Property(element, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    [GeneratedRegex(@"/0\.167\.0(?![\w.])")]
    private static partial Regex VersionToken();
}
