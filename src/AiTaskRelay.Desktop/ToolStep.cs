using System.ComponentModel;
using System.Text.RegularExpressions;
using Avalonia.Media;

namespace AiTaskRelay.Desktop;

/// <summary>
/// One tool call in the transcript, laid out like Claude Code's: "Read  README.md", "Edited  App.cs +3 −1", "Ran  git status".
/// The step's text is its title line, then what it read, ran or changed; an edit's hunks ("@@ -a,b +c,d @@") number its lines.
/// </summary>
public sealed partial class ToolStep : INotifyPropertyChanged
{
    internal enum StepKind { Read, Edit, Search, Command, Web, Other }

    private bool _expanded;
    private readonly IReadOnlyList<ToolLine> _lines;

    private ToolStep(StepKind kind, string verb, string target, string fullTarget, IReadOnlyList<ToolLine> lines, IReadOnlyList<string> files)
    {
        Kind = kind;
        Verb = verb;
        Target = target;
        FullTarget = fullTarget;
        _lines = lines;
        Files = files;
        Added = lines.Count(line => line.Change == '+');
        Removed = lines.Count(line => line.Change == '-');
        Note = kind switch
        {
            StepKind.Read when lines.Where(line => line.Number.Length > 0).ToList() is [var first, .., var last] => $"({first.Number}–{last.Number})",
            StepKind.Read when lines.Where(line => line.Number.Length > 0).ToList() is [var only] => $"({only.Number})",
            StepKind.Search => Matches(lines),
            _ => "",
        };
    }

    // Grep's files mode opens with "Found N files"; content and Glob list one match per line.
    private static string Matches(IReadOnlyList<ToolLine> lines)
    {
        if (lines.Count == 0)
            return "";
        if (FoundFiles().Match(lines[0].Text) is { Success: true } found)
            return $"· {found.Groups[1].Value} {(found.Groups[1].Value == "1" ? "file" : "files")}";
        if (lines[0].Text.StartsWith("No ", StringComparison.Ordinal))
            return "· no matches";
        var count = lines.Count(line => !line.IsHeader && line.Text.Length > 0 && !line.Text.StartsWith("… ", StringComparison.Ordinal));
        var files = lines.Count(line => line.IsHeader);
        return $"· {count} {(count == 1 ? "match" : "matches")}" + (files > 0 ? $" in {files} {(files == 1 ? "file" : "files")}" : "");
    }

    public string Note { get; }
    public bool HasNote => Note.Length > 0;

    public event PropertyChangedEventHandler? PropertyChanged;
    internal StepKind Kind { get; }
    public string Verb { get; }
    public string Target { get; }
    public string FullTarget { get; }
    internal IReadOnlyList<string> Files { get; }
    public int Added { get; }
    public int Removed { get; }
    public bool HasChanges => Added + Removed > 0;
    public string AddedText => $"+{Added}";
    public string RemovedText => $"−{Removed}";
    public bool HasBody => _lines.Count > 0;

    /// <summary>Lines are only built into controls once the step is opened.</summary>
    public IReadOnlyList<ToolLine> ShownLines => _expanded ? _lines : [];

    public bool Expanded
    {
        get => _expanded;
        set
        {
            if (_expanded == value)
                return;
            _expanded = value;
            PropertyChanged?.Invoke(this, new(nameof(Expanded)));
            PropertyChanged?.Invoke(this, new(nameof(ShownLines)));
        }
    }

