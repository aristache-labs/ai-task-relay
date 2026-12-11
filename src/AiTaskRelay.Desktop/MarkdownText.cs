using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace AiTaskRelay.Desktop;

/// <summary>
/// Shows agent replies with the little markdown they use: **bold**, `code`, # headings and | tables |. Everything else stays plain text.
/// shortcut: tables are aligned monospace text (a long row wraps), and there are no links or nested emphasis; switch to a markdown control if replies need them.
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

    internal static IReadOnlyList<(string Text, bool Bold, bool Code, bool Table)> Parse(string text)
    {
        var parts = new List<(string, bool, bool, bool)>();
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
                parts.Add((heading.Groups[1].Value, true, false, false));
            else
                foreach (Match token in Inline().Matches(line))
                    parts.Add(token.Groups["bold"].Success ? (token.Groups["bold"].Value, true, false, false)
                        : token.Groups["code"].Success ? (token.Groups["code"].Value, false, true, false)
                        : (token.Value, false, false, false));
            if (index < lines.Length - 1)
                parts.Add(("\n", false, false, false));
        }

        return parts;
    }

    /// <summary>A table as aligned monospace rows: the header bold, then a rule, then each row. Cell markup (** and `) is dropped.</summary>
    private static void AddTable(List<(string, bool, bool, bool)> parts, string header, IReadOnlyList<string> rows)
    {
        var table = new[] { header }.Concat(rows).Select(Cells).ToList();
        var columns = table.Max(cells => cells.Count);
        var widths = Enumerable.Range(0, columns).Select(column => table.Max(cells => column < cells.Count ? cells[column].Length : 0)).ToList();
        string Row(List<string> cells) => string.Join(" │ ", widths.Select((width, column) => (column < cells.Count ? cells[column] : "").PadRight(width))).TrimEnd();
        parts.Add((Row(table[0]), true, false, true));
        parts.Add(("\n" + string.Join("─┼─", widths.Select(width => new string('─', width))), false, false, true));
        foreach (var cells in table.Skip(1))
            parts.Add(("\n" + Row(cells), false, false, true));
    }

    private static List<string> Cells(string row) =>
        row.Trim().Trim('|').Split('|').Select(cell => cell.Replace("**", "").Replace("`", "").Trim()).ToList();

    private static void Render(SelectableTextBlock block, string? text)
    {
        var parts = Parse(text ?? "");
        if (parts.All(part => !part.Bold && !part.Code && !part.Table))
        {
            // Plain text keeps the simple Text path, which selection and copy use.
            block.Inlines?.Clear();
            block.Text = text;
            return;
        }

        block.Text = null;
        block.Inlines ??= [];
        block.Inlines.Clear();
        foreach (var run in Runs(parts))
            block.Inlines.Add(run);
    }

    /// <summary>Only code runs get their own font and colour; setting Foreground to null would make the text invisible.</summary>
    internal static IEnumerable<Run> Runs(IReadOnlyList<(string Text, bool Bold, bool Code, bool Table)> parts)
    {
        foreach (var (part, bold, code, table) in parts)
        {
            var run = new Run(part);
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

    [GeneratedRegex(@"\*\*(?<bold>[^*\n]+?)\*\*|`(?<code>[^`\n]+?)`|[^*`]+|[*`]")]
    private static partial Regex Inline();
}
