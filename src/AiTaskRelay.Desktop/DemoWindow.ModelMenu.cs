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
    private void OpenModelMenu(object? sender, RoutedEventArgs args)
    {
        var current = ChatModelSelector.SelectedItem;
        var menu = new MenuFlyout { Placement = PlacementMode.TopEdgeAlignedLeft };
        if (SpeedRow() is { } speed)
            menu.Items.Add(speed);
        menu.Items.Add(new MenuItem { Header = MenuRow(current, true), IsHitTestVisible = false });
        menu.Items.Add(new Separator());
        if (ChatEffortPicker.IsVisible && ChatEffortSelector.ItemsSource is IEnumerable<string> efforts && efforts.Any())
        {
            var recommended = (current as ModelOption)?.DefaultEffort;
            menu.Items.Add(Opens(menu, SubmenuHeader("Effort", ComposerMenu.Label.Convert(ChatEffortSelector.SelectedItem, typeof(string), null, null) as string),
                efforts.Select(item => Choice(ChatEffortSelector, item, item == recommended ? Badge("Recommended", "#33322E", "#B0ACA4")
                    : item is "max" or "ultra" ? Badge("⚠ Uses limits much faster", "#3A2E1A", "#E0B866") : null))));
        }
        var models = ChatModelSelector.ItemsSource?.Cast<object>().ToList() ?? [];
        if (models.Count > 1)
            menu.Items.Add(Opens(menu, SubmenuHeader("More models", null), models.Select(item => Choice(ChatModelSelector, item))));
        else
            menu.Items.Add(new MenuItem { Header = "No model list yet — the chat has not loaded one", IsEnabled = false });
        menu.ShowAt(ChatModelButton);
    }

    /// <summary>"⚡ 1.5x speed · More usage", like the design; only when the model (on Auto, any offered model) has a faster tier.</summary>
    private MenuItem? SpeedRow()
    {
        if (Chat is not { } chat || _pickerFor is not { } kind)
            return null;
        var offered = ChatModelSelector.SelectedItem is ModelOption model ? [model] : chat.Offered(kind);
        if (!offered.Any(option => option.FastTier is not null))
            return null;
        var on = chat.Fast(kind);
        var row = new MenuItem
        {
            Header = MenuRow("⚡ 1.5x speed", on, null),
            [ToolTip.TipProperty] = kind == AgentKind.Claude
                ? "Claude fast mode: billed to usage credits. On Team or Enterprise an Owner must turn it on, or Claude reports it is unavailable."
                : "Codex's faster service tier: uses your limits faster.",
        };
        row.Click += (_, _) =>
        {
            chat.SetFast(kind, !on);
            SaveSettings();
        };
        return row;
    }

    private MenuFlyout? _sideMenu;
    private MenuItem? _sideRow;

    /// <summary>A main-menu row that opens its list in a second menu beside the first, on hover or click.</summary>
    private MenuItem Opens(MenuFlyout parent, Control header, IEnumerable<MenuItem> choices)
    {
        var row = new MenuItem { Header = header, StaysOpenOnClick = true };
        void Show()
        {
            if (_sideMenu is { IsOpen: true } && _sideRow == row)
                return;
            _sideMenu?.Hide();
            // The row whose list is open stays highlighted while the pointer is in that list.
            _sideRow?.Classes.Remove("open");
            row.Classes.Add("open");
            _sideRow = row;
            var list = new MenuFlyout { Placement = PlacementMode.RightEdgeAlignedTop, HorizontalOffset = 6 };
            foreach (var choice in choices)
            {
                choice.Click += (_, _) => parent.Hide();
                list.Items.Add(choice);
            }
            list.Closed += (_, _) => row.Classes.Remove("open");
            _sideMenu = list;
            list.ShowAt(row);
        }
        row.PointerEntered += (_, _) => Show();
        row.Click += (_, _) => Show();
        return row;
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

    private static Border Badge(string text, string back, string ink) => new()
    {
        Background = Brush.Parse(back), CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 1), Margin = new Thickness(8, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = text, FontSize = 11, Foreground = Brush.Parse(ink) },
    };

    private static MenuItem Choice(ComboBox owner, object item, Control? badge = null)
    {
        var row = new MenuItem { Header = MenuRow(item, Equals(owner.SelectedItem, item), badge) };
        row.Click += (_, _) => owner.SelectedItem = item;
        return row;
    }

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
        text.Width = 250; // one width for every row, with or without a badge, so labels and checks line up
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