    internal static ToolStep Parse(string text)
    {
        var parts = text.Replace("\r\n", "\n").Split('\n', 2);
        var title = StatSuffix().Replace(parts[0], "");
        var body = parts.Length > 1 ? parts[1] : "";
        string name, target;
        var open = title.IndexOf('`');
        var close = open > 0 ? title.IndexOf('`', open + 1) : -1;
        var quoted = close > 0;
        if (quoted)
            (name, target) = (title[..open].Trim(), title[(open + 1)..close] + title[(close + 1)..]);
        else
            (name, target) = title.Split(' ', 2) is [var first, var rest] ? (first, rest) : (title, "");

        var kind = name switch
        {
            "Read" or "NotebookRead" => StepKind.Read,
            "Edit" or "MultiEdit" or "Write" or "NotebookEdit" or "Edited" => StepKind.Edit,
            "Grep" or "Glob" or "LS" => StepKind.Search,
            "Bash" or "PowerShell" or "Ran" => StepKind.Command,
            "WebFetch" or "WebSearch" => StepKind.Web,
            _ => title.StartsWith("Searched the web", StringComparison.Ordinal) ? StepKind.Web
                : title.StartsWith("Edit ", StringComparison.Ordinal) ? StepKind.Edit : StepKind.Other,
        };
        var verb = kind switch
        {
            StepKind.Read => "Read",
            StepKind.Edit => name == "Write" ? "Wrote" : "Edited",
            StepKind.Search => "Searched",
            StepKind.Command => "Ran",
            StepKind.Web => name == "WebFetch" ? "Fetched" : "Searched the web",
            _ => name,
        };
        var path = quoted && kind is StepKind.Read or StepKind.Edit;
        if (kind == StepKind.Command && ShellWrapper().Match(target) is { Success: true } wrapped)
            // Codex runs every command through its shell: show the command itself, as Claude Code does.
            target = wrapped.Groups[1].Value.Trim().Trim('"', '\'').Replace("\\\\", "\\") + wrapped.Groups[2].Value;
        if (title.StartsWith("Searched the web", StringComparison.Ordinal))
            target = title["Searched the web".Length..].TrimStart(':', ' ');
        var lines = kind == StepKind.Edit ? Diff(body) : Plain(body, kind);
        var files = path ? [target] : kind == StepKind.Edit ? lines.Where(line => line.IsHeader).Select(line => line.Text).ToList() : [];
        return new(kind, verb, path ? FileName(target) : target, target, lines, files);
    }

    private static string FileName(string path) => Path.GetFileName(path.TrimEnd('/', '\\')) is { Length: > 0 } name ? name : path;

    private static List<ToolLine> Diff(string body)
    {
        var lines = new List<ToolLine>();
        long? oldLine = null, newLine = null;
        foreach (var line in Split(body))
        {
            if (Hunk().Match(line) is { Success: true } hunk)
            {
                if (lines.Count > 0 && !lines[^1].IsHeader)
                    lines.Add(new ToolLine("", "⋯", ' ', IsHeader: false));
                (oldLine, newLine) = (long.Parse(hunk.Groups[1].Value), long.Parse(hunk.Groups[2].Value));
                continue;
            }
            // An empty line in a hunk is an empty context line (some diffs drop its leading space), not a file name.
            switch (line.Length > 0 ? line[0] : oldLine is null ? '\0' : ' ')
            {
                case '+':
                    lines.Add(new(Number(ref newLine), line[1..], '+'));
                    break;
                case '-':
                    lines.Add(new(Number(ref oldLine), line[1..], '-'));
                    break;
                case ' ':
                    Number(ref oldLine);
                    lines.Add(new(Number(ref newLine), line.Length > 0 ? line[1..] : "", ' '));
                    break;
                default:
                    // A file's path (Codex) or a "… more lines" note.
                    lines.Add(new("", line, ' ', IsHeader: true));
                    (oldLine, newLine) = (null, null);
                    break;
            }
        }
        return lines;
    }

    private static List<ToolLine> Plain(string body, StepKind kind)
    {
        var lines = new List<ToolLine>();
        string? file = null;
        foreach (var line in Split(body))
            // Grep's content mode prints "path:line:text"; group it under each file like Claude Code.
            if (kind == StepKind.Search && GrepLine().Match(line) is { Success: true } hit)
            {
                if (hit.Groups[1].Value != file)
                    lines.Add(new("", file = hit.Groups[1].Value, ' ', IsHeader: true));
                lines.Add(new(hit.Groups[2].Value, hit.Groups[3].Value, ' '));
            }
            else lines.Add(kind == StepKind.Read && Numbered().Match(line) is { Success: true } numbered
                ? new(numbered.Groups[1].Value, numbered.Groups[2].Value, ' ')
                : new("", line, ' ', IsCommand: kind == StepKind.Command && line.StartsWith("$ ", StringComparison.Ordinal)));
        return lines;
    }

    private static string[] Split(string body) => body.Length == 0 ? [] : body.Split('\n');

