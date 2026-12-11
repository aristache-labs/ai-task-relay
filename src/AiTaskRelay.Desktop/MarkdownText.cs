using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace AiTaskRelay.Desktop;

/// <summary>
/// Shows agent replies with the little markdown they use: **bold**, `code`, # headings and | tables |. Everything else stays plain text.
/// [label](target) links are clickable (see <see cref="LinkActions"/>).
/// shortcut: tables are aligned monospace text (a long row wraps), and there is no nested emphasis; switch to a markdown control if replies need it.
/// </summary>
public static partial class MarkdownText
{
    public static readonly AttachedProperty<string?> TextProperty =
        AvaloniaProperty.RegisterAttached<SelectableTextBlock, string?>("Text", typeof(MarkdownText));

    private static readonly FontFamily Code = new("Consolas");
    private static readonly IBrush CodeBrush = new SolidColorBrush(Color.Parse("#9FE3C8"));

    static MarkdownText() => TextProperty.Changed.AddClassHandler<SelectableTextBlock>((block, _) => Render(block, block.GetValue(TextProperty)));

    public static string? GetText(SelectableTextBlock block) => block.GetValue(TextProperty);

    public static void SetText(SelectableTextBlock block, string? value) => block.SetValue(TextProperty, value);

    internal static IReadOnlyList<(string Text, bool Bold, bool Code, bool Table, string? Link)> Parse(string text)
    {
        var parts = new List<(string, bool, bool, bool, string?)>();
        var lines = text.Replace("\r\n", "\n").Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            var heading = Heading().Match(line);
            if (TableRow().IsMatch(line) && index + 1 < lines.Length && TableRule().IsMatch(lines[index + 1]))
            {
                var end = index + 2;
                while (end < lines.Length && TableRow().IsMatch(lines[end]))
                    end++;
                AddTable(parts, lines[index], lines[(index + 2)..end]);
                index = end - 1;
            }
            else if (heading.Success)
                parts.Add((heading.Groups[1].Value, true, false, false, null));
            else
                foreach (Match token in Inline().Matches(line))
                    parts.Add(token.Groups["label"].Success ? (token.Groups["label"].Value, false, false, false, token.Groups["link"].Value)
                        : token.Groups["bold"].Success ? (token.Groups["bold"].Value, true, false, false, null)
                        : token.Groups["code"].Success ? (token.Groups["code"].Value, false, true, false, null)
                        : (token.Value, false, false, false, null));
            if (index < lines.Length - 1)
                parts.Add(("\n", false, false, false, null));
        }

