using System.Security.Cryptography;
using AiTaskRelay.Core;

namespace AiTaskRelay.Harness;

public sealed class FixtureScenario : IDisposable
{
    private readonly DirectoryInfo _root;

    public GitWorktree Source { get; }
    public GitWorktree Worktree { get; }
    public string DirectoryPath => _root.FullName;
    public string HistoryPath => Path.Combine(_root.FullName, "relay-history", "task.json");

    public FixtureScenario()
    {
        _root = Directory.CreateTempSubdirectory("ai-task-relay-");
        Source = new GitWorktree(Directory.CreateDirectory(Path.Combine(_root.FullName, "source")).FullName);
        Worktree = new GitWorktree(Path.Combine(_root.FullName, "task"));
        try
        {
            Source.Run("init", "--template=", "--initial-branch=main", "--object-format=sha1");
            Source.Run("config", "core.autocrlf", "false");
            // Fixed loose objects for tracked.txt, the root tree, and the fixture commit.
            Import("d950090c376331ff798cc2c5d2b081dba5c5880a", "eJxLyslPUjA0Z0jLrCgpLUpVSEosTs3JzEvlAgBuKgic");
            Import("dbd91c72df794fa1e52366535988dd95e51f79ab", "eJwrKUpNVTC2ZDA0MDAzMVEoKUpMzk5N0SupKGG4GcDJY55s+L+y59DRSxsaby892sEFAG7UEmY=");
            Import("b2d5011fffa7936cdb3467ffcbbe03f88412d2e5", "eJyljUEOwiAQRV1zitmbmEKllMQYVz2ANxiYIZJAa5AavL1RewP/4udt/vt+yTlWUJ3c1cIM5MhKbxQFY48BJWvVD4PutR1HIqtZy2AsOoFrvS0FrpzwBVNsdS0Mp/CDCzfM98SHOD8xRTqDNN0W2H9a+O9x5T8UYoqNCbYBOHxwijOLN9CDQ2M=");
            Source.Run("update-ref", "HEAD", "b2d5011fffa7936cdb3467ffcbbe03f88412d2e5");
            Source.Run("read-tree", "HEAD");
            Source.Run("checkout-index", "--all");
            Source.Run("worktree", "add", "--detach", Worktree.Path, "HEAD");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private FixtureScenario(DirectoryInfo root)
    {
        _root = root;
        ValidateRoot();
        Source = new GitWorktree(Path.Combine(root.FullName, "source"));
        Worktree = new GitWorktree(Path.Combine(root.FullName, "task"));
        var sourceHead = Source.Run("rev-parse", "HEAD").TrimEnd('\r', '\n');
        if (sourceHead != "b2d5011fffa7936cdb3467ffcbbe03f88412d2e5" ||
            Worktree.Run("rev-parse", "HEAD").TrimEnd('\r', '\n') != sourceHead)
            throw new IOException("The saved demo fixture no longer matches its baseline.");
    }

    public static FixtureScenario Reopen(string directory) => new(new DirectoryInfo(directory));

    public void Dispose()
    {
        ValidateRoot();

        // Git writes loose objects read-only on Windows.
        var files = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in _root.EnumerateFiles("*", files))
        {
            if (file.IsReadOnly)
                file.IsReadOnly = false;
        }
        // A killed process can hold its working directory for a moment after Windows reports it exited, so retry briefly.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                _root.Delete(recursive: true);
                return;
            }
            catch (Exception error) when (attempt < 20 && error is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
                _root.Refresh();
            }
        }
    }

    private void ValidateRoot()
    {
        var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        if (!_root.Exists || Path.GetDirectoryName(_root.FullName) != tempRoot ||
            !_root.Name.StartsWith("ai-task-relay-", StringComparison.Ordinal) ||
            (_root.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Expected a disposable Relay fixture in the system temporary directory.");
    }

    private void Import(string id, string compressed)
    {
        var directory = Directory.CreateDirectory(Path.Combine(Source.Path, ".git", "objects", id[..2]));
        File.WriteAllBytes(Path.Combine(directory.FullName, id[2..]), Convert.FromBase64String(compressed));
    }

    public async Task RunHandoffAsync(AgentKind from, AgentKind to, Action<string> report)
    {
        const string request = "Update the tracked fixture and run its check.";
        const string check = "Fixture check";
        const string stagedText = "staged fixture edit\n";
        const string workingText = "staged fixture edit\nunstaged fixture edit\n";
        const string workingStatus = "MM tracked.txt\0?? notes.txt\0";

        var originalStatus = Source.Run("status", "--porcelain=v1", "-z");
        var originalHead = Source.Run("rev-parse", "HEAD");
        var originalFile = File.ReadAllText(Path.Combine(Source.Path, "tracked.txt"));
        var originalIndex = IndexPath(Source);
        var indexHash = HashFile(originalIndex);
        Require(Worktree.Run("rev-parse", "HEAD") == originalHead, "The worktree did not use the fixed baseline.");
        Require(IndexPath(Worktree) != originalIndex && File.Exists(IndexPath(Worktree)),
            "The linked worktree must have its own index.");

        var writer = new SimulatedWriterLease();
        var coordinator = new TaskCoordinator(Worktree, writer, new MemoryTaskStore(), new TaskRecord(request));
        var first = new FakeAgentAdapter(from, onStart: run =>
        {
            var tracked = Path.Combine(run.WorktreePath, "tracked.txt");
            File.WriteAllText(tracked, stagedText);
            Worktree.Run("add", "--", "tracked.txt");
            File.WriteAllText(tracked, workingText);
            File.WriteAllText(Path.Combine(run.WorktreePath, "notes.txt"), "untracked fixture edit\n");
            coordinator.RecordCheck(run.Id, check, CheckStatus.Running);
        });
        var receiver = new FakeAgentAdapter(to, onStart: run =>
        {
            Require(run.WorktreePath == Worktree.Path, "The receiver started in a different worktree.");
            Require(Worktree.Run("show", ":tracked.txt") == stagedText, "The staged bytes changed before the receiver started.");
            Require(File.ReadAllText(Path.Combine(run.WorktreePath, "tracked.txt")) == workingText, "The unstaged bytes changed.");
            Require(File.ReadAllText(Path.Combine(run.WorktreePath, "notes.txt")) == "revised untracked fixture edit\n", "The untracked bytes changed.");
        });

        Require(coordinator.Start(first) && first.Runs.Single().Input == request, "The first fake did not start.");
        coordinator.UpdateContext("Keep the staged edit.", "Continue from the existing files.", "Rerun the interrupted fixture check.");
        Require(Worktree.Run("status", "--porcelain=v1", "-z") == workingStatus, "Expected staged, unstaged, and untracked changes.");

        var firstRun = first.Runs.Single().Id;
        coordinator.ObserveTurnEnd(firstRun, RunOutcome.Interrupted);
        Require(coordinator.Task.Stage == TaskStage.Stopping && writer.IsHeld, "The terminal event released the writer.");
        Require(!coordinator.ObserveWriterExit() && coordinator.Preview(to) is null && receiver.Runs.Count == 0,
            "The receiver was allowed to start while the writer was active.");
        report("Simulated terminal event received. Handoff blocked while the simulated writer remains active.");

        writer.ConfirmExit(firstRun);
        Require(coordinator.ObserveWriterExit(), "Independent writer exit was not accepted.");
        var canceled = coordinator.Preview(to) ?? throw new InvalidOperationException("Expected a preview.");
        coordinator.Cancel(canceled.Id);
        Require(!coordinator.Confirm(canceled.Id, receiver) && receiver.Runs.Count == 0, "Cancel sent a handoff.");

        var stale = coordinator.Preview(to) ?? throw new InvalidOperationException("Expected a preview.");
        File.WriteAllText(Path.Combine(Worktree.Path, "notes.txt"), "revised untracked fixture edit\n");
        Require(Worktree.Run("status", "--porcelain=v1", "-z") == workingStatus, "The stale-preview fixture changed its status codes.");
        Require(!coordinator.Confirm(stale.Id, receiver) && receiver.Runs.Count == 0, "A stale preview was sent.");

        var preview = coordinator.Preview(to) ?? throw new InvalidOperationException("Expected a fresh preview.");
        Require(preview.Text.Contains("Unverified: Fixture check", StringComparison.Ordinal), "Preview lost interrupted check evidence.");
        Require(preview.Text.Contains("Keep the staged edit.", StringComparison.Ordinal) &&
            preview.Text.Contains("Continue from the existing files.", StringComparison.Ordinal) &&
            preview.Text.Contains("Rerun the interrupted fixture check.", StringComparison.Ordinal), "Preview lost task context.");
        Require(!preview.Text.Contains("revised untracked fixture edit", StringComparison.Ordinal), "Preview included raw file contents.");
        preview = coordinator.RevisePreview(preview.Id, preview.Text.Replace("Keep the staged edit.", "Preserve the staged edit.", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("Could not revise the preview.");
        report($"Simulated operator preview for {to}{Environment.NewLine}{preview.Text.TrimEnd()}");

        var startTogether = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmations = Enumerable.Range(0, 2).Select(async _ =>
        {
            await startTogether.Task;
            return coordinator.Confirm(preview.Id, receiver);
        }).ToArray();
        startTogether.SetResult();
        var results = await Task.WhenAll(confirmations);
        Require(results.Count(accepted => accepted) == 1 && receiver.Runs.Single().Input == preview.Text,
            "Duplicate confirmation started more than one run or the reviewed text changed.");
        var continuedRun = receiver.Runs.Single().Id;
        coordinator.ObserveTurnEnd(continuedRun, RunOutcome.Completed);
        writer.ConfirmExit(continuedRun);
        Require(coordinator.ObserveWriterExit() && coordinator.Task.Stage == TaskStage.Completed, "The receiver did not finish.");

        Require(coordinator.Task.Checks.Single().Status == CheckStatus.Unverified, "An interrupted check was reported as verified.");
        Require(Worktree.Run("status", "--porcelain=v1", "-z") == workingStatus &&
            Worktree.Run("rev-parse", "HEAD") == originalHead, "Switching changed the worktree status or HEAD.");
        Require(Source.Run("status", "--porcelain=v1", "-z") == originalStatus &&
            Source.Run("rev-parse", "HEAD") == originalHead &&
            HashFile(originalIndex) == indexHash &&
            File.ReadAllText(Path.Combine(Source.Path, "tracked.txt")) == originalFile &&
            !File.Exists(Path.Combine(Source.Path, "notes.txt")), "The original checkout or its index changed.");
        Require(!Directory.Exists(Path.GetDirectoryName(HistoryPath)), "The memory-only task wrote local history.");
        report("One confirmation accepted. Cancel and stale preview sent nothing. The interrupted check remains Unverified.");
        report("Real Git verified MM tracked.txt and ?? notes.txt, preserved staged bytes and HEAD, and an unchanged original checkout and index hash.");
        report("Memory-only run created no Relay history files.");
    }

    private static string IndexPath(GitWorktree worktree) =>
        worktree.Run("rev-parse", "--path-format=absolute", "--git-path", "index").TrimEnd('\r', '\n');

    private static string HashFile(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
