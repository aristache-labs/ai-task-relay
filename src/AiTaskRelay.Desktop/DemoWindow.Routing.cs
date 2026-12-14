using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using AiTaskRelay.Core;

namespace AiTaskRelay.Desktop;

/// <summary>Auto routing: the composer's Auto toggle, the Retry-with-Strong button, and the tier pickers in Settings → Agents.</summary>
public partial class DemoWindow
{
    private const string DefaultTier = "Default";
    private readonly Dictionary<(AgentKind, RouteTier), ComboBox> _tierBoxes = [];
    private bool _fillingTiers;

    /// <summary>The model picker's first entry: Relay routes each message instead of the composer's model and effort.</summary>
    internal const string AutoChoice = "Auto";

    private void EscalateClicked(object? sender, RoutedEventArgs args)
    {
        if (Chat is { } chat)
            RunAction(async () => await Task.Run(chat.Escalate));
    }

    private void ShowEscalation(LiveChatSession chat)
    {
        var offer = chat.Escalation();
        EscalateButton.IsVisible = offer is not null;
        EscalateButton.Content = offer;
    }

    /// <summary>Fills one picker per agent and tier with the allowed models; "Default" follows the composer's model. Effort comes from the composer.</summary>
    private void FillTiers(LiveChatSession chat)
    {
        _fillingTiers = true;
        foreach (var kind in new[] { AgentKind.Codex, AgentKind.Claude })
            foreach (var tier in Enum.GetValues<RouteTier>())
            {
                if (!_tierBoxes.TryGetValue((kind, tier), out var box))
                {
                    box = new ComboBox { MinWidth = 170, Tag = (kind, tier) };
                    AutomationProperties.SetName(box, $"{kind} {tier} tier");
                    box.SelectionChanged += TierChanged;
                    Grid.SetRow(box, kind == AgentKind.Codex ? 1 : 2);
                    Grid.SetColumn(box, (int)tier + 1);
                    TierGrid.Children.Add(box);
                    _tierBoxes[(kind, tier)] = box;
                }
                box.ItemsSource = chat.Offered(kind).Select(model => model.Id).Prepend(DefaultTier).ToList();
                var saved = chat.TierSetting(kind, tier);
                box.SelectedItem = saved is null ? DefaultTier : saved.Model;
                if (box.SelectedItem is null)
                    box.SelectedIndex = 0;
                ToolTip.SetTip(box, chat.Tier(kind, tier) is { } now ? $"Now: {now.Model} / {now.Effort}" : "Shows once the model list is read");
            }
        _fillingTiers = false;
    }

    private void TierChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (_fillingTiers || Chat is not { } chat || sender is not ComboBox { Tag: (AgentKind kind, RouteTier tier), SelectedItem: string pick })
            return;
        chat.SetTier(kind, tier, ParsePair(pick));
        FillTiers(chat);
        SaveSettings();
    }

    /// <summary>A tier keeps only its model; an older "model / effort" save keeps its model. "Default" is no saved model.</summary>
    internal static RequestedSettings? ParsePair(string pick) =>
        pick == DefaultTier || string.IsNullOrWhiteSpace(pick) ? null : new RequestedSettings(pick.Split(" / ", 2)[0], "");
}
