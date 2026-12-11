using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiTaskRelay.ClaudeCode;
using AiTaskRelay.Core;
using AiTaskRelay.Desktop;

namespace AiTaskRelay.Harness;

internal static class EditVerifyCommand
{
    internal const string LiveFlag = "--live";
    internal const string CreditAutoReloadOffFlag = "--confirm-codex-auto-reload-off";
    internal const string ClaudeModel = "claude-haiku-5-5";
    internal const string ClaudeEffort = "low";
    private const int ApprovalTimeoutMinutes = 10;

    // Recorded owner confirmation applies only to the browser workspace matched by this organization ID hash.
    private const string ReviewedTeamIdHash = "1D4C4795D852135BF91B7500CD7E640006E0AFD9B28C92229E87ECFBF54F77A0";

    internal static string? LiveBlock =>
        $"The edit-verify live gate remains closed without explicit opt-in and Codex auto-reload confirmation ({LiveFlag} {CreditAutoReloadOffFlag}).";

    internal static IReadOnlyList<string> ClaudeArguments { get; } =
        [.. ClaudeLaunchArguments.BuildDiagnostic(), "--model", ClaudeModel, "--effort", ClaudeEffort];

    internal static async Task<int> RunAsync(string[] args, TextWriter output, Func<ILiveBackend> createBackend,
        string? liveBlock, Func<Task<string?>> readApproval)
    {
        if (args is not ([] or ["--dry-run"] or [LiveFlag]))
        {
            output.WriteLine($"Usage: edit-verify [--dry-run | {LiveFlag} {CreditAutoReloadOffFlag}]");
            return 2;
        }

        PrintPlan(output, liveBlock);
        if (args is not [LiveFlag])
        {
            output.WriteLine("Recorded live diagnostic RLY-05622B16: PASSED. Relay read fixture.txt from disk; Codex returned OBSERVED status=ready; id=RLY-05622B16.");
            output.WriteLine("Recorded run: both session-reported models matched, effective effort was unverified, and Windows confirmed both jobs empty. Normal Live mode remains closed. See docs/edit-verify-run.md.");
            output.WriteLine("Dry run complete. No provider processes started, no requests sent, and no fixture created.");
            return 0;
        }

        if (liveBlock is not null)
            return 1;

        var backend = createBackend();
        if (backend.Requested(AgentKind.Claude) != new RequestedSettings(ClaudeModel, ClaudeEffort) ||
            backend.Requested(AgentKind.Codex) != new RequestedSettings(LaunchGate.CodexDiagnosticModel, LaunchGate.CodexDiagnosticEffort))
        {
            output.WriteLine("Blocked: the backend did not supply both exact model and effort pins.");
            return 1;
        }

        if (!await ApproveAsync(output, readApproval, "1. Send this exact prompt to Claude", EditVerifySession.ClaudePrompt))
            return 1;

        using var session = new EditVerifySession(backend, requireExactModelReport: true);
        session.BeginClaude();
        await WaitAsync(session, EditPhase.AwaitingWriteApproval);
        if (session.PendingDiff is not { } diff)
            return Report(output, session);

        foreach (var run in session.Diagnostics)
            output.WriteLine(run.CopyLine());
        var allowWrite = await ApproveAsync(output, readApproval, "2. Allow Relay to apply this exact diff", diff);
        session.DecideWrite(allowWrite);
        await WaitAsync(session, EditPhase.ReadyForSwitch);
        if (session.Preview() is not { } preview)
            return Report(output, session);

        if (!await ApproveAsync(output, readApproval, "3. Send this exact disk snapshot payload to Codex", preview.Text))
            session.StopHandoff(preview);
        else
            session.BeginHandoff(preview);
        await WaitAsync(session, EditPhase.Passed);
        return Report(output, session);
    }

