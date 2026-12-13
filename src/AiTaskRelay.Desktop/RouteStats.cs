using System.Text.Json;

namespace AiTaskRelay.Desktop;

/// <summary>The local routing log: one JSON line per turn, no message text, never sent anywhere, the newest rows kept.</summary>
internal static class RouteStats
{
    internal const int MaxRows = 1000;

    internal static readonly string DefaultPath = Path.Combine(Path.GetDirectoryName(ChatSettings.DefaultPath)!, "routing-stats.jsonl");

    internal static void Append(string path, RouteStat stat)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var rows = File.Exists(path) ? File.ReadAllLines(path).ToList() : [];
            rows.Add(JsonSerializer.Serialize(stat));
            File.WriteAllLines(path, rows.Skip(Math.Max(0, rows.Count - MaxRows)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } // a lost row only thins the stats
    }

    internal static IReadOnlyList<RouteStat> Read(string path)
    {
        try { return File.ReadAllLines(path).Select(line => JsonSerializer.Deserialize<RouteStat>(line)!).ToList(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    internal static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
