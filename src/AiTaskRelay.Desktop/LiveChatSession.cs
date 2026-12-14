using System.Text;
using AiTaskRelay.Core;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Desktop;

/// <summary>What the window shows for Live chat. Streaming is the active turn's text so far; Approval is the request awaiting the operator.</summary>
internal sealed record ChatSnapshot(int Version, AgentKind Active, bool Busy, string Streaming, ChatApproval? Approval, string Status,
    string Activity = "Working", DateTime ActivitySince = default, string? VerboseStreaming = null, string? PlanFile = null);

/// <summary>
/// Live chat with real providers in a linked worktree. One agent writes at a time: each turn runs in its own Windows Job Object, and the
/// next turn starts only after Windows confirms that job empty. Follow-ups with the same agent resume its provider session; moving to the
/// other agent always goes through a reviewed, confirmed handoff. Every edit or command the agent asks for waits for the operator.
/// </summary>
internal sealed partial class LiveChatSession : IRelaySession
{
    private readonly object _gate = new();
    private readonly ILiveChatBackend _backend;
    private readonly GitWorktree _worktree;
    private readonly WindowsWriterLease _lease;
    private readonly Dictionary<AgentKind, IReadOnlyList<ModelOption>> _catalogs = [];
    private readonly Dictionary<AgentKind, RequestedSettings> _selections = [];
    // In memory only: every new window starts each agent in its asking mode.
    private readonly Dictionary<AgentKind, PermissionMode> _modes = [];

    // Codex's plan mode is a switch beside its permissions (as in the Codex app); Claude's is one of its permission modes.
    private readonly HashSet<AgentKind> _planning = [];
    private string? _planFile;

    /// <summary>Where finished plans are written as markdown, one file per plan.</summary>
    internal static string PlansFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AiTaskRelay", "plans");

    internal bool Planning(AgentKind kind)
    {
        lock (_gate)
            return kind == AgentKind.Claude ? Mode(kind) == PermissionMode.Plan : _planning.Contains(kind);
    }

    /// <summary>Codex only: turns its plan mode on or off from the next turn, keeping the permission mode.</summary>
    internal void SetPlanning(AgentKind kind, bool on)
    {
        if (kind != AgentKind.Codex)
            throw new ArgumentException("Only Codex has a separate plan switch.", nameof(kind));
        lock (_gate)
        {
            if (on ? _planning.Add(kind) : _planning.Remove(kind))
                _version++;
        }
    }

    /// <summary>Writes a finished plan to its own .md file, named from its first heading, and shows it.</summary>
    internal void SavePlan(AgentKind kind, string text)
    {
        string path;
        try
        {
            Directory.CreateDirectory(PlansFolder);
            path = Path.Combine(PlansFolder, $"{DateTime.Now:yyyyMMdd-HHmmss}-{PlanSlug(text, kind)}.md");
            File.WriteAllText(path, text);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            AddMessage(new TaskMessage("Relay", $"The plan could not be saved as a file: {error.Message}"));
            return;
        }
        lock (_gate)
        {
            _planFile = path;
            _relay?.SetPlanFile(path);
            _version++;
        }
    }

