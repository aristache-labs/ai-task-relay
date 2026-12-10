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
                : options.LiveHandoff ? new DemoWindow(new RealLiveBackend())
                : new DemoWindow(options.NoSave, options.HistoryDirectory);
            if (options.Stress && options.Error is null)
                window.SeedHistory(5000);
            desktop.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }
}
