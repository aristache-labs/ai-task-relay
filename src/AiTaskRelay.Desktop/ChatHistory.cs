using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiTaskRelay.Core;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Desktop;

/// <summary>
/// The saved Live chat of one project folder: which worktree it works in and its conversation, encrypted for this Windows user
/// (<see cref="EncryptedTaskStore"/>, with a recovery copy). Reopening the folder reopens that worktree and continues the chat;
/// Delete removes the conversation and starts a new one in the same worktree. The worktree's files are never touched.
/// </summary>
internal sealed class ChatHistory
{
    private sealed record Pointer(string ChatId, string WorktreePath, string? PrivateGitDirectory);

    private readonly string _folder;
    private readonly IKeyProtector _protector;

    private ChatHistory(string folder, string chatId, IKeyProtector protector)
    {
        _folder = folder;
        ChatId = chatId;
        _protector = protector;
        Store = new EncryptedTaskStore(Path.Combine(folder, chatId + ".chat"), protector, keepRecovery: true);
    }

    internal string ChatId { get; }
    internal EncryptedTaskStore Store { get; }

    /// <summary>The project's saved chat and its worktree when both still exist; otherwise null and a new chat starts.</summary>
    internal static (ChatHistory History, GitWorktree Worktree)? Open(string root, string repository, IKeyProtector? protector = null)
    {
        var folder = Folder(root, repository);
        try
        {
            var pointer = JsonSerializer.Deserialize<Pointer>(File.ReadAllText(Path.Combine(folder, "current.json")));
            if (pointer is null || !Directory.Exists(pointer.WorktreePath) ||
                pointer.PrivateGitDirectory is { } git && !Directory.Exists(git) || !SafeId(pointer.ChatId))
                return null;
            var history = new ChatHistory(folder, pointer.ChatId, protector ?? new CurrentUserKeyProtector());
            return (history, new GitWorktree(pointer.WorktreePath, pointer.PrivateGitDirectory));
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>A new, empty chat for the project in <paramref name="worktree"/>, remembered as the one to reopen.</summary>
    internal static ChatHistory Start(string root, string repository, GitWorktree worktree, IKeyProtector? protector = null)
    {
        var folder = Folder(root, repository);
        Directory.CreateDirectory(folder);
        var history = new ChatHistory(folder, Guid.NewGuid().ToString("N"), protector ?? new CurrentUserKeyProtector());
        history.Remember(worktree);
        return history;
    }

    /// <summary>Deletes this conversation and its recovery copies, then returns a new empty chat for the same worktree.</summary>
    internal ChatHistory DeleteAndStartOver(GitWorktree worktree)
    {
        Store.Delete();
        var next = new ChatHistory(_folder, Guid.NewGuid().ToString("N"), _protector);
        next.Remember(worktree);
        return next;
    }

    private void Remember(GitWorktree worktree)
    {
        var pointer = Path.Combine(_folder, "current.json");
        var temp = pointer + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new Pointer(ChatId, worktree.Path, worktree.PrivateGitDirectory)));
        File.Move(temp, pointer, overwrite: true);
    }

    private static bool SafeId(string id) => id.Length == 32 && id.All(char.IsAsciiHexDigit);

    private static string Folder(string root, string repository)
    {
        var full = Path.GetFullPath(repository).TrimEnd(Path.DirectorySeparatorChar);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full.ToUpperInvariant())))[..16];
        return Path.Combine(root, key);
    }
}
