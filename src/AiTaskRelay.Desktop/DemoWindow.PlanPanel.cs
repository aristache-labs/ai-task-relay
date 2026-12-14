using System.Diagnostics;
using AiTaskRelay.Core;
using Avalonia.Interactivity;

namespace AiTaskRelay.Desktop;

/// <summary>The Plan side panel: the latest plan's .md file, opened when a new plan is saved, and the Codex plan-mode chip.</summary>
public partial class DemoWindow
{
    private string? _shownPlan;

    internal string? ShownPlan => _shownPlan;

    private void ShowPlanFile(string? path)
    {
        PlanToggle.IsVisible = path is not null;
        if (path is null)
        {
            // Another chat with no plan: drop this one's panel.
            if (_shownPlan is not null)
            {
                _shownPlan = null;
                PlanBlocks.ItemsSource = null;
                ShowPlan(false);
            }
            return;
        }
        if (path == _shownPlan)
            return;
        _shownPlan = path;
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { text = $"The plan file could not be read: {error.Message}"; }
        PlanName.Text = Path.GetFileName(path);
        PlanBlocks.ItemsSource = MarkdownText.Blocks(text);
        ShowPlan(true);
    }

    private void TogglePlanPanel(object? sender, RoutedEventArgs args) => ShowPlan(!PlanPanel.IsVisible);

    private void ShowPlan(bool show)
    {
        PlanPanel.IsVisible = show;
        PlanToggle.Classes.Set("drawerOpen", show);
        if (show && ChangesPanel.IsVisible)
        {
            ChangesPanel.IsVisible = false;
            ChangesToggle.Classes.Set("drawerOpen", false);
        }
        LayoutSidePanels();
    }

    private void OpenPlanFile(object? sender, RoutedEventArgs args)
    {
        if (_shownPlan is not { } path)
            return;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { ActivityText.Text = $"Could not open the plan file: {error.Message}"; }
    }

    private void PlanChipClicked(object? sender, RoutedEventArgs args) => Chat?.SetPlanning(AgentKind.Codex, false);
}
