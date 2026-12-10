using AiTaskRelay.Core;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Desktop;

internal sealed class DemoHistory : IDisposable
{
    internal static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AI Task Relay Demo", "History");

    private readonly FileStream _access;
    internal EncryptedTaskStore Store { get; }

    internal DemoHistory(string directory)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Saved demo history requires Windows CurrentUser DPAPI.");

        Directory.CreateDirectory(directory);
        _access = new FileStream(Path.Combine(directory, "history.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Store = new EncryptedTaskStore(Path.Combine(directory, "task.json"), new CurrentUserKeyProtector(), keepRecovery: true);
    }

    public void Dispose() => _access.Dispose();
}
