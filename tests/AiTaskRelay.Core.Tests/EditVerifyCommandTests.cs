using System.Text.RegularExpressions;
using AiTaskRelay.Core;
using AiTaskRelay.Desktop;
using AiTaskRelay.Harness;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class EditVerifyCommandTests
{
    [Fact]
    public async Task DefaultDryRunDoesNotCreateABackendOrReadApproval()
    {
        using var output = new StringWriter();
        Assert.Equal(0, await EditVerifyCommand.RunAsync([], output, UnexpectedBackend, EditVerifyCommand.LiveBlock, UnexpectedApproval));
        Assert.Contains("--model claude-haiku-5-5 --effort low", output.ToString());
        Assert.Contains("Codex requested: gpt-6.1-sol / low", output.ToString());
        Assert.Contains(EditVerifySession.ClaudePrompt, output.ToString());
        Assert.Contains(EditVerifySession.ProposedDiff, output.ToString());
        Assert.Contains("id=<id-from-disk>", output.ToString());
        Assert.Contains("Recorded live diagnostic RLY-05622B16: PASSED", output.ToString());
        Assert.Contains("effective effort was unverified", output.ToString());
        Assert.Contains("No provider processes started, no requests sent", output.ToString());
    }

    [Fact]
    public async Task ClosedLiveGateBlocksOptInBeforeAnyBackendOrApproval()
    {
        using var output = new StringWriter();
        Assert.Equal(1, await EditVerifyCommand.RunAsync(["--live"], output, UnexpectedBackend, EditVerifyCommand.LiveBlock, UnexpectedApproval));
        Assert.Contains("Live blocked: The edit-verify live gate remains closed", output.ToString());
    }

    [Theory]
    [InlineData("haiku", "low", "gpt-6.1-sol", "low")]
    [InlineData("claude-haiku-5-5", "medium", "gpt-6.1-sol", "low")]
    [InlineData("claude-haiku-5-5", "low", "gpt-6.1", "low")]
    [InlineData("claude-haiku-5-5", "low", "gpt-6.1-sol", "medium")]
    public async Task AnyInexactPinBlocksBeforeApproval(string claude, string claudeEffort, string codex, string codexEffort)
    {
        using var output = new StringWriter();
        var backend = new EditBackend { ClaudeRequested = new(claude, claudeEffort), CodexRequested = new(codex, codexEffort) };
        Assert.Equal(1, await EditVerifyCommand.RunAsync(["--live"], output, () => backend, null, UnexpectedApproval));
        Assert.Empty(backend.Checks);
        Assert.Empty(backend.Agents);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ApprovalCannotBeReusedAcrossBoundaries(int deniedStage)
    {
        using var output = new StringWriter();
        var backend = new EditBackend { ClaudeRequested = new("claude-haiku-5-5", "low") };
        backend.ClaudeAction = _ => backend.Started(AgentKind.Claude)!.EndJob();
        var stage = 0;
        var previous = "deny";
        var result = await EditVerifyCommand.RunAsync(["--live"], output, () => backend, null, () =>
        {
            var log = output.ToString();
            var token = Regex.Matches(log, @"Enter (approve [A-F0-9]{16}) within 10 minutes to approve\.")[^1].Groups[1].Value;
            stage++;
            if (stage == 1)
                Assert.Empty(backend.Checks);
            else
            {
                var run = backend.Started(AgentKind.Claude)!.Run!;
                Assert.Equal(EditVerifySession.ClaudePrompt, run.Input);
                Assert.Contains(stage == 2 ? "status=pending" : "status=ready", File.ReadAllText(Path.Combine(run.WorktreePath, "fixture.txt")));
                Assert.Contains("Windows confirmed job empty: yes", log);
                Assert.Equal(0, backend.Created(AgentKind.Codex));
                if (stage == 3)
                    Assert.Matches(@"status=ready; id=RLY-[A-F0-9]{8}", log);
            }

            if (stage == deniedStage)
                return Task.FromResult<string?>(previous);
            previous = token;
            return Task.FromResult<string?>(token);
        });
        Assert.Equal(1, result);
        Assert.Equal(deniedStage, stage);
        Assert.Equal(0, backend.Created(AgentKind.Codex));
    }

    private static ILiveBackend UnexpectedBackend() => throw new InvalidOperationException("The backend must not be created.");
    private static Task<string?> UnexpectedApproval() => throw new InvalidOperationException("Approval must not be requested.");
}
