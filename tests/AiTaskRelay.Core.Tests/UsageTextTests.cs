using System.Text.Json;
using AiTaskRelay.ClaudeCode;
using AiTaskRelay.Codex;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class UsageTextTests
{
    [Fact]
    public void VerboseFileChangeReportsPathsAndCountsOnlyDiffContent()
    {
        var item = JsonSerializer.SerializeToElement(new
        {
            type = "fileChange",
            status = "completed",
            changes = new[] { new { path = "README.md", diff = "--- a/README.md\n+++ b/README.md\n@@ -1 +1,2 @@\n-old\n+new\n+++ title" } },
        });
        Assert.Equal(("tool", "Edited 1 file · +2 −1\nREADME.md"), CodexAdapter.Describe(item, started: false));
    }

    [Fact]
    public void CodexPlanLimitsNameEachWindowWithItsUsedShare()
    {
        var limits = JsonSerializer.SerializeToElement(new
        {
            rateLimits = new
            {
                primary = new { usedPercent = 24, windowDurationMins = 300 },
                secondary = new { usedPercent = 28, windowDurationMins = 10080 },
            },
        });

        Assert.Equal("5-hour limit 24% used; Weekly limit 28% used", CodexRoute.DescribeLimits(limits));
        Assert.Null(CodexRoute.DescribeLimits(JsonSerializer.SerializeToElement(new { rateLimits = new { } })));
    }

    [Fact]
    public void CodexTokensUseTheThreadTotal()
    {
        var usage = JsonSerializer.SerializeToElement(new
        {
            total = new { totalTokens = 41230, outputTokens = 1204, inputTokens = 40026, cachedInputTokens = 0, reasoningOutputTokens = 0 },
            last = new { totalTokens = 10, outputTokens = 1, inputTokens = 9, cachedInputTokens = 0, reasoningOutputTokens = 0 },
        });

        Assert.Equal($"{41230:N0} tokens in this conversation ({1204:N0} output)", CodexRoute.DescribeTokens(usage));
    }

    [Fact]
    public void ClaudeTurnUsageCountsCachedInput()
    {
        var usage = JsonSerializer.SerializeToElement(new { input_tokens = 40, cache_read_input_tokens = 11900, cache_creation_input_tokens = 400, output_tokens = 512 });

        Assert.Equal($"{12340:N0} input ({12300:N0} cached), 512 output tokens this turn", ClaudeCodeAdapter.ClaudeUsage(usage));
    }
}
