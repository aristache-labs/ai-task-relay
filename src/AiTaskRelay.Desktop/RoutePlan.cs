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
    /// The tier's saved pair when it is still allowed, else the default: Normal is the composer's pick, Light and Strong are that
    /// model at its lowest and highest allowed effort. Null when neither is allowed.
    /// </summary>
    internal static RequestedSettings? Resolve(RouteTier tier, RequestedSettings? saved, RequestedSettings normal, AgentPreference preference, IReadOnlyList<ModelOption> catalog)
    {
        var offered = preference.Filter(catalog);
        if (saved is not null && offered.Any(model => model.Lists(saved.Model, saved.Effort)))
            return saved;
        if (offered.FirstOrDefault(model => model.Lists(normal.Model, normal.Effort)) is not { } listed)
            return null;
        var efforts = listed.Efforts;
        return tier switch
        {
            RouteTier.Light => normal with { Effort = efforts[0] },
            RouteTier.Strong => normal with { Effort = efforts[^1] },
            _ => normal,
        };
    }
}
