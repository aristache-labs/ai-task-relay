using System.Text;
using System.Text.Json;
using AiTaskRelay.Core;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.ClaudeCode;

public sealed record ClaudeCodeLaunch(string Executable, IReadOnlyList<string> Arguments, string Model, string Effort, LaunchPermit Permit);

public sealed class ClaudeCodeAdapter(
    WindowsWriterLease lease, ClaudeCodeLaunch launch,
    Func<string, JsonElement, Task<bool>> approve,
    Action<string> messageDelta,
    Action<Guid, RunOutcome> turnEnded,
    Action<string>? approvalCancelled = null,
    Action<string>? frameObserved = null) : IAgentAdapter
{
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<bool, UsageWindow> _limits = new();

    /// <summary>The plan windows the last rate_limit_events reported: 5-hour and weekly, newest of each.</summary>
    public IReadOnlyList<UsageWindow> Limits => [.. _limits.Values];

    /// <summary>True for the weekly windows, false for the 5-hour one, null for anything else (overage, unknown).</summary>
    private static bool? PlanWindow(string? type) => type switch
    {
        "five_hour" => false,
        "seven_day" or "seven_day_opus" or "seven_day_sonnet" => true,
        _ => null,
    };

    /// <summary>
    /// Every plan window in one rate_limit_info. Claude Code sends both in unifiedWindows on each turn
    /// ({"five_hour":{"utilization":0.19,...},"seven_day":{...}}); older builds only send the top-level window.
    /// </summary>
    internal static IEnumerable<UsageWindow> Windows(JsonElement info)
    {
        var found = new List<UsageWindow>();
        if (info.TryGetProperty("unifiedWindows", out var unified) && unified.ValueKind == JsonValueKind.Object)
            foreach (var entry in unified.EnumerateObject())
                if (entry.Value.ValueKind == JsonValueKind.Object && Window(entry.Value, entry.Name) is { } window)
                    found.Add(window);
        if (Window(info) is { } top && !found.Any(window => window.Weekly == top.Weekly))
            found.Add(top);
        // On paid extra usage (overage) a plan window is used up, so the fullest one counts as 100% and auto-switch moves off Claude.
        if (info.TryGetProperty("isUsingOverage", out var overage) && overage.ValueKind == JsonValueKind.True)
        {
            var spent = found.MaxBy(window => window.UsedPercent);
            found.Remove(spent!);
            found.Add(new(spent?.Weekly ?? false, 100, spent?.ResetsAt ?? Reset(info)));
        }
        // Several weekly windows (all models, Opus, Sonnet): the fullest one decides.
        return found.GroupBy(window => window.Weekly).Select(group => group.MaxBy(window => window.UsedPercent)!);
    }

    /// <summary>
    /// The plan windows in a get_usage control response's rate_limits, read before Claude's first turn (Claude Code 2.1.345). Unlike
    /// rate_limit_event, utilization here is already a percent and resets_at is an ISO time. Several weekly windows: the fullest decides.
    /// </summary>
    public static IReadOnlyList<UsageWindow> StartupWindows(JsonElement rateLimits)
    {
        if (rateLimits.ValueKind != JsonValueKind.Object)
            return [];
        var found = new List<UsageWindow>();
        foreach (var entry in rateLimits.EnumerateObject())
        {
            if (PlanWindow(entry.Name) is not { } weekly || entry.Value.ValueKind != JsonValueKind.Object)
                continue;
            var value = entry.Value;
            var used = value.TryGetProperty("utilization_precise", out var precise) && precise.ValueKind == JsonValueKind.Number ? precise
                : value.TryGetProperty("utilization", out var plain) && plain.ValueKind == JsonValueKind.Number ? plain : default;
            if (used.ValueKind != JsonValueKind.Number)
                continue;
            DateTimeOffset? reset = Text(value, "resets_at") is { } at && DateTimeOffset.TryParse(at, out var parsed) ? parsed : null;
            found.Add(new(weekly, used.GetDouble(), reset));
        }
        return [.. found.GroupBy(window => window.Weekly).Select(group => group.MaxBy(window => window.UsedPercent)!)];
    }

    private static DateTimeOffset? Reset(JsonElement info) =>
        info.TryGetProperty("resetsAt", out var at) && at.ValueKind == JsonValueKind.Number ? DateTimeOffset.FromUnixTimeSeconds(at.GetInt64()) : null;

    /// <summary>A rejection is 100% used. Otherwise only a reported utilization counts (a fraction, or a percent above 1); none means unknown.</summary>
    internal static UsageWindow? Window(JsonElement info, string? type = null)
    {
        if (PlanWindow(type ?? Text(info, "rateLimitType")) is not { } weekly)
            return null;
        var reset = Reset(info);
        if (Text(info, "status") == "rejected")
            return new(weekly, 100, reset);
        if (!info.TryGetProperty("utilization", out var used) || used.ValueKind != JsonValueKind.Number)
            return null;
        var value = used.GetDouble();
        return new(weekly, value <= 1 ? value * 100 : value, reset);
    }

    /// <summary>Live chat only: what Claude is doing ("status") and each finished step ("thinking" or "tool"), for the transcript.</summary>
    /// <summary>
    /// Live chat only: the input sent back with an approved tool call. AskUserQuestion gets the operator's answers this way; other tools
    /// keep their input unchanged.
    /// </summary>
    public Func<string, JsonElement, JsonElement>? AllowedInput { get; init; }

    /// <summary>Live chat only: a --permission-mode value the session switches to when this approved tool call goes through.</summary>
    public Func<string, string?>? ModeAfter { get; init; }

    public Action<string, string>? Activity { get; init; }

    internal static string Step(JsonElement block)
    {
        var name = Text(block, "name") ?? "a tool";
        if (!block.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Object)
            return name;
        var target = Text(input, "command") ?? Text(input, "file_path") ?? Text(input, "pattern") ?? Text(input, "path") ?? Text(input, "url") ?? Text(input, "description");
        return target is null ? name : $"{name} `{(target.Length > 160 ? target[..160] + "…" : target)}`";
    }
    // Test seam: lets a test hold the transport writer to stage the decision-versus-cancellation race.
    internal SemaphoreSlim WriterGate => _send;
    private StreamWriter? _input;
    private volatile bool _active;
    private int _interruptSent;
    public AgentKind Kind => AgentKind.Claude;
    public Task? Completion { get; private set; }
    public string? Executable => launch.Permit.Executable;
    /// <summary>The session id from this run's own init frame; a later chat turn resumes exactly this session.</summary>
    public string? SessionId { get; private set; }

    public AgentStart Start(AgentRun run)
    {
        if (Completion is not null)
            throw new InvalidOperationException("Use one Claude Code adapter per run.");
        // The prompt is sent before the init event, so a real session's facts cannot be verified first: block until proven live.
        // Only the offline harness or the opt-in diagnostic permit can start; the diagnostic is bound to its exact sanitized environment.
        var permit = launch.Permit;
        var environment = permit.Diagnostic || permit.Chat ? permit.Environment : null;
        if (!(permit.Fixture || permit.Diagnostic || permit.Chat) || ClaudeLaunchArguments.HasForbidden(launch.Arguments) ||
            !permit.TryConsume(AgentKind.Claude, launch.Executable, launch.Arguments, environment, launch.Model, launch.Effort))
            return AgentStart.Blocked;
        if (!File.Exists(launch.Executable))
            return AgentStart.MissingCli;
        var pipes = lease.LaunchStdio(run.Id, launch.Executable, launch.Arguments, run.WorktreePath, environment);
        Completion = Task.Run(() => RunAsync(run, pipes));
        return AgentStart.Started;
    }

    public async Task<bool> InterruptAsync()
    {
        if (!_active || Interlocked.Exchange(ref _interruptSent, 1) != 0)
            return false;
        await Send(new { type = "control_request", request_id = "interrupt", request = new { subtype = "interrupt" } });
        return true;
    }

    private async Task RunAsync(AgentRun run, WriterStdio pipes)
    {
        using (pipes)
        using (var output = new StreamReader(pipes.Output))
        {
            _input = new StreamWriter(pipes.Input, new UTF8Encoding(false)) { AutoFlush = true };
            var drain = pipes.Error.CopyToAsync(Stream.Null);
            var outcome = RunOutcome.TransientFailure;
            var failure = RunOutcome.ProviderFailure;
            var confirmedQuota = false;
            var interrupted = false;
            var approvalReplySent = false;
            var initialized = false;
            string? session = null;
            bool textStreamed = false, textBlockPending = false;
            (string? Id, JsonElement Input, Task<bool> Decision, string Tool)? pending = null;
            var toolUses = new Dictionary<string, JsonElement>();
            try
            {
                await Send(new { type = "control_request", request_id = "initialize", request = new { subtype = "initialize" } });
                var nextLine = output.ReadLineAsync();
                while (true)
                {
                    if (pending is { } approval)
                    {
                        await Task.WhenAny(nextLine, approval.Decision);
                        // Process any available transport frame before accepting an operator reply.
                        if (!nextLine.IsCompleted)
                        {
                            var accepted = await approval.Decision;
                            var allowed = accepted && AllowedInput is { } answer ? answer(approval.Tool, approval.Input) : approval.Input;
                            if (await SendApproval(approval.Id, allowed, accepted, nextLine, accepted ? ModeAfter?.Invoke(approval.Tool) : null))
                            {
                                approvalReplySent = true;
                                pending = null;
                                continue;
                            }
                        }
                    }
                    if (await nextLine is not { } line)
                    {
                        if (pending is not null || approvalReplySent)
                            outcome = RunOutcome.Interrupted;
                        break;
                    }
                    using var document = JsonDocument.Parse(line);
                    var frame = document.RootElement;
                    var type = Text(frame, "type");
                    frameObserved?.Invoke(type + (Text(frame, "subtype") is { } kind ? "/" + kind : ""));
                    if (type == "control_response")
                    {
                        var response = frame.GetProperty("response");
                        if (Text(response, "request_id") == "initialize" && !initialized)
                        {
                            if (Text(response, "subtype") != "success")
                            {
                                outcome = RunOutcome.ProviderFailure;
                                break;
                            }
                            initialized = true;
                            await Send(new
                            {
                                type = "user", session_id = "", parent_tool_use_id = (string?)null,
                                message = new { role = "user", content = new[] { new { type = "text", text = run.Input } } },
                            });
                        }
                        if (Text(response, "request_id") == "interrupt" && Volatile.Read(ref _interruptSent) != 0)
                            interrupted = Text(response, "subtype") == "success";
                    }
                    else if (type == "system" && Text(frame, "subtype") == "init")
                    {
                        if (!initialized || session is not null || (!launch.Permit.Diagnostic && Text(frame, "model") != launch.Model) ||
                            Text(frame, "session_id") is not { Length: > 0 } id)
                        {
                            outcome = RunOutcome.ProviderFailure;
                            break;
                        }
                        session = id;
                        SessionId = id;
                        frameObserved?.Invoke("session-model=" + Text(frame, "model"));
                        _active = true;
                    }
                    else if (type == "control_request")
                    {
                        var request = frame.GetProperty("request");
                        var id = frame.GetProperty("request_id").GetString();
                        if (Text(request, "subtype") != "can_use_tool")
                            await Send(new { type = "control_response", response = new { subtype = "error", request_id = id, error = "Unsupported control request" } });
                        else
                        {
                            var input = request.GetProperty("input").Clone();
                            if (session is not null && pending is null && Volatile.Read(ref _interruptSent) == 0)
                            {
                                var tool = request.GetProperty("tool_name").GetString()!;
                                pending = (id, input, approve(tool, input), tool);
                            }
                            else
                                await SendApproval(id, input, accepted: false);
                        }
                    }
                    else if (type == "control_cancel_request")
                    {
                        // Only the request still awaiting the operator is cancelled. A stale or unrelated id changes
                        // nothing, and no allow or deny is ever sent for the cancelled request. The turn and writer
                        // lease are not affected; the stream keeps running and a fresh request can be approved.
                        if (pending is { Id: { } cancelled } && Text(frame, "request_id") == cancelled)
                        {
                            pending = null;
                            approvalCancelled?.Invoke(cancelled);
                        }
                    }
                    else if (session is not null && Text(frame, "session_id") == session)
                    {
                        if (type == "stream_event")
                        {
                            var streamEvent = frame.GetProperty("event");
                            // Claude sends one turn's reply as several text blocks (around tool calls); keep them apart as paragraphs.
                            if (Text(streamEvent, "type") == "content_block_start" && streamEvent.TryGetProperty("content_block", out var started) &&
                                Text(started, "type") == "text" && textStreamed)
                                textBlockPending = true;
                            if (Text(streamEvent, "type") == "content_block_start" && streamEvent.TryGetProperty("content_block", out var opened))
                                switch (Text(opened, "type"))
                                {
                                    case "thinking": Activity?.Invoke("status", "Thinking"); break;
                                    case "tool_use": Activity?.Invoke("status", $"Using {Text(opened, "name") ?? "a tool"}"); break;
                                    case "text": Activity?.Invoke("status", "Writing"); break;
                                }
                            if (Text(streamEvent, "type") == "content_block_delta" &&
                                Text(streamEvent.GetProperty("delta"), "type") == "text_delta")
                            {
                                if (textBlockPending)
                                    messageDelta("\n\n");
                                textBlockPending = false;
                                textStreamed = true;
                                messageDelta(streamEvent.GetProperty("delta").GetProperty("text").GetString()!);
                            }
                        }
                        // Diagnostic observation only: report any tool-use block so a smoke test can fail on it.
                        if (type == "assistant" && frame.TryGetProperty("message", out var assistant) &&
                            assistant.TryGetProperty("content", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
                            foreach (var block in blocks.EnumerateArray())
                            {
                                if (Text(block, "type") is { } blockType && blockType.EndsWith("tool_use", StringComparison.Ordinal))
                                {
                                    frameObserved?.Invoke("tool_use");
                                    // Shown once its result arrives, so the step can expand to what it read, ran or changed.
                                    if (Text(block, "id") is { } useId)
                                        toolUses[useId] = block.Clone();
                                    else
                                        Activity?.Invoke("tool", Step(block));
                                }
                                if (Text(block, "type") == "thinking" && Text(block, "thinking") is { Length: > 0 } thought)
                                    Activity?.Invoke("thinking", thought.Trim());
                            }
                        if (type == "user" && frame.TryGetProperty("message", out var user) &&
                            user.TryGetProperty("content", out var results) && results.ValueKind == JsonValueKind.Array)
                            foreach (var block in results.EnumerateArray())
                                if (Text(block, "type") == "tool_result" && Text(block, "tool_use_id") is { } resultId && toolUses.Remove(resultId, out var use))
                                    Activity?.Invoke("tool", ClaudeToolStep.Describe(use, block,
                                        frame.TryGetProperty("tool_use_result", out var structured) ? structured : null));
                        if (type == "rate_limit_event")
                        {
                            var limit = frame.GetProperty("rate_limit_info");
                            // A rejection on the plan's 5-hour or weekly window, or on paid extra usage (overage), is a used-up limit, like credits_required.
                            confirmedQuota = Text(limit, "status") == "rejected" &&
                                (Text(limit, "errorCode") == "credits_required" || Text(limit, "rateLimitType") == "overage" || PlanWindow(Text(limit, "rateLimitType")) is not null);
                            foreach (var window in Windows(limit))
                                _limits[window.Weekly] = window;
                            if (Text(limit, "status") == "rejected")
                                failure = RunOutcome.TransientFailure;
                        }
                        if (type == "system" && Text(frame, "subtype") == "api_retry" &&
                            Text(frame, "error") is "rate_limit" or "overloaded" or "server_error")
                            failure = RunOutcome.TransientFailure;
                        if (type == "result")
                        {
                            if (frame.TryGetProperty("usage", out var used) && used.ValueKind == JsonValueKind.Object)
                                frameObserved?.Invoke("usage=" + ClaudeUsage(used));
                            outcome = Text(frame, "subtype") == "success" && frame.GetProperty("is_error").ValueKind == JsonValueKind.False
                                ? RunOutcome.Completed : confirmedQuota ? RunOutcome.ConfirmedQuota
                                : interrupted ? RunOutcome.Interrupted : failure;
                            break;
                        }
                    }
                    nextLine = output.ReadLineAsync();
                }
            }
            catch (IOException)
            {
                outcome = pending is not null || approvalReplySent
                    ? RunOutcome.Interrupted : RunOutcome.TransientFailure;
            }
            catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                outcome = RunOutcome.ProviderFailure;
            }
            finally
            {
                // A call the turn ended before answering (interrupt, failure) still shows, with its input only.
                foreach (var unanswered in toolUses.Values)
                    Activity?.Invoke("tool", ClaudeToolStep.Describe(unanswered, null, null));
                _active = false;
                await _send.WaitAsync();
                try
                {
                    try { _input.Dispose(); } catch (IOException) { }
                    _input = null;
                }
                finally { _send.Release(); }
                pipes.Dispose();
                turnEnded(run.Id, outcome);
                // A child process can inherit stderr and keep it open; the Job Object check after the turn ends any leftover.
                try { await drain.WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (Exception error) when (error is IOException or ObjectDisposedException or TimeoutException) { }
            }
        }
    }

    private Task<bool> SendApproval(string? id, JsonElement input, bool accepted, Task? pendingRead = null, string? mode = null) =>
        WriteUnlessReadReady(_send, pendingRead, () =>
        {
            object decision = accepted && Volatile.Read(ref _interruptSent) == 0
                ? mode is null
                    ? new { behavior = "allow", updatedInput = input }
                    : new { behavior = "allow", updatedInput = input, updatedPermissions = new[] { new { type = "setMode", mode, destination = "session" } } }
                : new { behavior = "deny", message = "Denied by Relay operator." };
            return WriteFrame(new { type = "control_response", response = new { subtype = "success", request_id = id, response = decision } });
        });

    private async Task Send(object frame)
    {
        await WriteUnlessReadReady(_send, null, () => WriteFrame(frame));
    }

    private Task WriteFrame(object frame) =>
        (_input ?? throw new IOException("Claude Code stdio closed.")).WriteLineAsync(JsonSerializer.Serialize(frame));

    internal static async Task<bool> WriteUnlessReadReady(SemaphoreSlim send, Task? pendingRead, Func<Task> write)
    {
        await send.WaitAsync();
        try
        {
            // A read can complete while the approval reply waits for the writer.
            if (pendingRead?.IsCompleted == true)
                return false;
            await write();
            return true;
        }
        finally { send.Release(); }
    }

    /// <summary>Tokens of one Claude turn from its result frame, e.g. "12,340 input (11,900 cached), 512 output tokens this turn".</summary>
    internal static string ClaudeUsage(JsonElement usage)
    {
        long Count(string key) => usage.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt64() : 0;
        var cached = Count("cache_read_input_tokens") + Count("cache_creation_input_tokens");
        return $"{Count("input_tokens") + cached:N0} input ({cached:N0} cached), {Count("output_tokens"):N0} output tokens this turn";
    }

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
