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
        Assert.Equal(("tool", "Edited 1 file · +2 −1\nREADME.md\n@@ -1 +1,2 @@\n-old\n+new\n+++ title"), CodexAdapter.Describe(item, started: false));
    }

    [Fact]
    public void ClaudeEditStepCarriesTheNumberedPatchAndBashItsOutput()
    {
        var edit = JsonSerializer.SerializeToElement(new { type = "tool_use", id = "t1", name = "Edit", input = new { file_path = "C:\\a\\README.md", old_string = "old", new_string = "new" } });
        var patch = JsonSerializer.SerializeToElement(new { structuredPatch = new[] { new { oldStart = 3, oldLines = 1, newStart = 3, newLines = 1, lines = new[] { "-old", "+new" } } } });
        var ok = JsonSerializer.SerializeToElement(new { type = "tool_result", tool_use_id = "t1", content = "done" });
        Assert.Equal("Edit `C:\\a\\README.md`\n@@ -3,1 +3,1 @@\n-old\n+new", ClaudeToolStep.Describe(edit, ok, patch));
        Assert.Equal("Edit `C:\\a\\README.md`\n-old\n+new", ClaudeToolStep.Describe(edit, null, null));

        var bash = JsonSerializer.SerializeToElement(new { type = "tool_use", id = "t2", name = "Bash", input = new { command = "git status" } });
        var output = JsonSerializer.SerializeToElement(new { type = "tool_result", tool_use_id = "t2", content = new[] { new { type = "text", text = "clean\n" } } });
        Assert.Equal("Bash `git status`\n$ git status\nclean", ClaudeToolStep.Describe(bash, output, null));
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
