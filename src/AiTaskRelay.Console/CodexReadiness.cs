using System.Text;
using System.Text.Json;
using AiTaskRelay.Codex;
using AiTaskRelay.Core;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Harness;

/// <summary>
/// Read-only Codex route preflight on the dedicated Relay profile. It never sends a prompt, thread/start,
/// turn/start or model/list. Without the approval flag it only prints its plan and starts nothing.
/// </summary>
internal static class CodexReadiness
{
    internal const string ApprovalFlag = "--approved-app-server-start";
    private const string Executable = @"C:\Users\adrian.cristache\AppData\Local\Programs\OpenAI\Codex\bin\codex.exe";

    internal static async Task<int> RunAsync(bool approved)
    {
        var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AiTaskRelay", "codex-profile");
        var defaultHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        var executable = ExecutableResolver.Validate(Executable);
        // The expected version is checked against what the server itself reports on initialize.
        var (route, routeReason) = CodexRoute.Create(CodexRoute.SupportedVersion, profile, defaultHome, Environment.GetEnvironmentVariable);
        Console.WriteLine($"Executable: {executable.Path ?? executable.Error}");
        Console.WriteLine($"Dedicated profile: {profile} ({(route is null ? routeReason : "present")})");
        Console.WriteLine($"Child environment: {(route is null ? "n/a" : string.Join(", ", route.Environment.Keys.Order(StringComparer.OrdinalIgnoreCase)))} (names only; no provider keys or overrides are inherited)");
        Console.WriteLine("Read-only queries on one connection: initialize, account/read, config/read, configRequirements/read, account/rateLimits/read.");
        Console.WriteLine("Never sent: thread/start, turn/start, model/list, any prompt. Live smoke tests stay blocked.");
        if (executable.Path is null || route is null)
            return 1;
        if (!approved)
        {
            Console.WriteLine($"Dry run only. Nothing was started. Re-run with {ApprovalFlag} after explicit approval.");
            return 3;
        }

        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var run = Guid.NewGuid();
        if (!lease.TryAcquire(run))
            throw new InvalidOperationException("The disposable worktree is busy.");
        using var pipes = lease.LaunchStdio(run, executable.Path, ["app-server", "--listen", "stdio://"], fixture.Worktree.Path, route.Environment);
        using var output = new StreamReader(pipes.Output);
        var input = new StreamWriter(pipes.Input, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        var drain = pipes.Error.CopyToAsync(Stream.Null);
        var blocked = new List<string>();
        try
        {
            var init = await Query(1, "initialize", new { clientInfo = new { name = "ai_task_relay", version = "0.1.0" } });
            if (init is not { } initResult)
                return Fail("initialize returned no result.");
            Console.WriteLine($"Server-reported user agent: {(initResult.TryGetProperty("userAgent", out var agent) && agent.ValueKind == JsonValueKind.String ? agent.GetString() : "not returned")}");
            Check("process, profile and version (initialize)", route.CheckInitialize(initResult));
            await Send(new { method = "initialized" });

            Check("ChatGPT account type (account/read)", await Query(2, "account/read", new { refreshToken = false }) is { } account
                ? CodexRoute.CheckAccount(account) : "No result.");
            Console.WriteLine("Requested by the profile's config.toml (Relay does not read it): forced_login_method=chatgpt, sandbox_mode=workspace-write, approval_policy=on-request, network_access=false.");
            Console.WriteLine("Effective config/read results (observed = reported by this server; unavailable = not reported):");
            if (await Query(3, "config/read", new { includeLayers = false, cwd = fixture.Worktree.Path }) is { } config)
                foreach (var finding in CodexRoute.EvaluateConfig(config))
                    Check($"config/read {finding.Name}", finding.State == FindingState.Observed ? null : finding.Detail,
                        finding.State == FindingState.Observed ? $"observed {finding.Detail}" : finding.State.ToString().ToLowerInvariant());
            else
                Check("config/read", "No result.");
            Check("managed requirements (configRequirements/read)",
                await Query(4, "configRequirements/read", new { }) is { } requirements
                    ? CodexRoute.CheckRequirements(requirements) : "No result.");
            var limits = await Query(5, "account/rateLimits/read", new { });
            Console.WriteLine(limits is { } returned ? CodexRoute.DescribeCredits(returned) : "The server did not return a credit balance.");
            Console.WriteLine("Auto-reload: off and balance zero, confirmed by you on this account; not verified by Relay and not a permanent guarantee.");

            Console.WriteLine(blocked.Count == 0
                ? "Route checks: all passed on this connection. This proves only the ChatGPT authentication route and no API-key fallback on it."
                : $"Route checks: BLOCKED ({blocked.Count}).");
            Console.WriteLine("Live gate: CLOSED. Spending (paid credits, extra usage) is not established by these checks.");
            return blocked.Count == 0 ? 0 : 1;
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

        void Check(string name, string? reason, string? note = null)
        {
            Console.WriteLine($"{(reason is null ? "PASS" : "BLOCK")}: {name}{(note is null ? "" : " [" + note + "]")}{(reason is null ? "" : " - " + reason)}");
            if (reason is not null)
                blocked.Add(name);
        }

        int Fail(string message)
        {
            Console.WriteLine($"BLOCK: {message}");
            return 1;
        }

        Task Send(object frame) => input.WriteLineAsync(JsonSerializer.Serialize(frame).AsMemory(), timeout.Token);

        // Returns the result object, or null when the server answered with an error or no result.
        async Task<JsonElement?> Query(int id, string method, object parameters)
        {
            await Send(new { id, method, @params = parameters });
            while (true)
            {
                using var document = JsonDocument.Parse(await output.ReadLineAsync(timeout.Token) ?? throw new EndOfStreamException());
                var frame = document.RootElement;
                var hasId = frame.TryGetProperty("id", out var responseId);
                if (hasId && frame.TryGetProperty("method", out _))
                    throw new InvalidOperationException("A server request interrupted the read-only preflight.");
                if (!hasId || responseId.ValueKind != JsonValueKind.Number || responseId.GetInt32() != id)
                    continue;
                return frame.TryGetProperty("result", out var result) ? result.Clone() : null;
            }
        }
    }
}
