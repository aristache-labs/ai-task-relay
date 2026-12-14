using AiTaskRelay.Core;
using AiTaskRelay.Desktop;
using Xunit;
using static AiTaskRelay.Core.Tests.LiveChatSessionTests;

namespace AiTaskRelay.Core.Tests;

public sealed class RoutingTests
{
    private static readonly IReadOnlyList<ModelOption> Catalog = [new("sol", ["low", "medium", "high", "max"]), new("terra", ["low", "medium"])];

    [Theory]
    [InlineData("what does this function do?", JobKind.Question)]
    [InlineData("plan the next step for the parser", JobKind.Question)]
    [InlineData("add a settings page", JobKind.Change)]
    [InlineData("Fix the failing test", JobKind.Change)]
    [InlineData("please refactor Handoff.cs", JobKind.Change)]
    public void ClassifyTellsQuestionsFromChanges(string text, JobKind expected) =>
        Assert.Equal(expected, RoutePlan.Classify(text));

    [Fact]
    public void ALongMessageIsAChangeEvenWithoutAnEditVerb() =>
        Assert.Equal(JobKind.Change, RoutePlan.Classify(new string('x', RoutePlan.LongMessage)));

    [Fact]
    public void DefaultTiersUseTheComposerModelAndEffortAndStrongTakesTheHighestAllowed()
    {
        var normal = new RequestedSettings("sol", "medium");
        var preference = AgentPreference.Unrestricted; // max is off by default
        Assert.Equal(normal, RoutePlan.Resolve(RouteTier.Light, null, normal, preference, Catalog));
        Assert.Equal(normal, RoutePlan.Resolve(RouteTier.Normal, null, normal, preference, Catalog));
        Assert.Equal(new RequestedSettings("sol", "high"), RoutePlan.Resolve(RouteTier.Strong, null, normal, preference, Catalog));
    }

    [Fact]
    public void ASavedTierPicksOnlyTheModelAndKeepsTheComposerEffort()
    {
        var normal = new RequestedSettings("sol", "high");
        Assert.Equal(new RequestedSettings("terra", "medium"), // terra has no "high": its middle effort
            RoutePlan.Resolve(RouteTier.Light, new("terra", ""), normal, AgentPreference.Unrestricted, Catalog));
        Assert.Equal(new RequestedSettings("terra", "low"),
            RoutePlan.Resolve(RouteTier.Light, new("terra", ""), normal with { Effort = "low" }, AgentPreference.Unrestricted, Catalog));
        Assert.Equal(new RequestedSettings("sol", "medium"),
            RoutePlan.Resolve(RouteTier.Normal, new("gone", ""), normal with { Effort = "medium" }, AgentPreference.Unrestricted, Catalog));
        Assert.Equal(new RequestedSettings("sol", "high"),
            RoutePlan.Resolve(RouteTier.Strong, new("sol", "max"), normal, AgentPreference.Unrestricted, Catalog));
    }