    private static string Number(ref long? counter)
    {
        if (counter is not { } value)
            return "";
        counter = value + 1;
        return value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    internal const char Separator = '\u001e';
    internal const string TreePrefix = "tree:";

    /// <summary>The Git tree the turn started from, when the changes message carries one; Undo restores to it.</summary>
    internal static string? Baseline(string joined) =>
        joined.StartsWith(TreePrefix, StringComparison.Ordinal) ? joined[TreePrefix.Length..].Split(Separator, 2)[0] : null;

    /// <summary>A turn's edit steps, one row per file (several edits to a file join their hunks), for the "Changed N files" card.</summary>
    internal static IReadOnlyList<ToolStep> Changed(string joined)
    {
        var files = new List<(string Key, string Title, List<string> Bodies)>();
        foreach (var text in joined.Split(Separator, StringSplitOptions.RemoveEmptyEntries).SelectMany(PerFile))
        {
            var step = Parse(text);
            if (step.Kind != StepKind.Edit)
                continue;
            var parts = text.Replace("\r\n", "\n").Split('\n', 2);
            var key = step.Files is [var path] && path == step.FullTarget ? path.ToUpperInvariant() : text;
            if (files.FindIndex(file => file.Key == key) is var index and >= 0)
                files[index].Bodies.Add(parts.Length > 1 ? parts[1] : "");
            else
                files.Add((key, parts[0], [parts.Length > 1 ? parts[1] : ""]));
        }
        return [.. files.Select(file => Parse(file.Title + "\n" + string.Join("\n", file.Bodies.Where(body => body.Length > 0))))];
    }

    /// <summary>One "Edit `path`" step per file of a Git unified diff, its hunks kept; paths made absolute under <paramref name="root"/>.</summary>
    internal static IReadOnlyList<string> FromPatch(string root, string patch)
    {
        var steps = new List<string>();
        string? path = null;
        var hunks = new List<string>();
        var inHunks = false;
        foreach (var line in patch.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                Flush();
                (path, hunks, inHunks) = (null, [], false);
            }
            else if (!inHunks && line.StartsWith("+++ b/", StringComparison.Ordinal))
                path = line[6..];
            else if (!inHunks && line.StartsWith("--- a/", StringComparison.Ordinal))
                path ??= line[6..];
            else if (!inHunks && line.StartsWith("Binary files ", StringComparison.Ordinal) && BinaryPath().Match(line) is { Success: true } binary)
                // A new binary has only the b/ side and a deleted one only the a/ side; an empty path would mean the folder itself.
                path = binary.Groups[2].Success ? binary.Groups[2].Value : binary.Groups[1].Value;
            else if (line.StartsWith("@@ ", StringComparison.Ordinal) || inHunks)
            {
                inHunks = true;
                if (!line.StartsWith('\\'))
                    hunks.Add(line);
            }
        }
        Flush();
        return steps;

        void Flush()
        {
            if (!string.IsNullOrEmpty(path))
                steps.Add($"Edit `{Path.GetFullPath(Path.Combine(root, path))}`\n" + string.Join("\n", hunks).TrimEnd('\n'));
        }
    }

    [GeneratedRegex(@"Binary files (?:a/(.+?)|/dev/null) and (?:b/(.+)|/dev/null) differ")]
    private static partial Regex BinaryPath();

    // A Codex change lists several files under one title: each file's path line, then its hunks. Give each file its own step.
    private static IEnumerable<string> PerFile(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        if (lines[0].Contains('`') || !lines[0].StartsWith("Edit", StringComparison.Ordinal))
        {
            yield return text;
            yield break;
        }
        string? path = null;
        var hunks = new List<string>();
        foreach (var line in lines.Skip(1))
        {
            if (line.Length > 0 && line[0] is not ('+' or '-' or ' ' or '@'))
            {
                if (path is not null)
                    yield return $"Edit `{path}`\n" + string.Join("\n", hunks);
                (path, hunks) = (line, []);
            }
            else
                hunks.Add(line);
        }
        if (path is not null)
            yield return $"Edit `{path}`\n" + string.Join("\n", hunks);
    }

    /// <summary>The group's one-line heading: "Searched code, read 4 files, edited 3 files".</summary>
    internal static string Summarize(IReadOnlyList<ToolStep> steps)
    {
        var parts = new List<string>();
        foreach (var kind in steps.Select(step => step.Kind).Distinct())
        {
            var of = steps.Where(step => step.Kind == kind).ToList();
            parts.Add(kind switch
            {
                StepKind.Read => Count(of.Count, "read", "file"),
                StepKind.Edit => Count(Math.Max(1, of.SelectMany(step => step.Files).Distinct(StringComparer.OrdinalIgnoreCase).Count()), "edited", "file"),
                StepKind.Search => "searched code",
                StepKind.Command => of.Count == 1 ? "ran a command" : $"ran {of.Count} commands",
                StepKind.Web => "used the web",
                _ => Count(of.Count, "used", "tool"),
            });
        }
        var text = string.Join(", ", parts);
        return text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

        static string Count(int count, string verb, string noun) => $"{verb} {count} {noun}{(count == 1 ? "" : "s")}";
    }