    private static void PrintPlan(TextWriter output, string? liveBlock)
    {
        output.WriteLine("AI Task Relay edit-and-verify diagnostic");
        output.WriteLine($"Claude requested: {ClaudeModel} (Claude Haiku 5.5) / {ClaudeEffort}");
        output.WriteLine("Claude launch: ~/.local/bin/claude.exe  " +
            string.Join(" ", ClaudeArguments.Select(argument => argument.Length == 0 ? "\"\"" : argument)));
        output.WriteLine($"Codex requested: {LaunchGate.CodexDiagnosticModel} / {LaunchGate.CodexDiagnosticEffort}");
        output.WriteLine($"Codex launch: {CodexSmoke.Executable}  {string.Join(" ", RealLiveBackend.CodexArguments)}");
        output.WriteLine("Codex session: dedicated Relay profile, ChatGPT sign-in, official OpenAI route, zero credits required.");
        output.WriteLine("Codex isolation: ephemeral, read-only, network disabled, on-request approvals declined; interrupt on tool or approval events.");
        output.WriteLine("Claude isolation: sanitized environment, claude.ai login required, tools disabled. Both turns use Windows Job Objects.");
        PrintClaudeWorkspaceEvidence(output);
        output.WriteLine("Claude first reports its model after the prompt; a missing or mismatched model blocks the write. Effective effort is unverified.");
        output.WriteLine("Codex must list the exact model and effort and report the exact thread model before receiving the payload.");
        if (liveBlock is not null)
            output.WriteLine("Live blocked: " + liveBlock);
        output.WriteLine("Exact Claude proposal prompt");
        output.WriteLine(EditVerifySession.ClaudePrompt);
        output.WriteLine("Expected one-line diff");
        output.WriteLine(EditVerifySession.ProposedDiff);
        output.WriteLine("Codex payload template. Relay generates the actual snapshot from disk after the approved write.");
        output.Write(Handoff.Build(new TaskRecord(EditVerifySession.ClaudePrompt)
        {
            Decisions = [EditVerifySession.Decision],
            RemainingWork = EditVerifySession.ObservedSnapshot("<status-from-disk>", "<id-from-disk>"),
        }, new WorktreeSnapshot("", [" M fixture.txt"])));
    }

    private static void PrintClaudeWorkspaceEvidence(TextWriter output)
    {
        var (organization, cached) = ReadClaudeWorkspaceEvidence();
        if (organization is null)
        {
            output.WriteLine("Claude workspace: local profile could not be matched to the reviewed Team workspace. Usage-credit status unverified.");
            return;
        }

        output.WriteLine($"Claude workspace: {organization} (Team). Cached organization ID matches the workspace checked in the browser.");
        output.WriteLine("Claude CLI startup check (2.1.345): Haiku 5.5 with low effort · Claude Team. No prompt was sent.");
        output.WriteLine("Claude usage credits: OFF per workspace owner confirmation and company policy.");
        output.WriteLine(cached switch
        {
            JsonValueKind.False => "Claude local profile: cached usage-credit status agrees.",
            JsonValueKind.True => "Claude local profile: cached usage-credit status disagrees with the owner confirmation.",
            _ => "Claude local profile: cached usage-credit status unavailable.",
        });
    }

    internal static (string? Organization, JsonValueKind Credits) ReadClaudeWorkspaceEvidence()
    {
        var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude.json");
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(profile));
            var account = document.RootElement.GetProperty("oauthAccount");
            var organization = account.GetProperty("organizationName").GetString();
            if (account.GetProperty("organizationType").GetString() == "claude_team" &&
                account.GetProperty("organizationUuid").GetString() is { } id &&
                Guid.TryParse(id, out var teamId) &&
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(teamId.ToString("D")))) == ReviewedTeamIdHash &&
                !string.IsNullOrWhiteSpace(organization) && !organization.Any(char.IsControl))
            {
                var cached = account.TryGetProperty("hasExtraUsageEnabled", out var credits) ? credits.ValueKind : JsonValueKind.Undefined;
                return (organization, cached);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            // A missing or unreadable cache cannot establish the workspace match.
        }

        return (null, JsonValueKind.Undefined);
    }

    private static async Task<bool> ApproveAsync(TextWriter output, Func<Task<string?>> readApproval, string heading, string preview)
    {
        // A fresh challenge binds this response to this preview and this single approval request.
        var challenge = "approve " + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("N") + heading + preview)))[..16];
        output.WriteLine(heading);
        output.WriteLine(preview);
        output.WriteLine($"Enter {challenge} within {ApprovalTimeoutMinutes} minutes to approve.");
        output.Flush();
        try
        {
            if (await readApproval().WaitAsync(TimeSpan.FromMinutes(ApprovalTimeoutMinutes)) == challenge)
                return true;
        }
        catch (TimeoutException) { }

        output.WriteLine("Approval denied or expired. Diagnostic stopped.");
        return false;
    }

    internal static Task<string?> ReadApprovalAsync() => Console.IsInputRedirected
        ? Task.FromResult<string?>(null)
        : Task.Run(Console.ReadLine);

    private static async Task WaitAsync(EditVerifySession session, EditPhase target)
    {
        while (session.Phase != target && session.Phase is not (EditPhase.Stopped or EditPhase.Passed or EditPhase.Canceled))
            await Task.Delay(50);
    }

    private static int Report(TextWriter output, EditVerifySession session)
    {
        foreach (var run in session.Diagnostics)
            output.WriteLine(run.CopyLine());
        output.WriteLine(session.Text);
        return session.Phase == EditPhase.Passed ? 0 : 1;
    }
}
