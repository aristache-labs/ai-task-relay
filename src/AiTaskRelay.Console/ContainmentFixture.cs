using System.Diagnostics;
using System.Runtime.InteropServices;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Harness;

public static class ContainmentFixture
{
    public static string Dotnet { get; } = Path.GetFullPath(Path.Combine(
        RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet.exe"));

    public static string[] Arguments(string role, string directory) =>
        [typeof(ContainmentFixture).Assembly.Location, "containment-fixture", role, directory];

    /// <summary>
    /// How to start a fixture process: through dotnet.exe when the app runs on a shared runtime, else (a self-contained publish,
    /// which has no dotnet.exe) through the running app's own exe, which answers the same "containment-fixture" arguments.
    /// </summary>
    public static (string Executable, string[] Arguments) Launcher(string role, string directory) => File.Exists(Dotnet)
        ? (Dotnet, Arguments(role, directory))
        : (Environment.ProcessPath!, ["containment-fixture", role, directory]);

    public static Process Start(string role, string directory, bool isolateStdio = false)
    {
        var (executable, arguments) = Launcher(role, directory);
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = isolateStdio,
            RedirectStandardOutput = isolateStdio,
            RedirectStandardError = isolateStdio,
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new InvalidOperationException("Could not start fixture process.");
    }

    public static async Task<int> RunAsync(string role, string directory)
    {
        if (role == "owner")
        {
            using var lease = new WindowsWriterLease(directory);
            var run = Guid.NewGuid();
            if (!lease.TryAcquire(run))
                return 1;
            var (executable, arguments) = Launcher("parent", directory);
            lease.Launch(run, executable, arguments, directory);
            await Task.Delay(TimeSpan.FromSeconds(45));
            return 0;
        }

        var next = role switch
        {
            "parent" => "child",
            "child" => "grandchild",
            "grandchild" => null,
            _ => throw new ArgumentException("Unknown fixture process role.", nameof(role)),
        };
        using var descendant = next is null ? null : Start(next, directory);
        var marker = Path.Combine(directory, role + ".pid");
        File.WriteAllText(marker + ".tmp", Environment.ProcessId.ToString());
        File.Move(marker + ".tmp", marker);
        var timeout = Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(directory, role + ".stop")) && timeout.Elapsed < TimeSpan.FromSeconds(45))
        {
            if (role == "child" && File.Exists(Path.Combine(directory, "child.write")))
            {
                File.AppendAllText(Path.Combine(directory, "tracked.txt"), "child still writing\n");
                // Signal only after the write is complete and the file is closed; the child then stays alive.
                var wrote = Path.Combine(directory, "child.wrote");
                File.WriteAllText(wrote + ".tmp", "");
                File.Move(wrote + ".tmp", wrote);
                File.Delete(Path.Combine(directory, "child.write"));
            }
            await Task.Delay(25);
        }
        return 0;
    }
}
