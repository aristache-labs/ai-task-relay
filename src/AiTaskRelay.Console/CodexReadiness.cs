using System.Text;
using System.Text.Json;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Harness;

internal static class CodexReadiness
{
    private const string Executable = @"C:\Users\adrian.cristache\AppData\Local\Programs\OpenAI\Codex\bin\codex.exe";
    private const string Model = "gpt-6.1-sol";
    private const string Effort = "low";

    internal static async Task<int> RunAsync()
    {
        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var run = Guid.NewGuid();
        if (!lease.TryAcquire(run))
            throw new InvalidOperationException("The disposable worktree is busy.");
        using var pipes = lease.LaunchStdio(run, Executable, ["app-server", "--listen", "stdio://"], fixture.Worktree.Path);
        using var output = new StreamReader(pipes.Output);
        var input = new StreamWriter(pipes.Input, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        var drain = pipes.Error.CopyToAsync(Stream.Null);
        try
        {
            if (await Query(ReadinessQuery.Initialize, new { clientInfo = new { name = "ai_task_relay", version = "0.1.0" } }) is null)
                return 1;
            await Send(new { method = "initialized" });
            var account = await Query(ReadinessQuery.Account, new { refreshToken = false });
            var config = await Query(ReadinessQuery.Config, new { includeLayers = false, cwd = fixture.Worktree.Path });
            var sandbox = await Query(ReadinessQuery.WindowsSandbox, new { });
            var requirements = await Query(ReadinessQuery.Requirements, new { });
            var catalog = await Query(ReadinessQuery.Models, new { modelProvider = "openai", limit = 100 });

            var identity = Property(account, "account");
            var type = Known(identity, "type", "chatgpt", "apiKey", "amazonBedrock");
            var plan = Known(identity, "planType", "free", "go", "plus", "pro", "team", "business", "enterprise", "edu");
            var effective = Property(config, "config");
            var provider = Known(effective, "model_provider", "openai");
            var mode = Known(effective, "sandbox_mode", "workspace-write", "read-only", "danger-full-access");
            var approval = Known(effective, "approval_policy", "on-request", "untrusted", "on-failure", "never");
            var reviewer = Known(effective, "approvals_reviewer", "user", "auto_review");
            var network = Boolean(Property(Property(effective, "sandbox_workspace_write"), "network_access"));
            var readiness = Known(sandbox, "status", "ready", "notConfigured", "updateRequired");
            var authRequired = Boolean(Property(account, "requiresOpenaiAuth"));
            var models = Property(catalog, "data");
            var available = models is { ValueKind: JsonValueKind.Array } list &&
                list.EnumerateArray().Any(model => Known(model, "model", Model) == Model &&
                    Property(model, "supportedReasoningEfforts") is { ValueKind: JsonValueKind.Array } efforts &&
                    efforts.EnumerateArray().Any(effort => Known(effort, "reasoningEffort", Effort) == Effort));

            Console.WriteLine($"Account type: {type}; plan: {plan}; OpenAI authentication required: {authRequired}");
            Console.WriteLine($"Configured model provider: {provider}; requested catalog pair: {Model} / {Effort}; pair reported: {available}");
            Console.WriteLine($"Configured sandbox: {mode}; Windows readiness: {readiness}; workspace network access: {network}");
            Console.WriteLine($"Configured approval policy: {approval}; reviewer: {reviewer}");
            Console.WriteLine($"Managed approval policies: {Allowed(requirements, "allowedApprovalPolicies", "on-request", "untrusted", "on-failure", "never")}");
            Console.WriteLine($"Managed sandbox modes: {Allowed(requirements, "allowedSandboxModes", "workspace-write", "read-only", "danger-full-access")}");
            Console.WriteLine("No turn submitted. An approval checkpoint for the fixture command must be verified before any smoke turn.");
            return 3;
        }
        finally
        {
            try { input.Dispose(); } catch (IOException) { }
            pipes.Dispose();
            if (!lease.ObserveExit(run))
            {
                lease.Terminate(run);
                using var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (!lease.ObserveExit(run))
                    await Task.Delay(25, exitTimeout.Token);
            }
            try { await drain; } catch (IOException) { } catch (ObjectDisposedException) { }
        }

        Task Send(object frame) => input.WriteLineAsync(JsonSerializer.Serialize(frame).AsMemory(), timeout.Token);

        async Task<JsonElement?> Query(ReadinessQuery query, object parameters)
        {
            var method = query switch
            {
                ReadinessQuery.Initialize => "initialize",
                ReadinessQuery.Account => "account/read",
                ReadinessQuery.Config => "config/read",
                ReadinessQuery.WindowsSandbox => "windowsSandbox/readiness",
                ReadinessQuery.Requirements => "configRequirements/read",
                ReadinessQuery.Models => "model/list",
                _ => throw new ArgumentOutOfRangeException(nameof(query)),
            };
            var id = (int)query;
            await Send(new { id, method, @params = parameters });
            while (true)
            {
                using var document = JsonDocument.Parse(await output.ReadLineAsync(timeout.Token) ?? throw new EndOfStreamException());
                var frame = document.RootElement;
                var responseId = Property(frame, "id");
                if (responseId is not null && Property(frame, "method") is not null)
                    throw new InvalidOperationException("A server request interrupted read-only preflight.");
                if (responseId is not { ValueKind: JsonValueKind.Number } number || number.GetInt32() != id)
                    continue;
                var result = Property(frame, "result");
                Console.WriteLine($"{method}: {(result is null ? "unavailable" : "received")}");
                return result?.Clone();
            }
        }
    }

    private static JsonElement? Property(JsonElement? element, string key) =>
        element is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(key, out var value) ? value : null;

    private static string Known(JsonElement? element, string key, params string[] choices) =>
        Property(element, key) is { ValueKind: JsonValueKind.String } value && choices.Contains(value.GetString())
            ? value.GetString()! : "unknown";

    private static string Boolean(JsonElement? value) => value?.ValueKind switch
    {
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => "unknown",
    };

    private static string Allowed(JsonElement? response, string field, params string[] known)
    {
        var requirements = Property(response, "requirements");
        if (requirements is { ValueKind: JsonValueKind.Null })
            return "no managed requirements reported";
        if (Property(requirements, field) is not { ValueKind: JsonValueKind.Array } list)
            return "unknown";
        return string.Join(", ", list.EnumerateArray().Select(value =>
            value.ValueKind == JsonValueKind.String && known.Contains(value.GetString()) ? value.GetString() : "unknown"));
    }

    private enum ReadinessQuery { Initialize = 1, Account, Config, WindowsSandbox, Requirements, Models }
}
