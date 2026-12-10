using AiTaskRelay.Desktop;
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
