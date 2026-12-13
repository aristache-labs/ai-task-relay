using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia;
using Avalonia.VisualTree;

namespace AiTaskRelay.Desktop;

/// <summary>
/// A virtualized transcript whose rows are never selected: clicks, drags and arrow keys leave text selection
/// (and Ctrl+C) to the message text, and the keys only move focus between rows.
/// </summary>
public sealed class TranscriptListBox : ListBox
{
    private const int PageRows = 5;

    protected override Type StyleKeyOverride => typeof(ListBox);

    public TranscriptListBox()
    {
        // Safety net for any path that still selects a row, such as focus changes.
        SelectionChanged += (_, _) =>
        {
            if (SelectedIndex >= 0)
                SelectedIndex = -1;
        };
    }

    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey) => new TranscriptItem();

    protected override bool NeedsContainerOverride(object? item, int index, out object? recycleKey) =>
        NeedsContainer<TranscriptItem>(item, out recycleKey);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || ItemCount == 0)
        {
            // Ctrl+A would select every row; leave it to a focused message's own text selection.
            if (e.Key == Key.A && e.KeyModifiers == KeyModifiers.Control)
                return;
            base.OnKeyDown(e);
            return;
        }

        var current = FocusedRow();
        var target = e.Key switch
        {
            Key.Down => current + 1,
            Key.Up => current < 0 ? 0 : current - 1,
            Key.PageDown => current + PageRows,
            Key.PageUp => current - PageRows,
            Key.Home => 0,
            Key.End => ItemCount - 1,
            _ => int.MinValue,
        };
        if (target == int.MinValue)
        {
            base.OnKeyDown(e);
            return;
        }

        e.Handled = true;
        target = Math.Clamp(target, 0, ItemCount - 1);
        if (e.Key == Key.Home && this.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is { } viewer)
        {
            // Index 0 has a known offset, even when the virtual panel is still estimating the extent.
            viewer.Offset = new Vector(viewer.Offset.X, 0);
            UpdateLayout();
        }
        else
            ScrollIntoView(target);
        ContainerFromIndex(target)?.Focus(NavigationMethod.Directional);
    }

    private int FocusedRow()
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
        for (; focused is not null && focused != this; focused = focused.GetVisualParent())
            if (focused is TranscriptItem row)
                return IndexFromContainer(row);
        return -1;
    }
}

/// <summary>A row that takes keyboard focus but never selects itself from a pointer press.</summary>
public sealed class TranscriptItem : ListBoxItem
{
    protected override Type StyleKeyOverride => typeof(ListBoxItem);

    public TranscriptItem() =>
        // Clicking a button inside a row (expand a step, Undo) focuses it, and focus asks the list to scroll it into view.
        // An opened step is often taller than the window, so that scroll jumped the chat; the row is already where the user clicked.
        AddHandler(RequestBringIntoViewEvent, (_, args) =>
        {
            if (args.TargetObject != this && args.TargetObject is Button or ToggleButton)
                args.Handled = true;
        });

    private SelectableTextBlock? _selecting;
    private int _anchor;

    // A press the message text did not take (the bubble's padding, the gap around it) starts a selection in that text,
    // clamped to its nearest character, like a press on the text itself.
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || MessageText(e) is not { } block)
            return;
        _selecting = block;
        _anchor = PositionAt(block, e);
        block.SelectionStart = block.SelectionEnd = _anchor;
        block.Focus(NavigationMethod.Pointer);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (_selecting is { } block)
            (block.SelectionStart, block.SelectionEnd) = (_anchor, PositionAt(block, e));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_selecting is null)
            return;
        _selecting = null;
        e.Pointer.Capture(null);
    }

    // The text block nearest the press (a reply can be several: prose and code blocks), by vertical distance.
    private SelectableTextBlock? MessageText(PointerEventArgs e) =>
        this.GetVisualDescendants().OfType<SelectableTextBlock>().Where(block => block.Classes.Contains("message") && block.IsEffectivelyVisible)
            .MinBy(block =>
            {
                var y = e.GetPosition(block).Y;
                return y < 0 ? -y : y > block.Bounds.Height ? y - block.Bounds.Height : 0;
            });

    private static int PositionAt(SelectableTextBlock block, PointerEventArgs e)
    {
        var point = e.GetPosition(block);
        var inside = new Point(Math.Clamp(point.X - block.Padding.Left, 0, Math.Max(0, block.TextLayout.WidthIncludingTrailingWhitespace)),
            Math.Clamp(point.Y - block.Padding.Top, 0, Math.Max(0, block.TextLayout.Height - 1)));
        return block.TextLayout.HitTestPoint(inside).TextPosition;
    }
}
