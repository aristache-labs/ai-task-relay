using System.Diagnostics;
using AiTaskRelay.Core;
using AiTaskRelay.Desktop;
using AiTaskRelay.Harness;
using AiTaskRelay.Platform.Windows;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Xunit;

namespace AiTaskRelay.Core.Tests;

/// <summary>A scripted stand-in for the two providers. It models the session contract only: no real provider is ever launched.</summary>
internal sealed class FakeLiveBackend : ILiveBackend
{
    private readonly string _dir = Directory.CreateTempSubdirectory("relay-live-ui-").FullName;
    public readonly List<string> Checks = [];
    public readonly List<FakeLiveAgent> Agents = [];
    public bool ClaudeChecksPass = true;
    public string CodexReply = "CODENAME=Moonfox; CHECKPOINT=47";
    public bool CodexUsesATool;
    public string? CodexReportedModel = "gpt-6.1-sol";
    public string? ClaudeReportedModel = "claude-haiku-5-5";
    public bool ReportClaudeOnStart = true;
    public string StartDescription => "Receiver: Codex (scripted)." + Environment.NewLine + HandoffSmokeLogic.CodexPrompt;
    public TimeSpan CodexTimeout => TimeSpan.FromSeconds(30);
    public TimeSpan ClaudeTimeout => TimeSpan.FromSeconds(30);
    public TimeSpan SettleTimeout => TimeSpan.FromSeconds(60);
    public RequestedSettings Requested(AgentKind kind) => kind == AgentKind.Codex
        ? new("gpt-6.1-sol", "low") : new(RequestedSettings.ProviderDefault, RequestedSettings.ProviderDefault);
    public IEnumerable<FakeLiveAgent> Started(AgentKind kind) => Agents.Where(agent => agent.Kind == kind && agent.Run is not null);

    public Task<LiveCheck> CheckAsync(AgentKind kind)
    {
        lock (Checks)
            Checks.Add(kind.ToString());
        return Task.FromResult(kind == AgentKind.Claude && !ClaudeChecksPass ? new LiveCheck(false, "scripted pre-check failure") : new(true, "scripted"));
    }

    public LiveAgent CreateAgent(AgentKind kind, LiveContext context)
    {
        var agent = new FakeLiveAgent(kind, context, this, Directory.CreateDirectory(Path.Combine(_dir, Agents.Count.ToString())).FullName);
        lock (Agents)
            Agents.Add(agent);
        return new(agent, () => agent.Completion, agent.InterruptAsync,
            () => new(null, agent.Run is not null, agent.ToolObserved, agent.Reported ? agent.ModelToReport : null), Requested(kind));
    }

    public void Cleanup()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }
}

internal sealed class FakeLiveAgent(AgentKind kind, LiveContext context, FakeLiveBackend backend, string directory) : IAgentAdapter
{
    private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private RunOutcome _outcome = RunOutcome.Completed;
    public AgentKind Kind { get; } = kind;
    public AgentRun? Run { get; private set; }
    public Task? Completion { get; private set; }
    public int ProcessId { get; private set; }
    public bool ToolObserved => Kind == AgentKind.Codex && backend.CodexUsesATool;
    public bool Reported { get; private set; }
    public string? ModelToReport => Kind == AgentKind.Codex ? backend.CodexReportedModel : backend.ClaudeReportedModel;

    /// <summary>The scripted provider reports its model on its own connection; the test decides when.</summary>
    public void Report()
    {
        if (ModelToReport is null)
            return;
        Reported = true;
        context.Reported(ModelToReport, null);
    }

    public AgentStart Start(AgentRun run)
    {
        Run = run;
        // A real process in the real Windows Job Object, so the writer lease and the exit check are the real ones.
        ProcessId = context.Lease.Launch(run.Id, ContainmentFixture.Dotnet, ContainmentFixture.Arguments("parent", directory), directory);
        if (Kind == AgentKind.Codex || backend.ReportClaudeOnStart)
            Report();
        Completion = Task.Run(async () =>
        {
            await _gate.Task;
            context.Delta(Kind == AgentKind.Codex ? backend.CodexReply : ClaudeReply(run.Input));
            context.TurnEnded(run.Id, _outcome);
        });
        return AgentStart.Started;
    }

