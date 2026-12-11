using System.Collections.ObjectModel;
using AiTaskRelay.Desktop;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Xunit;

namespace AiTaskRelay.Core.Tests;

/// <summary>Opt-in: saves a picture of the demo window to RELAY_SCREENSHOT for a visual check. Skipped (passes) otherwise.</summary>
public sealed class WindowScreenshotTests
{
    [AvaloniaFact]
    public async Task SavesAPictureOfTheDemoWindow()
    {
        if (Environment.GetEnvironmentVariable("RELAY_SCREENSHOT") is not { Length: > 0 } folder)
            return;
        using var fixture = new AiTaskRelay.Harness.FixtureScenario();
        var window = new DemoWindow(noSave: true, historyDirectory: Path.GetDirectoryName(fixture.HistoryPath)!) { Width = 1440, Height = 900 };
        window.Show();
        try
        {
            var chat = window.GetVisualDescendants().OfType<ListBox>().First(list => list.Name == "ChatList");
            var lines = (ObservableCollection<DemoWindow.ChatLine>)chat.ItemsSource!;
            lines.Add(new("You", "check the project and find what is wrong", true));
            lines.Add(new("Codex", "I ran the checks. **Two problems:**\n\n- `cargo test` crashes with `0xc0000139`\n- the README is behind\n\n| Check | Result |\n|---|---|\n| no_mocks | Pass |\n| updater_check | **Fail** |", false));
            lines.Add(new("Relay", "Codex usage: 20,498 tokens in this conversation (10 output).", false));
            lines.Add(new("Relay", "Codex → Claude · confirmed handoff · claude-haiku-5-5 / low", false));
            lines.Add(new("You", "update the readme", true));
            lines.Add(new("Claude · thinking", "The README version is stale; check Cargo.toml first.", false));
            lines.Add(new("Claude · tool", "Read `lumabar-clone/README.md`", false));
            lines.Add(new("Claude", "I'll update the version line and the command count.", false, "Thinking 12s"));
            for (var tick = 0; tick < 30; tick++)
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                await Task.Delay(50);
            }
            window.CaptureRenderedFrame()!.Save(Path.Combine(folder, "relay-window.png"));
        }
        finally { window.Close(); }
    }
}
