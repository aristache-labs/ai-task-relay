using AiTaskRelay.Core;

namespace AiTaskRelay.Desktop;

internal enum SetupState { Ok, Missing, NeedsAction, Warning }

internal enum SetupAction { None, InstallGit, InstallCodex, InstallClaude, ChooseExecutable, SignInCodex, SignInClaude, CodexSandbox, UpdateCodex, UpdateClaude }

/// <summary>One line of the Setup screen: what was checked, what Relay found, and the one action that fixes it.</summary>
internal sealed record SetupItem(string Name, SetupState State, string Detail, SetupAction Action = SetupAction.None);

/// <summary>
/// Builds the Setup checklist from read-only status. Installs run only from a button, in a visible terminal, using the official
/// installers; Relay never uninstalls anything and never signs in for the operator.
/// </summary>
internal static class SetupCheck
{
    internal const string GitInstall = "winget install --id Git.Git --exact --source winget";
    internal const string CodexInstall = "winget install --id OpenAI.Codex --exact --source winget";
    internal const string ClaudeInstall = "irm https://claude.ai/install.ps1 | iex";

    internal static string? InstallCommand(SetupAction action) => action switch
    {
        SetupAction.InstallGit => GitInstall,
        SetupAction.InstallCodex => CodexInstall,
        SetupAction.InstallClaude => ClaudeInstall,
        _ => null,
    };

    /// <summary>The CLI's own updater, run on the install Relay uses. Null for any other action.</summary>
    internal static string? UpdateCommand(SetupAction action, string? executable) =>
        executable is not null && action is SetupAction.UpdateCodex or SetupAction.UpdateClaude
            ? $"& '{executable.Replace("'", "''")}' update" : null;

    internal static IReadOnlyList<SetupItem> Build(bool gitFound, AgentStatus codex, AgentStatus claude, string? latestCodex = null, string? latestClaude = null)
    {
        List<SetupItem> items =
        [
            gitFound ? new("Git", SetupState.Ok, "Found on PATH.") : new("Git", SetupState.Missing, "Relay needs Git to track what agents change.", SetupAction.InstallGit),
            Cli(codex, "Codex CLI", SetupAction.InstallCodex, latestCodex, SetupAction.UpdateCodex),
            Cli(claude, "Claude Code", SetupAction.InstallClaude, latestClaude, SetupAction.UpdateClaude),
        ];
        if (codex.Executable is not null)
        {
            items.Add(SignIn(codex, "Codex sign-in", SetupAction.SignInCodex));
            items.Add(codex.WindowsSandbox == "ready"
                ? new("Codex Windows sandbox", SetupState.Ok, "Ready.")
                : new("Codex Windows sandbox", SetupState.NeedsAction,
                    $"Status: {codex.WindowsSandbox ?? "unknown"}. Without it Codex runs read-only and Relay will not start it.", SetupAction.CodexSandbox));
        }

        if (claude.Executable is not null)
            items.Add(SignIn(claude, "Claude sign-in", SetupAction.SignInClaude));
        return items;
    }

    private static SetupItem Cli(AgentStatus status, string name, SetupAction install, string? latest = null, SetupAction update = SetupAction.None)
    {
        if (status.Executable is { } path && LatestVersions.IsOlder(status.Version, latest))
            return new(name, SetupState.Warning, $"{status.VersionText} at {path}. Update available: {latest} is the latest official release.", update);
        if (status.Executable is { } path2)
            return status.VersionVerified || status.CanChat
                ? new(name, SetupState.Ok, $"{status.VersionText} at {path2}")
                : new(name, SetupState.Warning, $"{status.VersionText} at {path2}. See the chat readiness checks below.");
        if (status.Candidates.Count > 1)
            return new(name, SetupState.NeedsAction,
                $"{status.Candidates.Count} installs found. Choose one below; removing the extra install is up to you:\n  " + string.Join("\n  ", status.Candidates),
                SetupAction.ChooseExecutable);
        return new(name, SetupState.Missing, status.Blocker ?? "Not installed.", install);
    }

    private static SetupItem SignIn(AgentStatus status, string name, SetupAction action) => status.SignIn switch
    {
        SignInState.SignedIn => new(name, SetupState.Ok, $"Signed in ({status.AuthMethod})."),
        SignInState.WrongMethod => new(name, SetupState.NeedsAction, $"Signed in with {status.AuthMethod}; Relay needs an account sign-in.", action),
        _ => new(name, SetupState.NeedsAction, status.Blocker ?? "Not signed in.", action),
    };
}