    /// <summary>Claude's scripted answer is derived from the payload it received, as the real handoff requires.</summary>
    private static string ClaudeReply(string input)
    {
        var line = input.Split('\n').First(text => text.Contains("Codex reply: CODENAME=", StringComparison.Ordinal));
        var parsed = HandoffSmokeLogic.ParseCodexReply(line.Trim().Replace("- Codex reply: ", ""))!.Value;
        return HandoffSmokeLogic.ExpectedClaudeReply(parsed.Codename, parsed.Number);
    }

    public void FinishTurn() => _gate.TrySetResult();
    public void EndJob() => context.Lease.Terminate(Run!.Id);

    public Task<bool> InterruptAsync()
    {
        _outcome = RunOutcome.Interrupted;
        _gate.TrySetResult();
        return Task.FromResult(true);
    }
}

public sealed class LiveHandoffWindowTests
{
    private static string[] Authors(Window window) => Get<ListBox>(window, "ChatList").Items.Cast<DemoWindow.ChatLine>().Select(line => line.Author).ToArray();
    private static string[] Lines(Window window) => Get<ListBox>(window, "ChatList").Items.Cast<DemoWindow.ChatLine>().Select(line => line.Text).ToArray();

    internal static async Task<(DemoWindow Window, FakeLiveBackend Backend)> OpenAsync(Action<FakeLiveBackend>? configure = null)
    {
        var backend = new FakeLiveBackend();
        configure?.Invoke(backend);
        var window = new DemoWindow(backend);
        window.Show();
        await Until(() => Get<Border>(window, "PreviewCard").IsVisible && Get<Button>(window, "ConfirmButton").IsEnabled);
        return (window, backend);
    }

    internal static async Task Finish(DemoWindow window, FakeLiveBackend backend)
    {
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.Close();
        await Until(() => closed);
        backend.Cleanup();
    }

    /// <summary>Runs the first confirmation and Codex's turn until Windows reports its job empty.</summary>
    internal static async Task<FakeLiveAgent> RunCodexAsync(DemoWindow window, FakeLiveBackend backend)
    {
        Click(Get<Button>(window, "ConfirmButton"));
        await Until(() => backend.Started(AgentKind.Codex).Any());
        var codex = backend.Started(AgentKind.Codex).Single();
        codex.FinishTurn();
        await Task.Delay(300);
        codex.EndJob();
        await Until(() => Get<Button>(window, "SwitchButton").IsEnabled);
        return codex;
    }

    [AvaloniaFact]
    public async Task FirstConfirmationShowsWhatCodexWillReceiveAndCancelStartsNothing()
    {
        var (window, backend) = await OpenAsync();
        try
        {
            Assert.Equal("Live handoff test", Get<TextBlock>(window, "ModeBadge").Text);
            Assert.Equal("Start Codex turn", Get<Button>(window, "ConfirmButton").Content);
            Assert.Contains("Codex", Get<TextBlock>(window, "PreviewTitle").Text);
            Assert.Contains(HandoffSmokeLogic.CodexPrompt, Get<SelectableTextBlock>(window, "PreviewText").Text);
            Assert.Contains("Nothing runs until you confirm", Get<TextBlock>(window, "PreviewNote").Text);
            Assert.False(Get<Button>(window, "SwitchButton").IsEnabled);
            Assert.False(Get<Button>(window, "SendButton").IsEnabled);
            Assert.False(Get<TextBox>(window, "Composer").IsEnabled);
            Assert.Empty(backend.Checks);
            Assert.Empty(backend.Agents);

            Click(Get<Button>(window, "CancelPreviewButton"));
            await Until(() => Get<TextBlock>(window, "ActivityLabel").Text == "CANCELED");
            await Task.Delay(400);
            Assert.Empty(backend.Checks);
            Assert.Empty(backend.Agents);
            Assert.False(Get<Border>(window, "PreviewCard").IsVisible);
            Assert.False(Get<Button>(window, "ConfirmButton").IsEnabled);
            Assert.False(Get<Button>(window, "SwitchButton").IsEnabled);
            Assert.Equal(["Relay"], Authors(window));
        }
        finally { await Finish(window, backend); }
    }

