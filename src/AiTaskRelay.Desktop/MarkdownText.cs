using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace AiTaskRelay.Desktop;

/// <summary>
/// Shows agent replies with the little markdown they use: **bold**, `code`, # headings and | tables |. Everything else stays plain text.
/// [label](target) links are clickable (see <see cref="Open"/>).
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

    private static void Render(SelectableTextBlock block, string? text)
    {
        var parts = Parse(text ?? "");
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
        foreach (var run in Runs(parts))
        {
            // A link is a small control inside the text: give it the message's own font so it sits level with its words.
            if (run is InlineUIContainer { Child: TextBlock link })
            {
                link.Bind(TextBlock.FontSizeProperty, block.GetObservable(TextBlock.FontSizeProperty));
                link.Bind(TextBlock.FontFamilyProperty, block.GetObservable(TextBlock.FontFamilyProperty));
            }
            block.Inlines.Add(run);
        }
    }

    /// <summary>Only code runs get their own font and colour; setting Foreground to null would make the text invisible.</summary>
    internal static IEnumerable<Inline> Runs(IReadOnlyList<(string Text, bool Bold, bool Code, bool Table, string? Link)> parts)
    {
        foreach (var (part, bold, code, table, link) in parts)
        {
            if (link is not null)
            {
                yield return Link(part, link);
                continue;
            }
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

    private static readonly IBrush LinkBrush = new SolidColorBrush(Color.Parse("#7FB4F5"));

    private static Inline Link(string label, string target)
    {
        var text = new TextBlock
        {
            Text = label, Foreground = LinkBrush, TextDecorations = TextDecorations.Underline, Padding = default, Margin = default,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        ToolTip.SetTip(text, target);
        text.PointerReleased += (_, args) =>
        {
            args.Handled = true;
            Open(target);
        };
        // Baseline keeps the link on the same line as the text around it; TextBottom lifted it and made the line taller.
        return new InlineUIContainer(text) { BaselineAlignment = BaselineAlignment.Baseline };
    }

    /// <summary>
    /// Web links open in the browser. A file link (with an optional :line suffix) is shown selected in Explorer rather than
    /// opened: the agent wrote the link, and opening a .js, .bat or .exe would run it.
    /// </summary>
    internal static void Open(string target)
    {
        try
        {
            if (Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                return;
            }
            if (FilePath(target) is { } path)
                System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    /// <summary>The existing local file a link names, without its ":16" or ":16:3" suffix; null for anything else.</summary>
    internal static string? FilePath(string target)
    {
        var path = LineSuffix().Replace(Uri.UnescapeDataString(target.StartsWith("file:///", StringComparison.OrdinalIgnoreCase) ? target[8..] : target), "");
        if (!Path.IsPathFullyQualified(path) || path.Contains('"'))
            return null;
        path = Path.GetFullPath(path);
        return File.Exists(path) || Directory.Exists(path) ? path : null;
    }

    [GeneratedRegex(@"(:\d+){1,2}$")]
    private static partial Regex LineSuffix();

    [GeneratedRegex(@"^\s*\|.*\|\s*$")]
    private static partial Regex TableRow();

    [GeneratedRegex(@"^\s*\|?\s*:?-+:?\s*(\|\s*:?-+:?\s*)*\|?\s*$")]
    private static partial Regex TableRule();

    [GeneratedRegex(@"^\s{0,3}#{1,6}\s+(.+?)\s*#*\s*$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"\[(?<label>[^\]\n]+)\]\((?<link>[^)\s]+)\)|\*\*(?<bold>[^*\n]+?)\*\*|`(?<code>[^`\n]+?)`|[^*`\[]+|[*`\[]")]
    private static partial Regex Inline();
}
