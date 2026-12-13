using Avalonia;

namespace AiTaskRelay.Desktop;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args) =>
        // The demo's fixture processes run through this exe when the app is published self-contained (see ContainmentFixture.Launcher).
        args is ["containment-fixture", var role, var directory]
            ? AiTaskRelay.Harness.ContainmentFixture.RunAsync(role, directory).GetAwaiter().GetResult()
            : AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
}
