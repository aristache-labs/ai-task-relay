using AiTaskRelay.Core;
using AiTaskRelay.Desktop;
using AiTaskRelay.Harness;
using AiTaskRelay.Platform.Windows;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(AiTaskRelay.Core.Tests.DemoTestApp))]

namespace AiTaskRelay.Core.Tests;

public static class DemoTestApp
{
    // RELAY_SCREENSHOT=<folder> renders real pixels (Skia) so WindowScreenshotTests can save pictures of the window; normal runs draw nothing.
    public static AppBuilder BuildAvaloniaApp() => Environment.GetEnvironmentVariable("RELAY_SCREENSHOT") is { Length: > 0 }
        ? AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
        : AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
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
            await Until(() => Get<Button>(owner, "StopButton").IsEnabled);
            Click(Get<Button>(owner, "StopButton"));
            await Until(() => Get<Button>(owner, "SwitchButton").IsEnabled);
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
    public async Task ScrollingUpStopsFollowingAndJumpToLatestReturnsToTheEnd()
    {
        using var fixture = new AiTaskRelay.Harness.FixtureScenario();
        var window = new DemoWindow(noSave: true, historyDirectory: Path.GetDirectoryName(fixture.HistoryPath)!);
        window.SeedHistory(300);
        window.Show();
        try
        {
            var chat = Get<ListBox>(window, "ChatList");
            var jump = Get<Button>(window, "JumpToLatest");
            var viewer = chat.GetVisualDescendants().OfType<ScrollViewer>().First();
            bool AtEnd() => viewer.Offset.Y + viewer.Viewport.Height >= viewer.Extent.Height - 80;
            await Until(() => viewer.Extent.Height > viewer.Viewport.Height && AtEnd());
            Assert.False(jump.IsVisible);

            viewer.Offset = new Vector(0, viewer.Offset.Y - 2000);
            await Until(() => jump.IsVisible);
            Click(jump);
            await Until(() => AtEnd() && !jump.IsVisible);
        }
        finally { window.Close(); }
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
            var checks = Get<ItemsControl>(window, "CheckRows");

            await Until(() => stop.IsEnabled && approval.IsVisible);
            Assert.True(stop.IsVisible);
            Assert.False(Get<Button>(window, "SendButton").IsVisible);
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

            Assert.False(changes.IsVisible);
            Click(changeToggle);
            Assert.True(changes.IsVisible);
            Click(stop);
            Assert.Contains("active writer", activity.Text);
            Assert.False(switchAgent.IsEnabled);
            Assert.False(approval.IsVisible);
            Assert.Equal("Keep my draft while streaming", composer.Text);
            await Until(() => switchAgent.IsEnabled);
            Assert.False(stop.IsVisible);
            Assert.True(Get<Button>(window, "SendButton").IsVisible);
            // The interrupted runs and the new one are the same check: one card, however many times it ran.
            Assert.Single(checks.Items.Cast<DemoWindow.CheckRow>());
            Assert.False(Directory.Exists(noSaveDirectory));
            Click(switchAgent);
            await Until(() => preview.IsVisible && Get<Button>(window, "CancelPreviewButton").IsEnabled);
            Assert.Contains("Unverified", Get<SelectableTextBlock>(window, "PreviewText").Text);
            Click(Get<Button>(window, "CancelPreviewButton"));
            await Until(() => !preview.IsVisible && switchAgent.IsEnabled);
            Assert.Contains("Codex", active.Text);

            Click(switchAgent);
            await Until(() => Get<Button>(window, "ConfirmButton").IsEnabled);
            await SelectAndReview(window, "claude-sonnet-5-5", "xhigh");
            await Until(() => Get<Button>(window, "ConfirmButton").IsEnabled);
            Click(Get<Button>(window, "ConfirmButton"));
            await Until(() => stop.IsEnabled && approval.IsVisible);
            Assert.Contains("Claude", active.Text);
            Assert.Equal("Claude · simulated\nclaude-sonnet-5-5 / xhigh", Get<TextBlock>(window, "RailAgent").Text);
            Click(Get<Button>(window, "DisconnectButton"));
            Assert.False(approval.IsVisible);
            Assert.False(switchAgent.IsEnabled);
            await Until(() => switchAgent.IsEnabled);
            Click(switchAgent);
            await Until(() => Get<Button>(window, "ConfirmButton").IsEnabled);
            await SelectAndReview(window, "gpt-6.1-terra", "medium");
            await Until(() => Get<Button>(window, "ConfirmButton").IsEnabled);
            Click(Get<Button>(window, "ConfirmButton"));
            await Until(() => stop.IsEnabled);
            Assert.Contains("Codex", active.Text);
            Assert.Equal("Codex · simulated\ngpt-6.1-terra / medium", Get<TextBlock>(window, "RailAgent").Text);
            var files = Get<ItemsControl>(window, "FileRows").Items.Cast<string>();
            Assert.Contains("MM tracked.txt", files);
            Assert.Contains("?? notes.txt", files);
            Assert.Single(checks.Items.Cast<DemoWindow.CheckRow>()); // still the one card for the same check after the handoff
        }
        finally
        {
            var closed = false;
            window.Closed += (_, _) => closed = true;
            window.Close();
            await Until(() => closed);
        }

