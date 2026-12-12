using AiTaskRelay.Core;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace AiTaskRelay.Desktop;

public sealed partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var options = LaunchOptions.Parse(desktop.Args ?? []);
            // The live test starts nothing at launch: the window waits for the operator's first confirmation.
            var window = options.Error is { } error ? new DemoWindow(error)
                : options.LiveChatRepository is { } repository ? LiveChat(repository)
                : options.LiveHandoff ? new DemoWindow(new RealLiveBackend())
                : new DemoWindow(options.NoSave, options.HistoryDirectory);
            if (options.Stress && options.Error is null)
                window.SeedHistory(5000);
            desktop.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Opens Live chat on a new linked worktree, or in place on a plain folder. No provider runs until the operator sends a message.</summary>
    private static DemoWindow LiveChat(string repository)
    {
        try
        {
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AiTaskRelay");
            var chats = Path.Combine(data, "chats");
            // The project's saved chat reopens in its own worktree. Otherwise a Git repository gets a new linked worktree and a plain
            // folder is edited in place, tracked by Relay's private history.
            if (ChatHistory.Open(chats, repository) is var (history, saved))
                return new DemoWindow(new RealLiveChatBackend(ChatSettings.ExecutablesPath), saved, DemoWindow.LastAgent(), history, chats);
            var worktree = GitWorktree.IsRepository(repository)
                ? GitWorktree.CreateLinked(repository, Path.Combine(data, "worktrees"))
                : GitWorktree.OpenPlainFolder(repository, Path.Combine(data, "folder-history"));
            return new DemoWindow(new RealLiveChatBackend(ChatSettings.ExecutablesPath), worktree, DemoWindow.LastAgent(), ChatHistory.Start(chats, repository, worktree), chats);
        }
        catch (IOException error)
        {
            return new DemoWindow($"Live chat could not open {repository}: {error.Message}");
        }
    }
}
