using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AiTaskRelay.Desktop;

/// <summary>
/// The transcript follows new output while the reader is at the end. Scrolling up stops following and shows a
/// "jump to latest" button; scrolling back to the end, or the button, follows again.
/// </summary>
public partial class DemoWindow
{
    private const double FollowSlack = 80;
    private bool _followTail = true;
    private ScrollViewer? _chatViewer;

    private ScrollViewer? ChatViewer => _chatViewer ??= HookChatViewer();

    private ScrollViewer? HookChatViewer()
    {
        if (ChatList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is not { } viewer)
            return null;
        viewer.ScrollChanged += ChatScrolled;
        return viewer;
    }

    private static bool AtEnd(ScrollViewer viewer) => viewer.Offset.Y + viewer.Viewport.Height >= viewer.Extent.Height - FollowSlack;

    private void ChatScrolled(object? sender, ScrollChangedEventArgs args)
    {
        var viewer = (ScrollViewer)sender!;
        var atEnd = AtEnd(viewer);
        if (args.OffsetDelta.Y < 0 && !atEnd)
            _followTail = false;
        else if (atEnd)
            _followTail = true;
        if (_followTail && !atEnd && (args.ExtentDelta.Y > 0 || args.ViewportDelta.Y != 0))
            viewer.ScrollToEnd();
        JumpToLatest.IsVisible = !_followTail && !atEnd;
    }

    // Let virtualized items be measured before bringing the tail into view.
    private void ScrollToLatest()
    {
        _followTail = true;
        Dispatcher.UIThread.Post(() => ChatViewer?.ScrollToEnd(), DispatcherPriority.Background);
    }

    private void JumpToLatestClicked(object? sender, RoutedEventArgs args)
    {
        JumpToLatest.IsVisible = false;
        ScrollToLatest();
    }
}