        static async Task SelectAndReview(DemoWindow window, string model, string effort)
        {
            var selector = Get<ComboBox>(window, "DemoModelSelector");
            var efforts = Get<ComboBox>(window, "DemoEffortSelector");
            var confirm = Get<Button>(window, "ConfirmButton");
            var review = Get<Button>(window, "ReviewDemoSelectionButton");
            selector.SelectedItem = ((IEnumerable<ModelOption>)selector.ItemsSource!).Single(option => option.Id == model);
            Assert.False(confirm.IsEnabled);
            Assert.True(review.IsVisible);
            Click(review);
            await Until(() => confirm.IsEnabled);
            efforts.SelectedItem = effort;
            Assert.Equal(effort, efforts.SelectedItem);
            Assert.False(confirm.IsEnabled);
            Assert.Contains("Review the updated handoff", Get<TextBlock>(window, "PreviewNote").Text);
            Click(review);
        }
    }

    [AvaloniaFact]
    public async Task SettingsShowsAllSectionsAndClosesWithEscape()
    {
        using var fixture = new AiTaskRelay.Harness.FixtureScenario();
        var window = new DemoWindow(noSave: true, historyDirectory: Path.GetDirectoryName(fixture.HistoryPath)!);
        window.Show();
        try
        {
            await Until(() => Get<Button>(window, "StopButton").IsEnabled);
            Click(Get<Button>(window, "SettingsButton"));
            var card = Get<Border>(window, "SettingsCard");
            var sidebar = Get<Border>(window, "ProjectSidebar");
            var shell = Get<Grid>(window, "Shell");
            Assert.True(card.IsVisible);
            await Until(() => card.Bounds.Width > 0 && card.Bounds.Width == shell.Bounds.Width);
            Assert.False(sidebar.IsVisible);
            Assert.Equal(["General", "Agents", "Privacy", "Setup", "Keyboard"],
                Get<TabControl>(window, "SettingsTabs").Items.Cast<TabItem>().Select(tab => (string)tab.Header!));
            Assert.Contains("No-save", Get<TextBlock>(window, "SettingsGeneral").Text);
            Assert.Contains("gpt-6.1-sol / Low", Get<TextBlock>(window, "CodexSummary").Text);
            Assert.Contains("claude-haiku-5-5 / Low", Get<TextBlock>(window, "ClaudeSummary").Text);
            Assert.Contains("DPAPI", Get<TextBlock>(window, "SettingsPrivacy").Text);
            Assert.Contains("Esc", Get<TextBlock>(window, "SettingsKeyboard").Text);

            card.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            Assert.False(card.IsVisible);
            Assert.True(sidebar.IsVisible);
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
    public async Task ChangingDemoSettingsRevokesTheOriginalApprovalEvenAfterReverting()
    {
        using var session = new DemoSession(new MemoryTaskStore(), null);
        session.EndTurn();
        session.RequestShutdown();
        await Until(() => session.ConfirmShutdown());

        var old = session.Preview()!;
        var initial = session.Selection(AgentKind.Claude);
        session.Select(AgentKind.Claude, initial with { Effort = "medium" });
        session.Select(AgentKind.Claude, initial);

        Assert.False(session.Confirm(old));
        Assert.Equal(AgentKind.Codex, session.ActiveAdapter!.Kind);
        Assert.False(session.WriterHeld);
        var fresh = session.Preview()!;
        Assert.NotEqual(old.Id, fresh.Id);
        Assert.True(session.Confirm(fresh));
        Assert.Equal(AgentKind.Claude, session.ActiveAdapter!.Kind);
        Assert.Equal(initial, session.ActiveAdapter.Requested);
        Assert.Equal(fresh.Text, Assert.Single(session.ActiveAdapter.Runs).Input);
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
            var first = chat.GetVisualDescendants().OfType<ListBoxItem>().First();
            var name = Avalonia.Automation.AutomationProperties.GetName(first);
            Assert.StartsWith("You: Update the tracked fixture", name);
            Assert.DoesNotContain("ChatLine", name);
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
    public async Task TranscriptRowsAreNeverSelectedButMessageTextStillSelects()
    {
        using var fixture = new AiTaskRelay.Harness.FixtureScenario();
        var window = new DemoWindow(noSave: true, historyDirectory: Path.GetDirectoryName(fixture.HistoryPath)!);
        window.SeedHistory(2000);
        window.Show();
        try
        {
            var chat = Get<ListBox>(window, "ChatList");
            await Until(() => chat.ItemCount > 0 && chat.GetVisualDescendants().OfType<ListBoxItem>().Any());
            var viewer = chat.GetVisualDescendants().OfType<ScrollViewer>().First();
            viewer.Offset = new Vector(0, 400);
            await Until(() => viewer.Offset.Y > 0);
            AssertNoRowSelected(chat);

            // Click the row, then drag across its text: the text selects partially, the row never does.
            ListBoxItem? Placed() => chat.GetVisualDescendants().OfType<ListBoxItem>()
                .FirstOrDefault(item => item.Bounds.Height > 0 && item.TranslatePoint(default, window) is not null);
            await Until(() => Placed() is not null);
            var row = Placed()!;
            var text = row.GetVisualDescendants().OfType<SelectableTextBlock>().First();
            window.MouseDown(Point(window, row, 6, row.Bounds.Height / 2), MouseButton.Left);
            window.MouseUp(Point(window, row, 6, row.Bounds.Height / 2), MouseButton.Left);
            AssertNoRowSelected(chat);

            // Re-query: the realized containers can be recycled between pointer events.
            text = chat.GetVisualDescendants().OfType<SelectableTextBlock>()
                .First(block => block.Bounds.Width > 0 && block.TranslatePoint(default, window) is not null);
            var from = Point(window, text, 4, text.Bounds.Height / 2);
            var to = Point(window, text, Math.Min(text.Bounds.Width - 4, 90), text.Bounds.Height / 2);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(Point(window, text, 40, text.Bounds.Height / 2), RawInputModifiers.LeftMouseButton);
            window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            window.MouseUp(to, MouseButton.Left);
            AssertNoRowSelected(chat);

            // Headless Avalonia cannot hit-test glyphs, so partial text selection is set directly here;
            // the native Windows run covers the real pointer drag and Ctrl+C.
            text.SelectionStart = 0;
            text.SelectionEnd = 6;
            Assert.Equal(text.Text![..6], text.SelectedText);
            AssertNoRowSelected(chat);

            // Keyboard navigation moves focus between rows but never selects one.
            row.Focus();
            foreach (var key in new[] { Key.Down, Key.Down, Key.PageDown, Key.Up, Key.PageUp, Key.End, Key.Home })
            {
                window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
                AssertNoRowSelected(chat);
            }
            // Navigation still works: End and Home move focus to the last and first rows.
            window.KeyPress(Key.End, RawInputModifiers.None, PhysicalKey.None, null);
            Assert.Equal(chat.ItemCount - 1, FocusedRowIndex(window, chat));
            window.KeyPress(Key.Home, RawInputModifiers.None, PhysicalKey.None, null);
            Assert.Equal(0, FocusedRowIndex(window, chat));
            window.KeyPress(Key.A, RawInputModifiers.Control, PhysicalKey.A, null);
            AssertNoRowSelected(chat);
            Assert.InRange(chat.GetVisualDescendants().OfType<ListBoxItem>().Count(), 1, 150);
        }
        finally
        {
            var closed = false;
            window.Closed += (_, _) => closed = true;
            window.Close();
            await Until(() => closed);
        }
    }

    private static int FocusedRowIndex(Window window, ListBox chat)
    {
        var focused = TopLevel.GetTopLevel(window)!.FocusManager!.GetFocusedElement() as Visual;
        var row = focused?.GetSelfAndVisualAncestors().OfType<ListBoxItem>().FirstOrDefault();
        return row is null ? -1 : chat.IndexFromContainer(row);
    }

    private static void AssertNoRowSelected(ListBox chat)
    {
        Assert.Equal(-1, chat.SelectedIndex);
        Assert.Null(chat.SelectedItem);
        Assert.DoesNotContain(chat.GetVisualDescendants().OfType<ListBoxItem>(), item => item.IsSelected);
    }

    private static Point Point(Window window, Visual target, double x, double y) =>
        target.TranslatePoint(new Point(x, y), window)!.Value;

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
