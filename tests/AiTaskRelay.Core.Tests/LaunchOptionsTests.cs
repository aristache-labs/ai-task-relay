using AiTaskRelay.Desktop;
using AiTaskRelay.Harness;
using AiTaskRelay.Platform.Windows;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;

namespace AiTaskRelay.Core.Tests;

public sealed class LaunchOptionsTests
{
    [Fact]
    public void NoFlagKeepsDefaultBehavior()
    {
        var options = LaunchOptions.Parse([]);
        Assert.Null(options.HistoryDirectory);
        Assert.Null(options.Error);
        Assert.False(options.NoSave);
        Assert.True(LaunchOptions.Parse(["--no-save"]).NoSave);
        Assert.True(LaunchOptions.Parse(["--stress"]).NoSave);
    }

    [Fact]
    public void ValidPathBecomesAFullPath()
    {
        var options = LaunchOptions.Parse(["--history-dir", Path.Combine("relative", "history")]);
        Assert.Null(options.Error);
        Assert.Equal(Path.GetFullPath(Path.Combine("relative", "history")), options.HistoryDirectory);
    }

    [Theory]
    [InlineData("--history-dir")]
    [InlineData("--history-dir", "")]
    [InlineData("--history-dir", "   ")]
    [InlineData("--history-dir", "--no-save")]
    [InlineData("--history-dir", "bad\0path")]
    public void MissingOrInvalidPathIsAStartupErrorWithoutAFallback(params string[] args)
    {
        var options = LaunchOptions.Parse(args);
        Assert.NotNull(options.Error);
        Assert.Null(options.HistoryDirectory);
    }

    [Fact]
    public void PathThatIsAFileIsRejected()
    {
        var file = Path.GetTempFileName();
        try
        {
            var options = LaunchOptions.Parse(["--history-dir", file]);
            Assert.Contains("file", options.Error);
            Assert.Null(options.HistoryDirectory);
        }
        finally { File.Delete(file); }
    }

    [AvaloniaFact]
    public async Task StartupErrorWindowStartsNothingAndNeverTouchesDefaultHistory()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var before = Snapshot(DemoHistory_Default());
        var window = new DemoWindow("--history-dir needs a folder path.");
        window.Show();
        try
        {
            await Task.Delay(300);
            Assert.Equal("STARTUP ERROR", Text(window, "ActivityLabel"));
            Assert.Contains("needs a folder path", Text(window, "ActivityText"));
            foreach (var name in new[] { "SendButton", "NoSaveButton", "NewSavedButton", "DeleteHistoryButton" })
                Assert.False(window.FindControl<Button>(name)!.IsEnabled, name);
            Assert.Equal(0, window.FindControl<ListBox>("ChatList")!.ItemCount);
        }
        finally { await Close(window); }
        Assert.Equal(before, Snapshot(DemoHistory_Default()));
    }

    [AvaloniaFact]
    public async Task ValidHistoryDirIsUsedAndDefaultHistoryIsUntouched()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var sandbox = new FixtureScenario();
        var directory = Path.Combine(Path.GetDirectoryName(sandbox.HistoryPath)!, "custom-history");
        var before = Snapshot(DemoHistory_Default());
        var window = new DemoWindow(noSave: false, historyDirectory: directory);
        window.Show();
        string? demoFixture = null;
        try
        {
            await Until(() => window.FindControl<Button>("SendButton")!.IsEnabled);
            var checkpoint = Path.Combine(directory, "task.json");
            Assert.True(File.Exists(checkpoint));
            demoFixture = new EncryptedTaskStore(checkpoint, new CurrentUserKeyProtector(), keepRecovery: true).Load()!.FixtureDirectory;
        }
        finally
        {
            await Close(window);
            if (demoFixture is not null)
                FixtureScenario.Reopen(demoFixture).Dispose();
        }
        Assert.Equal(before, Snapshot(DemoHistory_Default()));
    }

    private static string DemoHistory_Default() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AI Task Relay Demo", "History");

    private static string Text(Window window, string name) => window.FindControl<TextBlock>(name)!.Text ?? "";

    private static string[] Snapshot(string directory) => !Directory.Exists(directory) ? ["<absent>"] :
        Directory.GetFileSystemEntries(directory, "*", SearchOption.AllDirectories).Order()
            .Select(path => $"{path}|{(File.Exists(path) ? new FileInfo(path).Length : -1)}|{File.GetLastWriteTimeUtc(path).Ticks}").ToArray();

    private static async Task Close(Window window)
    {
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.Close();
        await Until(() => closed);
    }

    private static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!ready())
            await Task.Delay(25, timeout.Token);
    }
}
