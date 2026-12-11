using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using XTerm.Buffer;
using XKey = XTerm.Input.Key;
using XMods = XTerm.Input.KeyModifiers;

namespace AiTaskRelay.Desktop;

/// <summary>
/// Draws a <see cref="TerminalSession"/>'s screen and sends what you type to its shell. Ctrl+C copies a selection or interrupts,
/// Ctrl+V pastes, the wheel scrolls back, dragging selects. Resizing the control resizes the pseudo console.
/// shortcut: mouse events are not reported to full-screen programs (wheel and drag always scroll and select); add
/// GenerateMouseEvent when a program needs mouse input.
/// </summary>
internal sealed class TerminalView : Control
{
    private static readonly Typeface Font = new("Cascadia Mono, Consolas, Courier New");
    private static readonly Typeface BoldFont = new(Font.FontFamily, FontStyle.Normal, FontWeight.Bold);
    private const double FontSize = 12.5;
    private const double Pad = 8;
    private static readonly IBrush SelectionBrush = new SolidColorBrush(Color.FromArgb(0x70, 0x3A, 0x6E, 0xA5));
    private const int Background = 0x0F1214;
    private const int Foreground = 0xC9CED4;
    private TerminalSession? _session;
    private Size _cell;
    private (int Row, int Col)? _anchor, _end; // selection, in absolute buffer rows
    private bool _redrawQueued;

