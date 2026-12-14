using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace AiTaskRelay.Desktop;

/// <summary>
/// Shows agent replies with the little markdown they use: **bold**, `code`, # headings and | tables |. Everything else stays plain text.
/// [label](target) links are clickable (see <see cref="LinkActions"/>).
/// In chat replies tables are grids (<see cref="Blocks"/>); elsewhere (plan card) they are aligned monospace text.
/// shortcut: no nested emphasis; switch to a markdown control if replies need it.
/// </summary>
public static partial class MarkdownText
{
    public static readonly AttachedProperty<string?> TextProperty =
        AvaloniaProperty.RegisterAttached<SelectableTextBlock, string?>("Text", typeof(MarkdownText));

    private static readonly FontFamily Code = new("Consolas");
    private static readonly IBrush CodeBrush = new SolidColorBrush(Color.Parse("#C3D0BA"));

    static MarkdownText()
    {
        TextProperty.Changed.AddClassHandler<SelectableTextBlock>((block, _) => Render(block, block.GetValue(TextProperty)));
        RowsProperty.Changed.AddClassHandler<Grid>((grid, _) => RenderTable(grid, grid.GetValue(RowsProperty)));
    }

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

    /// <summary>One piece of a reply: prose (rendered by <see cref="Parse"/>) or a command/code block shown with Copy and Run.</summary>
    public sealed record Block(string Text, bool IsCode)
    {
        /// <summary>A markdown table's cells, header row first; null for prose and code.</summary>
        public IReadOnlyList<IReadOnlyList<string>>? Rows { get; init; }
        public bool IsTable => Rows is not null;
        public bool IsProse => !IsCode && !IsTable;
    }

    public static readonly AttachedProperty<IReadOnlyList<IReadOnlyList<string>>?> RowsProperty =
        AvaloniaProperty.RegisterAttached<Grid, IReadOnlyList<IReadOnlyList<string>>?>("Rows", typeof(MarkdownText));

    public static IReadOnlyList<IReadOnlyList<string>>? GetRows(Grid grid) => grid.GetValue(RowsProperty);

    public static void SetRows(Grid grid, IReadOnlyList<IReadOnlyList<string>>? value) => grid.SetValue(RowsProperty, value);

    private static readonly IBrush RuleBrush = new SolidColorBrush(Color.Parse("#34322F"));
    private static readonly IBrush HeaderBrush = new SolidColorBrush(Color.Parse("#262523"));

    /// <summary>Lays a table out as a grid: a shaded header, a line under every row, and cells that wrap and keep inline markdown.</summary>
    private static void RenderTable(Grid grid, IReadOnlyList<IReadOnlyList<string>>? rows)
    {
        grid.Children.Clear();
        grid.RowDefinitions.Clear();
        grid.ColumnDefinitions.Clear();
        if (rows is not { Count: > 0 })
            return;
        var columns = rows.Max(row => row.Count);
        for (var c = 0; c < columns; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star) { MinWidth = 60 });
        for (var r = 0; r < rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (var c = 0; c < columns; c++)
            {
                var text = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = r == 0 ? FontWeight.SemiBold : FontWeight.Normal, Classes = { "message" } };
                SetText(text, c < rows[r].Count ? rows[r][c] : "");
                var cell = new Border
                {
                    Child = text, Padding = new Thickness(10, 7), BorderBrush = RuleBrush,
                    BorderThickness = new Thickness(c == 0 ? 0 : 1, 0, 0, r == rows.Count - 1 ? 0 : 1),
                    Background = r == 0 ? HeaderBrush : Brushes.Transparent,
                };
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }
    }

    /// <summary>
    /// Splits a reply into prose and code blocks: ``` fences, and an inline `command` (like `git checkout -- README.md`) is also
    /// shown as a block under its line, so it can be copied or run. Text without either is one prose block.
    /// </summary>
    internal static IReadOnlyList<Block> Blocks(string text)
    {
        var blocks = new List<Block>();
        var prose = new List<string>();
        var code = (List<string>?)null;
        void Flush()
        {
            if (prose.Count > 0)
                blocks.Add(new(string.Join("\n", prose), false));
            prose.Clear();
        }
        var lines = text.Replace("\r\n", "\n").Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (code is null && TableRow().IsMatch(line) && index + 1 < lines.Length && TableRule().IsMatch(lines[index + 1]))
            {
                Flush();
                var end = index + 2;
                while (end < lines.Length && TableRow().IsMatch(lines[end]))
                    end++;
                IReadOnlyList<IReadOnlyList<string>> rows = [.. new[] { line }.Concat(lines[(index + 2)..end]).Select(row => (IReadOnlyList<string>)Cells(row))];
                blocks.Add(new(string.Join("\n", lines[index..end]), false) { Rows = rows });
                index = end - 1;
                continue;
            }
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                if (code is null)
                {
                    Flush();
                    code = [];
                }
                else
                {
                    blocks.Add(new(string.Join("\n", code), true));
                    code = null;
                }
                continue;
            }
            if (code is not null)
            {
                code.Add(line);
                continue;
            }
            prose.Add(line);
            var commands = Inline().Matches(line).Where(token => token.Groups["code"].Success && IsCommand(token.Groups["code"].Value)).ToList();
            if (commands.Count == 0)
                continue;
            Flush();
            blocks.AddRange(commands.Select(command => new Block(command.Groups["code"].Value, true)));
        }
        if (code is not null)
            blocks.Add(new(string.Join("\n", code), true));
        Flush();
        return blocks;
    }

    private static readonly HashSet<string> CommandNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "git", "gh", "dotnet", "npm", "npx", "pnpm", "yarn", "bun", "deno", "node", "python", "python3", "py", "pip", "uv", "pytest",
        "cargo", "go", "make", "cmake", "docker", "kubectl", "pwsh", "powershell", "cd", "ls", "dir", "mkdir", "rm", "del", "copy",
        "move", "curl", "winget", "choco", "java", "mvn", "gradle", "Get-ChildItem", "Set-Location", "Remove-Item",
    };

    /// <summary>A shell command worth a Run button: a known program followed by arguments, or a script path like .\build.ps1 -x.</summary>
    internal static bool IsCommand(string code)
    {
        var words = code.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 2 && (CommandNames.Contains(words[0]) || words[0].StartsWith(".\\", StringComparison.Ordinal) || words[0].StartsWith("./", StringComparison.Ordinal));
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
        // `code` naming a project file becomes a link here, not in Parse, which stays independent of the open project.
        var parts = Parse(text ?? "").Select(part => part is { Code: true, Link: null } && LinkActions.ProjectFile(part.Text) is { } file
            ? part with { Link = file } : part).ToList();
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