    [Fact]
    public void StatsKeepTheNewestRows()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("relay-stats-").FullName, "stats.jsonl");
        for (var i = 0; i < RouteStats.MaxRows + 5; i++)
            RouteStats.Append(path, new RouteStat(DateTimeOffset.UtcNow, AgentKind.Codex, "sol", "low", "question", true, i, "Completed"));
        var rows = RouteStats.Read(path);
        Assert.Equal(RouteStats.MaxRows, rows.Count);
        Assert.Equal(5, rows[0].UsedPercent);
        RouteStats.Delete(path);
        Assert.Empty(RouteStats.Read(path));
    }

    [Fact]
    public async Task AutoKeepsTheComposerEffortForQuestionsAndChanges()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            session.Select(AgentKind.Codex, new("gpt-6.1-sol", "medium"));
            session.Auto = true;
            Assert.True(session.Send("what does the parser do?"));
            Assert.Equal("medium", backend.Agents[0].Settings.Effort);
            backend.Agents[0].Finish();
            await Until(() => !session.Snapshot.Busy);
            Assert.True(session.Send("add a page"));
            Assert.Equal("medium", backend.Agents[1].Settings.Effort);
            Assert.Equal("Codex is working · Auto: change → gpt-6.1-sol / medium", session.Snapshot.Status);
        }
        finally { Close(opened); }
    }

    [Fact]
    public async Task FastIsRequestedOnlyOnAModelThatListsAFasterTier()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, _, _) = opened;
        try
        {
            session.Select(AgentKind.Codex, new("gpt-6.1-sol", "medium"));
            session.SetFast(AgentKind.Codex, true);
            Assert.True(session.Fast(AgentKind.Codex));
            Assert.False(session.Planned(AgentKind.Codex)!.Fast); // the fixture's model lists no service tier
        }
        finally { Close(opened); }
    }

    [Fact]
    public async Task WithoutAutoTheComposerPickIsUsed()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            session.Select(AgentKind.Codex, new("gpt-6.1-sol", "medium"));
            Assert.True(session.Send("what does the parser do?"));
            Assert.Equal("medium", backend.Agents[0].Settings.Effort);
        }
        finally { Close(opened); }
    }

    [Fact]
    public async Task AfterAFailureAutoOffersOneRetryAtStrong()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            var stats = new List<RouteStat>();
            session.StatSink = stats.Add;
            session.Select(AgentKind.Codex, new("gpt-6.1-sol", "medium"));
            session.Auto = true;
            backend.Outcome = RunOutcome.ProviderFailure;
            Assert.True(session.Send("add a page"));
            backend.Agents[0].Finish();
            await Until(() => !session.Snapshot.Busy);
            Assert.Equal("Retry with gpt-6.1-sol / xhigh", session.Escalation());

            backend.Outcome = RunOutcome.Completed;
            Assert.True(session.Escalate());
            Assert.Equal("xhigh", backend.Agents[1].Settings.Effort);
            Assert.Null(session.Escalation());
            var row = Assert.Single(stats);
            Assert.Equal(("change", "ProviderFailure", "escalate", true), (row.Job, row.Outcome, row.NextAction, row.Auto));

            var messageCountBeforeRetryCompletes = session.Record.Messages.Count();
            backend.Agents[1].Finish();
            await Until(() => !session.Snapshot.Busy);
            Assert.False(session.WriterHeld);
            Assert.Null(session.Escalation());
            Assert.False(session.Escalate());
            Assert.Equal(RunOutcome.Completed, session.Record.Outcome);
            Assert.Contains(session.Record.Messages.Skip(messageCountBeforeRetryCompletes),
                message => message.Text.StartsWith("Codex reply to:"));
        }
        finally { Close(opened); }
    }

    [Theory]
    [InlineData(false, RunOutcome.ProviderFailure)]
    [InlineData(true, RunOutcome.TransientFailure)]
    [InlineData(true, RunOutcome.Completed)]
    public async Task NoRetryIsOfferedWithoutAutoOrAfterOtherOutcomes(bool auto, RunOutcome outcome)
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            session.Select(AgentKind.Codex, new("gpt-6.1-sol", "medium"));
            session.Auto = auto;
            backend.Outcome = outcome;
            Assert.True(session.Send("add a page"));
            backend.Agents[0].Finish();
            await Until(() => !session.Snapshot.Busy);
            Assert.Null(session.Escalation());
            Assert.False(session.Escalate());
        }
        finally { Close(opened); }
    }

    [Fact]
    public async Task AgentRepliesCarryTheModelNameShownInTheHeader()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            Assert.Null(session.ModelLabel(AgentKind.Codex));
            session.Select(AgentKind.Codex, new("gpt-6.1-sol", "medium"));
            Assert.True(session.Send("explain the code"));
            Assert.Equal("Codex gpt-6.1-sol", session.ModelLabel(AgentKind.Codex));
            backend.Agents[0].Finish();
            await Until(() => !session.Snapshot.Busy);
            Assert.All(session.Record.Messages.Where(message => message.Author == "Codex"), message => Assert.Equal("Codex gpt-6.1-sol", message.Model));
        }
        finally { Close(opened); }
    }
}
