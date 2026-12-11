using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AiTaskRelay.ClaudeCode;
using AiTaskRelay.Core;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Harness;

/// <summary>
/// Opt-in, one-turn Claude diagnostic through the real adapter and Windows Job Object. Normal live execution stays blocked: only a
/// diagnostic permit from <see cref="LaunchGate.AuthorizeClaudeDiagnostic"/> can start, and it claims the login context, not the session's billing.
/// Raw CLI output, account details and settings values are never printed.
/// </summary>
internal static class ClaudeSmoke
{
    internal const string ApprovalFlag = "--approved-live-claude-turn";
    private const string Prompt = "Reply with exactly RELAY_CLAUDE_SMOKE_OK and nothing else.";
    private const string Marker = "RELAY_CLAUDE_SMOKE_OK";
    private static readonly string[] Allowlist =
    [
        "SystemRoot", "windir", "ComSpec", "PATH", "PATHEXT", "TEMP", "TMP", "USERPROFILE", "LOCALAPPDATA", "APPDATA",
        "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS", "OS", "SystemDrive",
    ];
    private static readonly string[] RequiredHelpFlags =
    [
        "--safe-mode", "--tools", "--disable-slash-commands", "--strict-mcp-config", "--no-session-persistence",
        "--permission-prompts", "--include-partial-messages", "--input-format", "--output-format",
    ];

