using AiTaskRelay.Core;
using AiTaskRelay.Harness;

if (args is ["containment-fixture", var role, var directory])
    return await ContainmentFixture.RunAsync(role, directory);
if (args is ["codex-fake", var scenario, var fixtureDirectory])
    return await CodexStdioFixture.RunAsync(scenario, fixtureDirectory);
if (args is ["claude-fake", var claudeScenario])
    return await ClaudeStdioFixture.RunAsync(claudeScenario);
if (args is ["codex-readiness", ..var readinessFlags] && readinessFlags.All(flag => flag == CodexReadiness.ApprovalFlag))
    return await CodexReadiness.RunAsync(readinessFlags.Length == 1);

if (args is ["claude-smoke", ..var smokeFlags] && smokeFlags.All(flag => flag == ClaudeSmoke.ApprovalFlag))
    return await ClaudeSmoke.RunAsync(smokeFlags.Length == 1);

if (args is ["codex-smoke", ..var codexSmokeFlags] && codexSmokeFlags.All(flag => flag == CodexSmoke.ApprovalFlag))
    return await CodexSmoke.RunAsync(codexSmokeFlags.Length == 1);

if (args is ["chat-revert-smoke", var revertAgent, var revertModel, var revertEffort] && Enum.TryParse<AgentKind>(revertAgent, true, out var revertKind))
    return await ChatSmoke.RunAsync(revertKind, revertModel, revertEffort, edit: true, revert: true);
// Unrestricted mode (Codex Full access / Claude Bypass permissions): the same one-file edit, expected to run with no approvals.
if (args is ["chat-unrestricted-smoke", var freeAgent, var freeModel, var freeEffort, ..var freeExe] && freeExe.Length <= 1 && Enum.TryParse<AgentKind>(freeAgent, true, out var freeKind))
    return await ChatSmoke.RunAsync(freeKind, freeModel, freeEffort, freeExe.FirstOrDefault(), edit: true, mode: PermissionMode.FullAccess);
if (args is ["chat-edit-smoke", var editAgent, var editModel, var editEffort, ..var editExe] && editExe.Length <= 1 && Enum.TryParse<AgentKind>(editAgent, true, out var editKind))
    return await ChatSmoke.RunAsync(editKind, editModel, editEffort, editExe.FirstOrDefault(), edit: true);
if (args is ["chat-resume-smoke", var resumeAgent, var resumeModel, var resumeEffort, ..var resumeExe] && resumeExe.Length <= 1 && Enum.TryParse<AgentKind>(resumeAgent, true, out var resumeKind))
    return await ChatSmoke.RunAsync(resumeKind, resumeModel, resumeEffort, resumeExe.FirstOrDefault(), resume: true);
if (args is ["chat-smoke", var chatAgent, var chatModel, var chatEffort, ..var chatExe] && chatExe.Length <= 1 && Enum.TryParse<AgentKind>(chatAgent, true, out var chatKind))
    return await ChatSmoke.RunAsync(chatKind, chatModel, chatEffort, chatExe.FirstOrDefault());

if (args is ["handoff-smoke", ..var handoffFlags])
    return await HandoffSmoke.RunAsync(handoffFlags);

if (args is ["edit-verify", ..var editFlags])
{
    var creditAutoReloadOff = editFlags is [EditVerifyCommand.LiveFlag, EditVerifyCommand.CreditAutoReloadOffFlag];
    return await EditVerifyCommand.RunAsync(creditAutoReloadOff ? [EditVerifyCommand.LiveFlag] : editFlags,
        Console.Out, () => new AiTaskRelay.Desktop.RealLiveBackend(editVerify: creditAutoReloadOff),
        creditAutoReloadOff ? null : EditVerifyCommand.LiveBlock, EditVerifyCommand.ReadApprovalAsync);
}

var direction = args is [var value] ? value : "";
if (direction is not ("codex-to-claude" or "claude-to-codex"))
{
    Console.Error.WriteLine("Usage: AiTaskRelay.Console <codex-to-claude|claude-to-codex>");
    return 2;
}

var (from, to) = direction == "codex-to-claude"
    ? (AgentKind.Codex, AgentKind.Claude)
    : (AgentKind.Claude, AgentKind.Codex);
using var fixture = new FixtureScenario();
Console.WriteLine($"Manual handoff demo: {from} -> {to}. Provider calls and writer ownership are simulated.");
await fixture.RunHandoffAsync(from, to, Console.WriteLine);
return 0;
