using System.Diagnostics;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Input.Platform;

namespace AiTaskRelay.Desktop;

/// <summary>
/// What a link in an agent reply does: a web address opens in the browser, a folder in Explorer, a file in its default app;
/// right-click offers Open in (default app or an installed editor), Show in Explorer, and Copy path.
/// Relative links are resolved against <see cref="BaseFolder"/>, the project the agents work in.
/// </summary>
public static partial class LinkActions
{
    /// <summary>The folder relative links are read from: Live chat sets it to its worktree.</summary>
    public static string? BaseFolder { get; set; }

    // Opening these with the default app would run them (the agent wrote the link), so a click shows them in Explorer instead.
    private static readonly HashSet<string> Runnable = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta", ".msi", ".msp",
        ".scr", ".lnk", ".url", ".pif", ".cpl", ".reg", ".jar", ".appref-ms",
    };

    internal sealed record Target(string? Url, string? Path, int? Line)
    {
        public bool IsFolder => Path is not null && Directory.Exists(Path);
        public bool Exists => Path is not null && (File.Exists(Path) || Directory.Exists(Path));
    }

    internal static Target Resolve(string link)
    {
        if (Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            return new(uri.AbsoluteUri, null, null);
        var text = Uri.UnescapeDataString(link.StartsWith("file:///", StringComparison.OrdinalIgnoreCase) ? link[8..] : link);
        int? line = null;
        if (LineSuffix().Match(text) is { Success: true } suffix)
        {
            line = int.Parse(suffix.Groups[1].Value);
            text = text[..suffix.Index];
        }
        if (text.Length == 0 || text.Contains('"') || text.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            return new(null, null, null);
        var path = Path.IsPathFullyQualified(text) ? text : BaseFolder is { } root ? Path.Combine(root, text) : null;
        return new(null, path is null ? null : Path.GetFullPath(path), line);
    }

    /// <summary>The "relay-chat:" scheme: a link to another saved chat (a fork's "Forked from" note), opened by the window.</summary>
    internal const string ChatScheme = "relay-chat:";
    public static Action<string>? OpenChat { get; set; }

    /// <summary>`code` that names a file or folder in the project (README.md, src/App.cs:12) as a link to it; null otherwise.</summary>
    internal static string? ProjectFile(string code, string? folder = null)
    {
        folder ??= BaseFolder;
        if (folder is null || code.Contains(' ') || code.Length > 260 || !code.Any(c => c is '.' or '/' or '\\') || code.Contains("://"))
            return null;
        try { return File.Exists(Path.Combine(folder, code)) || Directory.Exists(Path.Combine(folder, code)) || Path.IsPathFullyQualified(code) && File.Exists(code) ? code : null; }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    internal static void Open(string link)
    {
        if (link.StartsWith(ChatScheme, StringComparison.Ordinal))
        {
            OpenChat?.Invoke(link[ChatScheme.Length..]);
            return;
        }
        var target = Resolve(link);
        if (target.Url is { } url)
            Start(new ProcessStartInfo(url) { UseShellExecute = true });
        else if (!target.Exists)
            return;
        else if (target.IsFolder)
            Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { target.Path! } });
        else if (Runnable.Contains(Path.GetExtension(target.Path!)))
            Reveal(target.Path!);
        else
            Start(new ProcessStartInfo(target.Path!) { UseShellExecute = true });
    }

    private static void Reveal(string path) => Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\""));

    internal static ContextMenu Menu(string link, Control owner)
    {
        var menu = new ContextMenu();
        if (link.StartsWith(ChatScheme, StringComparison.Ordinal))
        {
            menu.Items.Add(Item("Open chat", () => Open(link)));
            return menu;
        }
        var target = Resolve(link);
        if (target.Url is { } url)
        {
            menu.Items.Add(Item("Open in browser", () => Open(link)));
            menu.Items.Add(Item("Copy link", () => Copy(owner, url)));
            return menu;
        }
        if (target.Path is not { } path)
            return menu;

        var open = new MenuItem { Header = "Open in", IsEnabled = target.Exists };
        open.Items.Add(Item("Default app", () => Open(link)));
        if (!target.IsFolder)
            foreach (var (name, exe, lineArguments) in Editors())
                open.Items.Add(Item(name, () => Start(Editor(exe, path, target.Line, lineArguments))));
        menu.Items.Add(open);
        menu.Items.Add(Item("Show in Explorer", () => Reveal(path), target.Exists));
        var copy = new MenuItem { Header = "Copy" };
        copy.Items.Add(Item("Absolute path", () => Copy(owner, path)));
        copy.Items.Add(Item("Relative path", () => Copy(owner, BaseFolder is { } root ? Path.GetRelativePath(root, path) : path)));
        copy.Items.Add(Item("Filename", () => Copy(owner, Path.GetFileName(path))));
        menu.Items.Add(copy);
        return menu;
    }

    /// <summary>Editors found on this machine, each with how it takes a line number.</summary>
    internal static IEnumerable<(string Name, string Exe, Func<int, string, string[]>? Line)> Editors()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var candidates = new (string, string, Func<int, string, string[]>?)[]
        {
            ("Cursor", Path.Combine(local, "Programs", "cursor", "Cursor.exe"), (line, file) => ["-g", $"{file}:{line}"]),
            ("VS Code", Path.Combine(local, "Programs", "Microsoft VS Code", "Code.exe"), (line, file) => ["-g", $"{file}:{line}"]),
            ("VS Code", Path.Combine(programs, "Microsoft VS Code", "Code.exe"), (line, file) => ["-g", $"{file}:{line}"]),
            ("Notepad++", Path.Combine(programs, "Notepad++", "notepad++.exe"), (line, file) => [$"-n{line}", file]),
            ("Notepad", Path.Combine(Environment.SystemDirectory, "notepad.exe"), null),
        };
        return candidates.Where(editor => File.Exists(editor.Item2)).DistinctBy(editor => editor.Item1);
    }

    private static ProcessStartInfo Editor(string exe, string path, int? line, Func<int, string, string[]>? lineArguments)
    {
        var start = new ProcessStartInfo(exe);
        foreach (var argument in line is { } number && lineArguments is not null ? lineArguments(number, path) : [path])
            start.ArgumentList.Add(argument);
        return start;
    }

    private static MenuItem Item(string header, Action action, bool enabled = true)
    {
        var item = new MenuItem { Header = header, IsEnabled = enabled };
        item.Click += (_, _) => action();
        return item;
    }

    private static void Copy(Control owner, string text) =>
        _ = TopLevel.GetTopLevel(owner)?.Clipboard?.SetTextAsync(text);

    private static void Start(ProcessStartInfo start)
    {
        try { Process.Start(start)?.Dispose(); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    [GeneratedRegex(@":(\d+)(?::\d+)?$")]
    private static partial Regex LineSuffix();
}
