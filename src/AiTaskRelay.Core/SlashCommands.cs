namespace AiTaskRelay.Core;

/// <summary>A custom slash command the agent has installed as a markdown file.</summary>
public sealed record SlashCommand(string Name, string Description, string Body);

/// <summary>
/// Reads the agents' own command files from disk. Relay starts Claude with no setting sources (so allow rules and hooks can't
/// answer approvals), which also hides these commands from the agent; Relay expands them into the prompt instead.
/// </summary>
public static class SlashCommands
{
    /// <summary>Command folders in increasing priority: a later folder's command wins over an earlier one with the same name.</summary>
    public static IReadOnlyList<string> Folders(AgentKind agent, string? projectRoot, string home) => agent == AgentKind.Claude
        ? projectRoot is null
            ? [Path.Combine(home, ".claude", "commands")]
            : [Path.Combine(home, ".claude", "commands"), Path.Combine(projectRoot, ".claude", "commands")]
        : [Path.Combine(home, ".codex", "prompts")];

    public static IReadOnlyList<SlashCommand> Discover(AgentKind agent, string? projectRoot, string home)
    {
        var found = new Dictionary<string, SlashCommand>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in Folders(agent, projectRoot, home))
        {
            if (!Directory.Exists(folder))
                continue;
            // Codex reads only the top level of its prompts folder; Claude namespaces subfolders as "sub:name".
            var option = agent == AgentKind.Claude ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(folder, "*.md", option).ToList(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }

            foreach (var file in files)
            {
                string text;
                try { text = File.ReadAllText(file); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
                var name = Path.ChangeExtension(Path.GetRelativePath(folder, file), null).Replace(Path.DirectorySeparatorChar, ':');
                var (description, body) = Split(text);
                found[name] = new SlashCommand(name, description, body);
            }
        }
        return [.. found.Values.OrderBy(command => command.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The prompt for "/name args" when name is a known command; null otherwise, so the text is sent as typed.</summary>
    public static string? Expand(string text, IEnumerable<SlashCommand> commands)
    {
        if (!text.StartsWith('/'))
            return null;
        var space = text.IndexOfAny([' ', '\n', '\r', '\t']);
        var name = space < 0 ? text[1..] : text[1..space];
        var args = space < 0 ? "" : text[(space + 1)..].Trim();
        var command = commands.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        if (command is null)
            return null;
        return command.Body.Contains("$ARGUMENTS", StringComparison.Ordinal)
            ? command.Body.Replace("$ARGUMENTS", args, StringComparison.Ordinal)
            : args.Length == 0 ? command.Body : $"{command.Body}\n\n{args}";
    }

    private static (string Description, string Body) Split(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "---")
            return (FirstLine(text), text.Trim());
        var end = Array.FindIndex(lines, 1, line => line.Trim() == "---");
        if (end < 0)
            return (FirstLine(text), text.Trim());
        var description = lines[1..end].Select(line => line.Trim())
            .FirstOrDefault(line => line.StartsWith("description:", StringComparison.OrdinalIgnoreCase))?["description:".Length..].Trim().Trim('"', '\'') ?? "";
        var body = string.Join('\n', lines[(end + 1)..]).Trim();
        return (description.Length > 0 ? description : FirstLine(body), body);
    }

    private static string FirstLine(string text) =>
        text.Split('\n').Select(line => line.Trim().TrimStart('#').Trim()).FirstOrDefault(line => line.Length > 0) ?? "";
}

/// <summary>Files and folders the operator attached to a message, sent as absolute paths the agent reads with its own tools.</summary>
public static class PromptAttachments
{
    public static string Render(string text, IEnumerable<string> paths)
    {
        var existing = paths.Where(path => File.Exists(path) || Directory.Exists(path)).Select(Path.GetFullPath).Distinct().ToList();
        return existing.Count == 0 ? text : $"{text}{Marker}{string.Join('\n', existing.Select(path => "- " + path))}";
    }

    private const string Marker = "\n\nAttached:\n";

    /// <summary>Splits a sent message back into what the operator typed and the attached paths, for showing paths as chips.</summary>
    public static (string Text, IReadOnlyList<string> Paths) Split(string message)
    {
        var at = message.LastIndexOf(Marker, StringComparison.Ordinal);
        if (at < 0)
            return (message, []);
        var lines = message[(at + Marker.Length)..].Split('\n');
        return lines.All(line => line.StartsWith("- ", StringComparison.Ordinal))
            ? (message[..at], [.. lines.Select(line => line[2..])])
            : (message, []);
    }
}
