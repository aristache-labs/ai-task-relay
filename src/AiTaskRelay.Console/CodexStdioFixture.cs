using System.Text.Json;

namespace AiTaskRelay.Harness;

internal static class CodexStdioFixture
{
    internal static async Task<int> RunAsync(string scenario, string root)
    {
        await Reply("initialize", new { });
        await Expect("initialized");
        var account = await Expect("account/read");
        if (account.GetProperty("params").GetProperty("refreshToken").GetBoolean())
            throw new InvalidOperationException("The client requested credential refresh.");
        await Write(new { id = account.GetProperty("id"), result = new
        {
            requiresOpenaiAuth = true, account = new { type = scenario == "metered" ? "apiKey" : "chatgpt", planType = "plus" },
        } });
        if (scenario == "metered")
            return await Console.In.ReadLineAsync() is null ? 0 : 1;
        await Reply("model/list", new { data = new[]
        {
            new { model = "gpt-6.1-sol", supportedReasoningEfforts = new[] { new { reasoningEffort = "low" } } },
        } });
        await Reply("thread/start", new
        {
            model = "gpt-6.1-sol", approvalPolicy = "on-request",
            sandbox = new { type = scenario == "permissions" ? "dangerFullAccess" : "workspaceWrite" },
            thread = new { id = "thread", modelProvider = "openai" },
        });
        if (scenario == "permissions")
            return await Console.In.ReadLineAsync() is null ? 0 : 1;
        var start = await Expect("turn/start");
        var parameters = start.GetProperty("params");
        if (parameters.GetProperty("input")[0].GetProperty("text").GetString() != "Edit the fixture." ||
            parameters.GetProperty("effort").GetString() != "low" ||
            parameters.GetProperty("sandboxPolicy").GetProperty("networkAccess").GetBoolean())
            throw new InvalidOperationException("Unexpected turn parameters.");
        if (scenario == "interactive")
            await Write(new { method = "item/agentMessage/delta", @params = new { threadId = "thread", turnId = "turn", delta = "before response" } });
        await Write(new { id = start.GetProperty("id"), result = new { turn = new { id = "turn" } } });

        if (scenario == "disconnect")
            return 0;
        if (scenario is "quota" or "transient")
        {
            object info = scenario == "quota" ? "usageLimitExceeded" : new { httpConnectionFailed = new { httpStatusCode = 503 } };
            await Write(new { method = "error", @params = new { threadId = "thread", turnId = "turn", willRetry = false, error = new { codexErrorInfo = info } } });
            await Finish("failed");
            return 0;
        }

        File.AppendAllText(Path.Combine(root, "tracked.txt"), "fake provider edit\n");
        await Approval(90, "item/fileChange/requestApproval", "decline");
        await Approval(91, "item/commandExecution/requestApproval", "accept");
        using var child = ContainmentFixture.Start("child", root);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!File.Exists(Path.Combine(root, "child.pid")))
            await Task.Delay(25, timeout.Token);
        await Write(new { method = "item/agentMessage/delta", @params = new { threadId = "thread", turnId = "turn", delta = "fixture running" } });
        await Reply("turn/interrupt", new { });
        await Finish("interrupted");
        return 0;

        async Task Approval(int id, string method, string expected)
        {
            await Write(new { id, method, @params = new { threadId = "thread", turnId = "turn", itemId = $"item-{id}", cwd = root, command = "local fixture child" } });
            using var response = JsonDocument.Parse(await Console.In.ReadLineAsync() ?? throw new EndOfStreamException());
            if (response.RootElement.GetProperty("id").GetInt32() != id ||
                response.RootElement.GetProperty("result").GetProperty("decision").GetString() != expected)
                throw new InvalidOperationException("Unexpected approval decision.");
        }
    }

    private static Task Finish(string status) =>
        Write(new { method = "turn/completed", @params = new { threadId = "thread", turn = new { id = "turn", status } } });

    private static async Task Reply(string method, object result)
    {
        var request = await Expect(method);
        await Write(new { id = request.GetProperty("id"), result });
    }

    private static async Task<JsonElement> Expect(string method)
    {
        using var document = JsonDocument.Parse(await Console.In.ReadLineAsync() ?? throw new EndOfStreamException());
        if (document.RootElement.GetProperty("method").GetString() != method)
            throw new InvalidOperationException($"Expected {method}.");
        return document.RootElement.Clone();
    }

    private static Task Write(object frame) => Console.Out.WriteLineAsync(JsonSerializer.Serialize(frame));
}