    [GeneratedRegex(@" · \+\d+ −\d+$")]
    private static partial Regex StatSuffix();

    [GeneratedRegex(@"^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@")]
    private static partial Regex Hunk();

    [GeneratedRegex(@"^""?[^""]*?(?:pwsh|powershell|cmd|bash|sh)(?:\.exe)?""?\s+(?:-NoProfile\s+)?(?:-Command|-c|-lc|/c)\s+(.+?)((?: · exit -?\d+)?)$", RegexOptions.IgnoreCase)]
    private static partial Regex ShellWrapper();

    [GeneratedRegex(@"^((?:[A-Za-z]:)?[^:\n]+):(\d+)[:-](.*)$")]
    private static partial Regex GrepLine();

    [GeneratedRegex(@"^Found (\d+) files?")]
    private static partial Regex FoundFiles();

    [GeneratedRegex(@"^\s*(\d+)[→\t](.*)$")]
    private static partial Regex Numbered();
}

/// <summary>
/// The Undo/Redo button of one "Changed files" card. Undo puts the files back as they were before the turn; Redo puts the
/// turn's version back, but only while the files are still exactly as Undo left them.
/// </summary>
public sealed class ChangesUndo(string tree) : INotifyPropertyChanged
{
    private bool _busy;
    public event PropertyChangedEventHandler? PropertyChanged;
    internal string Tree { get; } = tree;
    /// <summary>Set while undone: the turn's version (to redo) and the files as Undo left them (to check nothing changed).</summary>
    internal (string Turn, string Undone)? Undone { get; private set; }
    public bool CanAct => !_busy;
    public string Label => Undone is null ? "Undo" : "Redo";

    internal bool Busy
    {
        set { _busy = value; Changed(); }
    }

    internal void MarkUndone(string turn, string undone)
    {
        Undone = (turn, undone);
        Changed();
    }

    internal void MarkRedone()
    {
        Undone = null;
        Changed();
    }

    private void Changed()
    {
        PropertyChanged?.Invoke(this, new(nameof(CanAct)));
        PropertyChanged?.Invoke(this, new(nameof(Label)));
    }
}
/// <summary>One numbered line of a step's output or diff.</summary>
public sealed record ToolLine(string Number, string Text, char Change, bool IsHeader = false, bool IsCommand = false)
{
    public string Sign => Change == ' ' ? "" : Change == '-' ? "−" : "+";
    public IBrush Bar => Change switch { '+' => AddedBar, '-' => RemovedBar, _ => Brushes.Transparent };
    private static readonly IBrush AddedBar = new SolidColorBrush(Color.Parse("#3FB97A"));
    private static readonly IBrush RemovedBar = new SolidColorBrush(Color.Parse("#E5646E"));
    public IBrush Background => Change switch { '+' => AddedBack, '-' => RemovedBack, _ => Brushes.Transparent };
    public IBrush Foreground => IsHeader ? HeaderInk : IsCommand ? CommandInk : Change switch { '+' => AddedInk, '-' => RemovedInk, _ => PlainInk };
    public FontWeight Weight => IsHeader ? FontWeight.SemiBold : FontWeight.Normal;

    private static readonly IBrush AddedBack = new SolidColorBrush(Color.Parse("#1B3328"));
    private static readonly IBrush RemovedBack = new SolidColorBrush(Color.Parse("#3B1F23"));
    private static readonly IBrush AddedInk = new SolidColorBrush(Color.Parse("#D6DFCF"));
    private static readonly IBrush RemovedInk = new SolidColorBrush(Color.Parse("#F5C4C4"));
    private static readonly IBrush PlainInk = new SolidColorBrush(Color.Parse("#D2CEC6"));
    private static readonly IBrush HeaderInk = new SolidColorBrush(Color.Parse("#ECE9E3"));
    private static readonly IBrush CommandInk = new SolidColorBrush(Color.Parse("#8FA3D6"));
}
