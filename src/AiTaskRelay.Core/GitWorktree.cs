using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace AiTaskRelay.Core;

public sealed record WorktreeSnapshot(string Fingerprint, IReadOnlyList<string> Changes);

public sealed class GitWorktree(string path)
{
    public string Path { get; } = System.IO.Path.GetFullPath(path);

    public WorktreeSnapshot Snapshot()
    {
        var status = Run("status", "--porcelain=v1", "-z", "--untracked-files=all", "--no-renames");
        var changes = status.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Add(Run("rev-parse", "HEAD"));
        Add(Run("ls-files", "--stage", "-z"));
        Add(status);

        foreach (var change in changes)
        {
            var relativePath = change[3..];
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
                    throw new IOException("Changed Git submodules are unsupported by the fixture harness.");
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
    /// A tree object of the whole working tree as it is now, untracked files included and ignored ones not, written through a
    /// throwaway index so the real index is never touched.
    /// </summary>
    public string SnapshotTree()
    {
        var index = System.IO.Path.GetTempFileName();
        try
        {
            File.Delete(index);
            RunWithIndex(index, "add", "-A");
            return RunWithIndex(index, "write-tree").Trim();
        }
        finally { File.Delete(index); }
    }

    /// <summary>Puts one path back as it was in <paramref name="tree"/>: restored if it existed there, deleted if it did not.</summary>
    public void RestorePath(string tree, string relativePath)
    {
        var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(Path, relativePath));
        if (!full.StartsWith(Path.TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The path is outside the worktree.", nameof(relativePath));
        var gitPath = System.IO.Path.GetRelativePath(Path, full).Replace('\\', '/');
        if (Run("ls-tree", tree, "--", gitPath).Trim().Length > 0)
            Run("restore", "--source", tree, "--worktree", "--", gitPath);
        else if (File.Exists(full))
            File.Delete(full);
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
