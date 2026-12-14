using AiTaskRelay.Core;
using AiTaskRelay.Desktop;
using AiTaskRelay.Harness;
using Xunit;

namespace AiTaskRelay.Core.Tests;

/// <summary>A scripted provider: each turn is a real process in the real Job Object, so writer and exit checks are the real ones.</summary>
internal sealed class FakeChatBackend : ILiveChatBackend
{
    private readonly string _dir = Directory.CreateTempSubdirectory("relay-chat-").FullName;
    public readonly List<FakeChatAgent> Agents = [];
    public readonly List<AgentKind> Listed = [];
    public bool AskApproval;
    /// <summary>The request the agent makes when <see cref="AskApproval"/> is set; an edit of tracked.txt when null.</summary>
    public Func<AgentKind, ChatApproval>? Approval;
    /// <summary>A non-blocking question the agent posts (not awaited) before anything else in its turn.</summary>
    public Func<AgentKind, ChatApproval>? AskedLater;
    public readonly List<bool> LaterAnswers = [];
    /// <summary>The fake turn reports a status, a thinking step and a command, and streams part of its reply before it is finished.</summary>
    public bool Steps;
    public bool ReasoningSummary = true;
    public Func<AgentKind, IReadOnlyList<ModelOption>?>? Models;
    public Exception? Failure;
    public RunOutcome Outcome = RunOutcome.Completed;
    /// <summary>The plan windows each agent reports when its turn ends.</summary>
    public Func<AgentKind, IReadOnlyList<UsageWindow>>? Limits;
    public TimeSpan SettleTimeout => TimeSpan.FromMilliseconds(300);

    public Task<IReadOnlyList<ModelOption>> ModelsAsync(AgentKind kind)
    {
        lock (Listed)
            Listed.Add(kind);
        if (Failure is { } failure)
            return Task.FromException<IReadOnlyList<ModelOption>>(failure);
        if (Models?.Invoke(kind) is { } replaced)
            return Task.FromResult(replaced);
        IReadOnlyList<ModelOption> models = kind == AgentKind.Codex
            ? [new("gpt-6.1-sol", ["low", "medium", "high", "xhigh"]), new("gpt-6.1-terra", ["low", "medium"])]
            : [new("claude-haiku-5-5", ["low", "medium", "high"]), new("claude-sonnet-5-5", ["low", "medium", "high", "xhigh", "max"])];
        return Task.FromResult(models);
    }

    public LiveChatAgent CreateAgent(AgentKind kind, RequestedSettings settings, string? resumeSession, LiveChatContext context)
    {
        var agent = new FakeChatAgent(kind, settings, resumeSession, context, this, Directory.CreateDirectory(Path.Combine(_dir, Agents.Count.ToString())).FullName);
        lock (Agents)
            Agents.Add(agent);
        return new(agent, () => agent.Completion, agent.InterruptAsync, () => agent.Run is null ? null : $"{kind}-session", () => settings.Model,
            Limits: Limits is { } limits ? () => limits(kind) : null);
    }

    public void Cleanup()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

internal sealed class FakeChatAgent(AgentKind kind, RequestedSettings settings, string? resume, LiveChatContext context, FakeChatBackend backend, string directory)
    : IAgentAdapter
{
    private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private RunOutcome _outcome = backend.Outcome;
    public AgentKind Kind { get; } = kind;
    public RequestedSettings Settings { get; } = settings;
    public string? Resume { get; } = resume;
    public AgentRun? Run { get; private set; }
    public Task? Completion { get; private set; }
    public bool? Approved { get; private set; }

    public AgentStart Start(AgentRun run)
    {
        Run = run;
        context.Lease.Launch(run.Id, ContainmentFixture.Dotnet, ContainmentFixture.Arguments("parent", directory), directory);
        Completion = Task.Run(async () =>
        {
            if (backend.AskedLater is { } later && context.AskLater is { } askLater)
                _ = askLater(later(Kind)).ContinueWith(answer => { lock (backend.LaterAnswers) backend.LaterAnswers.Add(answer.Result); });
            if (backend.AskApproval)
                Approved = await context.Approve(backend.Approval?.Invoke(Kind) ?? new ChatApproval(Kind, "Edit", "tracked.txt"));
            if (backend.Steps)
            {
                context.Activity?.Invoke("status", "Thinking");
                if (backend.ReasoningSummary)
                {
                    context.Activity?.Invoke("thinking", "Check the README first.");
                    context.Delta("Partial ");
                }
                context.Activity?.Invoke("tool", "Ran `git status`");
                context.Activity?.Invoke("tool", "Edited 1 file · +1 −0\nREADME.md");
            }
            await _finish.Task;
            context.Delta($"{Kind} reply to: {run.Input.Split('\n')[0]}");
            context.TurnEnded(run.Id, _outcome);
        });
        return AgentStart.Started;
    }

    public void Finish() => _finish.TrySetResult();

    public Task<bool> InterruptAsync()
    {
        _outcome = RunOutcome.Interrupted;
        _finish.TrySetResult();
        return Task.FromResult(true);
    }
}

public sealed class LiveChatSessionTests
{
    internal static async Task Until(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 400 && !condition(); attempt++)
            await Task.Delay(25);
        Assert.True(condition());
    }

