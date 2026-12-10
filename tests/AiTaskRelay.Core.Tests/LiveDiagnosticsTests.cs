using AiTaskRelay.ClaudeCode;
using AiTaskRelay.Core;
using AiTaskRelay.Desktop;
using AiTaskRelay.Harness;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;
using static AiTaskRelay.Core.Tests.LiveHandoffWindowTests;

namespace AiTaskRelay.Core.Tests;

/// <summary>Offline: requested versus session-reported model and effort in the live handoff window. Scripted providers only.</summary>
public sealed class LiveDiagnosticsTests
{
    private static string RunRows(Window window) => Get<TextBlock>(window, "RunRows").Text!;

    [AvaloniaFact]
    public async Task EachConfirmationCardShowsWhatWillBeRequestedBeforeTheProviderStarts()
    {
        var (window, backend) = await OpenAsync();
        try
        {
            var requested = Get<TextBlock>(window, "PreviewRequested");
            Assert.True(requested.IsVisible);
            Assert.Contains("model gpt-6.1-sol · effort low", requested.Text);
            Assert.Empty(backend.Agents);

            await RunCodexAsync(window, backend);
            Click(Get<Button>(window, "SwitchButton"));
            await Until(() => Get<Border>(window, "PreviewCard").IsVisible);
            Assert.True(requested.IsVisible);
            // Claude's diagnostic passes neither flag: both are Provider default, never a model the provider happened to pick.
            Assert.Contains("model Provider default · effort Provider default", requested.Text);
            Assert.Contains("neither is passed", requested.Text);
            Assert.DoesNotContain("haiku", requested.Text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("low", requested.Text, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(backend.Started(AgentKind.Claude));
        }
        finally { await Finish(window, backend); }
    }

    [AvaloniaFact]
    public async Task MissingEffortIsNotVerifiedAndTheRequestIsNeverEchoedAsReported()
    {
        var (window, backend) = await OpenAsync();
        try
        {
            await RunCodexAsync(window, backend);
            var rows = RunRows(window);
            Assert.Contains("Requested  gpt-6.1-sol / low", rows);
            Assert.Contains("Reported   gpt-6.1-sol / Not verified", rows);
            Assert.DoesNotContain("MISMATCH", rows);
            Assert.Contains("Outcome    Completed · Windows confirmed job empty: yes", rows);
            var run = Assert.Single(((LiveHandoffSession)GetSession(window)).Diagnostics);
            Assert.Null(run.ReportedEffort);
        }
        finally { await Finish(window, backend); }
    }

    [AvaloniaFact]
    public async Task AReportedModelMismatchShowsBothValuesFlagsItAndStopsTheDiagnostic()
    {
        var (window, backend) = await OpenAsync(b => b.CodexReportedModel = "gpt-other");
        try
        {
            Click(Get<Button>(window, "ConfirmButton"));
            await Until(() => backend.Started(AgentKind.Codex).Any());
            var codex = backend.Started(AgentKind.Codex).Single();
            codex.FinishTurn();
            await Task.Delay(300);
            codex.EndJob();
            await Until(() => Get<TextBlock>(window, "ActivityLabel").Text == "DIAGNOSTIC STOPPED");
            var rows = RunRows(window);
            Assert.Contains("Requested  gpt-6.1-sol / low", rows);
            Assert.Contains("Reported   gpt-other / Not verified  ⚠ MODEL MISMATCH", rows);
            Assert.Contains("different model", Get<TextBlock>(window, "ActivityText").Text);
            Assert.False(Get<Button>(window, "SwitchButton").IsEnabled);
            Assert.Single(backend.Agents);
        }
        finally { await Finish(window, backend); }
    }

    [AvaloniaFact]
    public async Task BothRunsKeepTheirOwnValuesAfterTheHandoffAndNothingCarriesOver()
    {
        var (window, backend) = await OpenAsync(b => b.ReportClaudeOnStart = false);
        try
        {
            var codex = await RunCodexAsync(window, backend);
            Click(Get<Button>(window, "SwitchButton"));
            await Until(() => Get<Border>(window, "PreviewCard").IsVisible);
            Click(Get<Button>(window, "ConfirmButton"));
            await Until(() => backend.Started(AgentKind.Claude).Any());
            var claude = backend.Started(AgentKind.Claude).Single();

            // Claude is running and has not reported yet: it must not inherit Codex's model, and Codex's entry is untouched.
            await Until(() => Blocks(window).Length == 2);
            var (codexBlock, claudeBlock) = (Blocks(window)[0], Blocks(window)[1]);
            Assert.StartsWith("Codex", codexBlock);
            Assert.Contains("Reported   gpt-6.1-sol / Not verified", codexBlock);
            Assert.StartsWith("Claude", claudeBlock);
            Assert.Contains("Requested  Provider default / Provider default", claudeBlock);
            Assert.Contains("Reported   Not reported yet / Not verified", claudeBlock);
            Assert.DoesNotContain("gpt-6.1-sol", claudeBlock);

            claude.Report();
            await Until(() => RunRows(window).Contains("claude-haiku-5-5", StringComparison.Ordinal));
            claude.FinishTurn();
            await Task.Delay(300);
            claude.EndJob();
            await Until(() => Get<TextBlock>(window, "ActivityLabel").Text == "PASSED");

            var final = Blocks(window);
            Assert.Equal(2, final.Length);
            Assert.Contains("Requested  gpt-6.1-sol / low", final[0]);
            Assert.Contains("Reported   gpt-6.1-sol / Not verified", final[0]);
            Assert.DoesNotContain("claude", final[0], StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Requested  Provider default / Provider default", final[1]);
            Assert.Contains("Reported   claude-haiku-5-5 / Not verified", final[1]);
            Assert.DoesNotContain("gpt-6.1-sol", final[1]);
            Assert.All(final, block => Assert.Contains("Outcome    Completed · Windows confirmed job empty: yes", block));
            Assert.DoesNotContain("MISMATCH", RunRows(window));
            Assert.Equal(2, ((LiveHandoffSession)GetSession(window)).Diagnostics.Count);
            _ = codex;
        }
        finally { await Finish(window, backend); }
    }

    [AvaloniaFact]
    public async Task CopyDiagnosticsCopiesOnlyTheAllowedFields()
    {
        var (window, backend) = await OpenAsync();
        try
        {
            string? copied = null;
            window.CopyTextOverride = text =>
            {
                copied = text;
                return Task.CompletedTask;
            };
            var copy = Get<Button>(window, "CopyDiagnosticsButton");
            Assert.False(copy.IsEnabled);

            var codex = await RunCodexAsync(window, backend);
            Click(Get<Button>(window, "SwitchButton"));
            await Until(() => Get<Border>(window, "PreviewCard").IsVisible);
            Click(Get<Button>(window, "ConfirmButton"));
            await Until(() => backend.Started(AgentKind.Claude).Any());
            var claude = backend.Started(AgentKind.Claude).Single();
            claude.FinishTurn();
            await Task.Delay(300);
            claude.EndJob();
            await Until(() => Get<TextBlock>(window, "ActivityLabel").Text == "PASSED");

            await Until(() => copy.IsEnabled);
            Click(copy);
            await Until(() => copied is not null && Equals(copy.Content, "Copied"));
            var lines = copied!.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
            Assert.Equal(3, lines.Length);
            Assert.Equal("Provider: Codex | Requested: gpt-6.1-sol / low | Reported: gpt-6.1-sol / Not verified | Outcome: Completed | Windows confirmed job empty: yes", lines[1]);
            Assert.Equal("Provider: Claude | Requested: Provider default / Provider default | Reported: claude-haiku-5-5 / Not verified | Outcome: Completed | Windows confirmed job empty: yes", lines[2]);
            foreach (var forbidden in new[] { "Choose a short", "CODENAME", "Moonfox", "CONTINUED", "relay-live-ui", codex.Run!.WorktreePath, Path.GetTempPath(), "Continue the existing task" })
                Assert.DoesNotContain(forbidden, copied, StringComparison.OrdinalIgnoreCase);
        }
        finally { await Finish(window, backend); }
    }

    [Fact]
    public void ProviderReportedTextThatIsNotAPlainNameIsNeverShownOrCopied()
    {
        Assert.Equal("gpt-6.1-sol", LiveDiagnostics.Sanitize("gpt-6.1-sol"));
        Assert.Equal("claude-haiku-5-5", LiveDiagnostics.Sanitize("claude-haiku-5-5"));
        Assert.Null(LiveDiagnostics.Sanitize(null));
        foreach (var odd in new[] { @"C:\Users\someone\secret", "name with spaces", "a\nb", "", new string('a', 65), "tok=abc" })
            Assert.Equal("Unrecognized value", LiveDiagnostics.Sanitize(odd));
    }

    [Fact]
    public void RequestedValuesComeFromTheActualArgumentsAndAbsenceMeansProviderDefault()
    {
        Assert.Equal(new RequestedSettings("Provider default", "Provider default"), RequestedSettings.FromClaudeArguments(ClaudeLaunchArguments.BuildDiagnostic()));
        Assert.Equal(new RequestedSettings("opus", "high"), RequestedSettings.FromClaudeArguments(["-p", "--model", "opus", "--effort", "high"]));
        Assert.Equal(new RequestedSettings("Provider default", "Provider default"), RequestedSettings.FromClaudeArguments(["--model", "--effort"]));
        Assert.Equal(new RequestedSettings("Provider default", "Provider default"), RequestedSettings.FromClaudeArguments(["--model"]));

        var real = new RealLiveBackend();
        Assert.Equal(new RequestedSettings("gpt-6.1-sol", "low"), real.Requested(AgentKind.Codex));
        Assert.Equal(new RequestedSettings("Provider default", "Provider default"), real.Requested(AgentKind.Claude));
    }

    [Theory]
    [InlineData("gpt-6.1-sol", "low", "gpt-6.1-sol", null, false)]
    [InlineData("gpt-6.1-sol", "low", "GPT-6.1-SOL", null, false)]
    [InlineData("gpt-6.1-sol", "low", "gpt-other", null, true)]
    [InlineData("gpt-6.1-sol", "low", "gpt-6.1-sol", "high", true)]
    [InlineData("Provider default", "Provider default", "claude-haiku-5-5", null, false)]
    [InlineData("Provider default", "Provider default", "claude-haiku-5-5", "low", false)]
    public void OnlyAnExplicitRequestCanMismatchAKnownReportedValue(string model, string effort, string reportedModel, string? reportedEffort, bool mismatch)
    {
        var run = new RunDiagnostic(Guid.NewGuid(), AgentKind.Codex, new(model, effort), reportedModel, reportedEffort, "Completed", true);
        Assert.Equal(mismatch, run.HasMismatch);
        Assert.Equal(mismatch, run.Entry().Contains("MISMATCH", StringComparison.Ordinal));
    }

    private static string[] Blocks(Window window) => RunRows(window).Split(Environment.NewLine + Environment.NewLine);

    private static object GetSession(DemoWindow window) =>
        typeof(DemoWindow).GetField("_session", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(window)!;
}
