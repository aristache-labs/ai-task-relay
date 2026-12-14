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

    // Simulated App Server for the one-turn diagnostic: it models the protocol, it is not the real server.
    private static async Task<int> ServeDiagnosticAsync(string scenario, string root)
    {
        await Reply("initialize", new
        {
            userAgent = "codex_cli_rs/0.167.0 (Windows 10.0; x86_64)", codexHome = Environment.GetEnvironmentVariable("CODEX_HOME"),
            platformFamily = "windows", platformOs = "windows",
        });
        await Expect("initialized");
        await Reply("account/read", new { requiresOpenaiAuth = true, account = new { type = "chatgpt", planType = "plus" } });
        await Reply("config/read", new
        {
            config = new Dictionary<string, object?>
            {
                ["model_provider"] = "openai", ["forced_login_method"] = "chatgpt", ["sandbox_mode"] = "workspace-write",
                ["approval_policy"] = "on-request", ["sandbox_workspace_write"] = new { network_access = false },
                ["chatgpt_base_url"] = CodexRoute.OfficialBackendBaseUrl,
            },
            origins = new { },
        });
        await Reply("configRequirements/read", new { requirements = scenario == "diag-managed" ? new { allowedSandboxModes = new[] { "workspace-write" } } : null });
        var credits = scenario switch
        {
            "diag-credits" => (object)new { hasCredits = true, unlimited = false, balance = "5.00" },
            "diag-unlimited" => new { hasCredits = false, unlimited = true, balance = "0" },
            "diag-nocredits" => null!,
            _ => new { hasCredits = false, unlimited = false, balance = "0" },
        };
        await Reply("account/rateLimits/read", new { rateLimits = new { credits } });
        await Reply("model/list", new { data = new[]
        {
            new { model = scenario == "diag-model" ? "other-model" : "gpt-6.1-sol", supportedReasoningEfforts = new[] { new { reasoningEffort = "low" } } },
        } });
        var threadRequest = await Expect("thread/start");
        var requested = threadRequest.GetProperty("params");
        var overrides = requested.GetProperty("config");
        if (requested.GetProperty("sandbox").GetString() != "read-only" || requested.GetProperty("approvalPolicy").GetString() != "on-request" ||
            overrides.GetProperty("web_search").GetString() != "disabled" || overrides.GetProperty("features.shell_tool").ValueKind != JsonValueKind.False ||
            overrides.GetProperty("features.apps").ValueKind != JsonValueKind.False || overrides.GetProperty("features.plugins").ValueKind != JsonValueKind.False)
            throw new InvalidOperationException("Unexpected thread/start parameters.");
        object sandbox = scenario switch
        {
            "diag-sandbox" => new { type = "workspaceWrite" },
            "diag-network" => new { type = "readOnly", networkAccess = true },
            "diag-nonet" => new { type = "readOnly" },
            _ => new { type = "readOnly", networkAccess = false },
        };
        await Write(new
        {
            id = threadRequest.GetProperty("id"),
            result = new
            {
                model = "gpt-6.1-sol", approvalPolicy = scenario == "diag-approvalpolicy" ? "never" : "on-request", sandbox,
                thread = new { id = "thread", modelProvider = scenario == "diag-provider" ? "corp" : "openai" },
            },
        });
        var start = await Expect("turn/start");
        File.WriteAllText(Path.Combine(root, "turn-start.received"), "");
        var turn = start.GetProperty("params");
        if (turn.GetProperty("sandboxPolicy").GetProperty("type").GetString() != "readOnly" ||
            turn.GetProperty("sandboxPolicy").GetProperty("networkAccess").GetBoolean() || turn.GetProperty("effort").GetString() != "low")
            throw new InvalidOperationException("Unexpected turn parameters.");
        await Write(new { id = start.GetProperty("id"), result = new { turn = new { id = "turn" } } });

        if (scenario is "diag-tool" or "diag-approval")
        {
            if (scenario == "diag-tool")
                await Write(new { method = "item/started", @params = new { threadId = "thread", turnId = "turn", item = new { type = "commandExecution", id = "i1" } } });
            else
                await Write(new { id = 90, method = "item/commandExecution/requestApproval", @params = new { threadId = "thread", turnId = "turn", itemId = "i1", command = "x" } });
            var declined = scenario == "diag-tool";
            var interrupted = false;
            while (!(declined && interrupted))
            {
                using var frame = JsonDocument.Parse(await Console.In.ReadLineAsync() ?? throw new EndOfStreamException());
                var root2 = frame.RootElement;
                if (root2.TryGetProperty("method", out var m) && m.GetString() == "turn/interrupt")
                {
                    await Write(new { id = root2.GetProperty("id"), result = new { } });
                    interrupted = true;
                }
                else if (root2.TryGetProperty("result", out var r) && r.GetProperty("decision").GetString() == "decline" && root2.GetProperty("id").GetInt32() == 90)
                    declined = true;
                else
                    throw new InvalidOperationException("Unexpected frame after a tool signal.");
            }

            await Finish("interrupted");
            return 0;
        }

        await Write(new { method = "item/started", @params = new { threadId = "thread", turnId = "turn", item = new { type = "agentMessage", id = "m1" } } });
        var reply = scenario == "diag-wrong" ? "RELAY_CODEX_SMOKE_OK. Done." : "RELAY_CODEX_SMOKE_OK";
        foreach (var piece in scenario == "diag-split" ? [reply[..8], reply[8..]] : new[] { reply })
            await Write(new { method = "item/agentMessage/delta", @params = new { threadId = "thread", turnId = "turn", delta = piece } });
        await Write(new { method = "item/completed", @params = new { threadId = "thread", turnId = "turn", item = new { type = "agentMessage", id = "m1" } } });
        await Finish("completed");
        return 0;
    }

    private static async Task<int> ServeAsync(string scenario, string root)
    {
        if (scenario.StartsWith("diag-", StringComparison.Ordinal))
            return await ServeDiagnosticAsync(scenario, root);
        // The route facts below describe this process: its own CODEX_HOME and its own inherited credentials.
        var home = Environment.GetEnvironmentVariable("CODEX_HOME");
        var leaked = CredentialVariables.Any(name => Environment.GetEnvironmentVariable(name) is { Length: > 0 });
        var initialize = await Expect("initialize");
        // Plan mode is experimental in the App Server; the client must ask for it, and only then.
        var experimental = initialize.GetProperty("params").TryGetProperty("capabilities", out var capabilities) &&
            capabilities.ValueKind == JsonValueKind.Object && capabilities.GetProperty("experimentalApi").GetBoolean();
        if (experimental != scenario.StartsWith("plan", StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected initialize capabilities.");
        await Write(new { id = initialize.GetProperty("id"), result = new
        {
            userAgent = scenario == "route-version" ? "codex_cli_rs/0.166.0 (Windows 10.0; x86_64)" : "codex_cli_rs/0.167.0 (Windows 10.0; x86_64)",
            codexHome = home, platformFamily = "windows", platformOs = "windows",
        } });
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
        if (scenario.StartsWith("plan", StringComparison.Ordinal) && (!parameters.TryGetProperty("collaborationMode", out var collaboration) ||
            collaboration.GetProperty("mode").GetString() != "plan" || collaboration.GetProperty("settings").GetProperty("model").GetString() != "gpt-6.1-sol"))
            throw new InvalidOperationException("Plan mode was not requested.");
        if (!scenario.StartsWith("plan", StringComparison.Ordinal) && parameters.TryGetProperty("collaborationMode", out _))
            throw new InvalidOperationException("Plan mode was requested outside Plan.");
        if (scenario == "interactive")
            await Write(new { method = "item/agentMessage/delta", @params = new { threadId = "thread", turnId = "turn", delta = "before response" } });
        await Write(new { id = start.GetProperty("id"), result = new { turn = new { id = "turn" } } });

        if (scenario == "disconnect")
            return 0;
        if (scenario == "plan-async-late")
        {
            // The turn ends right after asking, before any answer: the answer must not be dropped.
            await Write(new { method = "item/completed", @params = new { threadId = "thread", turnId = "turn", item = new
            {
                type = "agentMessage", id = "call_q", text = "Which scope?", delivery = "async",
                questions = new[] { new { title = "Which scope?", options = new[] { "Small", "Large" } } },
            } } });
            await Finish("completed");
            return 0;
        }
        if (scenario == "plan-async")
        {
            // request_user_input_async: the question is a finished agent message; the answer comes back as a steer into this turn.
            await Write(new { method = "item/completed", @params = new { threadId = "thread", turnId = "turn", item = new
            {
                type = "agentMessage", id = "call_q", text = "Which scope?\n- Small\n- Large", delivery = "async",
                questions = new[] { new { title = "Which scope?", options = new[] { "Small", "Large" } } },
            } } });
            var steer = await Expect("turn/steer");
            var steered = steer.GetProperty("params");
            if (steered.GetProperty("expectedTurnId").GetString() != "turn")
                throw new InvalidOperationException("Steered into another turn.");
            await Write(new { id = steer.GetProperty("id"), result = new { turnId = "turn" } });
            await Write(new { method = "item/agentMessage/delta", @params = new { threadId = "thread", turnId = "turn", itemId = "m2", delta = "steered: " + steered.GetProperty("input")[0].GetProperty("text").GetString() } });
            await Finish("completed");
            return 0;
        }
        if (scenario == "plan")
        {
            await Write(new { id = 92, method = "item/tool/requestUserInput", @params = new
            {
                threadId = "thread", turnId = "turn", itemId = "ask", isBlocking = true,
                questions = new[] { new { id = "passwords", header = "Passwords", question = "Skip or mask?", options = new[] { new { label = "Skip", description = "Send nothing" } } } },
            } });
            using var answer = JsonDocument.Parse(await Console.In.ReadLineAsync() ?? throw new EndOfStreamException());
            var chosen = answer.RootElement.GetProperty("result").GetProperty("answers").GetProperty("passwords").GetProperty("answers")[0].GetString();
            await Write(new { method = "item/agentMessage/delta", @params = new { threadId = "thread", turnId = "turn", itemId = "m1", delta = "answered " + chosen } });
            await Write(new { method = "item/completed", @params = new { threadId = "thread", turnId = "turn", item = new { type = "plan", id = "p1", text = "# Plan\n1. Test it" } } });
            await Finish("completed");
            return 0;
        }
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