    internal static async Task<(LiveChatSession Session, FakeChatBackend Backend, FixtureScenario Fixture)> OpenAsync()
    {
        var fixture = new FixtureScenario();
        var backend = new FakeChatBackend();
        var session = new LiveChatSession(backend, fixture.Worktree, AgentKind.Codex);
        await session.ModelsAsync(AgentKind.Codex);
        await session.ModelsAsync(AgentKind.Claude);
        return (session, backend, fixture);
    }

    internal static void Close((LiveChatSession Session, FakeChatBackend Backend, FixtureScenario Fixture) opened)
    {
        opened.Session.Dispose();
        opened.Backend.Cleanup();
        opened.Fixture.Dispose();
    }

    [Fact]
    public async Task FollowUpResumesTheSameAgentWithTheNewlySelectedModel()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            Assert.Equal(new RequestedSettings("gpt-6.1-sol", "low"), session.Selection(AgentKind.Codex));
            Assert.True(session.Send("first"));
            Assert.False(session.Send("blocked while busy"));
            backend.Agents[0].Finish();
            await Until(() => !session.Snapshot.Busy);
            Assert.Contains(session.Record.Messages, message => message.Text == "Codex reply to: first");

            session.Select(AgentKind.Codex, new("gpt-6.1-terra", "medium"));
            Assert.True(session.Send("second"));
            var second = backend.Agents[1];
            Assert.Equal(new RequestedSettings("gpt-6.1-terra", "medium"), second.Settings);
            Assert.Equal("Codex-session", second.Resume);
            Assert.Equal("second", second.Run!.Input);
            second.Finish();
            await Until(() => !session.Snapshot.Busy);
            Assert.False(session.WriterHeld);
        }
        finally { Close(opened); }
    }

    [Fact]
    public async Task SwitchingAgentNeedsAConfirmedPreviewAndUsesTheReceiversSelection()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            Assert.True(session.Send("fix the table"));
            Assert.Null(session.Preview());
            backend.Agents[0].Finish();
            await Until(() => !session.Snapshot.Busy);

            session.Select(AgentKind.Claude, new("claude-sonnet-5-5", "xhigh"));
            var preview = session.Preview()!;
            Assert.Equal(AgentKind.Claude, preview.Receiver);
            Assert.True(session.Confirm(preview));
            Assert.False(session.Confirm(preview));
            var claude = backend.Agents[1];
            Assert.Equal(AgentKind.Claude, claude.Kind);
            Assert.Equal(preview.Text, claude.Run!.Input);
            Assert.Equal(new RequestedSettings("claude-sonnet-5-5", "xhigh"), claude.Settings);
            Assert.Null(claude.Resume);
            Assert.Equal(AgentKind.Claude, session.Snapshot.Active);
            claude.Finish();
            await Until(() => !session.Snapshot.Busy);

            Assert.True(session.Send("and add a test"));
            Assert.Equal(AgentKind.Claude, backend.Agents[2].Kind);
            Assert.Equal("Claude-session", backend.Agents[2].Resume);
            backend.Agents[2].Finish();
            await Until(() => !session.Snapshot.Busy);
        }
        finally { Close(opened); }
    }

    [Fact]
    public async Task RefreshKeepsAListedSelectionAndClearsAVanishedOneSoSendAndConfirmAreBlocked()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            session.Select(AgentKind.Codex, new("gpt-6.1-terra", "medium"));
            await session.RefreshModelsAsync(AgentKind.Codex);
            Assert.Equal(new RequestedSettings("gpt-6.1-terra", "medium"), session.Selection(AgentKind.Codex));

            backend.Models = kind => kind == AgentKind.Codex ? [new ModelOption("gpt-6.1-sol", ["low"])] : null;
            await session.RefreshModelsAsync(AgentKind.Codex);
            Assert.Null(session.Selection(AgentKind.Codex));
            Assert.False(session.Send("blocked: the selected model vanished"));
            Assert.Empty(backend.Agents);

            session.Select(AgentKind.Codex, new("gpt-6.1-sol", "low"));
            Assert.True(session.Send("first"));
            backend.Agents[0].Finish();
            await Until(() => !session.Snapshot.Busy);

            session.Select(AgentKind.Claude, new("claude-haiku-5-5", "low"));
            var preview = session.Preview()!;
            backend.Models = kind => kind == AgentKind.Claude ? [new ModelOption("claude-sonnet-5-5", ["low"])] : [new ModelOption("gpt-6.1-sol", ["low"])];
            await session.RefreshModelsAsync(AgentKind.Claude);
            Assert.False(session.Confirm(preview));
            Assert.Single(backend.Agents);

            backend.Failure = new InvalidOperationException("Codex is not signed in.");
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.RefreshModelsAsync(AgentKind.Codex));
            Assert.Null(session.Selection(AgentKind.Codex));
            Assert.False(session.Send("blocked: refresh failed"));
        }
        finally { Close(opened); }
    }

    [Fact]
    public async Task ApprovalWaitsForTheOperatorAndStopDeniesIt()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            backend.AskApproval = true;
            Assert.True(session.Send("edit it"));
            await Until(() => session.Snapshot.Approval is not null);
            Assert.Equal("tracked.txt", session.Snapshot.Approval!.Detail);
            session.Decide(true);
            await Until(() => backend.Agents[0].Approved is not null);
            Assert.True(backend.Agents[0].Approved);
            backend.Agents[0].Finish();
            await Until(() => !session.Snapshot.Busy);

            Assert.True(session.Send("edit again"));
            await Until(() => session.Snapshot.Approval is not null);
            session.Interrupt();
            await Until(() => !session.Snapshot.Busy);
            Assert.False(backend.Agents[1].Approved);
            Assert.Null(session.Snapshot.Approval);
            Assert.Equal(RunOutcome.Interrupted, session.Record.Outcome);
        }
        finally { Close(opened); }
    }

    [Fact]
    public async Task PreferencesLimitThePickerAndRejectPairsTheProviderDidNotList()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, _, _) = opened;
        try
        {
            session.Select(AgentKind.Claude, new("claude-sonnet-5-5", "xhigh"));
            session.SetPreference(AgentKind.Claude, new("claude-sonnet-5-5", new HashSet<string> { "low", "medium" }));
            Assert.Equal(new RequestedSettings("claude-sonnet-5-5", "low"), session.Selection(AgentKind.Claude));
            var offered = await session.ModelsAsync(AgentKind.Claude);
            Assert.All(offered, model => Assert.DoesNotContain("high", model.Efforts));
            Assert.Throws<ArgumentException>(() => session.Select(AgentKind.Claude, new("claude-sonnet-5-5", "high")));
            Assert.Throws<ArgumentException>(() => session.Select(AgentKind.Codex, new("gpt-unlisted", "low")));

            // Max is listed by the provider but hidden by default, like the providers' own apps; turning it on offers it.
            session.SetPreference(AgentKind.Claude, AgentPreference.Unrestricted);
            Assert.Throws<ArgumentException>(() => session.Select(AgentKind.Claude, new("claude-sonnet-5-5", "max")));
            session.SetPreference(AgentKind.Claude, new("claude-sonnet-5-5", new HashSet<string> { "low", "max" }));
            session.Select(AgentKind.Claude, new("claude-sonnet-5-5", "max"));
        }
        finally { Close(opened); }
    }

    [Fact]
    public async Task UsageLimitLeavesTheTaskReadyForAManualSwitch()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            backend.Outcome = RunOutcome.ConfirmedQuota;
            Assert.True(session.Send("work"));
            backend.Agents[0].Finish();
            await Until(() => !session.Snapshot.Busy);
            Assert.Contains("usage limit", session.Snapshot.Status);
            Assert.Equal(TaskStage.ReadyForHandoff, session.Record.Stage);
            Assert.Equal(AgentKind.Claude, session.Preview()!.Receiver);
        }
        finally { Close(opened); }
    }

    [Fact]
    public async Task AutoSwitchHandsOffOncePerMessageAndOnlyOnConfirmedQuota()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            backend.Outcome = RunOutcome.TransientFailure;
            session.AutoSwitch = true;
            Assert.True(session.Send("work"));
            backend.Agents[0].Finish();
            await Until(() => !session.Snapshot.Busy);
            Assert.False(session.CanAutoSwitch());

            backend.Outcome = RunOutcome.ConfirmedQuota;
            Assert.True(session.Send("again"));
            backend.Agents[1].Finish();
            await Until(() => !session.Snapshot.Busy);
            session.AutoSwitch = false;
            Assert.False(session.CanAutoSwitch());
            session.AutoSwitch = true;
            Assert.True(session.CanAutoSwitch());

            Assert.True(session.AutoConfirm());
            Assert.Equal(AgentKind.Claude, backend.Agents[2].Kind);
            backend.Agents[2].Finish();
            await Until(() => !session.Snapshot.Busy);
            Assert.Contains(session.Record.Messages, message => message.Text.Contains("automatic handoff"));
            // Both agents exhausted: no ping-pong until the operator sends again.
            Assert.False(session.CanAutoSwitch());
            Assert.False(session.AutoConfirm());
        }
        finally { Close(opened); }
    }

    [Fact]
    public async Task LowUsageSendsTheNextMessageToTheOtherAgentUnlessBothAreLow()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            var codexUsed = 50.0;
            var claudeUsed = 10.0;
            backend.Limits = kind => [new(false, kind == AgentKind.Codex ? codexUsed : claudeUsed, null)];
            session.AutoSwitch = true;
            Assert.True(session.Send("work"));
            backend.Agents[0].Finish();
            await Until(() => !session.Snapshot.Busy);
            Assert.Null(session.LowUsage(AgentKind.Codex));

            codexUsed = 97;
            Assert.True(session.Send("more"));
            backend.Agents[1].Finish();
            await Until(() => !session.Snapshot.Busy);
            Assert.Contains("5-hour limit 3% left", session.LowUsage(AgentKind.Codex));

            Assert.True(session.Send("next step"));
            Assert.Equal(AgentKind.Claude, backend.Agents[2].Kind);
            Assert.Contains("next step", backend.Agents[2].Run!.Input);
            backend.Agents[2].Finish();
            await Until(() => !session.Snapshot.Busy);
            Assert.Contains(session.Record.Messages, message => message.Text.Contains("switched before sending"));

            claudeUsed = 99;
            Assert.True(session.Send("finish"));
            backend.Agents[3].Finish();
            await Until(() => !session.Snapshot.Busy);
            Assert.True(session.Send("last"));
            Assert.Equal(AgentKind.Claude, backend.Agents[4].Kind);
            Assert.Contains(session.Record.Messages, message => message.Text.StartsWith("Both agents are low on usage"));
        }
        finally { Close(opened); }
    }

    [Fact]
    public async Task EachAgentUsesItsOwnReserve()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var opened = await OpenAsync();
        var (session, backend, _) = opened;
        try
        {
            backend.Limits = _ => [new(false, 20, null)];
            Assert.True(session.Send("work"));
            backend.Agents[0].Finish();
            await Until(() => !session.Snapshot.Busy);
            session.SetReserve(AgentKind.Codex, new(85, 3));
            Assert.Contains("80% left", session.LowUsage(AgentKind.Codex));
            session.SetReserve(AgentKind.Codex, new(75, 3));
            session.SetReserve(AgentKind.Claude, new(85, 3));
            Assert.Null(session.LowUsage(AgentKind.Codex));
        }
        finally { Close(opened); }
    }
}
