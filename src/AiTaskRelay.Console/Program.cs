using AiTaskRelay.Core;
using AiTaskRelay.Harness;

if (args is ["containment-fixture", var role, var directory])
    return await ContainmentFixture.RunAsync(role, directory);
if (args is ["codex-fake", var scenario, var fixtureDirectory])
    return await CodexStdioFixture.RunAsync(scenario, fixtureDirectory);
if (args is ["claude-fake", var claudeScenario])
    return await ClaudeStdioFixture.RunAsync(claudeScenario);
if (args is ["codex-readiness"])
    return await CodexReadiness.RunAsync();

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
