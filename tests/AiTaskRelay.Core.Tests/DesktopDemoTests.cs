using AiTaskRelay.Desktop;
using AiTaskRelay.Harness;
using AiTaskRelay.Platform.Windows;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(AiTaskRelay.Core.Tests.DemoTestApp))]

namespace AiTaskRelay.Core.Tests;

public static class DemoTestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

public sealed class DesktopDemoTests
{
    [AvaloniaFact]
    public async Task SecondWindowCannotRecoverOrRewriteDeletedHistory()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var sandbox = new FixtureScenario();
        var directory = Path.GetDirectoryName(sandbox.HistoryPath)!;
        var checkpoint = Path.Combine(directory, "task.json");
        var windows = new List<DemoWindow>();
        string? demoFixture = null;
        try
        {
            var owner = Open();
            await Until(() => Get<Button>(owner, "SendButton").IsEnabled);
            var store = new EncryptedTaskStore(checkpoint, new CurrentUserKeyProtector(), keepRecovery: true);
            demoFixture = store.Load()!.FixtureDirectory;
            Get<TextBox>(owner, "Composer").Text = "conversation about to be deleted";
            Click(Get<Button>(owner, "SendButton"));
            await Until(() => Get<TextBox>(owner, "Composer").Text == "" && Get<Button>(owner, "DeleteHistoryButton").IsEnabled);

            var second = Open();
            await Until(() => Get<TextBlock>(second, "ActivityLabel").Text == "DEMO PAUSED");
            Assert.Contains("Another demo window", Get<TextBlock>(second, "ActivityText").Text);
            Assert.Equal(0, Get<ListBox>(second, "ChatList").ItemCount);
            Assert.False(Get<Button>(second, "SendButton").IsEnabled);
            Assert.False(Get<Button>(second, "DeleteHistoryButton").IsEnabled);

            Click(Get<Button>(owner, "DeleteHistoryButton"));
            Click(Get<Button>(owner, "ConfirmDeleteButton"));
            await Until(() => Get<TextBlock>(owner, "ActivityLabel").Text == "HISTORY DELETED");
            await Close(owner);
            Assert.Equal(0, Get<ListBox>(second, "ChatList").ItemCount);
            Assert.False(Get<Button>(second, "SendButton").IsEnabled);

            var reopened = Open();
            await Until(() => Get<TextBlock>(reopened, "ActivityLabel").Text == "HISTORY DELETED");
            Assert.Equal(0, Get<ListBox>(reopened, "ChatList").ItemCount);
            Assert.False(Get<Button>(reopened, "SendButton").IsEnabled);
            Assert.Null(store.Load());
            Assert.False(File.Exists(checkpoint));
            Assert.False(File.Exists(checkpoint + ".previous"));
            Assert.True(File.Exists(Path.Combine(demoFixture!, "task", "tracked.txt")));
        }
        finally
        {
            foreach (var window in windows.ToArray())
                await Close(window);
            if (demoFixture is not null)
                FixtureScenario.Reopen(demoFixture).Dispose();
        }

        DemoWindow Open()
        {
            var window = new DemoWindow(noSave: false, historyDirectory: directory);
            windows.Add(window);
            window.Show();
            return window;
        }