    internal static string PlanSlug(string text, AgentKind kind)
    {
        var title = text.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0)?.TrimStart('#', ' ') ?? "";
        var slug = new string([.. title.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]);
        while (slug.Contains("--", StringComparison.Ordinal))
            slug = slug.Replace("--", "-", StringComparison.Ordinal);
        slug = slug.Trim('-');
        return slug.Length == 0 ? $"{kind.ToString().ToLowerInvariant()}-plan" : slug[..Math.Min(slug.Length, 60)].TrimEnd('-');
    }

    internal PermissionMode Mode(AgentKind kind)
    {
        lock (_gate)
            return _modes.TryGetValue(kind, out var mode) ? mode : PermissionMode.Ask;
    }

    /// <summary>Applies from the agent's next turn; a turn already running keeps the mode it started with.</summary>
    internal void SetMode(AgentKind kind, PermissionMode mode)
    {
        // A Codex chat saved while Plan was one of its permission modes: plan mode on, read only.
        if (kind == AgentKind.Codex && mode == PermissionMode.Plan)
        {
            SetPlanning(kind, true);
            mode = PermissionMode.ReadOnly;
        }
        if (!PermissionModes.For(kind).Contains(mode))
            throw new ArgumentException($"{kind} does not offer that mode.", nameof(mode));
        lock (_gate)
        {
            _modes[kind] = mode;
            _version++;
        }
    }
    private readonly Dictionary<AgentKind, AgentPreference> _preferences = [];
    private readonly Dictionary<AgentKind, string> _providerSessions = [];
    private readonly Dictionary<AgentKind, IReadOnlyList<UsageWindow>> _usage = [];
    private readonly Dictionary<(AgentKind, bool Weekly), List<double>> _turnCosts = [];
    private TaskCoordinator? _relay;
    private TaskRecord _empty = new("");
    private AgentKind _active;
    private LiveChatAgent? _current;
    private StringBuilder? _streaming;
    private int _publishedReplyLength;
    private string _activity = "Working";
    private DateTime _activitySince = DateTime.UtcNow;
    private int _toolSteps;
    private readonly List<string> _turnTools = [];
    private string? _turnBaseline;
    private bool _hasReasoningSummary;
    private (ChatApproval Request, TaskCompletionSource<bool> Decision)? _approval;
    // A question the agent asked without blocking (Codex request_user_input_async). It outlives the turn and never blocks an
    // approval: a blocking request is shown first, and this one comes back once that is decided.
    private (ChatApproval Request, TaskCompletionSource<bool> Decision)? _asked;
    // An answer that reached the adapter after its turn ended; sent as the next message once the turn is fully wound down.
    private string? _unsent;
    private string _status = "Nothing has been sent. Choose a model and effort, then send the first message.";
    private int _version;
    private bool _disposed;

    private ITaskStore _store;

    /// <summary>A saved chat in <paramref name="store"/> is reopened as it was: its agent, messages and provider sessions, so the next message continues it.</summary>
    internal LiveChatSession(ILiveChatBackend backend, GitWorktree worktree, AgentKind first, ITaskStore? store = null)
    {
        _backend = backend;
        _worktree = worktree;
        _active = first;
        _lease = new WindowsWriterLease(worktree.Path);
        _store = store ?? new MemoryTaskStore();
        if (_store.Load() is { Agent: { } agent } saved)
        {
            var cutOff = saved.Stage is TaskStage.Running or TaskStage.WaitingForApproval or TaskStage.Stopping;
            _relay = new TaskCoordinator(worktree, _lease, _store, saved);
            _active = agent;
            foreach (var (kind, session) in saved.ProviderSessions)
            {
                _providerSessions[kind] = session;
                _relay?.SetProviderSession(kind, session);
            }
            _status = $"Reopened the saved chat. The next message continues with {agent}.";
            if (cutOff)
            {
                // The provider's own session still holds the unfinished turn and could carry it on; start the agent afresh instead.
                _providerSessions.Remove(agent);
                _relay.ForgetProviderSession(agent);
                _relay.AppendMessage(new TaskMessage("Relay",
                    $"{agent}'s last turn was cut off when Relay closed. Its changes so far are kept in the folder, and that turn will not continue unless you ask again."));
                _status = $"Reopened after an interrupted turn. The next message starts {agent} afresh with the conversation as context.";
            }
        }
    }

    /// <summary>Forgets the conversation and starts the next one in <paramref name="store"/>. Refused while a turn runs. The worktree's files stay.</summary>
    internal bool StartOver(ITaskStore store)
    {
        lock (_gate)
        {
            if (_disposed || _current is not null || _lease.IsHeld)
                return false;
            (_store, _relay, _empty, _approval, _streaming) = (store, null, new TaskRecord(""), null, null);
            _providerSessions.Clear();
            _status = "Nothing has been sent. Choose a model and effort, then send the first message.";
            _version++;
            return true;
        }
    }

    /// <summary>Before the first message there is nothing to hand over, so the operator may pick either agent directly.</summary>
    internal bool TrySelectFirst(AgentKind kind)
    {
        lock (_gate)
        {
            if (_disposed || _relay is not null || _current is not null)
                return false;
            _active = kind;
            _version++;
            return true;
        }
    }

    public TaskRecord Record
    {
        get { lock (_gate) return _relay?.Task ?? _empty; }
    }

    public IReadOnlyList<string> Changes => _worktree.Snapshot().Changes;
    public bool WriterHeld => _lease.IsHeld;
    internal string WorktreePath => _worktree.Path;
    internal bool PlainFolder => _worktree.PrivateGitDirectory is not null;

    /// <summary>
    /// The checkout's branch, the tree the chat's first changing turn started from, and the diff from it to now with every
    /// line as context, for the Changes panel: only what changed during the chat, not what the checkout already differed by.
    /// shortcut: the start tree is an unreferenced Git object, so `git gc` may prune it after two weeks; then the panel is empty.
    /// </summary>
    internal (string Branch, string? Start, string Patch) ChatPatch()
    {
        var branch = _worktree.Run("rev-parse", "--abbrev-ref", "HEAD").Trim();
        var start = Record.Messages.Where(message => !message.IsUser && message.Author.EndsWith(" · changes", StringComparison.Ordinal))
            .Select(message => ToolStep.Baseline(message.Text)).FirstOrDefault(tree => tree is not null);
        // Before this chat's first turn (a new chat, or one started over after Delete history), show every uncommitted change,
        // as the Changes & checks file count does, instead of "No changes yet".
        start ??= _worktree.Run("rev-parse", "HEAD^{tree}").Trim();
        return (branch, start, _worktree.DiffTrees(start, _worktree.SnapshotTree(), int.MaxValue / 2));
    }

    /// <summary>Puts one file back as it was in <paramref name="tree"/> (deleted if it lacked it); refused while a turn is running.</summary>
    internal string? Discard(string fullPath, string tree)
    {
        if (Snapshot.Busy || _lease.IsHeld)
            return "Stop the running turn before discarding changes.";
        // A nested repository shows as one "Subproject commit" row; Relay never deletes or resets a whole repository.
        if (Directory.Exists(fullPath))
            return $"\"{Path.GetFileName(fullPath)}\" is a separate Git repository inside the project, so Relay leaves it alone. Move or delete that folder yourself if you do not need it.";
        try { _worktree.RestorePath(tree, Path.GetRelativePath(_worktree.Path, fullPath)); }
        catch (Exception error) when (error is IOException or ArgumentException) { return $"Could not discard: {error.Message}"; }
        return null;
    }

    public void AddMessage(TaskMessage message)
    {
        lock (_gate)
        {
            if (_relay is null)
                _empty = _empty with { Messages = _empty.Messages.Add(message.Stamped()) };
            else
                _relay.AppendMessage(message);
            _version++;
        }
    }

    internal ChatSnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                var reply = _streaming?.ToString() ?? "";
                return new(_version, _active, _current is not null || _checking is not null, reply, _approval?.Request ?? _asked?.Request, _status, _activity, _activitySince,
                    reply.Length >= _publishedReplyLength ? reply[_publishedReplyLength..] : reply, _planFile ?? _relay?.Task.PlanFile);
            }
        }
    }

    /// <summary>Asks the provider for its models once per session. Nothing is offered that the provider did not list.</summary>
    internal async Task<IReadOnlyList<ModelOption>> ModelsAsync(AgentKind kind)
    {
        lock (_gate)
            if (_catalogs.TryGetValue(kind, out var cached))
                return Preference(kind).Filter(cached);
        var catalog = await _backend.ModelsAsync(kind);
        lock (_gate)
        {
            _catalogs[kind] = catalog;
            if (!_selections.ContainsKey(kind) && Preference(kind).Initial(catalog) is { } initial)
                _selections[kind] = initial;
            _version++;
            return Preference(kind).Filter(catalog);
        }
    }

    /// <summary>The cached provider list limited by Settings; empty until <see cref="ModelsAsync"/> has read it. Never contacts the provider.</summary>
    internal IReadOnlyList<ModelOption> Offered(AgentKind kind)
    {
        lock (_gate)
            return _catalogs.TryGetValue(kind, out var catalog) ? Preference(kind).Filter(catalog) : [];
    }

    /// <summary>The cached provider list without the Settings limits, for Settings itself.</summary>
    internal IReadOnlyList<ModelOption> Listed(AgentKind kind)
    {
        lock (_gate)
            return _catalogs.TryGetValue(kind, out var catalog) ? catalog : [];
    }

    /// <summary>
    /// Reads the provider's list again. A selection that is still listed and allowed is kept; one that vanished is cleared so the operator
    /// chooses again, and Send stays blocked until they do. A failed refresh forgets the old list rather than launching from it.
    /// </summary>
    internal async Task<IReadOnlyList<ModelOption>> RefreshModelsAsync(AgentKind kind)
    {
        lock (_gate)
        {
            _catalogs.Remove(kind);
            _version++;
        }

        IReadOnlyList<ModelOption> catalog;
        try { catalog = await _backend.ModelsAsync(kind); }
        catch
        {
            lock (_gate)
            {
                _selections.Remove(kind);
                _version++;
            }

            throw;
        }

        lock (_gate)
        {
            _catalogs[kind] = catalog;
            var allowed = Preference(kind).Filter(catalog);
            if (_selections.TryGetValue(kind, out var current) && !allowed.Any(model => model.Lists(current.Model, current.Effort)))
                _selections.Remove(kind);
            _version++;
            return allowed;
        }
    }

    /// <summary>True when the pair is still listed by the provider and allowed by Settings.</summary>
    private bool Valid(AgentKind kind, RequestedSettings settings) =>
        _catalogs.TryGetValue(kind, out var catalog) && Preference(kind).Filter(catalog).Any(model => model.Lists(settings.Model, settings.Effort));

    internal RequestedSettings? Selection(AgentKind kind)
    {
        lock (_gate)
            return _selections.TryGetValue(kind, out var settings) ? settings : null;
    }

    /// <summary>The next turn of this agent requests exactly this pair. Only a pair the provider listed and the preferences allow is accepted.</summary>
    internal void Select(AgentKind kind, RequestedSettings settings)
    {
        lock (_gate)
        {
            if (!_catalogs.TryGetValue(kind, out var catalog) ||
                !Preference(kind).Filter(catalog).Any(model => model.Id == settings.Model && model.Efforts.Contains(settings.Effort)))
                throw new ArgumentException("Choose a model and effort the provider listed and your Agents settings allow.", nameof(settings));
            _selections[kind] = settings;
            _version++;
        }
    }

    internal AgentPreference Preference(AgentKind kind)
    {
        lock (_gate)
            return _preferences.TryGetValue(kind, out var preference) ? preference : AgentPreference.Unrestricted;
    }

    /// <summary>A newly chosen preferred model becomes the selection; otherwise a selection the new limits no longer allow falls back to it.</summary>
    internal void SetPreference(AgentKind kind, AgentPreference preference)
    {
        lock (_gate)
        {
            var preferredChanged = Preference(kind).PreferredModel != preference.PreferredModel;
            _preferences[kind] = preference;
            if (_catalogs.TryGetValue(kind, out var catalog))
            {
                var allowed = preference.Filter(catalog);
                if (preferredChanged || !_selections.TryGetValue(kind, out var current) ||
                    !allowed.Any(model => model.Id == current.Model && model.Efforts.Contains(current.Effort)))
                {
                    if (preference.Initial(catalog) is { } initial)
                        _selections[kind] = initial;
                    else
                        _selections.Remove(kind);
                }
            }

            _version++;
        }
    }

    /// <summary>Sends to the active agent: the first message starts the task, later ones resume that agent's session. False when it cannot start now.</summary>
    internal bool Send(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        LiveChatAgent agent;
        lock (_gate)
        {
            if (!_disposed && !_lease.IsHeld && _current is null && _checking is null)
                _job = RoutePlan.Classify(text);
            if (!_disposed && !_lease.IsHeld && SwitchBeforeSend(text) is { } switched)
            {
                if (switched)
                    _autoSwitched = true;
                return switched;
            }
            if (_disposed || _current is not null || _checking is not null || _lease.IsHeld || !Preference(_active).Enabled ||
                Pick(_active) is not { } settings ||
                (_relay is not null && _relay.Task.Agent != _active))
                return false;
            if (TryCreate(_active, settings) is not { } created)
                return false;
            agent = created;
            bool started;
            if (_relay is null)
            {
                _relay = new TaskCoordinator(_worktree, _lease, _store, new TaskRecord(text) { Messages = _empty.Messages });
                started = _relay.Start(agent.Adapter);
            }
            else
                // No provider session to resume (a fork, or a chat saved before sessions were kept): send the conversation along.
                started = _relay.Continue(agent.Adapter, _providerSessions.ContainsKey(_active) ? text : Handoff.WithConversation(_relay.Task, text));
            if (!started)
            {
                if (_relay.Task.Agent is null)
                    _relay = null;
                _streaming = null;
                return false;
            }

            _relay.AppendMessage(new TaskMessage("You", text, true));
            _autoSwitched = false;
            _round = 0;
            if (_switchNote is { } note)
                _relay.AppendMessage(new TaskMessage("Relay", note));
            _switchNote = null;
            Started(_active, settings, text, "message");
            return Begin(agent, $"{_active} is working · {Describe(settings)}");
        }
    }

    public HandoffShare Share { get; set; } = new();

    /// <summary>Opt-in: after a confirmed usage limit, the window may hand off to the other agent without a review.</summary>
    public bool AutoSwitch { get; set; }
    private bool _autoSwitched;

    /// <summary>Only a confirmed quota, never a transient or provider failure, and at most once per operator message.</summary>
    public bool CanAutoSwitch()
    {
        lock (_gate)
            return AutoSwitch && !_autoSwitched && _current is null && _relay?.Task.Outcome == RunOutcome.ConfirmedQuota &&
                _relay.Task.Agent is { } from && Preference(Other(from)).Enabled && _selections.ContainsKey(Other(from)) &&
                LowUsage(Other(from)) is null;
    }

    /// <summary>Hands off with the saved share defaults, as if the operator confirmed a fresh preview.</summary>
    internal bool AutoConfirm()
    {
        lock (_gate)
        {
            if (!CanAutoSwitch() || Preview() is not { } preview)
                return false;
            _autoSwitched = true;
            return Confirm(preview, "automatic handoff after usage limit");
        }
    }

    /// <summary>How much each plan window must keep in reserve before another turn starts.</summary>
    public UsageReserve Reserve(AgentKind kind)
    {
        lock (_gate)
            return _reserves.TryGetValue(kind, out var reserve) ? reserve : new();
    }

    public void SetReserve(AgentKind kind, UsageReserve reserve)
    {
        lock (_gate)
            _reserves[kind] = reserve;
    }

    private readonly Dictionary<AgentKind, UsageReserve> _reserves = [];

    /// <summary>Why this agent should not start another turn on its plan usage, or null when it can (or nothing was reported yet).</summary>
    public string? LowUsage(AgentKind kind)
    {
        lock (_gate)
            return Usage(kind) is { Count: > 0 } windows
                ? UsagePolicy.Low(kind, windows, weekly => _turnCosts.TryGetValue((kind, weekly), out var costs) ? costs : [], Reserve(kind), DateTimeOffset.UtcNow)
                : null;
    }

    /// <summary>The plan windows last reported for this agent: by its own turns in this chat, else by the startup status read.</summary>
    public IReadOnlyList<UsageWindow>? Usage(AgentKind kind)
    {
        lock (_gate)
            return _usage.TryGetValue(kind, out var windows) ? windows : _backend.Status(kind)?.Limits;
    }

    private void RecordUsage(AgentKind kind, IReadOnlyList<UsageWindow> windows)
    {
        if (_usage.TryGetValue(kind, out var before))
            foreach (var (weekly, cost) in UsagePolicy.Costs(before, windows))
            {
                if (!weekly)
                    _lastCost = cost;
                var costs = _turnCosts.TryGetValue((kind, weekly), out var list) ? list : _turnCosts[(kind, weekly)] = [];
                costs.Add(cost);
                if (costs.Count > UsagePolicy.RecentTurns)
                    costs.RemoveAt(0);
            }
        _usage[kind] = windows;
    }

    /// <summary>
    /// Before a message goes out: when auto-switch is on and the active agent is too low for another turn while the other agent is not,
    /// the message goes to the other agent instead. A started task is handed off with this message as its latest request.
    /// Null means send normally.
    /// </summary>
    private string? _switchNote;

    private bool? SwitchBeforeSend(string text)
    {
        if (!AutoSwitch || _current is not null || LowUsage(_active) is not { } reason)
            return null;
        var other = Other(_active);
        if (!Preference(other).Enabled || !_selections.TryGetValue(other, out var settings) || !Valid(other, settings))
            return null;
        if (LowUsage(other) is { } alsoLow)
        {
            _relay?.AppendMessage(new TaskMessage("Relay", $"Both agents are low on usage: {reason}; {alsoLow}. Sending to {_active} anyway."));
            return null;
        }
        if (_relay is null)
        {
            _active = other;
            _switchNote = $"Started with {other} instead of {Other(other)}: {reason}.";
            return null;
        }
        if (_relay.Task.Agent != _active)
            return null;
        _relay.AppendMessage(new TaskMessage("You", text, true));
        _autoSwitched = true;
        return Preview() is { } preview && Confirm(preview, $"switched before sending · {reason}");
    }

    /// <summary>The handoff the other agent would receive. Only after the current agent's job is empty.</summary>
    public HandoffPreview? Preview()
    {
        lock (_gate)
        {
            if (_relay?.Task.Agent is not { } from || _current is not null || _checking is not null)
                return null;
            var receiver = Other(from);
            _relay.Share = Share;
            return Preference(receiver).Enabled && _selections.ContainsKey(receiver) ? _relay.Preview(receiver) : null;
        }
    }

    public void Cancel(Guid id)
    {
        lock (_gate)
            _relay?.Cancel(id);
    }

    /// <summary>Starts the receiver with exactly the reviewed text. A changed worktree or payload invalidates the preview and sends nothing.</summary>
    internal bool Confirm(HandoffPreview preview, string label = "confirmed handoff")
    {
        lock (_gate)
        {
            if (_relay is null || _current is not null || Pick(preview.Receiver) is not { } settings)
            {
                _relay?.Cancel(preview.Id);
                return false;
            }
            var from = _relay.Task.Agent;
            if (TryCreate(preview.Receiver, settings) is not { } agent)
            {
                _relay.Cancel(preview.Id);
                return false;
            }
            if (!_relay.Confirm(preview.Id, agent.Adapter))
            {
                _streaming = null;
                return false;
            }

            _active = preview.Receiver;
            _relay.AppendMessage(new TaskMessage("Relay", $"{from} → {preview.Receiver} · {label} · {Describe(settings)}"));
            Started(preview.Receiver, settings, preview.Text, label.StartsWith("collaboration") ? label.Contains("review") ? "review" : "fix" : "switch");
            return Begin(agent, $"{preview.Receiver} is working · {Describe(settings)}");
        }
    }

    /// <summary>Sends the operator's edited text instead of the reviewed one. Empty or too long text sends nothing.</summary>
    internal bool ConfirmEdited(HandoffPreview preview, string text)
    {
        lock (_gate)
        {
            HandoffPreview? revised;
            try { revised = _relay?.RevisePreview(preview.Id, text); }
            catch (ArgumentException) { revised = null; }
            if (revised is null)
            {
                _relay?.Cancel(preview.Id);
                return false;
            }
            return Confirm(revised, "confirmed handoff · edited");
        }
    }

    /// <summary>The operator's answer to the pending edit or command. A stale answer changes nothing.</summary>
    private void Step(StringBuilder reply, AgentKind kind, string step, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        lock (_gate)
        {
            if (_disposed || _streaming != reply)
                return;
            if (step == "status")
            {
                (_activity, _activitySince) = (text, DateTime.UtcNow);
                _version++;
                return;
            }
            if (step == "tool")
            {
                _toolSteps++;
                _turnTools.Add(text);
            }
            if (step == "thinking")
                _hasReasoningSummary = true;
            PublishReplyPart(kind, reply);
            AddMessage(new TaskMessage($"{kind} · {step}", text));
        }
    }

    private void PublishReplyPart(AgentKind kind, StringBuilder reply)
    {
        if (reply.Length == _publishedReplyLength)
            return;
        // The adapter separates text blocks with "\n\n"; at the start of a part that is only a blank gap under the agent's name.
        var part = reply.ToString(_publishedReplyLength, reply.Length - _publishedReplyLength).TrimStart('\r', '\n');
        if (!string.IsNullOrWhiteSpace(part))
        {
            AddMessage(new TaskMessage($"{kind} · commentary", part) { Model = ModelLabel(kind) });
            _publishedReplyLength = reply.Length;
        }
    }

    internal void Decide(bool approved)
    {
        TaskCompletionSource<bool>? decision;
        lock (_gate)
        {
            decision = _approval?.Decision;
            _approval = null;
            _version++;
        }

        decision?.TrySetResult(approved);
    }

    internal void Interrupt()
    {
        LiveChatAgent? agent;
        lock (_gate)
        {
            agent = _current;
            _checking?.Cancel();
        }
        if (agent is null)
            return;
        Decide(false);
        _ = Task.Run(async () =>
        {
            try { await agent.Interrupt(); }
            catch (Exception error) when (error is IOException or InvalidOperationException or ObjectDisposedException) { }
        });
    }

    /// <summary>The backend refuses a launch it cannot authorize (not signed in, pair not listed, gate closed); the reason goes in the chat.</summary>
    private LiveChatAgent? TryCreate(AgentKind kind, RequestedSettings settings)
    {
        try { return Create(kind, settings); }
        catch (InvalidOperationException error)
        {
            _streaming = null;
            _status = $"{kind} did not start: {error.Message}";
            _version++;
            return null;
        }
    }

    private LiveChatAgent Create(AgentKind kind, RequestedSettings settings)
    {
        var reply = new StringBuilder();
        _streaming = reply;
        _publishedReplyLength = 0;
        (_activity, _activitySince) = ("Working", DateTime.UtcNow);
        _toolSteps = 0;
        _turnTools.Clear();
        // What the folder looked like before this turn, so the turn's Changed files card can undo it.
        try { _turnBaseline = _worktree.SnapshotTree(); } catch (IOException) { _turnBaseline = null; }
        _hasReasoningSummary = false;
        _providerSessions.TryGetValue(kind, out var resume);
        return _backend.CreateAgent(kind, settings with { Mode = _modes.TryGetValue(kind, out var mode) ? mode : PermissionMode.Ask, Plan = _planning.Contains(kind) }, resume, new LiveChatContext(_lease,
            delta => { lock (_gate) { reply.Append(delta); _version++; } },
            (run, outcome) => _relay?.ObserveTurnEnd(run, outcome),
            AskAsync,
            note => AddMessage(new TaskMessage("Relay", note)), _worktree, (step, text) => Step(reply, kind, step, text),
            AskLaterAsync, text => { lock (_gate) _unsent = text; }, plan => SavePlan(kind, plan)));
    }

    private bool Begin(LiveChatAgent agent, string status)
    {
        var task = _relay!.Task;
        if (task.Stage == TaskStage.Failed)
        {
            _relay.AppendMessage(new TaskMessage("Relay", $"{task.Agent} did not start ({task.Outcome}). Nothing was sent."));
            _status = $"{task.Agent} did not start ({task.Outcome}).";
            _streaming = null;
            _version++;
            return false;
        }

        _current = agent;
        _status = status;
        _version++;
        var runId = task.RunId!.Value;
        _ = Task.Run(() => WatchAsync(agent, task.Agent!.Value, runId));
        return true;
    }

    private Task<bool> AskLaterAsync(ChatApproval request)
    {
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        (ChatApproval, TaskCompletionSource<bool>)? replaced;
        lock (_gate)
        {
            if (_disposed)
                return Task.FromResult(false);
            replaced = _asked;
            _asked = (request, decision);
            _version++;
        }
        replaced?.Item2.TrySetResult(false); // a newer question supersedes an unanswered one
        return decision.Task;
    }

    /// <summary>
    /// The operator's answer on the card: a blocking approval if one is open, else the open non-blocking question. An answered
    /// question goes into the running turn when there is one, otherwise it is sent as the next message.
    /// </summary>
    internal void DecideFromOperator(bool approved)
    {
        (ChatApproval Request, TaskCompletionSource<bool> Decision)? asked;
        bool running;
        lock (_gate)
        {
            if (_approval is not null)
                asked = null;
            else
            {
                asked = _asked;
                _asked = null;
                _version++;
            }
            running = _current is not null;
        }
        if (asked is not { } question)
        {
            Decide(approved);
            return;
        }
        if (!approved || running)
        {
            question.Decision.TrySetResult(approved);
            return;
        }
        question.Decision.TrySetResult(false);
        if (!Send(ChatQuestions.AsText(question.Request.Questions ?? [], question.Request.Reply.Answers)))
            AddMessage(new TaskMessage("Relay", "Your answer could not be sent now. Send it as a message when the agent is free."));
    }

    /// <summary>A typed message answers the agent instead, so an open non-blocking question is closed.</summary>
    internal void DismissAsked()
    {
        (ChatApproval Request, TaskCompletionSource<bool> Decision)? asked;
        lock (_gate)
        {
            (asked, _asked) = (_asked, null);
            if (asked is not null)
                _version++;
        }
        asked?.Decision.TrySetResult(false);
    }

    private Task<bool> AskAsync(ChatApproval request)
    {
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            // One request at a time; a second one while the first is open is declined rather than queued unseen.
            if (_approval is not null || _disposed)
                return Task.FromResult(false);
            _approval = (request, decision);
            _version++;
        }

        return decision.Task;
    }

    private async Task WatchAsync(LiveChatAgent agent, AgentKind kind, Guid runId)
    {
        try
        {
            if (agent.Completion() is { } completion)
                await completion;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException) { }

        Decide(false);
        var verify = false;
        string? unsent;
        var empty = await WaitEmpty(runId, _backend.SettleTimeout);
        if (!empty)
        {
            try { _lease.Terminate(runId); } catch (System.ComponentModel.Win32Exception) { }
            empty = await WaitEmpty(runId, TimeSpan.FromSeconds(10));
        }

        lock (_gate)
        {
            if (_disposed)
                return;
            var text = _streaming?.ToString() ?? "";
            var ordered = _publishedReplyLength > 0;
            if (ordered && _streaming is { } reply)
                PublishReplyPart(kind, reply);
            if (_toolSteps > 0 || !_hasReasoningSummary && text.Length > 0)
            {
                var summary = _toolSteps switch
                {
                    0 => "",
                    1 => "1 tool step reported.",
                    _ => $"{_toolSteps} tool steps reported.",
                };
                if (!_hasReasoningSummary)
                    summary += (_toolSteps > 0 ? " " : "") + "The provider did not send a reasoning summary.";
                _relay!.AppendMessage(new TaskMessage($"{kind} · activity", summary));
            }
            if (text.Length > 0)
                _relay!.AppendMessage(new TaskMessage(kind.ToString(), text) { HasOrderedParts = ordered, Model = ModelLabel(kind) });
            // Like Claude Code's end-of-turn card: every file this turn changed, with its diff.
            var changed = ChangesText();
            if (changed is not null)
                _relay!.AppendMessage(new TaskMessage($"{kind} · changes", changed));
            if (agent.ProviderSession() is { Length: > 0 } session)
            {
                _providerSessions[kind] = session;
                _relay?.SetProviderSession(kind, session);
            }
            _relay!.ObserveWriterExit();
            var outcome = _relay.Task.Outcome;
            _status = !empty ? $"Windows could not confirm the {kind} job empty. Sending stays blocked until it is."
                : outcome switch
                {
                    RunOutcome.Completed => $"{kind} finished. Send a follow-up or switch agent.",
                    RunOutcome.ConfirmedQuota => $"{kind} reached its usage limit. Your changes are saved in the worktree. Wait, or switch agent.",
                    RunOutcome.Interrupted => $"{kind} stopped. Send a follow-up or switch agent.",
                    RunOutcome.TransientFailure => $"{kind} ended as a temporary failure (rate limit, overload or connection). Retry, or continue with {Other(kind)}.",
                    _ => $"{kind} ended as {outcome}. Send a follow-up or switch agent.",
                };
            if (outcome == RunOutcome.Interrupted)
                _relay.AppendMessage(new TaskMessage("Relay", $"{kind} stopped. Its changes so far are kept in the folder."));
            if (outcome == RunOutcome.ConfirmedQuota)
                _relay.AppendMessage(new TaskMessage("Relay", $"{kind} reached its usage limit. Nothing was lost; switch agent to continue with {Other(kind)}."));
            if (agent.ReportedModel() is { } reported && LiveDiagnostics.Sanitize(reported) is { } shown)
                _relay.AppendMessage(new TaskMessage("Relay", $"{kind} reported model {shown} for this turn."));
            if (agent.Limits?.Invoke() is { Count: > 0 } limits)
                RecordUsage(kind, limits);
            Ended(outcome);
            if (agent.Usage?.Invoke() is { } usage)
                _relay.AppendMessage(new TaskMessage("Relay", $"{kind} usage: {usage}"));
            _current = null;
            _streaming = null;
            verify = AfterTurn(kind, outcome == RunOutcome.Completed && empty, changed is not null);
            (unsent, _unsent) = (_unsent, null);
            _version++;
        }
        if (unsent is not null && !Send(unsent))
            AddMessage(new TaskMessage("Relay", "Your answer arrived after the turn ended and could not be sent now. Send it as a message."));
        if (verify)
            await VerifyAsync(kind);
    }

    private async Task<bool> WaitEmpty(Guid runId, TimeSpan limit)
    {
        var deadline = DateTime.UtcNow + limit;
        while (!_lease.ObserveExit(runId))
        {
            if (_disposed || DateTime.UtcNow >= deadline)
                return false;
            await Task.Delay(50);
        }

        return true;
    }

    /// <summary>
    /// Undo puts the card's files back as they were before its turn; Redo puts the turn's version back, refused if any of
    /// those files changed after the Undo. Both are refused while an agent runs. Null when done, else why not.
    /// </summary>
    internal string? Undo(ChangesUndo card, IReadOnlyList<string> paths)
    {
        var redo = card.Undone is not null;
        lock (_gate)
        {
            if (_current is not null || _lease.IsHeld)
                return $"Wait for the agent to finish before {(redo ? "redoing" : "undoing")}.";
            try
            {
                if (card.Undone is { } undone)
                {
                    var now = _worktree.SnapshotTree();
                    if (paths.Any(path => _worktree.PathEntry(now, path) != _worktree.PathEntry(undone.Undone, path)))
                        return "Redo is off: these files changed after the Undo, and redoing would overwrite that.";
                    foreach (var path in paths)
                        _worktree.RestorePath(undone.Turn, path);
                    card.MarkRedone();
                }
                else
                {
                    var turn = _worktree.SnapshotTree();
                    foreach (var path in paths)
                        _worktree.RestorePath(card.Tree, path);
                    card.MarkUndone(turn, _worktree.SnapshotTree());
                }
            }
            catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
            {
                return $"{(redo ? "Redo" : "Undo")} stopped: {error.Message}";
            }
        }
        var files = $"{paths.Count} {(paths.Count == 1 ? "file" : "files")}";
        AddMessage(new TaskMessage("Relay", redo ? $"Redid this turn's changes to {files}." : $"Undid this turn's changes to {files}."));
        return null;
    }
    /// <summary>
    /// The turn's "Changed files" card: what Git sees changed in the folder since the turn began, so an edit made through a
    /// command (sed, a script) shows too. Falls back to the agent's own edit steps when the folder could not be read.
    /// </summary>
    private string? ChangesText()
    {
        if (_turnBaseline is { } baseline)
        {
            try
            {
                var steps = ToolStep.FromPatch(_worktree.Path, _worktree.DiffTrees(baseline, _worktree.SnapshotTree()));
                return steps.Count == 0 ? null : ToolStep.TreePrefix + baseline + ToolStep.Separator + string.Join(ToolStep.Separator, steps);
            }
            catch (IOException) { }
        }
        var joined = string.Join(ToolStep.Separator, _turnTools);
        return ToolStep.Changed(joined).Count > 0 ? joined : null;
    }

    private static AgentKind Other(AgentKind kind) => kind == AgentKind.Codex ? AgentKind.Claude : AgentKind.Codex;

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            Flush("none");
            _checking?.Cancel(); // the lease's kill-on-close job ends a running check when the lease is disposed below
        }
        Decide(false);
        _asked?.Decision.TrySetResult(false);
        try
        {
            if (Record.RunId is { } id && _lease.IsHeld)
            {
                try { _lease.Terminate(id); } catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
                for (var attempt = 0; attempt < 100 && !_lease.ObserveExit(id); attempt++)
                    Thread.Sleep(20);
            }
        }
        finally { _lease.Dispose(); }
    }
}
