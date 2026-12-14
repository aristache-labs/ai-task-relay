using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data.Converters;
using Avalonia.Media;
using AiTaskRelay.Core;

namespace AiTaskRelay.Desktop;

public sealed class ComposerMenu : ComboBox
{
    protected override Type StyleKeyOverride => typeof(ComboBox);

    private readonly TextBlock _heading = new()
    {
        FontSize = 10, FontWeight = FontWeight.SemiBold, Margin = new Thickness(10, 7, 10, 5),
        Foreground = Brush.Parse("#B0ACA4"),
    };

    public string? Heading { get => _heading.Text; set => _heading.Text = value; }
    public bool AppliesFromNextMessage { get; set; }

    public static readonly IValueConverter Label = new FuncValueConverter<object?, string?>(item => item switch
    {
        DemoWindow.ModeChoice mode => mode.ToString().Split(" · ", 2)[0],
        string effort => AgentPreference.Label(effort),
        _ => item?.ToString(),
    });

    public static readonly IValueConverter Description = new FuncValueConverter<object?, string?>(item => item switch
    {
        DemoWindow.ModeChoice mode => mode.Description,
        DemoWindow.AutoChoice => "Relay picks the model and effort for each message from your tiers in Settings → Agents.",
        "⚡ 1.5x speed" => "More usage",
        "none" => "Uses the model without extra reasoning effort.",
        "minimal" or "low" => "Less time spent reasoning.",
        "medium" => "Balances reasoning time and depth.",
        "high" or "xhigh" or "max" or "ultra" => "More time for deeper reasoning.",
        ModelOption.NoEffortControl => "Uses the provider’s default reasoning effort.",
        DemoWindow.TranscriptView.Normal => "Conversation, Relay notes, and simple progress.",
        DemoWindow.TranscriptView.Focus => "Messages, replies, and handoffs.",
        DemoWindow.TranscriptView.Thinking => "Detailed progress and available reasoning summaries.",
        DemoWindow.TranscriptView.Verbose => "Detailed progress and individual tool and command entries.",
        _ => null,
    });

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        if (e.NameScope.Find<Popup>("PART_Popup")?.Child is not Border { Child: ScrollViewer items } frame)
            return;

        frame.Child = null;
        if (_heading.Parent is Panel oldMenu)
            oldMenu.Children.Remove(_heading);
        frame.MinWidth = 250;
        frame.CornerRadius = new CornerRadius(8);
        var footer = new Border
        {
            IsVisible = AppliesFromNextMessage,
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = Brush.Parse("#3D3B37"),
            Margin = new Thickness(4, 4, 4, 0),
            Padding = new Thickness(6, 6, 6, 5),
            Child = new TextBlock { Text = "Applies from the next message", FontSize = 11, Foreground = Brush.Parse("#B0ACA4") },
        };
        DockPanel.SetDock(_heading, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        frame.Child = new DockPanel { Children = { _heading, footer, items } };
    }
}
