using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AiTaskRelay.Desktop;

/// <summary>One row of a file's diff in the Changes panel: a line with its old and new numbers, or a fold of unchanged lines.</summary>
public sealed record DiffRow(string Old, string New, ToolLine Line, IReadOnlyList<DiffRow>? Folded = null)
{
    public bool IsFold => Folded is not null;
    public bool IsLine => Folded is null;
    public string FoldText => Folded is { Count: var count } ? $"⌃  {count} unmodified {(count == 1 ? "line" : "lines")}" : "";
    internal PanelFile? Owner { get; init; }
}

/// <summary>A changed file in the Changes panel. Its diff carries the whole file; long unchanged runs fold, and open on click.</summary>
public sealed partial class PanelFile : INotifyPropertyChanged
{
    /// <summary>Unchanged lines kept on each side of a change; longer runs fold.</summary>
    internal const int Context = 3;

    private readonly string _body;
    private bool _expanded;
    private IReadOnlyList<DiffRow>? _rows;

    public PanelFile(string full, string relative, string body)
    {
        Full = full;
        Relative = relative;
        _body = body;
        var slash = relative.LastIndexOf('/');
        Folder = slash < 0 ? "" : relative[..(slash + 1)];
        Name = relative[(slash + 1)..];
        foreach (var line in body.Split('\n'))
        {
            if (line.StartsWith('+')) Added++;
            else if (line.StartsWith('-')) Removed++;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public string Full { get; }
    public string Relative { get; }
    public string Folder { get; }
    public string Name { get; }
    public int Added { get; }
    public int Removed { get; }
    public string AddedText => $"+{Added}";
    public string RemovedText => $"−{Removed}";
    public bool IsBinary => _body.Length == 0;

    public bool Expanded
    {
        get => _expanded;
        set
        {
            if (_expanded == value)
                return;
            _expanded = value;
            PropertyChanged?.Invoke(this, new(nameof(Expanded)));
            PropertyChanged?.Invoke(this, new(nameof(Rows)));
        }
    }

    /// <summary>Built once the file is first opened.</summary>
    public IReadOnlyList<DiffRow> Rows => _expanded ? _rows ??= Fold(Parse(_body)) : [];

    internal void Unfold(DiffRow fold)
    {
        if (_rows is null || fold.Folded is not { } hidden)
            return;
        _rows = [.. _rows.SelectMany(row => ReferenceEquals(row, fold) ? hidden : [row])];
        PropertyChanged?.Invoke(this, new(nameof(Rows)));
    }

    internal static List<DiffRow> Parse(string body)
    {
        var rows = new List<DiffRow>();
        long oldLine = 0, newLine = 0;
        foreach (var line in body.Split('\n'))
        {
            if (Hunk().Match(line) is { Success: true } hunk)
            {
                (oldLine, newLine) = (long.Parse(hunk.Groups[1].Value), long.Parse(hunk.Groups[2].Value));
                continue;
            }
            var change = line.Length > 0 ? line[0] : ' ';
            var text = line.Length > 0 ? line[1..] : "";
            rows.Add(change switch
            {
                '+' => new("", Next(ref newLine), new ToolLine("", text, '+')),
                '-' => new(Next(ref oldLine), "", new ToolLine("", text, '-')),
                _ => new(Next(ref oldLine), Next(ref newLine), new ToolLine("", text, ' ')),
            });
        }
        return rows;
    }

    private IReadOnlyList<DiffRow> Fold(List<DiffRow> rows)
    {
        var shown = new List<DiffRow>();
        for (var start = 0; start < rows.Count;)
        {
            if (rows[start].Line.Change != ' ')
            {
                shown.Add(rows[start++]);
                continue;
            }
            var end = start;
            while (end < rows.Count && rows[end].Line.Change == ' ')
                end++;
            var keepBefore = start == 0 ? 0 : Context;
            var keepAfter = end == rows.Count ? 0 : Context;
            if (end - start > keepBefore + keepAfter)
            {
                shown.AddRange(rows.GetRange(start, keepBefore));
                shown.Add(new DiffRow("", "", new ToolLine("", "", ' '), rows.GetRange(start + keepBefore, end - start - keepBefore - keepAfter)) { Owner = this });
                shown.AddRange(rows.GetRange(end - keepAfter, keepAfter));
            }
            else
                shown.AddRange(rows.GetRange(start, end - start));
            start = end;
        }
        return shown;
    }

    private static string Next(ref long counter) => (counter++).ToString(CultureInfo.InvariantCulture);

    [GeneratedRegex(@"^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@")]
    private static partial Regex Hunk();
}
