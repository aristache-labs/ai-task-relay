using AiTaskRelay.Core;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Desktop;

internal sealed class DemoHistory : ITaskStore, IDisposable
{
    internal static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AI Task Relay Demo", "History");

    private readonly FileStream _access;
    private readonly EncryptedTaskStore _store;
    private readonly object _gate = new();
    private bool _disposed;

    internal DemoHistory(string directory)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Saved demo history requires Windows CurrentUser DPAPI.");

        Directory.CreateDirectory(directory);
        try
        {
            _access = new FileStream(Path.Combine(directory, "history.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error) when ((error.HResult & 0xFFFF) is 32 or 33)
        {
            throw new IOException("Another demo window is using saved history.", error);
        }
        _store = new EncryptedTaskStore(Path.Combine(directory, "task.json"), new CurrentUserKeyProtector(), keepRecovery: true);
    }

    internal bool IsDeleted => WithStore(() => _store.IsDeleted);
    public TaskRecord? Load() => WithStore(_store.Load);
    public void Save(TaskRecord task) => WithStore(() => { _store.Save(task); return true; });
    internal void Delete() => WithStore(() => { _store.Delete(); return true; });
    internal void StartAfterDeletion(TaskRecord task) => WithStore(() => { _store.StartAfterDeletion(task); return true; });

    private T WithStore<T>(Func<T> action)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return action();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _access.Dispose();
        }
    }
}
