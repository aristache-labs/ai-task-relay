using System.Security.Cryptography;
using System.Text;
using AiTaskRelay.ClaudeCode;
using AiTaskRelay.Core;
using AiTaskRelay.Desktop;

namespace AiTaskRelay.Harness;

internal static class EditVerifyCommand
{
    internal const string LiveFlag = "--live";
    internal const string ClaudeModel = "claude-haiku-5-5";
    internal const string ClaudeEffort = "low";

    // The local 2.1.345 binary contains the identifier. Neither its embedded strings nor
    // the available documentation establish low effort support for this model on claude.ai.
    internal static string? ClaudePinBlock =>
        "Claude Code 2.1.345 contains claude-haiku-5-5, but low effort support for this model on the claude.ai route is unverified.";

    internal static IReadOnlyList<string> ClaudeArguments { get; } =
        [.. ClaudeLaunchArguments.BuildDiagnostic(), "--model", ClaudeModel, "--effort", ClaudeEffort];

    internal static async Task<int> RunAsync(string[] args, TextWriter output, Func<ILiveBackend> createBackend,
        string? pinBlock, Func<Task<string?>> readApproval)
    {
        if (args is not ([] or ["--dry-run"] or [LiveFlag]))
        {
            output.WriteLine("Usage: edit-verify [--dry-run | --live]");
            return 2;
        }

        PrintPlan(output, pinBlock);
        if (args is not [LiveFlag])
        {
            output.WriteLine("Dry run complete. No provider processes started, no requests sent, and no fixture created.");
            return 0;
        }

        if (pinBlock is not null)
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

    private static void PrintPlan(TextWriter output, string? pinBlock)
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
        output.WriteLine("Claude first reports its model after the prompt; a missing or mismatched model blocks the write. Effective effort is unverified.");
        output.WriteLine("Codex must list the exact model and effort and report the exact thread model before receiving the payload.");
        if (pinBlock is not null)
            output.WriteLine("Live blocked: " + pinBlock);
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

    private static async Task<bool> ApproveAsync(TextWriter output, Func<Task<string?>> readApproval, string heading, string preview)
    {
        // A fresh challenge binds this response to this preview and this single approval request.
        var challenge = "approve " + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("N") + heading + preview)))[..16];
        output.WriteLine(heading);
        output.WriteLine(preview);
        output.WriteLine($"Enter {challenge} within 120 seconds to approve.");
        output.Flush();
        try
        {
            if (await readApproval().WaitAsync(TimeSpan.FromSeconds(120)) == challenge)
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
