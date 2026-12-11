namespace AiTaskRelay.Core;

/// <summary>
/// One model the provider listed, with the efforts it listed for it in the provider's order. A model without effort control lists only
/// <see cref="NoEffortControl"/>, and no effort is passed for it. IsDefault and DefaultEffort are what the provider reported, never assumed.
/// </summary>
public sealed record ModelOption(string Id, IReadOnlyList<string> Efforts, string? DisplayName = null, string? DefaultEffort = null, bool IsDefault = false)
{
    public const string NoEffortControl = "Provider default";

    public bool Lists(string model, string effort) => Id == model && Efforts.Contains(effort);
    public override string ToString() => DisplayName is { Length: > 0 } name && name != Id ? $"{name} · {Id}" : Id;
}