    public TerminalView()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Ibeam);
        var probe = new FormattedText("W", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Font, FontSize, null);
        _cell = new Size(Math.Max(1, probe.WidthIncludingTrailingWhitespace), Math.Ceiling(probe.Height));
    }

    public TerminalSession? Session
    {
        get => _session;
        set
        {
            if (_session == value)
                return;
            if (_session is not null)
                _session.Changed -= QueueRedraw;
            _session = value;
            _anchor = _end = null;
            if (value is not null)
            {
                value.Changed += QueueRedraw;
                FitToSize(Bounds.Size);
            }
            InvalidateVisual();
        }
    }

    /// <summary>The visible screen as text, one line per row, for tests and accessibility.</summary>
    public string ScreenText => _session is null ? "" : ScreenTextOf(_session.Screen);

    internal static string ScreenTextOf(XTerm.Terminal screen) => string.Join("\n",
        Enumerable.Range(screen.Buffer.YDisp, screen.Rows).Select(row => screen.Buffer.Lines[row]?.TranslateToString(true, 0, screen.Cols) ?? ""));

    private void QueueRedraw()
    {
        if (_redrawQueued)
            return;
        _redrawQueued = true;
        Dispatcher.UIThread.Post(() => { _redrawQueued = false; InvalidateVisual(); }, DispatcherPriority.Render);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs args)
    {
        base.OnSizeChanged(args);
        FitToSize(args.NewSize);
    }

    private void FitToSize(Size size)
    {
        if (size.Width > 0 && size.Height > 0)
            _session?.Resize((int)((size.Width - 2 * Pad) / _cell.Width), (int)((size.Height - 2 * Pad) / _cell.Height));
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brush(Background), new Rect(Bounds.Size));
        if (_session is not { } session)
            return;
        var screen = session.Screen;
        var buffer = screen.Buffer;
        var (start, end) = Ordered();
        for (var row = 0; row < screen.Rows; row++)
        {
            var absolute = buffer.YDisp + row;
            if (absolute >= buffer.Lines.Length || buffer.Lines[absolute] is not { } line)
                break;
            var y = Pad + row * _cell.Height;
            for (var col = 0; col < Math.Min(screen.Cols, line.Length);)
            {
                var cell = line[col];
                var (fg, bg) = CellColors(screen, cell.Attributes);
                var selected = _anchor is not null && Selected(absolute, col, start, end);
                // A run of cells with one style is drawn as one string; a wide character is drawn on its own so columns stay aligned.
                var text = new StringBuilder();
                var first = col;
                do
                {
                    var next = line[col];
                    text.Append(next.Width == 0 ? "" : next.Content.Length == 0 ? " " : next.Content);
                    col += Math.Max(1, next.Width);
                    if (next.Width > 1)
                        break;
                } while (col < Math.Min(screen.Cols, line.Length) && line[col].Width == 1 && SameStyle(line[col].Attributes, cell.Attributes)
                    && (_anchor is not null && Selected(absolute, col, start, end)) == selected);
                var rect = new Rect(Pad + first * _cell.Width, y, (col - first) * _cell.Width, _cell.Height);
                if (bg != Background || selected)
                    context.FillRectangle(selected ? SelectionBrush : Brush(bg), rect);
                if (cell.Attributes.IsInvisible() || text.ToString().Trim().Length == 0)
                    continue;
                var formatted = new FormattedText(text.ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    cell.Attributes.IsBold() ? BoldFont : Font, FontSize, Brush(fg));
                if (cell.Attributes.IsUnderline())
                    formatted.SetTextDecorations(TextDecorations.Underline);
                context.DrawText(formatted, rect.TopLeft);
            }
        }
        if (screen.CursorVisible && buffer.YBase == buffer.YDisp)
        {
            var cursor = new Rect(Pad + buffer.X * _cell.Width, Pad + buffer.Y * _cell.Height, _cell.Width, _cell.Height);
            if (IsFocused)
                context.FillRectangle(new SolidColorBrush(Color.FromArgb(0xA0, 0xE3, 0xE7, 0xEB)), cursor);
            else
                context.DrawRectangle(new Pen(Brush(Foreground)), cursor.Deflate(0.5));
        }
    }

    private static bool SameStyle(AttributeData a, AttributeData b) => a.Equals(b);

    /// <summary>The cell's colors as 0xRRGGBB, after the palette, the defaults and inverse video.</summary>
    internal static (int Fg, int Bg) CellColors(XTerm.Terminal screen, AttributeData attributes)
    {
        var fg = Resolve(screen, attributes.GetFgColorKind(), attributes.GetFgColor(), Foreground);
        var bg = Resolve(screen, attributes.GetBgColorKind(), attributes.GetBgColor(), Background);
        return attributes.IsInverse() ? (bg, fg) : (fg, bg);
    }

    private static int Resolve(XTerm.Terminal screen, XTerm.Common.ColorMode kind, int color, int fallback) => kind switch
    {
        XTerm.Common.ColorMode.RGB => color & 0xFFFFFF,
        XTerm.Common.ColorMode.Palette16 or XTerm.Common.ColorMode.Palette256 when color is >= 0 and < 256 => screen.Colors[color] & 0xFFFFFF,
        _ => fallback,
    };

    private static readonly Dictionary<int, IBrush> Brushes = [];

    private static IBrush Brush(int rgb)
    {
        if (!Brushes.TryGetValue(rgb, out var brush))
            Brushes[rgb] = brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        return brush;
    }

    // ── selection ──

    private ((int Row, int Col) Start, (int Row, int Col) End) Ordered() =>
        _anchor is not { } a || _end is not { } b ? default : a.CompareTo(b) <= 0 ? (a, b) : (b, a);

    private static bool Selected(int row, int col, (int Row, int Col) start, (int Row, int Col) end) =>
        (row, col).CompareTo(start) >= 0 && (row, col).CompareTo(end) <= 0;

    public string SelectedText => _session is null || _anchor is null || _anchor == _end ? "" : SelectionText(_session.Screen, Ordered().Start, Ordered().End);

    /// <summary>The text between two cells, inclusive; wrapped rows join without a line break.</summary>
    internal static string SelectionText(XTerm.Terminal screen, (int Row, int Col) start, (int Row, int Col) end)
    {
        var text = new StringBuilder();
        for (var row = start.Row; row <= end.Row && row < screen.Buffer.Lines.Length; row++)
        {
            var line = screen.Buffer.Lines[row];
            var from = row == start.Row ? start.Col : 0;
            var to = row == end.Row ? end.Col + 1 : screen.Cols;
            if (row > start.Row && line?.IsWrapped != true)
                text.Append(Environment.NewLine);
            text.Append(line?.TranslateToString(row != end.Row || to >= screen.Cols, from, Math.Min(to, screen.Cols)) ?? "");
        }
        return text.ToString();
    }

    private (int Row, int Col) CellAt(Point point)
    {
        var screen = _session!.Screen;
        var row = Math.Clamp((int)((point.Y - Pad) / _cell.Height), 0, screen.Rows - 1);
        var col = Math.Clamp((int)((point.X - Pad) / _cell.Width), 0, screen.Cols - 1);
        return (screen.Buffer.YDisp + row, col);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs args)
    {
        base.OnPointerPressed(args);
        Focus();
        if (_session is null || !args.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        _anchor = _end = CellAt(args.GetPosition(this));
        args.Pointer.Capture(this);
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs args)
    {
        base.OnPointerMoved(args);
        if (_session is null || _anchor is null || args.Pointer.Captured != this)
            return;
        _end = CellAt(args.GetPosition(this));
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs args)
    {
        base.OnPointerReleased(args);
        args.Pointer.Capture(null);
        if (_anchor == _end)
            _anchor = _end = null; // a click without a drag selects nothing
        InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs args)
    {
        base.OnPointerWheelChanged(args);
        if (_session is not { } session)
            return;
        if (session.Screen.IsAlternateBufferActive) // full-screen programs have no scrollback; the wheel moves their cursor
            session.Send(session.Screen.GenerateKeyInput(args.Delta.Y > 0 ? XKey.UpArrow : XKey.DownArrow, XMods.None));
        else
            session.Screen.ScrollLines(-(int)Math.Round(args.Delta.Y * 3));
        InvalidateVisual();
        args.Handled = true;
    }

    // ── keyboard ──

    protected override void OnGotFocus(GotFocusEventArgs args) { base.OnGotFocus(args); InvalidateVisual(); }
    protected override void OnLostFocus(Avalonia.Interactivity.RoutedEventArgs args) { base.OnLostFocus(args); InvalidateVisual(); }

    protected override void OnTextInput(TextInputEventArgs args)
    {
        base.OnTextInput(args);
        if (string.IsNullOrEmpty(args.Text) || _session is null)
            return;
        Type(args.Text);
        args.Handled = true;
    }

    protected override async void OnKeyDown(KeyEventArgs args)
    {
        base.OnKeyDown(args);
        if (_session is not { } session)
            return;
        var ctrl = args.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = args.KeyModifiers.HasFlag(KeyModifiers.Shift);
        args.Handled = true;
        if (ctrl && args.Key == Key.C && SelectedText is { Length: > 0 } selection)
        {
            _anchor = _end = null;
            InvalidateVisual();
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                await clipboard.SetTextAsync(selection);
            return;
        }
        if ((ctrl && args.Key == Key.V) || (shift && args.Key == Key.Insert))
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard && await clipboard.TryGetTextAsync() is { Length: > 0 } text)
            {
                ToBottom();
                session.Screen.Paste(text); // DataReceived sends it, bracketed when the shell asked for it
            }
            return;
        }
        if (shift && args.Key is Key.PageUp or Key.PageDown && !session.Screen.IsAlternateBufferActive)
        {
            session.Screen.ScrollLines((args.Key == Key.PageUp ? -1 : 1) * (session.Screen.Rows - 1));
            InvalidateVisual();
            return;
        }
        if (KeyInput(session.Screen, args.Key, args.KeyModifiers) is { } input)
            Type(input);
        else
            args.Handled = false; // printable keys arrive as TextInput
    }

    /// <summary>Sends input to the shell, as if typed. Used by keys, and by the Run button for a whole command.</summary>
    public void Type(string text)
    {
        if (_session is not { } session)
            return;
        ToBottom();
        if (!session.Running)
        {
            if (text.Contains('\r'))
                StartRequested?.Invoke();
            return;
        }
        session.Send(text);
    }

    /// <summary>Raised when Enter is pressed in a terminal whose shell has ended.</summary>
    public event Action? StartRequested;

    private void ToBottom()
    {
        _anchor = _end = null;
        _session?.Screen.ScrollToBottom();
        InvalidateVisual();
    }

    /// <summary>What a key sends, or null for a key that types a character (it arrives as text input).</summary>
    internal static string? KeyInput(XTerm.Terminal screen, Key key, KeyModifiers modifiers)
    {
        var mods = (modifiers.HasFlag(KeyModifiers.Shift) ? XMods.Shift : XMods.None)
            | (modifiers.HasFlag(KeyModifiers.Alt) ? XMods.Alt : XMods.None)
            | (modifiers.HasFlag(KeyModifiers.Control) ? XMods.Control : XMods.None);
        if (modifiers == KeyModifiers.Control && key is >= Key.A and <= Key.Z)
            return ((char)(key - Key.A + 1)).ToString(); // Ctrl+C is ETX, which the pseudo console turns into an interrupt
        XKey? special = key switch
        {
            Key.Enter => XKey.Enter, Key.Tab => XKey.Tab, Key.Back => XKey.Backspace, Key.Escape => XKey.Escape,
            Key.Up => XKey.UpArrow, Key.Down => XKey.DownArrow, Key.Left => XKey.LeftArrow, Key.Right => XKey.RightArrow,
            Key.Home => XKey.Home, Key.End => XKey.End, Key.PageUp => XKey.PageUp, Key.PageDown => XKey.PageDown,
            Key.Insert => XKey.Insert, Key.Delete => XKey.Delete,
            >= Key.F1 and <= Key.F12 => XKey.F1 + (key - Key.F1),
            _ => null,
        };
        if (special is { } xkey)
            return screen.GenerateKeyInput(xkey, mods);
        if (modifiers.HasFlag(KeyModifiers.Alt) && key is >= Key.A and <= Key.Z)
            return "\x1b" + (char)('a' + (key - Key.A));
        return null;
    }
}
