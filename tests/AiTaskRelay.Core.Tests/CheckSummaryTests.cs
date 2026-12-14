using AiTaskRelay.Core;
using AiTaskRelay.Desktop;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class CheckSummaryTests
{
    [Theory]
    [InlineData("Passed!  - Failed:     0, Passed:   532, Skipped:     0, Total:   532, Duration: 2 m 30 s - X.dll (net10.0)", "532 tests")]
    [InlineData("Failed!  - Failed:     2, Passed:    10, Skipped:     0, Total:    12, Duration: 1 s - X.dll\nPassed!  - Failed:     0, Passed:     8, Skipped:     0, Total:     8, Duration: 1 s - Y.dll", "2 of 20 tests failed")]
    [InlineData("=========== 14 passed in 1.84s ===========", "14 tests")]
    [InlineData("=== 2 failed, 12 passed in 3.10s ===", "2 of 14 tests failed")]
    [InlineData("Tests:       1 failed, 3 passed, 4 total", "1 of 4 tests failed")]
    [InlineData("test result: ok. 9 passed; 0 failed; 0 ignored", "9 tests")]
    [InlineData("Everything looks fine", null)]
    public void TheTestCountComesFromTheRunnersOwnSummaryLine(string output, string? expected) =>
        Assert.Equal(expected, CheckSummary.From(output));

    [Fact]
    public void TheReasonIsTheFirstErrorLineElseTheLastLine()
    {
        Assert.Equal("src/a.cs(3,1): error CS1002: ; expected", CheckSummary.Reason("Build started\nsrc/a.cs(3,1): error CS1002: ; expected\nBuild FAILED."));
        Assert.Equal("done", CheckSummary.Reason("starting\ndone\n"));
        Assert.Null(CheckSummary.Reason("   \n"));
        Assert.EndsWith("…", CheckSummary.Reason("error " + new string('x', 400)));
    }

    [Fact]
    public void ACardCarriesTheLatestRunsSummaryReasonOutputAndHistory()
    {
        var at = new DateTime(2026, 12, 14, 14, 2, 0);
        var failed = new CheckRun("dotnet test", new(CheckStatus.Failed, "failed, exit 1", "Failed!  - Failed:     1, Passed:     4, Skipped:     0, Total:     5, Duration: 3 s\nerror CS1002: boom", TimeSpan.FromSeconds(3)), at);
        var passed = new CheckRun("dotnet test", new(CheckStatus.Passed, "passed", "Passed!  - Failed:     0, Passed:     5, Skipped:     0, Total:     5, Duration: 1 s", TimeSpan.FromSeconds(1)), at.AddMinutes(4));
        var open = new HashSet<string>();

        var row = Assert.Single(DemoWindow.GroupChecks([new("dotnet test", CheckStatus.Failed), new("dotnet test", CheckStatus.Passed)], [failed, passed], open));
        Assert.Equal("5 tests · 1 s", row.Subtitle);
        Assert.False(row.HasReason); // it passed last, so there is nothing to explain
        Assert.Equal(["✓ 14:06  passed · 1 s", "✗ 14:02  failed, exit 1 · 3 s"], row.History.Split('\n'));

        var broken = Assert.Single(DemoWindow.GroupChecks([new("dotnet test", CheckStatus.Failed)], [failed], open));
        Assert.Equal("1 of 5 tests failed · 3 s", broken.Subtitle);
        Assert.Equal("error CS1002: boom", broken.Reason);
        Assert.Contains("error CS1002: boom", broken.Output);

        Assert.False(broken.Open);
        broken.Open = true;
        Assert.True(Assert.Single(DemoWindow.GroupChecks([new("dotnet test", CheckStatus.Failed)], [failed], open)).Open); // survives a refresh
        broken.Open = false;
        Assert.DoesNotContain("dotnet test", open);
    }
}
