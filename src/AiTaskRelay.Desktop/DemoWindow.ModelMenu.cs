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
        menu.Items.Add(new MenuItem { Header = MenuRow(current, true), IsHitTestVisible = false });
        menu.Items.Add(new Separator());
        if (ChatEffortPicker.IsVisible && ChatEffortSelector.ItemsSource is IEnumerable<string> efforts && efforts.Any())
        {
            var effort = new MenuItem { Header = SubmenuHeader("Effort", ComposerMenu.Label.Convert(ChatEffortSelector.SelectedItem, typeof(string), null, null) as string) };
            foreach (var item in efforts)
                effort.Items.Add(Choice(ChatEffortSelector, item));
            menu.Items.Add(effort);
        }
        var models = new MenuItem { Header = SubmenuHeader("More models", null) };
        foreach (var item in ChatModelSelector.ItemsSource?.Cast<object>() ?? [])
            models.Items.Add(Choice(ChatModelSelector, item));
        menu.Items.Add(models);
        menu.ShowAt(ChatModelButton);
    }

    private static MenuItem Choice(ComboBox owner, object item)
    {
        var row = new MenuItem { Header = MenuRow(item, Equals(owner.SelectedItem, item)) };
        row.Click += (_, _) => owner.SelectedItem = item;
        return row;
    }

    private static Control SubmenuHeader(string text, string? value) => new DockPanel
    {
        MinWidth = 190,
        Children =
        {
            new TextBlock { Text = value ?? "", Foreground = Brush.Parse("#8F8B84"), [DockPanel.DockProperty] = Dock.Right, Margin = new Thickness(12, 0, 0, 0) },
            new TextBlock { Text = text },
        },
    };

    /// <summary>Bold label, dim description, check on the selected one — the same row as the other composer menus.</summary>
    private static Control MenuRow(object? item, bool selected)
    {
        var description = ComposerMenu.Description.Convert(item, typeof(string), null, null) as string;
        var text = new StackPanel { Spacing = 2, Width = 200 };
        text.Children.Add(new TextBlock { Text = ComposerMenu.Label.Convert(item, typeof(string), null, null) as string, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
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
