using AiTaskRelay.Core;

namespace AiTaskRelay.Desktop;

internal enum SignInState { Unknown, SignedIn, SignedOut, WrongMethod }

/// <summary>
/// What Settings → Agents shows for one provider: which CLI and profile Relay uses, whether it is signed in, which models it reports,
/// and the one thing blocking a chat turn with the next action to take. Billing is information only and never blocks (user decision).
/// Account emails and tokens are never kept here.
/// </summary>
internal sealed record AgentStatus(
    AgentKind Agent,
    string? Executable,
    IReadOnlyList<string> Candidates,
    string? Version,
    bool VersionVerified,
    string? Profile,
    SignInState SignIn,
    string? AuthMethod,
    string Billing,
    IReadOnlyList<ModelOption> Models,
    string? CatalogError,
    string? Blocker,
    string? NextAction,
    string? WindowsSandbox = null,
    IReadOnlyList<UsageWindow>? Limits = null)
{
    internal bool CanChat => Blocker is null && Executable is not null && SignIn == SignInState.SignedIn && CatalogError is null && Models.Count > 0;

    internal string VersionText => Version is null ? "unknown"
        // Either agent: a newer CLI than the pinned diagnostic one is fine for chat once the chat checks pass.
        : CanChat ? $"{Version} (chat preflight passed)"
        : VersionVerified ? $"{Version} (verified)"
        : $"{Version} (detected)";

    internal string Describe() =>
        $"{Agent}{Environment.NewLine}" +
        $"  CLI       {Executable ?? "not selected"}{Environment.NewLine}" +
        $"  Version   {VersionText}{Environment.NewLine}" +
        $"  Profile   {Profile ?? "unknown"}{Environment.NewLine}" +
        $"  Sign-in   {SignIn switch { SignInState.SignedIn => "signed in", SignInState.SignedOut => "not signed in", SignInState.WrongMethod => "signed in with an unsupported method", _ => "unknown" }}" +
        (AuthMethod is null ? "" : $" ({AuthMethod})") + Environment.NewLine +
        $"  Billing   {Billing} (information only){Environment.NewLine}" +
        (WindowsSandbox is null ? "" : $"  Sandbox   Windows sandbox: {WindowsSandbox}{Environment.NewLine}") +
        $"  Models    {(CatalogError is not null ? "could not be read: " + CatalogError : $"{Models.Count} reported by the CLI")}" +
        (Blocker is null ? "" : $"{Environment.NewLine}  Blocked   {Blocker}{(NextAction is null ? "" : " → " + NextAction)}");
}

/// <summary>A login the operator started. Completing it requires the provider's own completion notification for this exact id.</summary>
internal sealed record LoginAttempt(string LoginId, string Url, string? UserCode);
