using System.Text;
using System.Text.Json;
using AiTaskRelay.Core;

namespace AiTaskRelay.Desktop;

/// <summary>
/// The commands Relay runs itself after an agent's change in a collaborating chat: suggested from the project's files, approved by
/// the operator once per project. Each runs as one program with arguments, never through a shell.
/// </summary>
internal static class CheckPlan
{
    private const string NpmPlaceholder = "no test specified";

    internal static string[] Detect(string folder)
    {
        var commands = new List<string>();
        bool Has(string pattern) => Directory.EnumerateFiles(folder, pattern).Any();
        bool File(string name) => System.IO.File.Exists(Path.Combine(folder, name));

        if (Has("*.sln") || Has("*.slnx") || Has("*.csproj"))
            commands.Add("dotnet test");
        if (File("package.json") && HasNpmTest(Path.Combine(folder, "package.json")))
            commands.Add("npm test");
        if (File("pyproject.toml") || File("pytest.ini") || PythonTests(Path.Combine(folder, "tests")))
            commands.Add("python -m pytest -q");
        if (File("Cargo.toml"))
            commands.Add("cargo test");
        if (File("go.mod"))
            commands.Add("go test ./...");
        return [.. commands];
    }

    private static bool PythonTests(string folder) =>
        Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*.py", SearchOption.AllDirectories).Any();

    private static bool HasNpmTest(string path)
    {
        try
        {
            using var json = JsonDocument.Parse(System.IO.File.ReadAllText(path));
            return json.RootElement.TryGetProperty("scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Object &&
                scripts.TryGetProperty("test", out var test) && test.GetString() is { Length: > 0 } script && !script.Contains(NpmPlaceholder);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return false; }
    }

    /// <summary>Splits on spaces, keeping "quoted parts" whole. Null for shell syntax (pipes, &&, redirects) or an unclosed quote.</summary>
    internal static string[]? Split(string command)
    {
        var parts = new List<string>();
        var part = new StringBuilder();
        var quoted = false;
        var started = false;
        foreach (var character in command)
        {
            if (character == '"')
            {
                quoted = !quoted;
                started = true;
            }
            else if (!quoted && char.IsWhiteSpace(character))
            {
                if (started)
                    parts.Add(part.ToString());
                part.Clear();
                started = false;
            }
            else if (!quoted && character is '|' or '&' or '<' or '>' or ';')
                return null;
            else
            {
                part.Append(character);
                started = true;
            }
        }
        if (quoted)
            return null;
        if (started)
            parts.Add(part.ToString());
        return parts.Count == 0 ? null : [.. parts];
    }

    /// <summary>
    /// The native program and arguments for <paramref name="command"/>, or null when no .exe is found. npm ships only as a script
    /// shim on Windows, so "npm …" runs node.exe with the npm-cli.js installed beside it.
    /// </summary>
    internal static (string Executable, string[] Arguments)? Resolve(string command, string? pathVariable)
    {
        if (Split(command) is not [var name, .. var arguments])
            return null;
        if (Path.IsPathFullyQualified(name))
            return System.IO.File.Exists(name) && Path.GetExtension(name).Equals(".exe", StringComparison.OrdinalIgnoreCase) ? (name, arguments) : null;
        if (Native(name, pathVariable) is { } executable)
            return (executable, arguments);
        if (name.Equals("npm", StringComparison.OrdinalIgnoreCase) && Native("node", pathVariable) is { } node &&
            Path.Combine(Path.GetDirectoryName(node)!, "node_modules", "npm", "bin", "npm-cli.js") is var cli && System.IO.File.Exists(cli))
            return (node, [cli, .. arguments]);
        return null;
    }

    // Discover adds the extension itself, so "where.exe" is looked up as "where".
    private static string? Native(string name, string? pathVariable) => ExecutableResolver.Discover(
            name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name, pathVariable)
        .FirstOrDefault(path => Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase));
}