        return parts;
    }

    /// <summary>A table as aligned monospace rows: the header bold, then a rule, then each row. Cell markup (** and `) is dropped.</summary>
    private static void AddTable(List<(string, bool, bool, bool, string?)> parts, string header, IReadOnlyList<string> rows)
    {
        var table = new[] { header }.Concat(rows).Select(Cells).ToList();
        var columns = table.Max(cells => cells.Count);
        var widths = Enumerable.Range(0, columns).Select(column => table.Max(cells => column < cells.Count ? cells[column].Length : 0)).ToList();
        string Row(List<string> cells) => string.Join(" │ ", widths.Select((width, column) => (column < cells.Count ? cells[column] : "").PadRight(width))).TrimEnd();
        parts.Add((Row(table[0]), true, false, true, null));
        parts.Add(("\n" + string.Join("─┼─", widths.Select(width => new string('─', width))), false, false, true, null));
        foreach (var cells in table.Skip(1))
            parts.Add(("\n" + Row(cells), false, false, true, null));
    }

    private static List<string> Cells(string row) =>
        row.Trim().Trim('|').Split('|').Select(cell => cell.Replace("**", "").Replace("`", "").Trim()).ToList();

    private static readonly IBrush LinkBrush = new SolidColorBrush(Color.Parse("#7FB4F5"));

    // Where each link sits in a block's text, for hit-testing clicks; a link is a plain underlined run so it keeps the line's font.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SelectableTextBlock, List<(int Start, int End, string Target)>> Links = new();

    private static void Render(SelectableTextBlock block, string? text)
    {
        var parts = Parse(text ?? "");
        var links = Links.GetValue(block, Attach);
        links.Clear();
        if (parts.All(part => !part.Bold && !part.Code && !part.Table && part.Link is null))
        {
            // Plain text keeps the simple Text path, which selection and copy use.
            block.Inlines?.Clear();
            block.Text = text;
            return;
        }

        block.Text = null;
        block.Inlines ??= [];
        block.Inlines.Clear();
        var offset = 0;
        foreach (var (run, part) in Runs(parts).Zip(parts))
        {
            if (part.Link is { } target)
                links.Add((offset, offset + part.Text.Length, target));
            offset += part.Text.Length;
            block.Inlines.Add(run);
        }
    }

    private static List<(int, int, string)> Attach(SelectableTextBlock block)
    {
        // Handled too: the block takes the press for text selection.
        block.AddHandler(Avalonia.Input.InputElement.PointerReleasedEvent, (_, args) =>
        {
            if (args.InitialPressMouseButton == Avalonia.Input.MouseButton.Left && LinkAt(block, args.GetPosition(block)) is { } target &&
                string.IsNullOrEmpty(block.SelectedText))
                LinkActions.Open(target);
        }, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        // Over a link, the link's menu replaces the block's own Copy menu, so only one popup opens.
        block.AddHandler(Control.ContextRequestedEvent, (_, args) =>
        {
            if (args.TryGetPosition(block, out var point) && LinkAt(block, point) is { } target)
            {
                args.Handled = true;
                LinkActions.Menu(target, block).Open(block);
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel | Avalonia.Interactivity.RoutingStrategies.Bubble);
        block.PointerMoved += (_, args) =>
        {
            var target = LinkAt(block, args.GetPosition(block));
            block.Cursor = target is null ? null : new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
            ToolTip.SetTip(block, target);
        };
        return [];
    }

    private static string? LinkAt(SelectableTextBlock block, Point point)
    {
        if (!Links.TryGetValue(block, out var links) || links.Count == 0)
            return null;
        var hit = block.TextLayout.HitTestPoint(point - new Point(block.Padding.Left, block.Padding.Top));
        if (!hit.IsInside)
            return null;
        var index = hit.TextPosition;
        return links.FirstOrDefault(link => index >= link.Start && index < link.End).Target;
    }

    /// <summary>Only code runs get their own font and colour; setting Foreground to null would make the text invisible.</summary>
    internal static IEnumerable<Inline> Runs(IReadOnlyList<(string Text, bool Bold, bool Code, bool Table, string? Link)> parts)
    {
        foreach (var (part, bold, code, table, link) in parts)
        {
            var run = new Run(part);
            if (link is not null)
            {
                run.Foreground = LinkBrush;
                run.TextDecorations = TextDecorations.Underline;
            }
            if (bold)
                run.FontWeight = FontWeight.SemiBold;
            if (table)
                run.FontFamily = Code;
            if (code)
            {
                run.FontFamily = Code;
                run.Foreground = CodeBrush;
            }
            yield return run;
        }
    }

    [GeneratedRegex(@"^\s*\|.*\|\s*$")]
    private static partial Regex TableRow();

    [GeneratedRegex(@"^\s*\|?\s*:?-+:?\s*(\|\s*:?-+:?\s*)*\|?\s*$")]
    private static partial Regex TableRule();

    [GeneratedRegex(@"^\s{0,3}#{1,6}\s+(.+?)\s*#*\s*$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"\[(?<label>[^\]\n]+)\]\((?<link>[^)\s]+)\)|\*\*(?<bold>[^*\n]+?)\*\*|`(?<code>[^`\n]+?)`|[^*`\[]+|[*`\[]")]
    private static partial Regex Inline();
}
