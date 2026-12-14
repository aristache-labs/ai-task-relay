namespace AiTaskRelay.Core;

/// <summary>
/// One model the provider listed, with the efforts it listed for it in the provider's order. A model without effort control lists only
/// <see cref="NoEffortControl"/>, and no effort is passed for it. IsDefault and DefaultEffort are what the provider reported, never assumed. FastTier is the faster speed tier to request for this model
/// (Codex: the service tier id it listed; Claude: <see cref="ClaudeFast"/>), or null when the model has none.
/// </summary>
public sealed record ModelOption(string Id, IReadOnlyList<string> Efforts, string? DisplayName = null, string? DefaultEffort = null, bool IsDefault = false,
    string? FastTier = null)
{
    public const string NoEffortControl = "Provider default";
    public const string ClaudeFast = "fastMode";

    public bool Lists(string model, string effort) => Id == model && Efforts.Contains(effort);
    public override string ToString() => string.IsNullOrWhiteSpace(DisplayName) ? Id : DisplayName;
}
