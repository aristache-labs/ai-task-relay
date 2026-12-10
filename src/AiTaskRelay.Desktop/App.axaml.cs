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
            var window = new DemoWindow();
            if (desktop.Args?.Contains("--stress") == true)
                window.SeedHistory(5000);
            desktop.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }
}
