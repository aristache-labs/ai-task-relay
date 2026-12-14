using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using AiTaskRelay.Core;
using AiTaskRelay.Platform.Windows;

namespace AiTaskRelay.Desktop;

/// <summary>One check's result: Passed only on exit code 0; a stop is Unverified, never Passed.</summary>
internal sealed record CheckResult(CheckStatus Status, string Detail, string Output, TimeSpan Elapsed);

/// <summary>One run of a check, kept while the chat is open so the Changes panel can show its summary, reason and output.</summary>
internal sealed record CheckRun(string Name, CheckResult Result, DateTime At);

/// <summary>
/// Runs one approved check in the worktree under the writer lease, like an agent: its own Job Object, confirmed empty before the
/// lease is released. Costs no model usage.
/// </summary>
internal static class CheckRunner
{
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);
    private const int OutputTail = 16_000;

    internal static async Task<CheckResult> RunAsync(WindowsWriterLease lease, string folder, string command, TimeSpan timeout, CancellationToken stop)
    {
        var clock = Stopwatch.StartNew();
        if (CheckPlan.Resolve(command, Environment.GetEnvironmentVariable("PATH")) is not { } launch)
            return new(CheckStatus.Failed, $"could not find {CheckPlan.Split(command)?.FirstOrDefault() ?? command} as a program (.exe) on PATH", "", clock.Elapsed);
        var runId = Guid.NewGuid();
        if (!lease.TryAcquire(runId))
            return new(CheckStatus.Unverified, "another run holds the worktree", "", clock.Elapsed);

        WriterStdio pipes;
        try { pipes = lease.LaunchStdio(runId, launch.Executable, launch.Arguments, folder); }
        catch (Exception error) when (error is Win32Exception or ArgumentException or InvalidOperationException)
        {
            try { lease.ReleaseWithoutStarting(runId); } catch (InvalidOperationException) { }
            return new(CheckStatus.Failed, $"could not start: {error.Message}", "", clock.Elapsed);
        }

        using (pipes)
        {
            pipes.Input.Dispose();
            var output = new StringBuilder();
            var read = Task.WhenAll(Pump(pipes.Output, output), Pump(pipes.Error, output));
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            limit.CancelAfter(timeout);
            var ended = true;
            try { await read.WaitAsync(limit.Token); }
            catch (OperationCanceledException)
            {
                ended = false;
                Terminate(lease, runId);
            }

            var empty = await Empty(lease, runId, TimeSpan.FromSeconds(10));
            if (!empty)
            {
                Terminate(lease, runId);
                empty = await Empty(lease, runId, TimeSpan.FromSeconds(10));
            }
            try { await read.WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }

            string tail;
            lock (output)
                tail = output.Length > OutputTail ? output.ToString(output.Length - OutputTail, OutputTail) : output.ToString();
            var exit = pipes.ExitCode();
            var (status, detail) = !empty ? (CheckStatus.Unverified, "Windows could not confirm the check's processes ended")
                : stop.IsCancellationRequested ? (CheckStatus.Unverified, "stopped, not verified")
                : !ended ? (CheckStatus.Failed, $"timed out after {Describe(timeout)}")
                : exit == 0 ? (CheckStatus.Passed, "passed")
                : (CheckStatus.Failed, exit is { } code ? $"failed, exit {code}" : "failed");
            return new(status, detail, tail, clock.Elapsed);
        }
    }

    internal static string Describe(TimeSpan time) =>
        time.TotalMinutes >= 1 ? $"{(int)time.TotalMinutes} min {time.Seconds} s" : $"{Math.Max(1, (int)Math.Round(time.TotalSeconds))} s";

    private static void Terminate(WindowsWriterLease lease, Guid runId)
    {
        try { lease.Terminate(runId); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or ObjectDisposedException) { }
    }

    private static async Task<bool> Empty(WindowsWriterLease lease, Guid runId, TimeSpan limit)
    {
        var deadline = DateTime.UtcNow + limit;
        while (true)
        {
            try
            {
                if (lease.ObserveExit(runId))
                    return true;
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException) { return false; }
            if (DateTime.UtcNow >= deadline)
                return false;
            await Task.Delay(50);
        }
    }

    private static async Task Pump(Stream stream, StringBuilder output)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        var buffer = new char[4096];
        try
        {
            int count;
            while ((count = await reader.ReadAsync(buffer)) > 0)
                lock (output)
                {
                    output.Append(buffer, 0, count);
                    if (output.Length > 2 * OutputTail)
                        output.Remove(0, output.Length - OutputTail);
                }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
    }
}
