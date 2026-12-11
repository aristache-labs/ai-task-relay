using System.Text.Json;
using AiTaskRelay.Core;

namespace AiTaskRelay.Desktop;

/// <summary>
/// Codex applies file edits inside its worktree without asking, even in a read-only sandbox. In Ask mode Relay shows each change
/// after Codex made it: Keep accepts it, Revert puts every changed path back as it was before the change.
/// </summary>
internal sealed class CodexEditReview(GitWorktree worktree, Func<ChatApproval, Task<bool>> ask)
{
    private string _baseline = worktree.SnapshotTree();

    internal async Task<bool> ReviewAsync(JsonElement item)
    {
        var paths = Paths(item);
        var keep = await ask(new ChatApproval(AgentKind.Codex, "Keep these changes?",
            "Codex already changed these files; it does not ask first:\n  " + string.Join("\n  ", paths), Review: true));
        if (keep)
        {
            _baseline = worktree.SnapshotTree();
            return true;
        }

        foreach (var path in paths)
            worktree.RestorePath(_baseline, path);
        return false;
    }

    /// <summary>Every path the item touched, relative to the worktree, including the source of a move.</summary>
    internal IReadOnlyList<string> Paths(JsonElement item)
    {
        var paths = new List<string>();
        foreach (var change in item.GetProperty("changes").EnumerateArray())
        {
            paths.Add(Relative(change.GetProperty("path").GetString()!));
            if (change.TryGetProperty("kind", out var kind) && kind.TryGetProperty("move_path", out var moved) && moved.ValueKind == JsonValueKind.String)
                paths.Add(Relative(moved.GetString()!));
        }

        return [.. paths.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private string Relative(string path) => Path.GetRelativePath(worktree.Path, Path.GetFullPath(path, worktree.Path));
}
