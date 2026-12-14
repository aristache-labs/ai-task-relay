using System.Text;
using System.Text.RegularExpressions;
using AiTaskRelay.Core;

namespace AiTaskRelay.Desktop;

/// <summary>What Relay asked the provider for, taken from the actual launch arguments or protocol request. Never a default the provider picked.</summary>
internal sealed record RequestedSettings(string Model, string Effort, PermissionMode Mode = PermissionMode.Ask, bool Fast = false, bool Plan = false)
{
    internal const string ProviderDefault = "Provider default";
    internal bool ModelExplicit => Model != ProviderDefault;
    internal bool EffortExplicit => Effort != ProviderDefault;

    /// <summary>Claude's diagnostic launch passes neither flag, so absence means the provider decides; no value is assumed.</summary>
    internal static RequestedSettings FromClaudeArguments(IReadOnlyList<string> arguments) =>
        new(ValueOf(arguments, "--model") ?? ProviderDefault, ValueOf(arguments, "--effort") ?? ProviderDefault);

    internal string Describe(AgentKind provider) =>
        $"Requested: model {Model} · effort {Effort}" + (!ModelExplicit && !EffortExplicit
            ? " (neither is passed, so the provider decides)"
            : provider == AgentKind.Codex ? " (sent in the thread and turn requests)" : "");

    private static string? ValueOf(IReadOnlyList<string> arguments, string flag)
    {
        var at = arguments.ToList().IndexOf(flag);
        return at >= 0 && at + 1 < arguments.Count && !arguments[at + 1].StartsWith("--", StringComparison.Ordinal) ? arguments[at + 1] : null;
    }
}

/// <summary>One provider run, kept in memory only. Reported values come only from that run's own connection and are never carried between runs.</summary>
internal sealed record RunDiagnostic(Guid Id, AgentKind Provider, RequestedSettings Requested, string? ReportedModel, string? ReportedEffort, string Outcome, bool? JobEmpty)
{
    internal const string NotVerified = "Not verified";
    private bool Finished => Outcome is not ("Not started" or "Running");

    internal bool ModelMismatch => Requested.ModelExplicit && ReportedModel is { } model && !string.Equals(model, Requested.Model, StringComparison.OrdinalIgnoreCase);
    internal bool EffortMismatch => Requested.EffortExplicit && ReportedEffort is { } effort && !string.Equals(effort, Requested.Effort, StringComparison.OrdinalIgnoreCase);
    internal bool HasMismatch => ModelMismatch || EffortMismatch;

    internal string ReportedText => $"{ReportedModel ?? (Finished ? NotVerified : "Not reported yet")} / {ReportedEffort ?? NotVerified}";
    internal string JobText => JobEmpty is { } empty ? (empty ? "yes" : "no") : "pending";
    internal string MismatchText => (ModelMismatch, EffortMismatch) switch
    {
        (true, true) => "MODEL AND EFFORT MISMATCH",
        (true, false) => "MODEL MISMATCH",
        (false, true) => "EFFORT MISMATCH",
        _ => "",
    };

    /// <summary>The compact entry shown in Changes and Checks.</summary>
    internal string Entry() =>
        $"{Provider}{Environment.NewLine}  Requested  {Requested.Model} / {Requested.Effort}{Environment.NewLine}" +
        $"  Reported   {ReportedText}{(HasMismatch ? "  ⚠ " + MismatchText : "")}{Environment.NewLine}" +
        $"  Outcome    {Outcome} · Windows confirmed job empty: {JobText}";

    /// <summary>One line for the clipboard: provider, requested and reported model and effort, outcome, and the Windows job check. Nothing else.</summary>
    internal string CopyLine() =>
        $"Provider: {Provider} | Requested: {Requested.Model} / {Requested.Effort} | Reported: {ReportedText}{(HasMismatch ? " | " + MismatchText : "")} | " +
        $"Outcome: {Outcome} | Windows confirmed job empty: {JobText}";
}

internal static class LiveDiagnostics
{
    private static readonly Regex Plain = new("^[A-Za-z0-9][A-Za-z0-9._:/-]{0,63}$", RegexOptions.CultureInvariant);

    /// <summary>A provider-reported string is shown only if it looks like a model or effort name, so nothing else can ride along into the view or the clipboard.</summary>
    internal static string? Sanitize(string? reported) => reported is null ? null : Plain.IsMatch(reported) ? reported : "Unrecognized value";

    internal static string Entries(IReadOnlyList<RunDiagnostic> runs) =>
        runs.Count == 0 ? "No run yet." : string.Join(Environment.NewLine + Environment.NewLine, runs.Select(run => run.Entry()));

    internal static string CopyText(IReadOnlyList<RunDiagnostic> runs)
    {
        var text = new StringBuilder("AI Task Relay live handoff diagnostics (in memory; no prompts, payloads, paths or account details)");
        foreach (var run in runs)
            text.AppendLine().Append(run.CopyLine());
        return text.ToString();
    }
}
