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

    public static Process Start(string role, string directory, bool isolateStdio = false)
    {
        var info = new ProcessStartInfo(Dotnet)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = isolateStdio,
            RedirectStandardOutput = isolateStdio,
            RedirectStandardError = isolateStdio,
        };
        foreach (var argument in Arguments(role, directory))
            info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new InvalidOperationException("Could not start fixture process.");
    }

    internal static async Task<int> RunAsync(string role, string directory)
    {
        if (role == "owner")
        {
            using var lease = new WindowsWriterLease(directory);
            var run = Guid.NewGuid();
            if (!lease.TryAcquire(run))
                return 1;
            lease.Launch(run, Dotnet, Arguments("parent", directory), directory);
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
