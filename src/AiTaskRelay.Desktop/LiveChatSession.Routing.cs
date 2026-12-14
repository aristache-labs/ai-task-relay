using AiTaskRelay.Core;

namespace AiTaskRelay.Desktop;

/// <summary>One content-free line per turn, kept locally to tune the routing rules later.</summary>
internal sealed record RouteStat(
    DateTimeOffset At, AgentKind Agent, string Model, string Effort, string Job, bool Auto,
    double? UsedPercent, string Outcome, string? Checks = null, int FixRounds = 0, string NextAction = "none");

internal sealed partial class LiveChatSession
{
    /// <summary>Auto routing: each turn's model and effort come from its job kind's tier instead of the composer pick.</summary>
    public bool Auto { get; set; }

    /// <summary>Receives one row per finished turn, once the next step is known.</summary>
    public Action<RouteStat>? StatSink { get; set; }

    private readonly Dictionary<(AgentKind, RouteTier), RequestedSettings> _tiers = [];
    private JobKind _job = JobKind.Change;
    private bool _escalate, _offer;
    private (AgentKind Kind, string Text)? _retry;
    private readonly Dictionary<AgentKind, RequestedSettings> _ran = [];
    private RouteStat? _pendingStat;
    private double? _lastCost;

    /// <summary>The model this agent last ran, named as the transcript header shows it ("Claude Sonnet 5.5"); null before its first turn.</summary>
    internal string? ModelLabel(AgentKind kind)
    {
        lock (_gate)
        {
            if (!_ran.TryGetValue(kind, out var ran))
                return null;
            var name = _catalogs.TryGetValue(kind, out var catalog) && catalog.FirstOrDefault(model => model.Id == ran.Model) is { } listed ? listed.ToString() : ran.Model;
            return name.StartsWith(kind.ToString(), StringComparison.OrdinalIgnoreCase) ? name : $"{kind} {name}";
        }
    }

    /// <summary>The saved pair for a tier, or null for the default derived from the agent's list.</summary>
    public RequestedSettings? TierSetting(AgentKind kind, RouteTier tier)
    {
        lock (_gate)
            return _tiers.TryGetValue((kind, tier), out var saved) ? saved : null;
    }

    public void SetTier(AgentKind kind, RouteTier tier, RequestedSettings? settings)
    {
        lock (_gate)
        {
            if (settings is null)
                _tiers.Remove((kind, tier));
            else
                _tiers[(kind, tier)] = settings;
            _version++;
        }
    }

    /// <summary>What this tier resolves to now; null until the agent's list was read.</summary>
    public RequestedSettings? Tier(AgentKind kind, RouteTier tier)
    {
        lock (_gate)
            return _catalogs.TryGetValue(kind, out var catalog) && _selections.TryGetValue(kind, out var normal)
                ? RoutePlan.Resolve(tier, TierSetting(kind, tier), normal, Preference(kind), catalog) : null;
    }

    /// <summary>What the next turn of this agent would run with now (the Auto pick on Auto); null when nothing valid is set.</summary>
    internal RequestedSettings? Planned(AgentKind kind)
    {
        lock (_gate)
            return Pick(kind);
    }

    /// <summary>The pair the next turn of this agent uses: the composer pick, or on Auto the job's tier. Null when nothing valid is set.</summary>
    private RequestedSettings? Pick(AgentKind kind)
    {
        if (!_selections.TryGetValue(kind, out var manual) || !Valid(kind, manual))
            return null;
        var tier = _escalate ? RouteTier.Strong : RoutePlan.TierFor(_job);
        var pick = Auto && Tier(kind, tier) is { } routed ? manual with { Model = routed.Model, Effort = routed.Effort } : manual;
        // Faster speed only on a model that lists it; on Auto a routed model without it runs at standard speed.
        return pick with { Fast = _fast.Contains(kind) && SupportsFast(kind, pick.Model) };
    }

    private readonly HashSet<AgentKind> _fast = [];

    /// <summary>The operator's 1.5x speed choice for this agent; it costs more usage and applies only to models that offer it.</summary>
    public bool Fast(AgentKind kind)
    {
        lock (_gate)
            return _fast.Contains(kind);
    }

    public void SetFast(AgentKind kind, bool on)
    {
        lock (_gate)
        {
            if (on ? _fast.Add(kind) : _fast.Remove(kind))
                _version++;
        }
    }

    internal bool SupportsFast(AgentKind kind, string model)
    {
        lock (_gate)
            return _catalogs.TryGetValue(kind, out var catalog) && catalog.Any(option => option.Id == model && option.FastTier is not null);
    }

    private string Describe(RequestedSettings settings) =>
        Auto ? $"Auto: {(_escalate ? "retry" : RoutePlan.Name(_job))} → {settings.Model} / {settings.Effort}" : $"{settings.Model} / {settings.Effort}";

    /// <summary>Called under the gate when a turn starts: closes the previous turn's stats row and remembers how to retry this one.</summary>
    private void Started(AgentKind kind, RequestedSettings settings, string text, string nextAction)
    {
        Flush(nextAction);
        _ran[kind] = settings;
        _retry = (kind, text);
        _offer = false;
        _pendingStat = new RouteStat(DateTimeOffset.UtcNow, kind, settings.Model, settings.Effort, _escalate ? "retry" : RoutePlan.Name(_job), Auto, null, "running");
    }

    private void Ended(RunOutcome? outcome)
    {
        if (_pendingStat is { } stat)
            _pendingStat = stat with { Outcome = outcome?.ToString() ?? "unknown", UsedPercent = _lastCost };
        _lastCost = null;
        if (outcome == RunOutcome.ProviderFailure)
            _offer = true;
    }

    private void Checked(string result, int rounds)
    {
        if (_pendingStat is { } stat)
            _pendingStat = stat with { Checks = result, FixRounds = rounds };
    }

    private void Flush(string nextAction)
    {
        if (_pendingStat is { } stat)
            StatSink?.Invoke(stat with { NextAction = nextAction });
        _pendingStat = null;
    }

    /// <summary>"Retry with model / effort" after a failure on Auto, when the strong pick differs from what ran; else null.</summary>
    public string? Escalation()
    {
        lock (_gate)
        {
            if (!Auto || !_offer || _current is not null || _checking is not null || _retry is not { } retry ||
                _relay?.Task.Agent != retry.Kind || Tier(retry.Kind, RouteTier.Strong) is not { } strong ||
                _ran.TryGetValue(retry.Kind, out var ran) && ran.Model == strong.Model && ran.Effort == strong.Effort)
                return null;
            return $"Retry with {strong.Model} / {strong.Effort}";
        }
    }

    /// <summary>Runs the last failed job again on the same agent at its Strong tier, once.</summary>
    internal bool Escalate()
    {
        lock (_gate)
        {
            if (Escalation() is null || _retry is not { } retry || _lease.IsHeld)
                return false;
            _escalate = true;
            try
            {
                if (Pick(retry.Kind) is not { } settings || TryCreate(retry.Kind, settings) is not { } agent)
                    return false;
                var input = _providerSessions.ContainsKey(retry.Kind) ? retry.Text : Handoff.WithConversation(_relay!.Task, retry.Text);
                if (!_relay!.Continue(agent.Adapter, input))
                {
                    _streaming = null;
                    return false;
                }
                _relay.AppendMessage(new TaskMessage("Relay", $"Retry at Strong · {settings.Model} / {settings.Effort}"));
                Started(retry.Kind, settings, retry.Text, "escalate");
                return Begin(agent, $"{retry.Kind} is working · {Describe(settings)}");
            }
            finally { _escalate = false; }
        }
    }
}
