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
            var stress = desktop.Args?.Contains("--stress") == true;
            var args = desktop.Args ?? [];
            var dirAt = Array.IndexOf(args, "--history-dir");
            // Lets manual checks use a disposable history folder instead of %LOCALAPPDATA%.
            var historyDirectory = dirAt >= 0 && dirAt + 1 < args.Length ? Path.GetFullPath(args[dirAt + 1]) : null;
            var window = new DemoWindow(noSave: stress || args.Contains("--no-save"), historyDirectory);
            if (stress)
                window.SeedHistory(5000);
            desktop.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }
}
