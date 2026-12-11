using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace AiTaskRelay.Desktop;

/// <summary>
/// Shows agent replies with the little markdown they use: **bold**, `code` and # headings. Everything else stays plain text.
/// shortcut: no tables, links or nested emphasis; switch to a markdown control if replies need them.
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

    internal static IReadOnlyList<(string Text, bool Bold, bool Code)> Parse(string text)
    {
        var parts = new List<(string, bool, bool)>();
        var lines = text.Replace("\r\n", "\n").Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            var heading = Heading().Match(line);
            if (heading.Success)
                parts.Add((heading.Groups[1].Value, true, false));
            else
                foreach (Match token in Inline().Matches(line))
                    parts.Add(token.Groups["bold"].Success ? (token.Groups["bold"].Value, true, false)
                        : token.Groups["code"].Success ? (token.Groups["code"].Value, false, true)
                        : (token.Value, false, false));
            if (index < lines.Length - 1)
                parts.Add(("\n", false, false));
        }

        return parts;
    }

    private static void Render(SelectableTextBlock block, string? text)
    {
        var parts = Parse(text ?? "");
        if (parts.All(part => !part.Bold && !part.Code))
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
    internal static IEnumerable<Run> Runs(IReadOnlyList<(string Text, bool Bold, bool Code)> parts)
    {
        foreach (var (part, bold, code) in parts)
        {
            var run = new Run(part);
            if (bold)
                run.FontWeight = FontWeight.SemiBold;
            if (code)
            {
                run.FontFamily = Code;
                run.Foreground = CodeBrush;
            }
            yield return run;
        }
    }

    [GeneratedRegex(@"^\s{0,3}#{1,6}\s+(.+?)\s*#*\s*$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"\*\*(?<bold>[^*\n]+?)\*\*|`(?<code>[^`\n]+?)`|[^*`]+|[*`]")]
    private static partial Regex Inline();
}