    internal static async Task<int> RunAsync(bool approved)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var executable = ExecutableResolver.Validate(Path.Combine(profile, ".local", "bin", "claude.exe"));
        var env = Allowlist.Select(name => (name, value: Environment.GetEnvironmentVariable(name)))
            .Where(pair => !string.IsNullOrEmpty(pair.value)).ToDictionary(pair => pair.name, pair => pair.value!, StringComparer.OrdinalIgnoreCase);
        Console.WriteLine($"Executable: {executable.Path ?? executable.Error}");
        Console.WriteLine($"Child environment: {string.Join(", ", env.Keys.Order(StringComparer.OrdinalIgnoreCase))} (names only)");
        Console.WriteLine($"Arguments: {string.Join(" ", ClaudeLaunchArguments.BuildDiagnostic().Select(argument => argument.Length == 0 ? "\"\"" : argument))}");
        if (executable.Path is null)
            return 1;
        if (!approved)
        {
            Console.WriteLine($"Dry run only. Nothing was started. Re-run with {ApprovalFlag} after explicit approval.");
            return 3;
        }

        var ready = await PreflightAsync(executable.Path, env);
        if (ready is null)
            return 1;
        return await Turn(ready.Executable, ready.Arguments, ready.Environment, ready.Permit);
    }

    internal sealed record ClaudeReady(string Executable, IReadOnlyList<string> Arguments, Dictionary<string, string> Environment, LaunchPermit Permit);

    /// <summary>Environment allowlist for the sanitized Claude launch context (names only are ever printed).</summary>
    internal static Dictionary<string, string> SanitizedEnvironment() => Allowlist
        .Select(name => (name, value: Environment.GetEnvironmentVariable(name)))
        .Where(pair => !string.IsNullOrEmpty(pair.value)).ToDictionary(pair => pair.name, pair => pair.value!, StringComparer.OrdinalIgnoreCase);

    /// <summary>The reviewed pre-launch checks. Read-only; sends no prompt. Returns null, after printing why, when anything blocks.</summary>
    internal static async Task<ClaudeReady?> PreflightAsync(string executablePath, Dictionary<string, string> env, IReadOnlyList<string>? pinnedArguments = null)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        // 1. Pinned version.
        var version = await Tool(executablePath, ["--version"], env);
        var versionOk = version.Exit == 0 && version.Output.Trim() == $"{LaunchGate.ClaudeDiagnosticVersion} (Claude Code)";
        if (!Check("pinned version", versionOk, versionOk ? $"reports {LaunchGate.ClaudeDiagnosticVersion}" : "not the pinned version or unreadable"))
            return null;

        // 2. The isolation controls exist in this binary's help.
        var help = await Tool(executablePath, ["--help"], env);
        var requiredFlags = pinnedArguments is null ? RequiredHelpFlags : [.. RequiredHelpFlags, "--model", "--effort"];
        var missing = requiredFlags.Where(flag => !help.Output.Contains(flag, StringComparison.Ordinal)).ToList();
        if (!Check("isolation controls listed in --help", help.Exit == 0 && missing.Count == 0, missing.Count == 0 ? "all present" : $"missing: {string.Join(", ", missing)}"))
            return null;

        // 3. Endpoint, proxy, key and managed-policy indications. Names and host comparisons only; no values.
        var indications = SettingsIndications(Path.Combine(profile, ".claude", "settings.json"));
        var managed = ManagedPolicyFiles();
        var custom = indications.Contains("custom-endpoint") || indications.Contains("proxy");
        var apiKey = indications.Contains("api-key");
        Check("user settings: custom endpoint or proxy", !custom, custom ? "indicated" : "none");
        Check("user settings: API-key or provider route", !apiKey && !indications.Contains("provider-route"), apiKey || indications.Contains("provider-route") ? "indicated" : "none");
        Check("managed policy files on this machine", managed.Count == 0, managed.Count == 0 ? "none found (server-managed policy cannot be seen from here)" : $"{managed.Count} present");
        if (custom || apiKey || indications.Contains("provider-route") || managed.Count > 0)
            return StopNull("an endpoint, proxy, key or managed-policy indication was found");

        // 4. Read-only auth status in the same sanitized context.
        var auth = await Tool(executablePath, ["auth", "status"], env);
        bool? loggedIn = null;
        string? method = null;
        var teamFirstParty = false;
        try
        {
            using var document = JsonDocument.Parse(auth.Output);
            loggedIn = document.RootElement.TryGetProperty("loggedIn", out var l) && l.ValueKind is JsonValueKind.True or JsonValueKind.False ? l.GetBoolean() : null;
            method = document.RootElement.TryGetProperty("authMethod", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            teamFirstParty = document.RootElement.TryGetProperty("subscriptionType", out var plan) && plan.ValueEquals("team") &&
                document.RootElement.TryGetProperty("apiProvider", out var provider) && provider.ValueEquals("firstParty");
        }
        catch (JsonException) { }
        Console.WriteLine($"auth status: exit={auth.Exit} signedIn={(loggedIn?.ToString() ?? "unknown")} method={method ?? "unknown"} (login context only; not the session's billing)");
        if (auth.Exit != 0 || loggedIn != true || method != "claude.ai")
            return StopNull("the login context is not a signed-in claude.ai subscription");
        if (pinnedArguments is not null && !teamFirstParty)
            return StopNull("the pinned diagnostic requires first-party Claude Team authentication");

        var evidence = new ClaudeDiagnosticEvidence(LaunchGate.ClaudeDiagnosticVersion, true, method, false, false, false);
        var arguments = pinnedArguments ?? ClaudeLaunchArguments.BuildDiagnostic();
        var permit = LaunchGate.AuthorizeClaudeDiagnostic(executablePath, arguments, env, evidence);
        if (permit is null)
            return StopNull("the launch gate refused the diagnostic permit");

        return new ClaudeReady(executablePath, arguments, env, permit);
    }

    private static ClaudeReady? StopNull(string reason)
    {
        Stop(reason);
        return null;
    }

    private static async Task<int> Turn(string executable, IReadOnlyList<string> arguments, Dictionary<string, string> env, LaunchPermit permit)
    {
        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var relay = new TaskCoordinator(fixture.Worktree, lease, new MemoryTaskStore(), new TaskRecord(Prompt));
        var text = new StringBuilder();
        var frames = new List<string>();
        var adapter = new ClaudeCodeAdapter(lease, new ClaudeCodeLaunch(executable, arguments, "default", "default", permit),
            (_, _) => Task.FromResult(false), delta => { lock (text) text.Append(delta); }, relay.ObserveTurnEnd, null,
            frame => { lock (frames) if (!frames.Contains(frame)) frames.Add(frame); });

        Console.WriteLine("Starting the one diagnostic turn (bounded at 90 seconds).");
        var started = relay.Start(adapter);
        if (!started)
            return Stop("the adapter did not start (blocked or missing CLI)");
        var runId = relay.Task.RunId!.Value;
        var timedOut = false;
        var forced = false;
        try
        {
            await adapter.Completion!.WaitAsync(TimeSpan.FromSeconds(90));
        }
        catch (TimeoutException)
        {
            timedOut = true;
            try { await adapter.InterruptAsync(); } catch (IOException) { }
            try { await adapter.Completion!.WaitAsync(TimeSpan.FromSeconds(10)); } catch (TimeoutException) { }
        }

        // Windows, not the adapter, decides whether the job is empty. Force the job only if the CLI did not exit on its own.
        var deadline = DateTime.UtcNow.AddSeconds(15);
        var empty = false;
        while (!(empty = lease.ObserveExit(runId)) && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        if (!empty)
        {
            forced = true;
            lease.Terminate(runId);
            deadline = DateTime.UtcNow.AddSeconds(10);
            while (!(empty = lease.ObserveExit(runId)) && DateTime.UtcNow < deadline)
                await Task.Delay(50);
        }

        string received;
        lock (text) received = text.ToString();
        var outcome = relay.Task.Outcome;
        lock (frames) Console.WriteLine($"Frame kinds seen: {string.Join(", ", frames)}");
        Console.WriteLine($"Outcome: {outcome}; timedOut={timedOut}; job empty (Windows confirmed): {empty}; forced termination: {forced}");
        Console.WriteLine($"Relay received text length {received.Length}; exact marker: {received == Marker}; contains marker: {received.Contains(Marker, StringComparison.Ordinal)}");
        var pass = !timedOut && outcome == RunOutcome.Completed && received == Marker && empty;
        Console.WriteLine(pass ? "PASS: Relay received the marker and Windows confirmed the job empty." : "FAIL: see the outcome above.");
        Console.WriteLine("Live gate: normal execution remains blocked. This confirms the login context only, not the session's billing.");
        return pass ? 0 : 1;
    }

    internal static async Task<(int Exit, string Output)> Tool(string executable, string[] args, Dictionary<string, string> env)
    {
        var directory = Directory.CreateTempSubdirectory("relay-claude-tool-");
        try
        {
            var start = new ProcessStartInfo(executable)
            {
                WorkingDirectory = directory.FullName, RedirectStandardOutput = true, RedirectStandardError = true,
                RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true,
            };
            foreach (var argument in args)
                start.ArgumentList.Add(argument);
            start.Environment.Clear();
            foreach (var (name, value) in env)
                start.Environment[name] = value;
            using var process = Process.Start(start)!;
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(30000))
            {
                process.Kill(entireProcessTree: true);
                return (-1, "");
            }

            await error;
            return (process.ExitCode, await output);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static HashSet<string> SettingsIndications(string path)
    {
        var found = new HashSet<string>();
        if (!File.Exists(path))
            return found;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (document.RootElement.TryGetProperty("apiKeyHelper", out _))
                found.Add("api-key");
            if (!document.RootElement.TryGetProperty("env", out var envBlock) || envBlock.ValueKind != JsonValueKind.Object)
                return found;
            foreach (var entry in envBlock.EnumerateObject())
            {
                var name = entry.Name.ToUpperInvariant();
                if (name.Contains("PROXY"))
                    found.Add("proxy");
                else if (name.EndsWith("BASE_URL", StringComparison.Ordinal) || name.EndsWith("UNIX_SOCKET", StringComparison.Ordinal))
                {
                    var official = entry.Name == "ANTHROPIC_BASE_URL" && entry.Value.ValueKind == JsonValueKind.String &&
                        Uri.TryCreate(entry.Value.GetString(), UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.Host == "api.anthropic.com" && uri.Port == 443;
                    if (!official)
                        found.Add("custom-endpoint");
                }
                else if (name is "ANTHROPIC_API_KEY" or "ANTHROPIC_AUTH_TOKEN" or "ANTHROPIC_FOUNDRY_API_KEY")
                    found.Add("api-key");
                else if (name.StartsWith("CLAUDE_CODE_USE_", StringComparison.Ordinal) || name is "ANTHROPIC_PROFILE" or "ANTHROPIC_FEDERATION_RULE_ID")
                    found.Add("provider-route");
            }
        }
        catch (JsonException) { found.Add("unreadable"); }
        return found;
    }

    private static List<string> ManagedPolicyFiles()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ClaudeCode");
        var files = new List<string>();
        if (File.Exists(Path.Combine(root, "managed-settings.json")))
            files.Add("managed-settings.json");
        var dropIns = Path.Combine(root, "managed-settings.d");
        if (Directory.Exists(dropIns))
            files.AddRange(Directory.EnumerateFiles(dropIns, "*.json").Select(Path.GetFileName)!);
        return files;
    }

    private static bool Check(string name, bool passed, string detail)
    {
        Console.WriteLine($"{(passed ? "PASS" : "BLOCK")}: {name} [{detail}]");
        return passed;
    }

    private static int Stop(string reason)
    {
        Console.WriteLine($"STOPPED before sending any prompt: {reason}. Live gate: CLOSED.");
        return 1;
    }
}
