using System.Collections.Concurrent;
using System.Text.Json;
using AiTaskRelay.ClaudeCode;
using AiTaskRelay.Codex;
using AiTaskRelay.Core;
using AiTaskRelay.Harness;

namespace AiTaskRelay.Desktop;

/// <summary>
/// Live chat on this machine's own Codex and Claude Code installs. Reading status and models runs probes only; a provider turn starts
/// only from <see cref="CreateAgent"/>, after the operator sent a message or confirmed a handoff, and only with a chat permit.
/// </summary>
internal sealed class RealLiveChatBackend(AgentProbe probe) : ILiveChatBackend
{
    private const int DetailLimit = 600;
    private readonly ConcurrentDictionary<AgentKind, AgentStatus> _status = new();
    private readonly ConcurrentDictionary<AgentKind, string> _selected = new();
    private readonly ConcurrentDictionary<AgentKind, Task<AgentStatus>> _refreshing = new();
    private CodexRoute? _codexRoute;

    internal RealLiveChatBackend() : this(AgentProbe.Default()) { }

    /// <summary>Remembers the operator's executable choices in <paramref name="choicesPath"/>, and starts with the saved ones that still exist.</summary>
    internal RealLiveChatBackend(string choicesPath) : this(AgentProbe.Default())
    {
        _choicesPath = choicesPath;
        try
        {
            foreach (var (kind, path) in JsonSerializer.Deserialize<Dictionary<AgentKind, string>>(File.ReadAllText(choicesPath)) ?? [])
                if (File.Exists(path))
                    _selected[kind] = path;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { } // none saved yet
    }

    private readonly string? _choicesPath;

    internal string? Chosen(AgentKind kind) => _selected.TryGetValue(kind, out var path) ? path : null;

    internal AgentProbe Probe => probe;
    public TimeSpan SettleTimeout => TimeSpan.FromSeconds(15);
    public AgentStatus? Status(AgentKind kind) => _status.TryGetValue(kind, out var status) ? status : null;

    /// <summary>Choosing another executable forgets that provider's status and models; the next refresh reads them again.</summary>
    internal void SelectExecutable(AgentKind kind, string executable)
    {
        _selected[kind] = executable;
        _status.TryRemove(kind, out _);
        if (_choicesPath is null)
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_choicesPath)!);
            File.WriteAllText(_choicesPath, JsonSerializer.Serialize(_selected.ToDictionary()));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } // the choice still holds for this launch
    }

    /// <summary>Reads status and models again. Concurrent refreshes of one provider share one probe.</summary>
    internal Task<AgentStatus> RefreshAsync(AgentKind kind) =>
        _refreshing.GetOrAdd(kind, key => Task.Run(async () =>
        {
            try
            {
                var status = await probe.StatusAsync(kind, _selected.TryGetValue(kind, out var chosen) ? chosen : null);
                if (kind == AgentKind.Codex && status.Executable is { } executable)
                    _codexRoute = (await probe.CodexChatRouteAsync(executable)).Route;
                _status[kind] = status;
                return status;
            }
            finally { _refreshing.TryRemove(kind, out _); }
        }));

    public async Task<IReadOnlyList<ModelOption>> ModelsAsync(AgentKind kind)
    {
        var status = await RefreshAsync(kind);
        return status.CanChat ? status.Models : throw new InvalidOperationException(status.Blocker ?? $"{kind} is not ready.");
    }

    public LiveChatAgent CreateAgent(AgentKind kind, RequestedSettings settings, string? resumeSession, LiveChatContext context)
    {
        var status = Status(kind) is { CanChat: true } ready ? ready
            : throw new InvalidOperationException(Status(kind)?.Blocker ?? $"{kind} is not ready. Open Settings → Agents and refresh.");
        return kind == AgentKind.Codex ? Codex(status, settings, resumeSession, context) : Claude(status, settings, resumeSession, context);
    }

    private LiveChatAgent Codex(AgentStatus status, RequestedSettings settings, string? resume, LiveChatContext context)
    {
        var route = _codexRoute ?? throw new InvalidOperationException("The Codex profile route is not ready. Refresh Codex in Settings → Agents.");
        var arguments = RealLiveBackend.CodexArguments;
        var permit = LaunchGate.AuthorizeChat(AgentKind.Codex, status.Executable!, arguments, route.Environment, settings.Model, settings.Effort, status.Models, signedIn: true, settings.Mode);
        if (permit.Permit is not { } granted)
            throw new InvalidOperationException(permit.Reason);
        CodexAdapter? adapter = null;
        adapter = new CodexAdapter(context.Lease, new CodexLaunch(status.Executable!, arguments, settings.Model, settings.Effort, granted, route, resume,
            settings.Fast ? status.Models.FirstOrDefault(model => model.Id == settings.Model)?.FastTier : null, settings.Plan || settings.Mode == PermissionMode.Plan),
            (method, parameters) => context.Approve(new ChatApproval(AgentKind.Codex,
                method.Contains("commandExecution", StringComparison.Ordinal) ? "Run a command" : "Change files", CodexDetail(parameters))),
            context.Delta,
            (run, outcome) =>
            {
                if (adapter?.Refusal is { } refusal)
                    context.Note($"Codex stopped before the turn: {refusal}");
                context.TurnEnded(run, outcome);
            })
        {
            Activity = context.Activity,
            AskUser = async parameters =>
            {
                var request = new ChatApproval(AgentKind.Codex, "Answer questions", "", Questions: ChatQuestions.FromCodex(parameters));
                return await context.Approve(request) ? request.Reply.Answers : null;
            },
            AnswerLater = async questions =>
            {
                var request = new ChatApproval(AgentKind.Codex, "Answer questions", "", Questions: ChatQuestions.FromCodexAsync(questions));
                // Its own channel: an open question never blocks or auto-declines a command or edit approval.
                return await (context.AskLater ?? context.Approve)(request) ? ChatQuestions.AsText(request.Questions!, request.Reply.Answers) : null;
            },
            Unsteered = context.Unsent,
            PlanReady = context.Plan,
            ReviewChange = settings.Mode == PermissionMode.Ask && context.Worktree is { } worktree
                ? new CodexEditReview(worktree, context.Approve).ReviewAsync
                : null,
        };
        return new(adapter, () => adapter.Completion, adapter.InterruptAsync, () => adapter.ThreadId, () => adapter.ReportedModel, () => adapter.Usage, () => adapter.Limits);
    }

    private static LiveChatAgent Claude(AgentStatus status, RequestedSettings settings, string? resume, LiveChatContext context)
    {
        var arguments = ClaudeLaunchArguments.BuildChat(settings.Model, settings.Effort, resume, settings.Mode,
            settings.Fast && status.Models.Any(model => model.Id == settings.Model && model.FastTier is not null));
        var environment = ClaudeSmoke.SanitizedEnvironment();
        var permit = LaunchGate.AuthorizeChat(AgentKind.Claude, status.Executable!, arguments, environment, settings.Model, settings.Effort, status.Models, signedIn: true, settings.Mode);
        if (permit.Permit is not { } granted)
            throw new InvalidOperationException(permit.Reason);
        string? reported = null, usage = null;
        ChatApproval? asked = null;
        var adapter = new ClaudeCodeAdapter(context.Lease, new ClaudeCodeLaunch(status.Executable!, arguments, settings.Model, settings.Effort, granted),
            (tool, input) => context.Approve(asked = tool switch
            {
                ChatQuestions.ClaudeAsk => new ChatApproval(AgentKind.Claude, "Answer questions", "", Questions: ChatQuestions.FromClaude(input)),
                ChatQuestions.ClaudeExitPlan when ChatQuestions.ClaudePlan(input) is { } plan => Planned(context, new ChatApproval(AgentKind.Claude, "Approve plan", "", Plan: plan)),
                _ => ClaudeApprovals.Describe(tool, input, context.Worktree?.Path) switch
                {
                    var (action, detail) => new ChatApproval(AgentKind.Claude, action, detail),
                },
            }),
            context.Delta, context.TurnEnded,
            _ => context.Note("Claude withdrew its permission request."),
            frame =>
            {
                if (frame.StartsWith("session-model=", StringComparison.Ordinal))
                    reported = frame["session-model=".Length..];
                if (frame.StartsWith("usage=", StringComparison.Ordinal))
                    usage = frame["usage=".Length..] + ".";
            }) {
                Activity = context.Activity,
                // Approving AskUserQuestion without answers would let Claude go on with none; the card requires one per question.
                AllowedInput = (tool, input) => tool == ChatQuestions.ClaudeAsk && asked is { Questions: not null } request
                    ? ChatQuestions.WithClaudeAnswers(input, request.Reply.Answers) : input,
                // An approved plan can switch this running session out of plan mode right away, as Claude's own app does.
                ModeAfter = tool => tool == ChatQuestions.ClaudeExitPlan && asked?.Reply.NextMode is { } next ? PermissionModes.ClaudeFlag(next) : null,
            };
        return new(adapter, () => adapter.Completion, adapter.InterruptAsync, () => adapter.SessionId, () => reported, () => usage, () => adapter.Limits);
    }

    private static string CodexDetail(JsonElement parameters) =>
        Clip(Text(parameters, "command") ?? Text(parameters, "reason") ?? "File changes in the worktree; see Changes & Checks.");

    private static string Clip(string value) => value.Length <= DetailLimit ? value : value[..(DetailLimit - 1)] + "…";

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static ChatApproval Planned(LiveChatContext context, ChatApproval approval)
    {
        context.Plan?.Invoke(approval.Plan!);
        return approval;
    }
}
