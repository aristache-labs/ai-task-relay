using AiTaskRelay.Core;
using AiTaskRelay.Desktop;
using AiTaskRelay.Platform.Windows;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class CollaborationTests
{
    private static string Folder(params (string Path, string Text)[] files)
    {
        var folder = Directory.CreateTempSubdirectory("relay-checks-").FullName;
        foreach (var (path, text) in files)
        {
            var full = System.IO.Path.Combine(folder, path);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
        return folder;
    }

    [Theory]
    [InlineData("App.sln", "", "dotnet test")]
    [InlineData("App.slnx", "", "dotnet test")]
    [InlineData("package.json", """{"scripts":{"test":"vitest run"}}""", "npm test")]
    [InlineData("pyproject.toml", "", "python -m pytest -q")]
    [InlineData("tests/test_app.py", "", "python -m pytest -q")]
    [InlineData("Cargo.toml", "", "cargo test")]
    [InlineData("go.mod", "", "go test ./...")]
    public void DetectSuggestsTheProjectsTestCommand(string file, string text, string expected)
    {
        var folder = Folder((file, text));
        try { Assert.Equal([expected], CheckPlan.Detect(folder)); }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void DetectSkipsNpmsPlaceholderTestScriptAndAnEmptyFolder()
    {
        var folder = Folder(("package.json", """{"scripts":{"test":"echo \"Error: no test specified\" && exit 1"}}"""));
        try { Assert.Empty(CheckPlan.Detect(folder)); }
        finally { Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData("dotnet test", new[] { "dotnet", "test" })]
    [InlineData("  go   test ./...  ", new[] { "go", "test", "./..." })]
    [InlineData("\"C:\\Program Files\\x.exe\" --a \"b c\"", new[] { "C:\\Program Files\\x.exe", "--a", "b c" })]
    public void SplitHonoursQuotes(string command, string[] expected) => Assert.Equal(expected, CheckPlan.Split(command));

    [Theory]
    [InlineData("npm test && npm run lint")]
    [InlineData("dotnet test | more")]
    [InlineData("pytest > out.txt")]
    [InlineData("echo \"open")]
    [InlineData("   ")]
    public void SplitRefusesShellSyntax(string command) => Assert.Null(CheckPlan.Split(command));

    private static string Native(string program, string arguments) =>
        $"\"{System.IO.Path.Combine(Environment.SystemDirectory, program)}\" {arguments}";

    private static async Task<CheckResult> Run(string command, TimeSpan timeout, CancellationToken stop = default)
    {
        var folder = Folder();
        using var lease = new WindowsWriterLease(folder);
        try
        {
            var result = await CheckRunner.RunAsync(lease, folder, command, timeout, stop);
            Assert.False(lease.IsHeld);
            return result;
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task RunnerPassesOnExitZeroAndKeepsTheOutput()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var result = await Run(Native("where.exe", "/?"), TimeSpan.FromMinutes(1));
        Assert.True(result.Status == CheckStatus.Passed, $"{result.Detail}\n{result.Output}");
        Assert.Contains("WHERE", result.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunnerFailsOnANonZeroExitAndOnTimeout()
    {
        if (!OperatingSystem.IsWindows())
            return;
        // where.exe exits 1 when it finds nothing.
        var failed = await Run(Native("where.exe", "/q relay-no-such-program"), TimeSpan.FromMinutes(1));
        Assert.Equal(CheckStatus.Failed, failed.Status);
        Assert.Contains("exit 1", failed.Detail);

        var slow = await Run(Native("ping.exe", "-n 30 127.0.0.1"), TimeSpan.FromSeconds(1));
        Assert.Equal(CheckStatus.Failed, slow.Status);
        Assert.Contains("timed out", slow.Detail);
    }

    [Fact]
    public async Task StoppingACheckIsNeverRecordedAsPassed()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var result = await Run(Native("ping.exe", "-n 30 127.0.0.1"), TimeSpan.FromMinutes(1), stop.Token);
        Assert.Equal(CheckStatus.Unverified, result.Status);
    }

    [Fact]
    public async Task AMissingProgramFailsWithoutHoldingTheWorktree()
    {
        var result = await Run("relay-no-such-program test", TimeSpan.FromMinutes(1));
        Assert.Equal(CheckStatus.Failed, result.Status);
        Assert.Contains("relay-no-such-program", result.Detail);
    }

    [Fact]
    public void FixJobCarriesTheFailureTailAndOneInstructionNotTheWholeConversation()
    {
        var output = string.Join('\n', Enumerable.Range(1, 200).Select(line => $"line {line}"));
        var task = new TaskRecord("Add the login page")
        {
            Agent = AgentKind.Codex,
            Messages = [new TaskMessage("You", "Add the login page", true), new TaskMessage("Codex", "SECRET-EARLIER-REPLY")],
        };

        var text = Handoff.BuildFix(task, [new FailedCheck("dotnet test", output)], "diff --git a/x b/x\n+changed", 1);

        Assert.Contains("Do not redo the task", text);
        Assert.Contains("dotnet test", text);
        Assert.Contains("line 200", text);
        Assert.DoesNotContain("line 100\n", text);
        Assert.Contains("+changed", text);
        Assert.DoesNotContain("SECRET-EARLIER-REPLY", text);
        Assert.True(text.Length <= Handoff.MaximumLength);
    }

    [Fact]
    public void ReviewJobAsksForFindingsOnlyAndFitsTheLimit()
    {
        var task = new TaskRecord("Add the login page") { Agent = AgentKind.Claude };
        var text = Handoff.BuildReview(task, new string('x', 50_000));
        Assert.Contains("do not edit", text, StringComparison.OrdinalIgnoreCase);
        Assert.True(text.Length <= Handoff.MaximumLength);
    }
}
