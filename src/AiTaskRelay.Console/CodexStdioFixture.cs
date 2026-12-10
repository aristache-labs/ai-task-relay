using System.Text.Json;
using AiTaskRelay.Codex;

namespace AiTaskRelay.Harness;

internal static class CodexStdioFixture
{
    // Provider credentials the fake would (pessimistically) let win over a stored ChatGPT login. Only names are checked.
    private static readonly string[] CredentialVariables = ["CODEX_API_KEY", "OPENAI_API_KEY", "CODEX_ACCESS_TOKEN"];

    internal static async Task<int> RunAsync(string scenario, string root)
    {
        try { return await ServeAsync(scenario, root); }
        catch (EndOfStreamException) { return 0; } // Relay refused the route and closed the connection.
    }

    private static async Task<int> ServeAsync(string scenario, string root)
    {
        // The route facts below describe this process: its own CODEX_HOME and its own inherited credentials.
        var home = Environment.GetEnvironmentVariable("CODEX_HOME");
        var leaked = CredentialVariables.Any(name => Environment.GetEnvironmentVariable(name) is { Length: > 0 });
        await Reply("initialize", new
        {
            userAgent = scenario == "route-version" ? "codex_cli_rs/0.166.0 (Windows 10.0; x86_64)" : "codex_cli_rs/0.167.0 (Windows 10.0; x86_64)",
            codexHome = home, platformFamily = "windows", platformOs = "windows",
        });
        await Expect("initialized");
        var account = await Expect("account/read");
        if (account.GetProperty("params").GetProperty("refreshToken").GetBoolean())
            throw new InvalidOperationException("The client requested credential refresh.");
        object? identity = scenario == "route-signed-out" ? null
            : new { type = scenario == "metered" || leaked ? "apiKey" : "chatgpt", planType = "plus" };
        await Write(new { id = account.GetProperty("id"), result = new { requiresOpenaiAuth = true, account = identity } });
        var config = new Dictionary<string, object?>
        {
            ["model_provider"] = scenario == "route-custom-provider" ? "corp" : "openai",
            ["forced_login_method"] = scenario == "route-not-forced" ? null : "chatgpt",
            ["sandbox_mode"] = scenario == "route-sandbox" ? "danger-full-access" : "workspace-write",
            ["approval_policy"] = scenario == "route-approval" ? "never" : "on-request",
            ["sandbox_workspace_write"] = new { network_access = scenario == "route-network" },
        };
        config["chatgpt_base_url"] = scenario switch
        {
            "route-endpoint-different" => "https://chatgpt.com.example.invalid/backend-api/",
            "route-endpoint-malformed" => "not a url",
            "route-endpoint-missing" => null,
            _ => CodexRoute.OfficialBackendBaseUrl,
        };
        if (scenario == "route-multi")
        {
            config["sandbox_mode"] = "danger-full-access";
            config["approval_policy"] = "never";
            config["sandbox_workspace_write"] = new { network_access = true };
            config["chatgpt_base_url"] = "http://chatgpt.com:8080/backend-api/?x=1";
        }
        if (scenario == "route-base-url")
            config["openai_base_url"] = "https://example.invalid/v1";
        if (scenario == "route-provider-override")
            config["model_providers"] = new Dictionary<string, object> { ["openai"] = new { model_catalog_url = "https://chatgpt.com/x" } };
        if (scenario == "route-missing-config")
            await Reply("config/read", new { origins = new { } });
        else
            await Reply("config/read", new { config, origins = new { } });
        object? requirements = scenario switch
        {
            "route-managed-api" => new { allowedLoginMethods = new[] { "api" } },
            "route-managed-sandbox" => new { allowedSandboxModes = new[] { "read-only" } },
            "route-managed-ok" => new
            {
                allowedLoginMethods = new[] { "chatgpt" }, allowedSandboxModes = new[] { "workspace-write", "read-only" },
                allowedApprovalPolicies = new[] { "on-request" }, modelProvider = "openai",
            },
            _ => null,
        };
        await Reply("configRequirements/read", new { requirements });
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
        File.WriteAllText(Path.Combine(root, "turn-start.received"), "");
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
        if (scenario is "quota" or "transient" or "route-managed-ok")
        {
            object info = scenario != "transient" ? "usageLimitExceeded" : new { httpConnectionFailed = new { httpStatusCode = 503 } };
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
