using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace AiTaskRelay.Core;

public sealed record WorktreeSnapshot(string Fingerprint, IReadOnlyList<string> Changes);

public sealed class GitWorktree(string path, string? privateGitDirectory = null)
{
    public string Path { get; } = System.IO.Path.GetFullPath(path);

    /// <summary>Set for a plain folder: Relay's own Git history for it, kept outside the folder. Null for a real repository.</summary>
    public string? PrivateGitDirectory { get; } = privateGitDirectory is null ? null : System.IO.Path.GetFullPath(privateGitDirectory);

    /// <summary>
    /// A plain folder edited in place, tracked by a private Git history under <paramref name="root"/> so nothing is added to the folder.
    /// Each call records the folder as it is now as the baseline, so Changes and Revert cover only what happens after opening it.
    /// </summary>
    public static GitWorktree OpenPlainFolder(string folder, string root)
    {
        var full = System.IO.Path.GetFullPath(folder).TrimEnd(System.IO.Path.DirectorySeparatorChar);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full.ToUpperInvariant())))[..16];
        var gitDirectory = System.IO.Path.Combine(System.IO.Path.GetFullPath(root), key);
        var tracked = new GitWorktree(full, gitDirectory);
        if (!Directory.Exists(gitDirectory))
        {
            Directory.CreateDirectory(gitDirectory);
            tracked.Run("init", "-q");
            // shortcut: fixed list of bulky build/dependency folders; a folder's own .gitignore also applies. Make it a setting if users need more.
            File.WriteAllText(System.IO.Path.Combine(gitDirectory, "info", "exclude"),
                "node_modules/\nbin/\nobj/\n.vs/\n.venv/\n__pycache__/\ndist/\nbuild/\ntarget/\n");
        }

        tracked.Run("add", "-A");
        tracked.Run("-c", "user.name=AI Task Relay", "-c", "user.email=relay@localhost", "commit", "-q", "--allow-empty", "--no-verify", "-m", "Relay baseline");
        return tracked;
    }

    public WorktreeSnapshot Snapshot()
    {
        var status = Run(["status", "--porcelain=v1", "-z", "--untracked-files=all", "--no-renames", "--", ".", .. ToolCaches]);
        var changes = status.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Add(Run("rev-parse", "HEAD"));
        Add(Run("ls-files", "--stage", "-z"));
        Add(status);

        foreach (var change in changes)
        {
            var relativePath = change[3..].TrimEnd('/');
            var fullPath = Path;
            var segments = relativePath.Split('/');
            string? linkTarget = null;
            for (var index = 0; index < segments.Length; index++)
            {
                var segment = segments[index];
                if (segment is "" or "." or ".." || segment.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)
                    throw new IOException("Git reported an unsupported path.");

                fullPath = System.IO.Path.Combine(fullPath, segment);
                linkTarget = new FileInfo(fullPath).LinkTarget;
                if (linkTarget is not null)
                {
                    if (index != segments.Length - 1)
                        throw new IOException("Git reported a path below a symbolic link.");

                    Add("link");
                    Add(linkTarget);
                    break;
                }
            }

            if (linkTarget is not null)
                continue;

            if (!File.Exists(fullPath))
            {
                if (Directory.Exists(fullPath))
                {
                    // A submodule or nested repository: fold in its commit and status instead of refusing the whole folder.
                    // shortcut: a tracked file edited again while already modified keeps the same status, so it is not seen; hash its files if that matters.
                    var nested = new GitWorktree(fullPath);
                    Add("repository");
                    try { Add(nested.Run("rev-parse", "HEAD")); } catch (IOException) { Add("no-commit"); }
                    Add(nested.Run("status", "--porcelain=v1", "-z", "--untracked-files=all"));
                    continue;
                }
                Add("missing");
                continue;
            }

            Add("file");
            using var file = File.OpenRead(fullPath);
            Add(Convert.ToHexString(SHA256.HashData(file)));
        }

        return new WorktreeSnapshot(Convert.ToHexString(hash.GetHashAndReset()), changes);

        void Add(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            Span<byte> size = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(size, bytes.Length);
            hash.AppendData(size);
            hash.AppendData(bytes);
        }
    }

    /// <summary>True when the folder is inside a Git work tree.</summary>
    public static bool IsRepository(string folder)
    {
        try { return new GitWorktree(folder).Run("rev-parse", "--is-inside-work-tree").Trim() == "true"; }
        catch (IOException) { return false; }
    }

    /// <summary>
    /// A linked worktree of <paramref name="repository"/> on a new relay/&lt;id&gt; branch from HEAD, under <paramref name="root"/>.
    /// The repository's own checkout, branch and index are not touched.
    /// </summary>
    public static GitWorktree CreateLinked(string repository, string root)
    {
        var top = new GitWorktree(repository).Run("rev-parse", "--show-toplevel").Trim();
        var id = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
        var target = System.IO.Path.Combine(System.IO.Path.GetFullPath(root), id);
        Directory.CreateDirectory(System.IO.Path.GetFullPath(root));
        new GitWorktree(top).Run("worktree", "add", "-b", "relay/" + id, target, "HEAD");
        return new GitWorktree(target);
    }

    /// <summary>
    /// Removes a linked worktree of <paramref name="repository"/> (never its main checkout or a plain folder), changes and all,
    /// then its relay/ branch unless the branch has commits the repository's HEAD lacks. Returns a note when the branch is kept.
    /// </summary>
    public static string? RemoveLinked(string repository, GitWorktree worktree)
    {
        if (worktree.PrivateGitDirectory is not null)
            return null;
        var main = new GitWorktree(new GitWorktree(repository).Run("rev-parse", "--show-toplevel").Trim());
        static string Normal(string path) => System.IO.Path.GetFullPath(path).TrimEnd('\\', '/').ToUpperInvariant();
        var linked = main.Run("worktree", "list", "--porcelain").Split('\n')
            .Where(line => line.StartsWith("worktree ", StringComparison.Ordinal)).Select(line => Normal(line[9..].Trim())).Skip(1);
        if (!linked.Contains(Normal(worktree.Path)))
            return null;
        var branch = worktree.Run("rev-parse", "--abbrev-ref", "HEAD").Trim();
        main.Run("worktree", "remove", "--force", worktree.Path);
        if (!branch.StartsWith("relay/", StringComparison.Ordinal))
            return null;
        try { main.Run("branch", "-d", branch); }
        catch (IOException) { return $"Kept the branch {branch}: it has commits that are not in your checkout."; }
        return null;
    }

    /// <summary>
    /// A tree object of the whole working tree as it is now, untracked files included and ignored ones not, written through a
    /// throwaway index so the real index is never touched.
    /// </summary>
    // shortcut: a fixed list of tool caches that projects without a .gitignore entry would otherwise show as turn changes; extend when another shows up.
    private static readonly string[] ToolCaches =
        [":(exclude,glob)**/__pycache__/**", ":(exclude,glob)**/.pytest_cache/**", ":(exclude,glob)**/.mypy_cache/**", ":(exclude,glob)**/.ruff_cache/**"];

    public string SnapshotTree()
    {
        var index = System.IO.Path.GetTempFileName();
        try
        {
            File.Delete(index);
            RunWithIndex(index, ["add", "-A", "--", ".", .. ToolCaches]);
            return RunWithIndex(index, "write-tree").Trim();
        }
        finally { File.Delete(index); }
    }

    /// <summary>Puts one path back as it was in <paramref name="tree"/>: restored if it existed there, deleted if it did not.</summary>
    public void RestorePath(string tree, string relativePath)
    {
        var (full, gitPath) = Inside(relativePath);
        if (Run("ls-tree", tree, "--", gitPath).Trim().Length > 0)
            Run("restore", "--source", tree, "--worktree", "--", gitPath);
        else if (File.Exists(full))
            File.Delete(full);
    }

    /// <summary>A unified diff between two trees from <see cref="SnapshotTree"/>, paths relative to the worktree.</summary>
    public string DiffTrees(string from, string to, int context = 3) => Run("-c", "core.quotepath=false", "diff", "--no-color", "--no-ext-diff", "--no-renames", $"-U{context}", from, to);

    /// <summary>The path's entry in <paramref name="tree"/> (mode, type and content id), or "" when absent: equal entries mean equal files.</summary>
    public string PathEntry(string tree, string relativePath) => Run("ls-tree", tree, "--", Inside(relativePath).GitPath).Trim();

    private (string Full, string GitPath) Inside(string relativePath)
    {
        var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(Path, relativePath));
        if (!full.StartsWith(Path.TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The path is outside the worktree.", nameof(relativePath));
        return (full, System.IO.Path.GetRelativePath(Path, full).Replace('\\', '/'));
    }

    private string RunWithIndex(string index, params string[] arguments) => Run(arguments, index);

    public string Run(params string[] arguments) => Run(arguments, null);

    private string Run(string[] arguments, string? index)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = Path,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        foreach (var key in startInfo.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            startInfo.Environment.Remove(key);
        startInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        if (PrivateGitDirectory is not null)
        {
            startInfo.Environment["GIT_DIR"] = PrivateGitDirectory;
            startInfo.Environment["GIT_WORK_TREE"] = Path;
        }
        if (index is not null)
            startInfo.Environment["GIT_INDEX_FILE"] = index;
        startInfo.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        startInfo.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo) ?? throw new IOException("Could not start Git.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new IOException($"Git {arguments[0]} exited with code {process.ExitCode}: {error.GetAwaiter().GetResult().Trim()}");
        return output.GetAwaiter().GetResult();
    }
}
