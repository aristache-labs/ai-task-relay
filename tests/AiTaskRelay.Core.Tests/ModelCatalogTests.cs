using System.Text.Json;
using AiTaskRelay.ClaudeCode;
using AiTaskRelay.Codex;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class ModelCatalogTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Fact]
    public async Task CodexFollowsEveryPageAndDropsHiddenAndMalformedRows()
    {
        var pages = new Dictionary<string, string>
        {
            [""] = """{"data":[{"model":"gpt-6.1-sol","displayName":"Sol","isDefault":true,"defaultReasoningEffort":"medium","hidden":false,"supportedReasoningEfforts":[{"reasoningEffort":"low"},{"reasoningEffort":"medium"}]},{"model":"gpt-secret","hidden":true,"supportedReasoningEfforts":[{"reasoningEffort":"low"}]},{"displayName":"no id"},7],"nextCursor":"p2"}""",
            ["p2"] = """{"data":[{"model":"gpt-6.1-terra","supportedReasoningEfforts":[{"reasoningEffort":"low"}]},{"model":"gpt-no-efforts","supportedReasoningEfforts":[]}],"nextCursor":null}""",
        };
        List<string?> asked = [];

        var models = await CodexCatalog.ListAsync(cursor =>
        {
            asked.Add(cursor);
            return Task.FromResult(Json(pages[cursor ?? ""]));
        });

        Assert.Equal([null, "p2"], asked);
        Assert.Equal(["gpt-6.1-sol", "gpt-6.1-terra"], models.Select(model => model.Id));
        var sol = models[0];
        Assert.Equal(["low", "medium"], sol.Efforts);
        Assert.True(sol.IsDefault);
        Assert.Equal("medium", sol.DefaultEffort);
        Assert.Equal("Sol", sol.DisplayName);
        Assert.Equal("Sol", sol.ToString());
        Assert.Equal("gpt-6.1-sol", (sol with { DisplayName = null }).ToString());
    }

    [Fact]
    public async Task CodexRejectsAMissingDataArrayAndARepeatedCursor()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => CodexCatalog.ListAsync(_ => Task.FromResult(Json("""{"items":[]}"""))));
        await Assert.ThrowsAsync<InvalidOperationException>(() => CodexCatalog.ListAsync(_ => Task.FromResult(Json("""{"data":[],"nextCursor":"same"}"""))));
    }

    [Fact]
    public void ClaudeRecordedInitializeKeysRowsByResolvedModelAndMarksTheDefault()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude-initialize-models.json");
        var response = Json(File.ReadAllText(path)).GetProperty("response").GetProperty("response");

        var models = ClaudeCatalog.Parse(response);

        Assert.Equal(models.Count, models.Select(model => model.Id).Distinct().Count());
        Assert.DoesNotContain(models, model => model.Id == "default");
        var opus = Assert.Single(models, model => model.Id == "claude-opus-5-5");
        Assert.True(opus.IsDefault);
        Assert.Equal(["low", "medium", "high", "xhigh", "max"], opus.Efforts);
        Assert.Equal(["low", "medium", "high", "max"], Assert.Single(models, model => model.Id == "claude-opus-4-6").Efforts);
        Assert.Equal([ModelOption.NoEffortControl], Assert.Single(models, model => model.Id == "claude-haiku-4-5-20251001").Efforts);
    }

    [Fact]
    public void FastTierComesFromCodexServiceTiersAndClaudeDocsList()
    {
        var codex = CodexCatalog.ParsePage(Json("""
            {"data":[
            {"model":"a","supportedReasoningEfforts":[{"reasoningEffort":"low"}],"defaultServiceTier":"default","serviceTiers":[{"id":"default","name":"Standard","description":""},{"id":"priority","name":"Fast","description":""}]},
            {"model":"b","supportedReasoningEfforts":[{"reasoningEffort":"low"}]}]}
            """)).Models;
        Assert.Equal("priority", codex[0].FastTier);
        Assert.Null(codex[1].FastTier);
        var claude = ClaudeCatalog.Parse(Json("""{"models":[{"value":"o","resolvedModel":"claude-opus-5-5"},{"value":"o5","resolvedModel":"claude-opus-5"},{"value":"s","resolvedModel":"claude-sonnet-5-5"},{"value":"o47","resolvedModel":"claude-opus-4-7"}]}"""));
        Assert.Equal([ModelOption.ClaudeFast, ModelOption.ClaudeFast, null, null], claude.Select(model => model.FastTier));
    }

    [Fact]
    public void ClaudeKeepsAModelWithMissingEffortLevelsButOffersNoEffort()
    {
        var models = ClaudeCatalog.Parse(Json("""{"models":[{"value":"x","resolvedModel":"claude-x","supportsEffort":true}]}"""));
        Assert.Empty(Assert.Single(models).Efforts);
        Assert.Throws<InvalidOperationException>(() => ClaudeCatalog.Parse(Json("{}")));
    }
}
