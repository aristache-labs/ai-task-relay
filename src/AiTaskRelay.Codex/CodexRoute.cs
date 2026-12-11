using AiTaskRelay.Core;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiTaskRelay.Codex;

/// <summary>
/// Version-scoped launch policy for the ChatGPT authentication route of Codex App Server 0.167.0.
/// It proves only the authentication route and the absence of an API-key fallback on one connection.
/// It says nothing about paid credits or extra usage; the billing gate stays separate and closed.
/// </summary>
public enum EndpointClass { Official, Different, Unverified }

/// <summary>Observed passes. Blocked contradicts the route. Unavailable means the evidence is missing. Only Observed opens a gate.</summary>
public enum FindingState { Observed, Blocked, Unavailable }

public sealed record RouteFinding(string Name, FindingState State, string Detail);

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

    private CodexRoute(string codexHome, IReadOnlyDictionary<string, string> environment, string installedVersion) =>
        (CodexHome, Environment, InstalledVersion) = (codexHome, environment, installedVersion);

    public string Version => SupportedVersion;
    /// <summary>What <c>codex --version</c> reported. Differs from <see cref="SupportedVersion"/> only for a route created with allowUnverifiedVersion.</summary>
    public string InstalledVersion { get; }
    public bool VersionVerified => InstalledVersion == SupportedVersion;
    public string CodexHome { get; }
    public IReadOnlyDictionary<string, string> Environment { get; }

    /// <summary>
    /// Builds the child environment for a dedicated profile. <paramref name="readParent"/> is called only for
    /// <see cref="InheritedVariables"/>, so no other value of Relay's environment is ever read.
    /// </summary>
    public static (CodexRoute? Route, string? Reason) Create(
        string installedVersion, string profileDirectory, string defaultCodexHome, Func<string, string?> readParent, bool allowUnverifiedVersion = false)
    {
        // Live chat accepts other versions and warns; the diagnostics never do.
        if (installedVersion != SupportedVersion && (!allowUnverifiedVersion || string.IsNullOrWhiteSpace(installedVersion)))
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
        return (new CodexRoute(home, environment, installedVersion), null);
    }

    /// <summary>initialize: the connection must belong to this profile and this exact version.</summary>
    public string? CheckInitialize(JsonElement result)
    {
        if (Text(result, "codexHome") is not { } home || !string.Equals(Normalize(home), CodexHome, StringComparison.OrdinalIgnoreCase))
            return "The server is not running on the dedicated Codex profile.";
        // shortcut: userAgent format was read from v1.rs field names only; confirm the format on the live binary.
        return !VersionVerified || Text(result, "userAgent") is { } agent && VersionToken().IsMatch(agent)
            ? null : $"The server did not report Codex {SupportedVersion}.";
    }

    /// <summary>account/read: this process's own auth manager must hold a ChatGPT login. planType is never read.</summary>
    public static string? CheckAccount(JsonElement result) =>
        Property(result, "requiresOpenaiAuth") is { ValueKind: JsonValueKind.True } &&
        Property(result, "account") is { ValueKind: JsonValueKind.Object } account && Text(account, "type") == ChatGptAuth
            ? null : "The connection is not signed in through the ChatGPT authentication route.";

    /// <summary>
    /// The ChatGPT backend base URL that the packaged defaults (config/defaults.toml, rust-v0.167.0) supply when no
    /// layer overrides it. It is used for auth, workspace routing and backend calls such as rate limits. Model
    /// inference on ChatGPT auth uses the built-in provider's own endpoint (CHATGPT_CODEX_BASE_URL), which only
    /// <c>openai_base_url</c> or a provider override can change, and both are checked separately.
    /// </summary>
    public const string OfficialBackendBaseUrl = "https://chatgpt.com/backend-api/";

    /// <summary>Classifies without ever echoing the value: official, different, or unverified.</summary>
    public static EndpointClass ClassifyBackendBaseUrl(JsonElement? value)
    {
        if (value is not { ValueKind: JsonValueKind.String } text || text.GetString() is not { Length: > 0 } url ||
            !Uri.TryCreate(url, UriKind.Absolute, out _))
            return EndpointClass.Unverified;
        // Exact comparison on purpose: it rejects lookalike hosts, http, ports, other paths, userinfo, queries and fragments.
        return string.Equals(url, OfficialBackendBaseUrl, StringComparison.Ordinal) ? EndpointClass.Official : EndpointClass.Different;
    }

    /// <summary>config/read (effective, with the worktree as cwd): every independent check, none short-circuiting the rest.</summary>
    public static IReadOnlyList<RouteFinding> EvaluateConfig(JsonElement result, bool diagnostic = false)
    {
        if (Property(result, "config") is not { ValueKind: JsonValueKind.Object } config)
            return [new("effective configuration", FindingState.Unavailable, "The effective configuration was not reported.")];
        var provider = Property(config, "model_provider");
        var workspaceWrite = Property(config, "sandbox_workspace_write");
        var network = workspaceWrite is { } write ? Property(write, "network_access") : null;
        // The server drops packaged-default entries from origins, so a value with no origin came from the defaults.
        var explicitLayer = Property(result, "origins") is { ValueKind: JsonValueKind.Object } origins &&
            origins.TryGetProperty("chatgpt_base_url", out _);
        var endpoint = ClassifyBackendBaseUrl(Property(config, "chatgpt_base_url"));
        var overrideKey = new[] { "openai_base_url", "profile" }.FirstOrDefault(key => Property(config, key) is { ValueKind: not JsonValueKind.Null });

        return
        [
            provider switch
            {
                null or { ValueKind: JsonValueKind.Null } => new("model provider", FindingState.Observed, "built-in default (openai)"),
                { ValueKind: JsonValueKind.String } text when text.GetString() == OpenAiProvider =>
                    new("model provider", FindingState.Observed, "openai"),
                { ValueKind: JsonValueKind.String } => new("model provider", FindingState.Blocked, "A custom model provider is configured."),
                _ => new("model provider", FindingState.Blocked, "The model provider is not reported as text."),
            },
            Text(config, "forced_login_method") == ChatGptAuth
                ? new("forced login method", FindingState.Observed, "chatgpt")
                : new("forced login method", Property(config, "forced_login_method") is null or { ValueKind: JsonValueKind.Null }
                    ? FindingState.Unavailable : FindingState.Blocked, "The profile does not force ChatGPT login."),
            endpoint switch
            {
                EndpointClass.Official => new("ChatGPT backend endpoint", FindingState.Observed,
                    $"official ({(explicitLayer ? "set by a configuration layer to the official value" : "packaged default, no layer override")})"),
                EndpointClass.Different => new("ChatGPT backend endpoint", FindingState.Blocked, "The ChatGPT backend endpoint is different from the official one."),
                _ => new("ChatGPT backend endpoint", FindingState.Unavailable, "The ChatGPT backend endpoint could not be verified."),
            },
            overrideKey is not null
                ? new("endpoint and profile overrides", FindingState.Blocked, $"The configuration sets {overrideKey}.")
                : Property(config, "model_providers") is { } providers && Overrides(providers)
                    ? new("endpoint and profile overrides", FindingState.Blocked, "The configuration overrides the built-in openai provider.")
                    : new("endpoint and profile overrides", FindingState.Observed, "none (openai_base_url, profile and openai provider override absent)"),
            Text(config, "sandbox_mode") switch
            {
                "workspace-write" => new("sandbox", FindingState.Observed, "workspace-write"),
                // The one-turn diagnostic narrows the thread to read-only; the profile may only request the same or a narrower mode.
                "read-only" when diagnostic => new("sandbox", FindingState.Observed, "read-only"),
                { } => new("sandbox", FindingState.Blocked, "The effective sandbox mode is not workspace-write."),
                null => new("sandbox", FindingState.Unavailable, "The effective sandbox mode is not reported."),
            },
            Text(config, "approval_policy") switch
            {
                "on-request" => new("approval policy", FindingState.Observed, "on-request"),
                { } => new("approval policy", FindingState.Blocked, "The effective approval policy is not on-request."),
                null => new("approval policy", FindingState.Unavailable, "The effective approval policy is not reported."),
            },
            network switch
            {
                { ValueKind: JsonValueKind.False } => new("command network access", FindingState.Observed, "disabled"),
                { ValueKind: JsonValueKind.True } => new("command network access", FindingState.Blocked, "Command network access is enabled."),
                _ => new("command network access", FindingState.Unavailable, "Command network access is not reported as disabled."),
            },
        ];
    }

    /// <summary>First reason the effective configuration blocks the route, or null. Unknown counts as blocked.</summary>
    public static string? CheckConfig(JsonElement result, bool diagnostic = false) =>
        EvaluateConfig(result, diagnostic).FirstOrDefault(finding => finding.State != FindingState.Observed)?.Detail;

    /// <summary>
    /// account/rateLimits/read: what the server itself returned about credits, for display only. It is never a
    /// spending guarantee, and absence is reported as absence. Auto-reload is not part of this response.
    /// </summary>
    /// <summary>The plan's usage windows as the server reports them (account/rateLimits/read or /updated), e.g. "5-hour limit 24% used, resets Thu 14:30".</summary>
    public static string? DescribeLimits(JsonElement result)
    {
        var snapshot = Property(result, "rateLimits") ?? result;
        var parts = new List<string>();
        foreach (var name in new[] { "primary", "secondary" })
        {
            if (Property(snapshot, name) is not { ValueKind: JsonValueKind.Object } window ||
                Property(window, "usedPercent") is not { ValueKind: JsonValueKind.Number } used)
                continue;
            var minutes = Property(window, "windowDurationMins") is { ValueKind: JsonValueKind.Number } length ? length.GetInt64() : (long?)null;
            var label = minutes switch
            {
                10080 => "Weekly",
                { } days when days % 1440 == 0 => $"{days / 1440}-day",
                { } hours when hours % 60 == 0 => $"{hours / 60}-hour",
                _ => name == "primary" ? "Short" : "Long",
            };
            var reset = Property(window, "resetsAt") is { ValueKind: JsonValueKind.Number } at
                ? $", resets {DateTimeOffset.FromUnixTimeSeconds(at.GetInt64()).ToLocalTime():ddd HH:mm}" : "";
            parts.Add($"{label} limit {used.GetInt32()}% used{reset}");
        }
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    /// <summary>The same windows as numbers, for the usage-based switch. A window longer than a day counts as weekly.</summary>
    public static IReadOnlyList<UsageWindow> Windows(JsonElement result)
    {
        var snapshot = Property(result, "rateLimits") ?? result;
        var windows = new List<UsageWindow>();
        foreach (var name in new[] { "primary", "secondary" })
        {
            if (Property(snapshot, name) is not { ValueKind: JsonValueKind.Object } window ||
                Property(window, "usedPercent") is not { ValueKind: JsonValueKind.Number } used)
                continue;
            var weekly = Property(window, "windowDurationMins") is { ValueKind: JsonValueKind.Number } length ? length.GetInt64() > 1440 : name == "secondary";
            DateTimeOffset? reset = Property(window, "resetsAt") is { ValueKind: JsonValueKind.Number } at ? DateTimeOffset.FromUnixTimeSeconds(at.GetInt64()) : null;
            windows.Add(new(weekly, used.GetDouble(), reset));
        }
        return windows;
    }

    /// <summary>Tokens the thread has used so far (thread/tokenUsage/updated), e.g. "41,230 tokens in this conversation (1,204 output)".</summary>
    public static string? DescribeTokens(JsonElement usage) =>
        Property(usage, "total") is { ValueKind: JsonValueKind.Object } total &&
        Property(total, "totalTokens") is { ValueKind: JsonValueKind.Number } all &&
        Property(total, "outputTokens") is { ValueKind: JsonValueKind.Number } output
            ? $"{all.GetInt64():N0} tokens in this conversation ({output.GetInt64():N0} output)"
            : null;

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

    /// <summary>
    /// The one-turn diagnostic requires the server itself to report no credit balance: credits present or unlimited, or a missing or
    /// unparseable report, all block. This is a report from the server, not a spending guarantee.
    /// </summary>
    public static string? CheckZeroCredits(JsonElement result)
    {
        var credits = Property(result, "rateLimits") is { } snapshot ? Property(snapshot, "credits") : null;
        if (credits is not { ValueKind: JsonValueKind.Object } value)
            return "The server did not report a credit balance.";
        if (Property(value, "hasCredits") is not { ValueKind: JsonValueKind.False })
            return "The server did not report hasCredits=false.";
        if (Property(value, "unlimited") is not { ValueKind: JsonValueKind.False })
            return "The server did not report unlimited=false.";
        return Property(value, "balance") is { ValueKind: JsonValueKind.String } balance &&
            decimal.TryParse(balance.GetString(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var amount) && amount == 0
            ? null : "The server did not report a zero credit balance.";
    }

    /// <summary>configRequirements/read: managed policy must permit, not contradict, the route and Relay's settings.</summary>
    public static string? CheckRequirements(JsonElement result, string sandboxMode = "workspace-write", string approvalPolicy = "on-request")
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
        if (!Permits(requirements, "allowedSandboxModes", sandboxMode))
            return $"Managed policy does not permit the {sandboxMode} sandbox.";
        return Permits(requirements, "allowedApprovalPolicies", approvalPolicy)
            ? null : $"Managed policy does not permit the {approvalPolicy} approval policy.";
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
