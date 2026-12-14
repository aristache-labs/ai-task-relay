using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiTaskRelay.Core;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Desktop;

/// <summary>A saved chat in the sidebar: its first message as the title, when it last changed, and the chat it was forked from.</summary>
internal sealed record ChatEntry(string ChatId, string Title, DateTime Updated, string? ParentId = null)
{
    /// <summary>How deep the sidebar nests it under the chat it was forked from.</summary>
    public int Depth { get; init; }
    public Avalonia.Thickness Indent => new(9 + Depth * 14, 4, 9, 4);
    /// <summary>How many forks it has directly, and whether they are shown.</summary>
    public int Forks { get; init; }
    public bool Expanded { get; init; } = true;
    public bool HasForks => Forks > 0;
    public string ChevronTip => Expanded ? "Hide nested chats" : $"Show {Forks} nested chat{(Forks == 1 ? "" : "s")}";

    /// <summary>Each chat followed by its forks (and theirs), keeping the given order among siblings; a fork whose parent is not listed is top level.
    /// The forks of a chat in <paramref name="collapsed"/> are left out.</summary>
    internal static List<ChatEntry> Nest(IReadOnlyList<ChatEntry> entries, IReadOnlySet<string>? collapsed = null)
    {
        var ids = entries.Select(entry => entry.ChatId).ToHashSet();
        var nested = new List<ChatEntry>();
        void Add(ChatEntry entry, int depth)
        {
            var forks = entries.Where(child => child.ParentId == entry.ChatId).ToList();
            var expanded = collapsed?.Contains(entry.ChatId) != true;
            nested.Add(entry with { Depth = depth, Forks = forks.Count, Expanded = expanded });
            if (expanded)
                foreach (var child in forks)
                    Add(child, depth + 1);
        }
        foreach (var root in entries.Where(entry => entry.ParentId is null || !ids.Contains(entry.ParentId)))
            Add(root, 0);
        return nested;
    }
}

/// <summary>
/// The saved Live chats of one project folder. Each chat keeps the worktree it works in and its conversation, encrypted for this
/// Windows user (<see cref="EncryptedTaskStore"/>, with a recovery copy). The last one used reopens at launch; the others are listed
/// to switch to. Deleting a chat removes its conversation; only <see cref="DeleteWithWorktree"/> also removes its linked worktree.
/// </summary>
internal sealed class ChatHistory
{
    private sealed record Pointer(string ChatId, string WorktreePath, string? PrivateGitDirectory, string? ParentId = null);

    private const string Current = "current.json";
    private readonly string _folder;
    private readonly IKeyProtector _protector;

    private ChatHistory(string folder, string repository, string chatId, IKeyProtector protector)
    {
        _folder = folder;
        Repository = repository;
        ChatId = chatId;
        _protector = protector;
        Store = new EncryptedTaskStore(Path.Combine(folder, chatId + ".chat"), protector, keepRecovery: true);
    }

    /// <summary>A No-save chat: kept in memory only, never listed, never reopened, and nothing of it is written here.</summary>
    internal bool IsUnsaved { get; private init; }

    internal static ChatHistory Unsaved(string root, string repository) =>
        new(Folder(root, repository), repository, Guid.NewGuid().ToString("N"), new CurrentUserKeyProtector()) { IsUnsaved = true };

    internal string Repository { get; }
    internal string ChatId { get; }
    internal EncryptedTaskStore Store { get; }

    /// <summary>The project's last used chat (or <paramref name="chatId"/>) and its worktree when both still exist; otherwise null.</summary>
    internal static (ChatHistory History, GitWorktree Worktree)? Open(string root, string repository, IKeyProtector? protector = null, string? chatId = null)
    {
        var folder = Folder(root, repository);
        if (chatId is not null && !SafeId(chatId) || Read(Path.Combine(folder, chatId is null ? Current : chatId + ".json")) is not { } pointer)
            return null;
        var history = new ChatHistory(folder, repository, pointer.ChatId, protector ?? new CurrentUserKeyProtector());
        history.Remember(pointer);
        MarkProject(folder, repository);
        return (history, new GitWorktree(pointer.WorktreePath, pointer.PrivateGitDirectory));
    }

    /// <summary>A new, empty chat for the project in <paramref name="worktree"/>, remembered as the one to reopen.</summary>
    internal static ChatHistory Start(string root, string repository, GitWorktree worktree, IKeyProtector? protector = null, string? parentId = null)
    {
        var folder = Folder(root, repository);
        Directory.CreateDirectory(folder);
        var history = new ChatHistory(folder, repository, Guid.NewGuid().ToString("N"), protector ?? new CurrentUserKeyProtector());
        history.Remember(new Pointer(history.ChatId, worktree.Path, worktree.PrivateGitDirectory, parentId));
        MarkProject(folder, repository);
        return history;
    }

    private const string ProjectFile = "project.txt";

    // The folder name is a hash of the path, so the path itself is kept beside the chats for the projects list.
    private static void MarkProject(string folder, string repository)
    {
        try { File.WriteAllText(Path.Combine(folder, ProjectFile), repository); }
        catch (IOException) { }
    }