    [AvaloniaFact]
    public async Task TwoConfirmationsGateTheTurnsSwitchWaitsForWindowsAndTheTranscriptContinues()
    {
        var (window, backend) = await OpenAsync();
        try
        {
            var switchAgent = Get<Button>(window, "SwitchButton");
            Click(Get<Button>(window, "ConfirmButton"));
            await Until(() => backend.Started(AgentKind.Codex).Any());
            var codex = backend.Started(AgentKind.Codex).Single();
            // Only the Codex route check ran; no Claude check or process before its own confirmation.
            Assert.Equal(["Codex"], backend.Checks);
            await Until(() => Get<TextBlock>(window, "ActivityLabel").Text == "CODEX · LIVE" && Get<Button>(window, "StopButton").IsEnabled);
            Assert.False(switchAgent.IsEnabled);

            // The turn ended but the job is still alive: Switch agent stays disabled until Windows reports it empty.
            codex.FinishTurn();
            await Until(() => Get<TextBlock>(window, "ActivityLabel").Text == "CODEX · FINISHING");
            await Task.Delay(500);
            Assert.False(switchAgent.IsEnabled);
            Assert.Single(backend.Agents);

            codex.EndJob();
            await Until(() => switchAgent.IsEnabled);
            Assert.Equal("READY TO HAND OFF", Get<TextBlock>(window, "ActivityLabel").Text);
            Assert.Contains("CODENAME=Moonfox; CHECKPOINT=47", Lines(window));

            // Second confirmation, first preview: shows exactly what Claude would receive; nothing sent.
            Click(switchAgent);
            await Until(() => Get<Border>(window, "PreviewCard").IsVisible);
            var payload = Get<SelectableTextBlock>(window, "PreviewText").Text!;
            Assert.Contains("Claude", Get<TextBlock>(window, "PreviewTitle").Text);
            Assert.Contains("sent to Claude", Get<TextBlock>(window, "PreviewNote").Text);
            Assert.Contains("- Codex reply: CODENAME=Moonfox; CHECKPOINT=47", payload);
            Assert.Equal("Confirm handoff", Get<Button>(window, "ConfirmButton").Content);
            Assert.Single(backend.Agents);

            // Cancel sends nothing and launches no Claude process.
            Click(Get<Button>(window, "CancelPreviewButton"));
            await Until(() => Get<TextBlock>(window, "ActivityLabel").Text == "HANDOFF CANCELED" && switchAgent.IsEnabled);
            Assert.Single(backend.Agents);
            Assert.Equal(["Codex"], backend.Checks);

            // A fresh preview is the same payload; confirming sends only that.
            Click(switchAgent);
            await Until(() => Get<Border>(window, "PreviewCard").IsVisible);
            Assert.Equal(payload, Get<SelectableTextBlock>(window, "PreviewText").Text);
            Click(Get<Button>(window, "ConfirmButton"));
            await Until(() => backend.Started(AgentKind.Claude).Any());
            var claude = backend.Started(AgentKind.Claude).Single();
            Assert.Equal(["Codex", "Claude"], backend.Checks);
            Assert.Equal(payload, claude.Run!.Input);
            Assert.Equal(codex.Run!.WorktreePath, claude.Run.WorktreePath);
            Assert.NotEqual(codex.Run.Id, claude.Run.Id);
            Assert.False(switchAgent.IsEnabled);

            claude.FinishTurn();
            await Until(() => Get<TextBlock>(window, "ActivityLabel").Text == "CLAUDE · FINISHING");
            await Task.Delay(300);
            Assert.NotEqual("PASSED", Get<TextBlock>(window, "ActivityLabel").Text);
            claude.EndJob();
            await Until(() => Get<TextBlock>(window, "ActivityLabel").Text == "PASSED");
            Assert.Contains("CONTINUED Moonfox 47", Get<TextBlock>(window, "ActivityText").Text);

            // One continuous conversation: the prompt, Codex's reply, the handoff and Claude's reply, in order.
            var authors = Authors(window);
            var lines = Lines(window);
            Assert.Equal("You", authors[0]);
            Assert.Equal(HandoffSmokeLogic.CodexPrompt, lines[0]);
            var codexAt = Array.IndexOf(authors, "Codex");
            var claudeAt = Array.IndexOf(authors, "Claude");
            Assert.InRange(codexAt, 1, authors.Length - 1);
            Assert.True(claudeAt > codexAt);
            Assert.Equal("CODENAME=Moonfox; CHECKPOINT=47", lines[codexAt]);
            Assert.Equal("CONTINUED Moonfox 47", lines[claudeAt]);
            Assert.Contains(lines, line => line.Contains("confirmed handoff", StringComparison.Ordinal));
            Assert.Contains(lines, line => line.StartsWith("PASS", StringComparison.Ordinal));
            Assert.False(Get<Button>(window, "SwitchButton").IsEnabled);
        }
        finally { await Finish(window, backend); }
    }

