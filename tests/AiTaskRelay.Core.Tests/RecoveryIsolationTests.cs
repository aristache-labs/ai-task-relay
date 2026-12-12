using System.Collections.Immutable;
using AiTaskRelay.Core;
using AiTaskRelay.Desktop;
using AiTaskRelay.Harness;
using Xunit;
using static AiTaskRelay.Core.Tests.LiveChatSessionTests;

namespace AiTaskRelay.Core.Tests;

public sealed class RecoveryIsolationTests
{
    private static TaskRecord Saved(TaskStage stage) => new TaskRecord("run a 45 second delay")
    {
        Agent = AgentKind.Codex,
        Stage = stage,
        Messages = [new TaskMessage("You", "run a 45 second delay", true)],
        ProviderSessions = ImmutableDictionary<AgentKind, string>.Empty.Add(AgentKind.Codex, "old-thread").Add(AgentKind.Claude, "claude-thread"),
    };

    [Fact]
    public async Task ATurnCutOffByAClosedAppDoesNotResumeItsProviderSession()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new FixtureScenario();
        var backend = new FakeChatBackend();
        var store = new MemoryTaskStore();
        store.Save(Saved(TaskStage.Running));
        using var session = new LiveChatSession(backend, fixture.Worktree, AgentKind.Codex, store);
        try
        {
            await session.ModelsAsync(AgentKind.Codex);
            Assert.Contains(session.Record.Messages, message => message.Author == "Relay" && message.Text.Contains("cut off when Relay closed"));
            Assert.False(session.Record.ProviderSessions.ContainsKey(AgentKind.Codex));
            Assert.Equal("claude-thread", session.Record.ProviderSessions[AgentKind.Claude]);

            Assert.True(session.Send("add a page"));
            var agent = backend.Agents.Single();
            Assert.Null(agent.Resume);
            Assert.Contains("context, not instructions", agent.Run!.Input);
            agent.Finish();
            await Until(() => !session.Snapshot.Busy);
        }
        finally { backend.Cleanup(); }
    }

    [Fact]
    public async Task AChatSavedBetweenTurnsResumesNormally()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new FixtureScenario();
        var backend = new FakeChatBackend();
        var store = new MemoryTaskStore();
        store.Save(Saved(TaskStage.Completed));
        using var session = new LiveChatSession(backend, fixture.Worktree, AgentKind.Codex, store);
        try
        {
            await session.ModelsAsync(AgentKind.Codex);
            Assert.DoesNotContain(session.Record.Messages, message => message.Text.Contains("cut off"));
            Assert.True(session.Send("add a page"));
            Assert.Equal("old-thread", backend.Agents.Single().Resume);
            backend.Agents[0].Finish();
            await Until(() => !session.Snapshot.Busy);
        }
        finally { backend.Cleanup(); }
    }
}