    /// <summary>Every project that has chats here, most recently used first; projects whose folder is gone are left out.</summary>
    internal static IReadOnlyList<string> Projects(string root)
    {
        if (!Directory.Exists(root))
            return [];
        var projects = new List<(string Path, DateTime Used)>();
        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            var file = Path.Combine(folder, ProjectFile);
            var current = Path.Combine(folder, Current);
            try
            {
                if (File.Exists(file) && File.ReadAllText(file).Trim() is { Length: > 0 } path && Directory.Exists(path))
                    projects.Add((path, File.GetLastWriteTimeUtc(File.Exists(current) ? current : file)));
            }
            catch (IOException) { }
        }
        return [.. projects.OrderByDescending(project => project.Used).Select(project => project.Path)];
    }

    /// <summary>The project's chats that have at least one message, newest first. A chat that cannot be read is left out.</summary>
    internal static IReadOnlyList<ChatEntry> List(string root, string repository, IKeyProtector? protector = null)
    {
        var folder = Folder(root, repository);
        if (!Directory.Exists(folder))
            return [];
        protector ??= new CurrentUserKeyProtector();
        var entries = new List<ChatEntry>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
        {
            if (Path.GetFileName(file) == Current || Read(file) is not { } pointer)
                continue;
            var chat = Path.Combine(folder, pointer.ChatId + ".chat");
            try
            {
                if (new EncryptedTaskStore(chat, protector, keepRecovery: true).Load() is { } record)
                    entries.Add(new(pointer.ChatId, pointer.ParentId is null ? Title(record) : $"{Title(record)} (fork)", File.GetLastWriteTimeUtc(chat), pointer.ParentId));
            }
            catch (Exception error) when (error is IOException or JsonException or CryptographicException or ArgumentException) { }
        }
        return entries.OrderByDescending(entry => entry.Updated).ToList();
    }

    /// <summary>Deletes this conversation and its recovery copies; the chat leaves the list.</summary>
    internal void Delete()
    {
        Store.Delete();
        File.Delete(Path.Combine(_folder, ChatId + ".json"));
    }

    /// <summary>Deletes this conversation and, for a repository chat, its linked worktree and relay/ branch. Returns a note if any is kept.</summary>
    internal string? DeleteWithWorktree(GitWorktree worktree)
    {
        Delete();
        try { return GitWorktree.RemoveLinked(Repository, worktree); }
        catch (IOException error) { return $"The chat was deleted, but its worktree could not be removed: {error.Message}"; }
    }

    /// <summary>
    /// Deletes every chat of <paramref name="repository"/> (with their linked worktrees and relay/ branches) and drops the project
    /// from the list. The project folder itself is never touched. Returns notes for anything kept.
    /// </summary>
    internal static IReadOnlyList<string> DeleteProject(string root, string repository, IKeyProtector? protector = null)
    {
        var folder = Folder(root, repository);
        if (!Directory.Exists(folder))
            return [];
        var notes = new List<string>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.json").ToList())
            if (Path.GetFileName(file) != Current && Read(file) is { } pointer && Open(root, repository, protector, pointer.ChatId) is var (history, worktree)
                && history.DeleteWithWorktree(worktree) is { } note)
                notes.Add(note);
        Directory.Delete(folder, recursive: true);
        return notes;
    }

    /// <summary>Deletes this conversation, then returns a new empty chat for the same worktree.</summary>
    internal ChatHistory DeleteAndStartOver(GitWorktree worktree)
    {
        Delete();
        var next = new ChatHistory(_folder, Repository, Guid.NewGuid().ToString("N"), _protector);
        next.Remember(new Pointer(next.ChatId, worktree.Path, worktree.PrivateGitDirectory));
        return next;
    }

    private static string Title(TaskRecord record)
    {
        var first = record.Messages.FirstOrDefault(message => message.IsUser)?.Text ?? record.Request;
        var line = first.ReplaceLineEndings(" ").Trim();
        return line.Length == 0 ? "New chat" : line;
    }

    private void Remember(Pointer pointer)
    {
        var json = JsonSerializer.Serialize(pointer);
        foreach (var name in new[] { ChatId + ".json", Current })
        {
            var path = Path.Combine(_folder, name);
            File.WriteAllText(path + ".tmp", json);
            File.Move(path + ".tmp", path, overwrite: true);
        }
    }

    private static Pointer? Read(string file)
    {
        try
        {
            var pointer = JsonSerializer.Deserialize<Pointer>(File.ReadAllText(file));
            return pointer is not null && Directory.Exists(pointer.WorktreePath) && SafeId(pointer.ChatId) &&
                (pointer.PrivateGitDirectory is null || Directory.Exists(pointer.PrivateGitDirectory)) ? pointer : null;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    private static bool SafeId(string id) => id.Length == 32 && id.All(char.IsAsciiHexDigit);

    private static string Folder(string root, string repository)
    {
        var full = Path.GetFullPath(repository).TrimEnd(Path.DirectorySeparatorChar);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full.ToUpperInvariant())))[..16];
        return Path.Combine(root, key);
    }
}
