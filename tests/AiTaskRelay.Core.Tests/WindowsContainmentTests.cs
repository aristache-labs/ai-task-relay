using System.ComponentModel;
using System.Diagnostics;
using AiTaskRelay.Harness;
using AiTaskRelay.Platform.Windows;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class WindowsContainmentTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitsForDescendantsOnGracefulAndHardStop(bool hardStop)
    {
        using var fixture = new FixtureScenario();
        var root = fixture.Worktree.Path;
        using var lease = new WindowsWriterLease(root);
        using var competitor = new WindowsWriterLease(root);
        var run = Guid.NewGuid();
        Assert.True(lease.TryAcquire(run));
        Assert.False(competitor.TryAcquire(Guid.NewGuid()));
        lease.Launch(run, ContainmentFixture.Dotnet, ContainmentFixture.Arguments("parent", root), root);
        using var parent = await FindProcess(root, "parent");
        using var child = await FindProcess(root, "child");
        using var grandchild = await FindProcess(root, "grandchild");

        Stop(root, "parent");
        await WaitUntil(() => parent.HasExited);
        Assert.False(lease.ObserveExit(run));
        Assert.False(competitor.TryAcquire(Guid.NewGuid()));
        Assert.False(child.HasExited);
        Assert.False(grandchild.HasExited);
        if (hardStop)
            lease.Terminate(run);
        else
        {
            Stop(root, "child");
            Stop(root, "grandchild");
        }
        await WaitUntil(() => lease.ObserveExit(run));
        await WaitUntil(() => child.HasExited && grandchild.HasExited);
        Assert.True(competitor.TryAcquire(Guid.NewGuid()));
    }

    [Fact]
    public async Task OwnerCrashKillsTheTreeAndAllowsReopen()
    {
        using var fixture = new FixtureScenario();
        var root = fixture.Worktree.Path;
        using var owner = ContainmentFixture.Start("owner", root);
        try
        {
            using var parent = await FindProcess(root, "parent");
            using var child = await FindProcess(root, "child");
            using var grandchild = await FindProcess(root, "grandchild");
            using var reopened = new WindowsWriterLease(root);
            var run = Guid.NewGuid();
            Assert.False(reopened.TryAcquire(run));
            owner.Kill();
            await WaitUntil(() => owner.HasExited && parent.HasExited && child.HasExited && grandchild.HasExited);
            await WaitUntil(() => reopened.TryAcquire(run));
        }
        finally
        {
            if (!owner.HasExited)
            {
                owner.Kill();
                await owner.WaitForExitAsync();
            }
        }
    }

    [Fact]
    public void FailedLaunchReleasesReservationWithoutStartingFixture()
    {
        using var fixture = new FixtureScenario();
        using var lease = new WindowsWriterLease(fixture.Worktree.Path);
        var run = Guid.NewGuid();
        Assert.True(lease.TryAcquire(run));
        Assert.Throws<Win32Exception>(() => lease.Launch(run, Path.Combine(fixture.Worktree.Path, "missing.exe"), [], fixture.Worktree.Path));
        lease.ReleaseWithoutStarting(run);
        Assert.False(lease.IsHeld);
    }

    private static void Stop(string root, string role) => File.WriteAllText(Path.Combine(root, role + ".stop"), "");

    private static async Task<Process> FindProcess(string root, string role)
    {
        var path = Path.Combine(root, role + ".pid");
        await WaitUntil(() => File.Exists(path));
        var process = Process.GetProcessById(int.Parse(File.ReadAllText(path)));
        _ = process.Handle;
        return process;
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(15), "Timed out waiting for fixture state.");
            await Task.Delay(25);
        }
    }
}