        async Task Close(DemoWindow window)
        {
            var closed = false;
            window.Closed += (_, _) => closed = true;
            window.Close();
            await Until(() => closed);
            windows.Remove(window);
        }
    }

    [AvaloniaFact]
    public async Task TypesAndScrollsDuringStreamingThenStopsAndHandsOffBothWays()
    {
        using var fixture = new AiTaskRelay.Harness.FixtureScenario();
        var noSaveDirectory = Path.GetDirectoryName(fixture.HistoryPath)!;
        var window = new DemoWindow(noSave: true, historyDirectory: noSaveDirectory);
        window.SeedHistory(5000);
        window.Show();
        try
        {
            var stop = Get<Button>(window, "StopButton");
            var changeToggle = Get<Button>(window, "ChangesToggle");
            var changes = Get<Border>(window, "ChangesPanel");
            var chat = Get<ListBox>(window, "ChatList");
            var composer = Get<TextBox>(window, "Composer");
            var activity = Get<TextBlock>(window, "ActivityText");
            var approval = Get<Border>(window, "ApprovalCard");
            var switchAgent = Get<Button>(window, "SwitchButton");
            var active = Get<TextBlock>(window, "ActiveAgent");
            var preview = Get<Border>(window, "PreviewCard");
            var check = Get<TextBlock>(window, "CheckRows");

            await Until(() => stop.IsEnabled && approval.IsVisible);
            Assert.Contains("Codex", active.Text);
            Assert.Equal(5002, chat.ItemCount);
            var viewer = chat.GetVisualDescendants().OfType<ScrollViewer>().First();
            await Until(() => viewer.Extent.Height > viewer.Viewport.Height);
            viewer.Offset = new Vector(0, 0);
            await Task.Delay(150);
            viewer.Offset = new Vector(0, 500);
            await Until(() => viewer.Offset.Y > 0);
            Assert.InRange(chat.GetVisualDescendants().OfType<ListBoxItem>().Count(), 1, 150);
            var streamedBefore = activity.Text;
            composer.Focus();
            window.KeyTextInput("Keep my draft while streaming");
            Assert.Equal("Keep my draft while streaming", composer.Text);
            await Until(() => activity.Text != streamedBefore);

            Click(changeToggle);
            Assert.False(changes.IsVisible);
            Click(changeToggle);
            Assert.True(changes.IsVisible);
            Click(stop);
            Assert.Contains("active writer", activity.Text);
            Assert.False(switchAgent.IsEnabled);
            Assert.False(approval.IsVisible);
            Assert.Equal("Keep my draft while streaming", composer.Text);
            await Until(() => switchAgent.IsEnabled);
            Assert.Contains("Unverified", check.Text);
            Assert.False(Directory.Exists(noSaveDirectory));
            Click(switchAgent);
            await Until(() => preview.IsVisible && Get<Button>(window, "CancelPreviewButton").IsEnabled);
            Assert.Contains("Unverified", Get<SelectableTextBlock>(window, "PreviewText").Text);
            Click(Get<Button>(window, "CancelPreviewButton"));
            await Until(() => !preview.IsVisible && switchAgent.IsEnabled);
            Assert.Contains("Codex", active.Text);

            Click(switchAgent);
            await Until(() => Get<Button>(window, "ConfirmButton").IsEnabled);
            Click(Get<Button>(window, "ConfirmButton"));
            await Until(() => stop.IsEnabled && approval.IsVisible);
            Assert.Contains("Claude", active.Text);
            Click(Get<Button>(window, "DisconnectButton"));
            Assert.False(approval.IsVisible);
            Assert.False(switchAgent.IsEnabled);
            await Until(() => switchAgent.IsEnabled);
            Click(switchAgent);
            await Until(() => Get<Button>(window, "ConfirmButton").IsEnabled);
            Click(Get<Button>(window, "ConfirmButton"));
            await Until(() => stop.IsEnabled);
            Assert.Contains("Codex", active.Text);
            Assert.Contains("MM tracked.txt", Get<TextBlock>(window, "FileRows").Text);
            Assert.Contains("?? notes.txt", Get<TextBlock>(window, "FileRows").Text);
            Assert.Contains("Unverified", check.Text);
        }
        finally
        {
            var closed = false;
            window.Closed += (_, _) => closed = true;
            window.Close();
            await Until(() => closed);
        }
    }

    [AvaloniaFact]
    public async Task ChatMessageTextIsSelectableForCopy()
    {
        using var fixture = new AiTaskRelay.Harness.FixtureScenario();
        var window = new DemoWindow(noSave: true, historyDirectory: Path.GetDirectoryName(fixture.HistoryPath)!);
        window.Show();
        try
        {
            var chat = Get<ListBox>(window, "ChatList");
            await Until(() => chat.ItemCount > 0 && chat.GetVisualDescendants().OfType<ListBoxItem>().Any());
            var texts = chat.GetVisualDescendants().OfType<SelectableTextBlock>().Select(text => text.Text).ToList();
            Assert.Contains("Update the tracked fixture, keep the staged edit, and finish the fixture check.", texts);
        }
        finally
        {
            var closed = false;
            window.Closed += (_, _) => closed = true;
            window.Close();
            await Until(() => closed);
        }
    }

    private static T Get<T>(Window window, string name) where T : Control => window.FindControl<T>(name)!;

    private static void Click(Button button)
    {
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!ready())
            await Task.Delay(25, timeout.Token);
    }
}
