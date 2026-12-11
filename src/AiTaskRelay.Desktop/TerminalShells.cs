namespace AiTaskRelay.Desktop;

/// <summary>A shell the terminal can start, always by full path.</summary>
internal sealed record TerminalShell(string Name, string Path, string[] Arguments, Dictionary<string, string>? Environment = null)
{
    public override string ToString() => Name;
}

/// <summary>
/// The shells installed on this machine, found only at their install locations by full path, so an exe of the same name
/// planted in the project folder (or earlier on PATH) is never the one started.
/// </summary>
internal static class TerminalShells
{
    // Shows only the folder's name in the prompt ("PS ai-task-relay>"), set after the profile so it wins over a profile prompt.
    private const string ShortPrompt = "function prompt { $p = $ExecutionContext.SessionState.Path.CurrentLocation.ProviderPath; " +
        "$n = Split-Path $p -Leaf; \"PS $(if ($n) { $n } else { $p })> \" }";

    internal static IReadOnlyList<TerminalShell> Find() => Find(File.Exists,
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.SystemDirectory);

    internal static IReadOnlyList<TerminalShell> Find(Func<string, bool> exists, string programFiles, string system32)
    {
        TerminalShell[] candidates =
        [
            new("PowerShell 7", Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe"), ["-NoLogo", "-NoExit", "-Command", ShortPrompt]),
            new("Windows PowerShell", Path.Combine(system32, "WindowsPowerShell", "v1.0", "powershell.exe"), ["-NoLogo", "-NoExit", "-Command", ShortPrompt]),
            new("Command Prompt", Path.Combine(system32, "cmd.exe"), []),
            new("Git Bash", Path.Combine(programFiles, "Git", "bin", "bash.exe"), ["--login", "-i"],
                // Runs before each prompt, after the profiles set PS1, so the prompt shows only the folder's name.
                new() { ["PROMPT_COMMAND"] = "PS1='\\W\\$ '" }),
            new("WSL", Path.Combine(system32, "wsl.exe"), []),
        ];
        return candidates.Where(shell => exists(shell.Path)).ToList();
    }

    /// <summary>The saved shell if it is still installed, else PowerShell 7, else the first one found.</summary>
    internal static TerminalShell? Pick(IReadOnlyList<TerminalShell> shells, string? saved) =>
        shells.FirstOrDefault(shell => string.Equals(shell.Path, saved, StringComparison.OrdinalIgnoreCase)) ?? shells.FirstOrDefault();
}