    [AvaloniaTheory]
    [InlineData(true, "CODENAME=Moonfox; CHECKPOINT=47", "tool")]
    [InlineData(false, "Sure! CODENAME=Moonfox; CHECKPOINT=47", "required")]
    [InlineData(false, "CODENAME=Moonfox; CHECKPOINT=4", "required")]
    public async Task ToolUseOrANonConformingCodexReplyStopsTheDiagnosticBeforeAnyHandoff(bool tool, string reply, string reason)
    {
        var (window, backend) = await OpenAsync(b => (b.CodexUsesATool, b.CodexReply) = (tool, reply));
        try
        {
            Click(Get<Button>(window, "ConfirmButton"));
            await Until(() => backend.Started(AgentKind.Codex).Any());
            var codex = backend.Started(AgentKind.Codex).Single();
            codex.FinishTurn();
            await Task.Delay(300);
            codex.EndJob();
            await Until(() => Get<TextBlock>(window, "ActivityLabel").Text == "DIAGNOSTIC STOPPED");
            Assert.Contains(reason, Get<TextBlock>(window, "ActivityText").Text);
            Assert.False(Get<Button>(window, "SwitchButton").IsEnabled);
            Assert.False(Get<Button>(window, "ConfirmButton").IsEnabled);
            Assert.Single(backend.Agents);
            Assert.Equal(["Codex"], backend.Checks);
        }
        finally { await Finish(window, backend); }
    }

    [AvaloniaFact]
    public async Task ChangingTheWorktreeInvalidatesTheReviewedPreviewAndNothingReachesClaude()
    {
        var (window, backend) = await OpenAsync();
        try
        {
            var codex = await RunCodexAsync(window, backend);
            Click(Get<Button>(window, "SwitchButton"));
            await Until(() => Get<Border>(window, "PreviewCard").IsVisible);
            File.WriteAllText(Path.Combine(codex.Run!.WorktreePath, "notes.txt"), "changed after the preview\n");
            Click(Get<Button>(window, "ConfirmButton"));
            await Until(() => Get<TextBlock>(window, "ActivityLabel").Text == "PREVIEW INVALIDATED");
            Assert.Empty(backend.Started(AgentKind.Claude));
            Assert.Contains(Lines(window), line => line.StartsWith("The handoff changed", StringComparison.Ordinal));
            Assert.False(Get<Border>(window, "PreviewCard").IsVisible);
        }
        finally { await Finish(window, backend); }
    }

