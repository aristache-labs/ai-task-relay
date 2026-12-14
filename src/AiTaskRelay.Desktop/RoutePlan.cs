using System.Text.RegularExpressions;
using AiTaskRelay.Core;

namespace AiTaskRelay.Desktop;

internal enum RouteTier { Light, Normal, Strong }

public enum JobKind { Question, Change, Fix, Review }

/// <summary>Transparent routing rules: the job kind picks a tier, the tier picks a model and effort inside the Settings limits.</summary>
internal static partial class RoutePlan
{
    internal const int LongMessage = 600;

    [GeneratedRegex(@"\b(add|change|fix|implement|refactor|rename|remove|write|create|update|build|delete|move|edit|replace|make)\b", RegexOptions.IgnoreCase)]
    private static partial Regex EditVerb();

    /// <summary>A short message with no edit verb is a question or a plan; anything else is a change.</summary>
    internal static JobKind Classify(string text) =>
        text.Length < LongMessage && !EditVerb().IsMatch(text) ? JobKind.Question : JobKind.Change;

    internal static RouteTier TierFor(JobKind job) => job == JobKind.Question ? RouteTier.Light : RouteTier.Normal;

    internal static string Name(JobKind job) => job.ToString().ToLowerInvariant();

    /// <summary>
    /// A tier picks only the model (its saved one while allowed, else the composer's); the effort is the composer's, since each agent
    /// names its efforts differently. Strong, used for a retry, takes that model's highest allowed effort. When the model does not list the
    /// composer's effort, its default (or middle) effort is used. Null when no model is allowed.
    /// </summary>
    internal static RequestedSettings? Resolve(RouteTier tier, RequestedSettings? saved, RequestedSettings normal, AgentPreference preference, IReadOnlyList<ModelOption> catalog)
    {
        var offered = preference.Filter(catalog);
        var model = (saved is null ? null : offered.FirstOrDefault(option => option.Id == saved.Model && option.Efforts.Count > 0))
            ?? offered.FirstOrDefault(option => option.Lists(normal.Model, normal.Effort));
        if (model is null)
            return null;
        var efforts = model.Efforts;
        var effort = tier == RouteTier.Strong ? efforts[^1]
            : efforts.Contains(normal.Effort) ? normal.Effort
            : model.DefaultEffort is { } fallback && efforts.Contains(fallback) ? fallback : efforts[efforts.Count / 2];
        return normal with { Model = model.Id, Effort = effort };
    }
}
