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
            var window = new DemoWindow(noSave: stress || desktop.Args?.Contains("--no-save") == true);
            if (stress)
                window.SeedHistory(5000);
            desktop.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }
}