    [AvaloniaFact]
    public async Task AFailingClaudePreCheckAfterTheSecondConfirmationSendsNothing()
    {
        var (window, backend) = await OpenAsync(b => b.ClaudeChecksPass = false);
        try
        {
            await RunCodexAsync(window, backend);
            Assert.Equal(["Codex"], backend.Checks);
            Click(Get<Button>(window, "SwitchButton"));
            await Until(() => Get<Border>(window, "PreviewCard").IsVisible);
            Click(Get<Button>(window, "ConfirmButton"));
            await Until(() => Get<TextBlock>(window, "ActivityLabel").Text == "DIAGNOSTIC STOPPED");
            Assert.Contains("pre-checks did not pass", Get<TextBlock>(window, "ActivityText").Text);
            Assert.Equal(["Codex", "Claude"], backend.Checks);
            Assert.Single(backend.Agents);
            Assert.Empty(backend.Started(AgentKind.Claude));
            Assert.False(Get<Button>(window, "SwitchButton").IsEnabled);
        }
        finally { await Finish(window, backend); }
    }

    [AvaloniaFact]
    public async Task StopInterruptsTheRunningTurnAndTheDiagnosticDoesNotPass()
    {
        var (window, backend) = await OpenAsync();
        try
        {
            Click(Get<Button>(window, "ConfirmButton"));
            await Until(() => backend.Started(AgentKind.Codex).Any() && Get<Button>(window, "StopButton").IsEnabled);
            var codex = backend.Started(AgentKind.Codex).Single();
            Click(Get<Button>(window, "StopButton"));
            await Task.Delay(300);
            codex.EndJob();
            await Until(() => Get<TextBlock>(window, "ActivityLabel").Text == "DIAGNOSTIC STOPPED");
            Assert.False(Get<Button>(window, "SwitchButton").IsEnabled);
            Assert.Single(backend.Agents);
        }
        finally { await Finish(window, backend); }
    }

    [AvaloniaFact]
    public async Task ClosingTheWindowDuringARunStopsTheProviderProcessTree()
    {
        var (window, backend) = await OpenAsync();
        Click(Get<Button>(window, "ConfirmButton"));
        await Until(() => backend.Started(AgentKind.Codex).Any());
        var pid = backend.Started(AgentKind.Codex).Single().ProcessId;
        Assert.False(Process.GetProcessById(pid).HasExited);
        await Finish(window, backend);
        await Until(() =>
        {
            try { return Process.GetProcessById(pid).HasExited; }
            catch (ArgumentException) { return true; }
        });
    }

    [Fact]
    public void LiveFlagKeepsHistoryInMemoryAndRefusesSavedOrStressModes()
    {
        var live = LaunchOptions.Parse(["--live-handoff-test"]);
        Assert.True(live.LiveHandoff);
        Assert.True(live.NoSave);
        Assert.Null(live.Error);
        Assert.False(LaunchOptions.Parse([]).LiveHandoff);
        Assert.NotNull(LaunchOptions.Parse(["--live-handoff-test", "--history-dir", "x"]).Error);
        Assert.NotNull(LaunchOptions.Parse(["--live-handoff-test", "--stress"]).Error);
    }

    [Fact]
    public void TheRealBackendDescribesTheFirstTurnWithoutStartingAnything()
    {
        var description = new RealLiveBackend().StartDescription;
        Assert.Contains(HandoffSmokeLogic.CodexPrompt, description);
        Assert.Contains("read-only sandbox", description);
        Assert.Contains("No Claude process is started before then", description);
        Assert.Contains("Auto-reload", description);
    }

    internal static T Get<T>(Window window, string name) where T : Control => window.FindControl<T>(name)!;

    internal static void Click(Button button)
    {
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    internal static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!ready())
            await Task.Delay(25, timeout.Token);
    }
}
