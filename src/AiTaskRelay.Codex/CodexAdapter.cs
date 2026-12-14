using System.Text;
using System.Text.Json;
using AiTaskRelay.Core;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Codex;

/// <param name="ResumeThreadId">A Live chat thread from an earlier turn on the same profile; null starts a new thread.</param>
public sealed record CodexLaunch(
    string Executable, IReadOnlyList<string> Arguments, string Model, string Effort, LaunchPermit Permit, CodexRoute Route, string? ResumeThreadId = null,
    string? ServiceTier = null, bool Plan = false);

public sealed class CodexAdapter(
    WindowsWriterLease lease, CodexLaunch launch,
    Func<string, JsonElement, Task<bool>> approve,
    Action<string> messageDelta,
    Action<Guid, RunOutcome> turnEnded,
    Action<string>? diagnostic = null) : IAgentAdapter
{
    /// <summary>Live chat only: what the agent is doing ("status") and each finished step ("thinking" or "tool"), for the transcript.</summary>
    public Action<string, string>? Activity { get; init; }

    /// <summary>
    /// Live chat only: answers Codex's request_user_input questions (plan mode). Gets the request params and returns question id → chosen
    /// answers, or null when the operator declined.
    /// </summary>
    public Func<JsonElement, Task<IReadOnlyDictionary<string, string[]>?>>? AskUser { get; init; }

    /// <summary>
    /// Live chat only: answers questions Codex asks without blocking (request_user_input_async, an agent message carrying "questions").
    /// Gets the questions array and returns the reply text, or null when the operator skipped. The reply is steered into the running turn.
    /// </summary>
    public Func<JsonElement, Task<string?>>? AnswerLater { get; init; }

    /// <summary>An <see cref="AnswerLater"/> reply that could not be steered because its turn had ended; the caller sends it as a message.</summary>
    public Action<string>? Unsteered { get; init; }

    /// <summary>Plan mode's finished plan (markdown), for the caller to save and show.</summary>
    public Action<string>? PlanReady { get; init; }

    internal static (string Kind, string Text)? Describe(JsonElement item, bool started)
    {
        var kind = Text(item, "type");
        if (started)
            return kind switch
            {
                "reasoning" => ("status", "Thinking"),
                "commandExecution" => ("status", "Running a command"),
                "fileChange" => ("status", "Editing files"),
                "webSearch" => ("status", "Searching the web"),
                "mcpToolCall" or "dynamicToolCall" => ("status", "Using a tool"),
                "agentMessage" => ("status", "Writing"),
                _ => null,
            };
        return kind switch
        {
            "reasoning" when Joined(item, "summary") is { Length: > 0 } summary => ("thinking", summary),
            "commandExecution" => ("tool", $"Ran `{Text(item, "command")}`" +
                (item.TryGetProperty("exitCode", out var exit) && exit.ValueKind == JsonValueKind.Number ? $" · exit {exit.GetInt32()}" : "") +
                $"\n$ {Text(item, "command")}" + (Text(item, "aggregatedOutput") is { Length: > 0 } output ? "\n" + output.TrimEnd() : "")),
            "fileChange" when item.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Array =>
                ("tool", DescribeChanges(changes, Text(item, "status"))),
            "webSearch" => ("tool", $"Searched the web: {Text(item, "query")}"),
            "mcpToolCall" => ("tool", $"Used {Text(item, "server")}.{Text(item, "tool")}"),
            "dynamicToolCall" => ("tool", $"Used {Text(item, "tool")}"),
            _ => null,
        };

        static string? Joined(JsonElement item, string name) => item.TryGetProperty(name, out var parts) && parts.ValueKind == JsonValueKind.Array
            ? string.Join("\n\n", parts.EnumerateArray().Select(part => part.ValueKind == JsonValueKind.String ? part.GetString() : Text(part, "text")).OfType<string>()).Trim()
            : null;
    }

    private static string DescribeChanges(JsonElement changes, string? status)
    {
        var files = changes.EnumerateArray().ToArray();
        var paths = files.Select(change => Text(change, "path")).OfType<string>().Distinct().ToArray();
        var count = paths.Length == 1 ? "1 file" : $"{paths.Length} files";
        var heading = status == "completed" ? $"Edited {count}" : $"Edit {status ?? "reported"} · {count}";
        if (status == "completed" && files.Length > 0)
        {
            var diffs = files.Select(file => (Text(file, "diff") ?? "").Split('\n')).ToArray();
            if (diffs.All(diff => diff.Any(line => line.StartsWith("@@ ", StringComparison.Ordinal))))
            {
                var additions = 0;
                var deletions = 0;
                foreach (var diff in diffs)
                    foreach (var line in diff.SkipWhile(line => !line.StartsWith("@@ ", StringComparison.Ordinal)))
                    {
                        if (line.StartsWith('+')) additions++;
                        if (line.StartsWith('-')) deletions++;
                    }
                heading += $" · +{additions} −{deletions}";
            }
        }
        // Each file's path, then its hunks from the first "@@" (the ---/+++ header would read as a change).
        var body = files.Select(file => (Text(file, "path") ?? "") + string.Concat((Text(file, "diff") ?? "").Replace("\r\n", "\n").Split('\n')
            .SkipWhile(line => !line.StartsWith("@@ ", StringComparison.Ordinal)).Select(line => "\n" + line)));
        return files.Length == 0 ? heading : $"{heading}\n{string.Join("\n", body)}";
    }

    private readonly SemaphoreSlim _send = new(1, 1);
    private StreamWriter? _input;
    private (string Thread, string Turn)? _turn;
    private readonly object _turnGate = new();
    public AgentKind Kind => AgentKind.Codex;
    public Task? Completion { get; private set; }
    public string? Executable => launch.Permit.Executable;
    /// <summary>Why the connection was refused before turn/start, if it was. Contains no provider values.</summary>
    public string? Refusal { get; private set; }
    /// <summary>Diagnostic only: true once turn/start was written to the connection.</summary>
    public bool TurnStartSent { get; private set; }
    /// <summary>Diagnostic only: a tool item or approval request was observed, so the smoke test failed.</summary>
    public bool ToolInvocationObserved { get; private set; }
    /// <summary>The model this connection's thread/start response reported. Evidence from the server, never the echoed request.</summary>
    public string? ReportedModel { get; private set; }

    /// <summary>Usage the server reported on this connection: thread tokens and plan limits. Null until it reports any.</summary>
    public string? Usage => (TokensUsed, PlanLimits) switch
    {
        (null, null) => null,
        ({ } tokens, null) => tokens + ".",
        (null, { } limits) => limits + ".",
        ({ } tokens, { } limits) => $"{tokens}. {limits}.",
    };

    private string? TokensUsed { get; set; }
    private string? PlanLimits { get; set; }
    /// <summary>The plan's usage windows from the last account/rateLimits/updated on this connection; empty until one arrives.</summary>
    public IReadOnlyList<UsageWindow> Limits { get; private set; } = [];
    /// <summary>The thread this connection used; a later chat turn resumes it.</summary>
    public string? ThreadId { get; private set; }
    private static readonly string[] TextOnlyItems = ["userMessage", "agentMessage", "reasoning"];

    public AgentStart Start(AgentRun run)
    {
        if (Completion is not null)
            throw new InvalidOperationException("Use one Codex adapter instance per run.");
        // The permit binds the environment, which carries CODEX_HOME, so it also binds the profile.
        if (!launch.Permit.TryConsume(AgentKind.Codex, launch.Executable, launch.Arguments, launch.Route.Environment,
                launch.Model, launch.Effort))
            return AgentStart.Blocked;
        if (!File.Exists(launch.Executable))
            return AgentStart.MissingCli;
        var pipes = lease.LaunchStdio(run.Id, launch.Executable, launch.Arguments, run.WorktreePath, launch.Route.Environment);
        Completion = Task.Run(() => RunAsync(run, pipes));
        return AgentStart.Started;
    }

    /// <summary>
    /// Chat only: called with each completed fileChange item, before Relay reads further. Returning false (the change was reverted)
    /// interrupts the turn, so Codex cannot build on a change the operator rejected.
    /// </summary>
    public Func<JsonElement, Task<bool>>? ReviewChange { get; init; }

    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(2);

    public async Task<bool> InterruptAsync()
    {
        (string Thread, string Turn)? current;
        lock (_turnGate)
            current = _turn;
        if (current is not { } turn)
            return false;
        await Send(new { id = 6, method = "turn/interrupt", @params = new { threadId = turn.Thread, turnId = turn.Turn } });
        return true;
    }

    private async Task RunAsync(AgentRun run, WriterStdio pipes)
    {
        var outcome = RunOutcome.ProviderFailure;
        using (pipes)
        using (var output = new StreamReader(pipes.Output))
        {
            _input = new StreamWriter(pipes.Input, new UTF8Encoding(false)) { AutoFlush = true };
            var drain = pipes.Error.CopyToAsync(Stream.Null);
            try
            {
                // Plan mode is an experimental collaboration mode; the capability is asked for only when it is used.
                await Request(1, "initialize", launch.Plan
                    ? new { clientInfo = new { name = "ai_task_relay", version = "0.1.0" }, capabilities = (object?)new { experimentalApi = true } }
                    : new { clientInfo = new { name = "ai_task_relay", version = "0.1.0" }, capabilities = (object?)null });
                if (Refuse(launch.Route.CheckInitialize(await Response(output, 1))))
                    return;
                await Send(new { method = "initialized" });
                // Every route fact below comes from this process and this connection, before any thread or turn.
                await Request(2, "account/read", new { refreshToken = false });
                if (Refuse(CodexRoute.CheckAccount(await Response(output, 2))))
                    return;
                const string authType = CodexRoute.ChatGptAuth;
                if (Refuse(launch.Permit.Required.Auth == authType ? null : "The permit does not require the ChatGPT route."))
                    return;
                await Request(7, "config/read", new { includeLayers = false, cwd = run.WorktreePath });
                var diag = launch.Permit.Diagnostic;
                if (Refuse(CodexRoute.CheckConfig(await Response(output, 7), diag)))
                    return;
                diagnostic?.Invoke("provider, forced ChatGPT login, official endpoint, no overrides, approval policy and command network: observed in config/read");
                await Request(8, "configRequirements/read", new { });
                if (Refuse(CodexRoute.CheckRequirements(await Response(output, 8), diag ? "read-only" : launch.Permit.Required.Sandbox!,
                        diag ? "on-request" : launch.Permit.Required.Approval!)))
                    return;
                if (diag)
                {
                    await Request(9, "account/rateLimits/read", new { });
                    var limits = await Response(output, 9);
                    if (Refuse(CodexRoute.CheckZeroCredits(limits)))
                        return;
                    diagnostic?.Invoke(CodexRoute.DescribeCredits(limits));
                }

                // Every page, hidden rows excluded: the same parser the picker uses. Page requests use ids 3, 30, 31, …
                var pageId = 3;
                var catalog = await CodexCatalog.ListAsync(async cursor =>
                {
                    var id = pageId;
                    pageId = pageId == 3 ? 30 : pageId + 1;
                    await Request(id, "model/list", cursor is null ? new { modelProvider = "openai", limit = 100 } : (object)new { modelProvider = "openai", limit = 100, cursor });
                    return await Response(output, id);
                });
                if (!catalog.Any(model => model.Lists(launch.Model, launch.Effort)))
                {
                    Refuse("The requested model and effort are not in the server's model list.");
                    return;
                }

                if (diag)
                    diagnostic?.Invoke("the requested model and effort are listed by the server");
                var chat = launch.Permit.Chat;
                if (chat && launch.ResumeThreadId is { } resumeId)
                    await Request(4, "thread/resume", new
                    {
                        threadId = resumeId, cwd = run.WorktreePath, model = launch.Model, modelProvider = "openai",
                        approvalPolicy = launch.Permit.Required.Approval, sandbox = launch.Permit.Required.Sandbox, approvalsReviewer = "user",
                    });
                else
                await Request(4, "thread/start", diag
                    ? new
                    {
                        cwd = run.WorktreePath, model = launch.Model, modelProvider = "openai",
                        approvalPolicy = "on-request", sandbox = "read-only", ephemeral = true, config = TextOnlyOverrides,
                    }
                    : new
                    {
                        cwd = run.WorktreePath, model = launch.Model, modelProvider = "openai",
                        approvalPolicy = launch.Permit.Required.Approval, sandbox = launch.Permit.Required.Sandbox, ephemeral = !chat,
                        approvalsReviewer = chat ? "user" : null, config = (Dictionary<string, object>?)null,
                    });
                var thread = await Response(output, 4);
                // The thread/start response reports the model. It reports an effort only as the thread's own value, which the turn's
                // request can override, so the effective effort for the turn is deliberately not taken from it.
                ReportedModel = Text(thread, "model");
                if (ReportedModel is { } reportedModel)
                    diagnostic?.Invoke("reported-model=" + reportedModel);
                if (diag)
                {
                    var sandbox = thread.GetProperty("sandbox");
                    var readOnly = Text(sandbox, "type") == "readOnly" && sandbox.TryGetProperty("networkAccess", out var net) && net.ValueKind == JsonValueKind.False;
                    if (Refuse(Text(thread, "model") != launch.Model ? "The thread reported another model."
                            : Text(thread.GetProperty("thread"), "modelProvider") != CodexRoute.OpenAiProvider ? "The thread's provider is not the built-in openai provider."
                            : !readOnly ? "The thread's effective sandbox is not read-only with network disabled."
                            : Text(thread, "approvalPolicy") != "on-request" ? "The thread's approval policy is not on-request." : null))
                        return;
                    diagnostic?.Invoke("thread: built-in openai provider, requested model, read-only sandbox with network disabled, on-request approvals");
                }
                // Billing route is not reported by the provider, so a real permit blocks here until a source is proven.
                var observed = new ProviderFacts(Text(thread.GetProperty("thread"), "modelProvider"), authType, null,
                    Text(thread.GetProperty("sandbox"), "type") switch
                    {
                        "workspaceWrite" => "workspace-write", "readOnly" => "read-only", "dangerFullAccess" => "danger-full-access", _ => null,
                    },
                    Text(thread, "approvalPolicy"));
                if (!diag && Refuse(Text(thread, "model") != launch.Model ? "The thread reported another model."
                        : launch.Permit.Accepts(observed) ? null
                        : launch.Permit.Accepts(observed with { Billing = launch.Permit.Required.Billing })
                            ? "The billing route is not verified; the ChatGPT route alone does not establish it."
                            : $"The thread's provider, sandbox or approval policy does not match (reported provider={observed.Provider ?? "none"}, " +
                              $"sandbox={Text(thread.GetProperty("sandbox"), "type") ?? "none"}, approval={(thread.TryGetProperty("approvalPolicy", out var policy) ? policy.ValueKind == JsonValueKind.String ? policy.GetString() : policy.ValueKind.ToString() : "none")})."))
                    return;
                // Approvals must reach the operator, never Codex's automatic reviewer.
                if (chat && Refuse(Text(thread, "approvalsReviewer") == "user" ? null : "The thread routes approvals to an automatic reviewer, not to you."))
                    return;
                var threadId = thread.GetProperty("thread").GetProperty("id").GetString()!;
                if (chat && launch.ResumeThreadId is { } expectedThread && threadId != expectedThread)
                {
                    Refuse("Codex resumed a different thread than the one requested.");
                    return;
                }
                ThreadId = threadId;
                TurnStartSent = diag;
                var turnStart = new Dictionary<string, object?>
                {
                    ["threadId"] = threadId, ["input"] = new[] { new { type = "text", text = run.Input } },
                    ["model"] = launch.Model, ["effort"] = launch.Effort, ["cwd"] = run.WorktreePath,
                    ["serviceTier"] = launch.ServiceTier, // null inherits the thread's tier, which is standard speed
                    ["approvalPolicy"] = "on-request",
                    // The turn's policy replaces the thread's, so a read-only thread (Read only, Plan) stays read-only here too.
                    ["sandboxPolicy"] = diag || launch.Permit.Required.Sandbox == "read-only"
                        ? new { type = "readOnly", networkAccess = false }
                        : new { type = "workspaceWrite", writableRoots = new[] { run.WorktreePath }, networkAccess = false },
                };
                if (launch.Plan && !diag)
                    // null instructions = Codex's built-in plan-mode instructions.
                    turnStart["collaborationMode"] = new { mode = "plan", settings = new { model = launch.Model, reasoning_effort = launch.Effort, developer_instructions = (string?)null } };
                await Request(5, "turn/start", turnStart);
                var earlyFrames = new Queue<JsonElement>();
                var turn = await Response(output, 5, earlyFrames);
                var turnId = turn.GetProperty("turn").GetProperty("id").GetString()!;
                string? lastMessageItem = null;
                lock (_turnGate)
                    _turn = (threadId, turnId);

                var failure = RunOutcome.ProviderFailure;
                while (true)
                {
                    var frame = earlyFrames.Count == 0 ? await Read(output) : earlyFrames.Dequeue();
                    var method = Text(frame, "method");
                    if (method is null)
                        continue;
                    var parameters = frame.GetProperty("params");
                    if (frame.TryGetProperty("id", out var requestId))
                    {
                        if (diag)
                            await ToolObserved(method, threadId, turnId);
                        if (method is "item/commandExecution/requestApproval" or "item/fileChange/requestApproval")
                        {
                            var accepted = !diag && Text(parameters, "threadId") == threadId && Text(parameters, "turnId") == turnId
                                && (!parameters.TryGetProperty("networkApprovalContext", out var network) || network.ValueKind == JsonValueKind.Null)
                                && (!parameters.TryGetProperty("availableDecisions", out var decisions) ||
                                    decisions.ValueKind == JsonValueKind.Null ||
                                    decisions.EnumerateArray().Any(decision => decision.ValueKind == JsonValueKind.String && decision.GetString() == "accept"))
                                && await approve(method, parameters);
                            await Send(new { id = requestId, result = new { decision = accepted ? "accept" : "decline" } });
                        }
                        else if (method == "item/tool/requestUserInput" && !diag && AskUser is { } ask &&
                                 Text(parameters, "threadId") == threadId && Text(parameters, "turnId") == turnId &&
                                 await ask(parameters.Clone()) is { } answers)
                            await Send(new { id = requestId, result = new { answers = answers.ToDictionary(pair => pair.Key, pair => new { answers = pair.Value }) } });
                        else
                            await Send(new { id = requestId, error = new { code = -32601, message = "Unsupported server request" } });
                        continue;
                    }
                    if (Text(parameters, "threadId") != threadId)
                        continue;
                    if (diag && method is "item/started" or "item/completed" && parameters.TryGetProperty("item", out var item) &&
                        Text(item, "type") is { } itemKind)
                    {
                        diagnostic?.Invoke("item:" + itemKind);
                        if (!TextOnlyItems.Contains(itemKind))
                            await ToolObserved(itemKind, threadId, turnId);
                    }
                    if (Activity is { } activity && method is "item/started" or "item/completed" && Text(parameters, "turnId") == turnId &&
                        parameters.TryGetProperty("item", out var step) && Describe(step, method == "item/started") is { } described)
                        activity(described.Kind, described.Text);
                    if (ReviewChange is { } review && launch.Permit.Chat && method == "item/completed" && Text(parameters, "turnId") == turnId &&
                        parameters.TryGetProperty("item", out var changed) && Text(changed, "type") == "fileChange" && Text(changed, "status") == "completed" &&
                        !await review(changed.Clone()))
                        await InterruptAsync();
                    if (method == "item/agentMessage/delta" && Text(parameters, "turnId") == turnId)
                    {
                        // Codex sends one turn's reply as several message items; keep them apart as paragraphs.
                        var itemId = Text(parameters, "itemId");
                        if (lastMessageItem is not null && itemId != lastMessageItem)
                            messageDelta("\n\n");
                        lastMessageItem = itemId;
                        messageDelta(parameters.GetProperty("delta").GetString()!);
                    }
                    // Async questions arrive as a finished agent message with no deltas; show it, and steer the answer into this turn.
                    if (method == "item/completed" && Text(parameters, "turnId") == turnId && parameters.TryGetProperty("item", out var asked) &&
                        Text(asked, "type") == "agentMessage" && asked.TryGetProperty("questions", out var questions) &&
                        questions.ValueKind == JsonValueKind.Array && questions.GetArrayLength() > 0)
                    {
                        if (lastMessageItem is not null)
                            messageDelta("\n\n");
                        lastMessageItem = Text(asked, "id");
                        messageDelta(Text(asked, "text") ?? "");
                        if (AnswerLater is { } answerLater && !diag)
                        {
                            var pending = questions.Clone();
                            var (askedThread, askedTurn) = (threadId, turnId);
                            _ = Task.Run(async () =>
                            {
                                if (await answerLater(pending) is not { Length: > 0 } reply)
                                    return;
                                bool active;
                                lock (_turnGate)
                                    active = _turn == (askedThread, askedTurn);
                                try
                                {
                                    if (active)
                                    {
                                        await Request(8, "turn/steer", new { threadId = askedThread, expectedTurnId = askedTurn, input = new[] { new { type = "text", text = reply } } });
                                        return;
                                    }
                                }
                                catch (Exception error) when (error is IOException or ObjectDisposedException) { }
                                Unsteered?.Invoke(reply); // the turn ended first: never drop the answer
                            });
                        }
                    }
                    // Plan mode's proposed plan is its own item, not a message; the completed item's text is authoritative.
                    if (method == "item/completed" && Text(parameters, "turnId") == turnId && parameters.TryGetProperty("item", out var planItem) &&
                        Text(planItem, "type") == "plan" && Text(planItem, "text") is { Length: > 0 } planText)
                    {
                        if (lastMessageItem is not null)
                            messageDelta("\n\n");
                        lastMessageItem = Text(planItem, "id");
                        messageDelta(planText);
                        PlanReady?.Invoke(planText);
                    }
                    if (method == "thread/tokenUsage/updated" && Text(parameters, "turnId") == turnId && parameters.TryGetProperty("tokenUsage", out var tokens))
                        TokensUsed = CodexRoute.DescribeTokens(tokens) ?? TokensUsed;
                    if (method == "account/rateLimits/updated")
                    {
                        PlanLimits = CodexRoute.DescribeLimits(parameters) ?? PlanLimits;
                        if (CodexRoute.Windows(parameters) is { Count: > 0 } windows)
                            Limits = windows;
                    }
                    if (method == "error" && Text(parameters, "turnId") == turnId)
                        failure = Classify(parameters.GetProperty("error"), parameters.TryGetProperty("willRetry", out var retry) && retry.ValueKind == JsonValueKind.True);
                    if (method != "turn/completed" || Text(parameters.GetProperty("turn"), "id") != turnId)
                        continue;
                    var finished = parameters.GetProperty("turn");
                    if (finished.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                    {
                        var classified = Classify(error, false);
                        if (classified != RunOutcome.ProviderFailure)
                            failure = classified;
                    }
                    outcome = Text(finished, "status") switch
                    {
                        "completed" => RunOutcome.Completed,
                        "interrupted" => RunOutcome.Interrupted,
                        "failed" => failure,
                        _ => RunOutcome.ProviderFailure,
                    };
                    return;
                }
            }
            catch (IOException)
            {
                outcome = RunOutcome.TransientFailure;
            }
            catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                outcome = RunOutcome.ProviderFailure;
            }
            finally
            {
                lock (_turnGate)
                    _turn = null;
                // End stdio independently of the Job Object's writer-exit check.
                await _send.WaitAsync();
                try { try { _input.Dispose(); } catch (IOException) { } }
                finally { _input = null; _send.Release(); }
                pipes.Dispose();
                turnEnded(run.Id, outcome);
                // A sandbox helper Codex started for a file write can inherit stderr and keep it open after Codex is done; never wait on it
                // past a moment. Leftover processes are ended by the Job Object check that follows every turn.
                try { await drain.WaitAsync(DrainTimeout); }
                catch (Exception error) when (error is IOException or ObjectDisposedException or TimeoutException) { }
            }
        }
    }

    /// <summary>Supported session controls that remove optional integrations. They do not prove that every tool is gone.</summary>
    private static readonly Dictionary<string, object> TextOnlyOverrides = new()
    {
        ["web_search"] = "disabled",
        ["features.shell_tool"] = false, ["features.view_image"] = false, ["features.apply_patch_freeform"] = false,
        ["features.hooks"] = false, ["features.apps"] = false, ["features.plugins"] = false, ["features.image_generation"] = false,
        ["features.multi_agent"] = false, ["features.tool_search"] = false, ["features.tool_suggest"] = false,
        ["features.js_repl"] = false, ["features.memories"] = false, ["features.goals"] = false,
    };

    private async Task ToolObserved(string what, string threadId, string turnId)
    {
        var first = !ToolInvocationObserved;
        ToolInvocationObserved = true;
        diagnostic?.Invoke("TOOL OBSERVED: " + what);
        if (first)
            await Send(new { id = 6, method = "turn/interrupt", @params = new { threadId, turnId } });
    }

    private bool Refuse(string? reason)
    {
        Refusal = reason;
        return reason is not null;
    }

    private static RunOutcome Classify(JsonElement error, bool willRetry)
    {
        if (!error.TryGetProperty("codexErrorInfo", out var info))
            return RunOutcome.ProviderFailure;
        if (!willRetry && info.ValueKind == JsonValueKind.String && info.GetString() == "usageLimitExceeded")
            return RunOutcome.ConfirmedQuota;
        if (willRetry || (info.ValueKind == JsonValueKind.Object && info.TryGetProperty("httpConnectionFailed", out var connection)
            && connection.TryGetProperty("httpStatusCode", out var status) && status.TryGetInt32(out var code) && (code == 429 || code >= 500)))
            return RunOutcome.TransientFailure;
        return RunOutcome.ProviderFailure;
    }

    private Task Request(int id, string method, object parameters) => Send(new { id, method, @params = parameters });

    private async Task Send(object frame)
    {
        await _send.WaitAsync();
        try { await (_input ?? throw new IOException("App Server stdio closed.")).WriteLineAsync(JsonSerializer.Serialize(frame)); }
        finally { _send.Release(); }
    }

    private static async Task<JsonElement> Response(StreamReader output, int id, Queue<JsonElement>? earlyFrames = null)
    {
        while (true)
        {
            var frame = await Read(output);
            if (frame.TryGetProperty("id", out var observed) && observed.ValueKind == JsonValueKind.Number &&
                observed.GetInt32() == id && !frame.TryGetProperty("method", out _))
                return frame.TryGetProperty("result", out var result) ? result : throw new InvalidOperationException("App Server rejected the request.");
            if (earlyFrames is not null && frame.TryGetProperty("method", out _))
            {
                if (earlyFrames.Count == 128)
                    throw new InvalidOperationException("Too many frames arrived before the turn response.");
                earlyFrames.Enqueue(frame);
            }
            else if (frame.TryGetProperty("id", out _) && frame.TryGetProperty("method", out _))
                throw new InvalidOperationException("Server request arrived before the active turn was established.");
        }
    }

    private static async Task<JsonElement> Read(StreamReader output)
    {
        using var document = JsonDocument.Parse(await output.ReadLineAsync() ?? throw new EndOfStreamException());
        return document.RootElement.Clone();
    }

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
