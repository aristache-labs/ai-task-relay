using AiTaskRelay.Core;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace AiTaskRelay.Desktop;

/// <summary>The composer's model pill: current model, an Effort submenu and a More models submenu, like the design.</summary>
public partial class DemoWindow
{
    // One popup holding the main list and the side list, so hovering Effort or More models always swaps the side list.
    // (Two separate menus stopped the first one reacting to hover once the second opened.)
    private void OpenModelMenu(object? sender, RoutedEventArgs args)
    {
        var current = ChatModelSelector.SelectedItem;
        var flyout = new Flyout { Placement = PlacementMode.TopEdgeAlignedLeft, FlyoutPresenterClasses = { "modelMenu" } };
        // Both side lists are built up front and stacked in one cell as big as the larger one, so the popup never changes size
        // (a resize moved and redrew the main list on every hover). Hover only shows one list and hides the other.
        var side = new Grid { Margin = new Thickness(6, 0, 0, 0) };
        var main = new StackPanel();
        Border? open = null;

        Border Row(Control content, Action? click = null, Control? list = null)
        {
            var row = new Border { Child = content, Classes = { "menuRow" } };
            row.PointerEntered += (_, _) =>
            {
                if (list is null || open == row)
                    return;
                open?.Classes.Remove("open");
                (open = row).Classes.Add("open");
                foreach (var shown in side.Children)
                    (shown.Opacity, shown.IsHitTestVisible) = shown == list ? (1, true) : (0, false);
            };
            row.PointerReleased += (_, _) =>
            {
                if (click is null)
                    return;
                click();
                flyout.Hide();
            };
            return row;
        }
        Control Choices(ComboBox owner, IEnumerable<object> items, Func<object, Control?>? badge = null)
        {
            var rows = new StackPanel();
            rows.Children.AddRange(items.Select(item => Row(MenuRow(item, Equals(owner.SelectedItem, item), badge?.Invoke(item)), () => owner.SelectedItem = item)));
            var panel = MenuPanel();
            // A long model list scrolls inside its own panel instead of growing past the window.
            panel.Child = new ScrollViewer { Content = rows, MaxHeight = 420, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
            panel.VerticalAlignment = VerticalAlignment.Bottom;
            (panel.Opacity, panel.IsHitTestVisible) = (0, false);
            side.Children.Add(panel);
            return panel;
        }

        if (Chat is { } chat && _pickerFor is { } kind && SpeedOffered(chat, kind))
        {
            var speed = Row(MenuRow("⚡ 1.5x speed", chat.Fast(kind)), () =>
            {
                chat.SetFast(kind, !chat.Fast(kind));
                SaveSettings();
            });
            ToolTip.SetTip(speed, kind == AgentKind.Claude
                ? "Claude fast mode: billed to usage credits. On Team or Enterprise an Owner must turn it on, or Claude reports it is unavailable."
                : "Codex's faster service tier: uses your limits faster.");
            main.Children.Add(speed);
        }
        main.Children.Add(new Border { Child = MenuRow(current, true), Padding = new Thickness(10, 6) });
        main.Children.Add(new Border { Height = 1, Background = Brush.Parse("#373531"), Margin = new Thickness(6, 3) });
        if (ChatEffortPicker.IsVisible && ChatEffortSelector.ItemsSource is IEnumerable<string> efforts && efforts.Any())
        {
            var recommended = (current as ModelOption)?.DefaultEffort;
            main.Children.Add(Row(SubmenuHeader("Effort", ComposerMenu.Label.Convert(ChatEffortSelector.SelectedItem, typeof(string), null, null) as string),
                list: Choices(ChatEffortSelector, efforts, item => (string)item == recommended ? Badge("Recommended", "#33322E", "#B0ACA4")
                    : item is "max" or "ultra" ? Badge("⚠ Uses limits much faster", "#3A2E1A", "#E0B866") : null)));
        }
        var models = ChatModelSelector.ItemsSource?.Cast<object>().ToList() ?? [];
        main.Children.Add(models.Count > 1
            ? Row(SubmenuHeader("More models", null), list: Choices(ChatModelSelector, models))
            : new Border { Padding = new Thickness(10, 6), Child = new TextBlock { Text = "No model list yet — the chat has not loaded one", Foreground = Brush.Parse("#8F8B84") } });

        var frame = MenuPanel();
        frame.Child = main;
        frame.VerticalAlignment = VerticalAlignment.Bottom; // keeps its own height when the side list is taller
        flyout.Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { frame, side } };
        flyout.ShowAt(ChatModelButton);
    }

    // The shield icon and padding are part of the permissions pill, so a click anywhere on it opens the menu.
    private void OpenModeMenu(object? sender, Avalonia.Input.PointerPressedEventArgs args)
    {
        // A press on the ComboBox itself is its own toggle; opening it here too made it open and close at once.
        if (args.Source is Avalonia.Visual source && Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<ComboBox>(source, includeSelf: true) is not null)
            return;
        if (ChatModeSelector.IsEffectivelyEnabled && !ChatModeSelector.IsDropDownOpen)
            ChatModeSelector.IsDropDownOpen = true;
    }

    private static Border MenuPanel() => new()
    {
        Background = Brush.Parse("#242321"), BorderBrush = Brush.Parse("#3D3B37"), BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8), Padding = new Thickness(4), Child = new StackPanel(),
    };

    /// <summary>"⚡ 1.5x speed · More usage" is offered when the model (on Auto, any offered model) has a faster tier.</summary>
    private bool SpeedOffered(LiveChatSession chat, AgentKind kind) =>
        (ChatModelSelector.SelectedItem is ModelOption model ? [model] : chat.Offered(kind)).Any(option => option.FastTier is not null);

    private static Border Badge(string text, string back, string ink) => new()
    {
        Background = Brush.Parse(back), CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 1), Margin = new Thickness(8, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = text, FontSize = 11, Foreground = Brush.Parse(ink) },
    };

    private static Control SubmenuHeader(string text, string? value) => new DockPanel
    {
        MinWidth = 190,
        Children =
        {
            new TextBlock { Text = value ?? "", Foreground = Brush.Parse("#8F8B84"), [DockPanel.DockProperty] = Dock.Right, Margin = new Thickness(12, 0, 0, 0) },
            new TextBlock { Text = text + "  ›" },
        },
    };

    /// <summary>Bold label, dim description, check on the selected one — the same row as the other composer menus.</summary>
    private static Control MenuRow(object? item, bool selected, Control? badge = null)
    {
        var description = ComposerMenu.Description.Convert(item, typeof(string), null, null) as string;
        var text = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Left };
        var label = new TextBlock { Text = ComposerMenu.Label.Convert(item, typeof(string), null, null) as string, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        text.Width = 220; // one width for every row, with or without a badge, so labels and checks line up
        text.Children.Add(badge is null ? label : new StackPanel { Orientation = Orientation.Horizontal, Children = { label, badge } });
        if (description is not null)
            text.Children.Add(new TextBlock { Text = description, FontSize = 11, Foreground = Brush.Parse("#B0ACA4"), TextWrapping = TextWrapping.Wrap });
        return new DockPanel
        {
            Children =
            {
                new TextBlock { Text = selected ? "✓" : "", Width = 16, Foreground = Brush.Parse("#E6E2DB"), [DockPanel.DockProperty] = Dock.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) },
                text,
            },
        };
    }
}
