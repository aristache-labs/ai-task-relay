using Avalonia.Data.Converters;

namespace AiTaskRelay.Desktop;

/// <summary>Shows a reasoning level id (xhigh) by its name (Extra high) in pickers; the id stays the selected value.</summary>
public static class EffortNames
{
    public static readonly IValueConverter Converter = new FuncValueConverter<object?, string?>(value =>
        value is string effort ? AgentPreference.Label(effort) : value?.ToString());
}
