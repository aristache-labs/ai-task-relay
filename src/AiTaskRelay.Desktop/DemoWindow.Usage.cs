using AiTaskRelay.Core;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AiTaskRelay.Desktop;

/// <summary>
/// The sidebar's plan usage card: each agent's 5-hour and weekly windows, as last reported. Settings → Agents chooses
/// both agents, only the active one, or none.
/// </summary>
public partial class DemoWindow
{
    internal enum UsageView { Both, Active, Off }

    private string? _shownUsage;

    private void ShowUsage(LiveChatSession chat)
    {
        var view = (UsageView)Math.Max(0, UsageViewSetting.SelectedIndex);
        AgentKind[] agents = view switch
        {
            UsageView.Both => [AgentKind.Codex, AgentKind.Claude],
            UsageView.Active => [chat.Snapshot.Active],
            _ => [],
        };
        var rows = agents.Select(kind => (kind, windows: chat.Usage(kind) ?? [])).ToList();
        var key = string.Join("|", rows.Select(row => $"{row.kind}:{string.Join(",", row.windows)}"));
        UsageCard.IsVisible = rows.Count > 0;
        if (key == _shownUsage)
            return;
        _shownUsage = key;
        UsageRows.Children.Clear();
        foreach (var (kind, windows) in rows)
        {
            UsageRows.Children.Add(new TextBlock { Text = kind.ToString(), FontWeight = FontWeight.SemiBold, FontSize = 12 });
            if (windows.Count == 0)
                UsageRows.Children.Add(new TextBlock { Text = "Shows after its first turn", Classes = { "label" }, FontWeight = FontWeight.Normal });
            foreach (var window in windows.OrderBy(window => window.Weekly))
                UsageRows.Children.Add(UsageRow(window));
        }
    }

    private static Control UsageRow(UsageWindow window)
    {
        var fresh = window.ResetsAt is { } reset && reset <= DateTimeOffset.UtcNow;
        var used = fresh ? 0 : Math.Clamp(window.UsedPercent, 0, 100);
        var name = window.Weekly ? "Weekly" : "5-hour";
        var resets = fresh ? "reset" : window.ResetsAt is { } at
            ? $"resets {at.ToLocalTime().ToString(window.Weekly ? "ddd HH:mm" : "HH:mm")}" : "";
        var bar = new ProgressBar
        {
            Minimum = 0, Maximum = 100, Value = used, Height = 4, MinHeight = 4, CornerRadius = new(2),
            Foreground = new SolidColorBrush(Color.Parse(used >= 90 ? "#E06C6C" : used >= 70 ? "#DDAE5A" : "#A3B49A")),
        };
        Avalonia.Automation.AutomationProperties.SetName(bar, $"{name} limit {used:0}% used");
        return new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new DockPanel
                {
                    Children =
                    {
                        new TextBlock { Text = $"{used:0}%", Classes = { "label" }, FontWeight = FontWeight.Normal, [DockPanel.DockProperty] = Dock.Right },
                        new TextBlock { Text = $"{name} {resets}", Classes = { "label" }, FontWeight = FontWeight.Normal, TextTrimming = TextTrimming.CharacterEllipsis },
                    },
                },
                bar,
            },
        };
    }

    private void UsageViewChanged(object? sender, SelectionChangedEventArgs args)
    {
        _shownUsage = null;
        if (Chat is { } chat)
            ShowUsage(chat);
    }
}
