using Avalonia.Interactivity;

namespace AiTaskRelay.Desktop;

/// <summary>
/// The composer's Collaborate toggle, the card where the operator approves the project's check commands (once per project, saved),
/// and Request review.
/// </summary>
public partial class DemoWindow
{
    /// <summary>Approved check commands by project (see <see cref="LiveChatSession.ProjectKey"/>).</summary>
    private Dictionary<string, string[]> _projectChecks = new(StringComparer.OrdinalIgnoreCase);
    private bool _syncingCollaborate;

    private void RestoreCollaborate(ChatSettings settings, LiveChatSession chat)
    {
        _projectChecks = new(settings.Checks ?? [], StringComparer.OrdinalIgnoreCase);
        var approved = _projectChecks.TryGetValue(chat.ProjectKey(), out var checks);
        chat.Checks = approved ? checks! : [];
        chat.Collaborate = settings.Collaborate && approved;
        SetCollaborateToggle(chat.Collaborate);
    }

    private void SetCollaborateToggle(bool on)
    {
        _syncingCollaborate = true;
        CollaborateToggle.IsChecked = on;
        _syncingCollaborate = false;
    }

    private void CollaborateChanged(object? sender, RoutedEventArgs args)
    {
        if (_syncingCollaborate || Chat is not { } chat)
            return;
        var on = CollaborateToggle.IsChecked == true;
        if (on && !_projectChecks.ContainsKey(chat.ProjectKey()))
        {
            ShowChecksCard(chat); // stays off in the session until the commands are approved
            return;
        }
        if (on)
            chat.Checks = _projectChecks[chat.ProjectKey()];
        chat.Collaborate = on;
        ChecksCard.IsVisible = false;
        SaveSettings();
    }

    private void EditChecksClicked(object? sender, RoutedEventArgs args)
    {
        if (Chat is { } chat)
            ShowChecksCard(chat);
    }

    private void ShowChecksCard(LiveChatSession chat)
    {
        var commands = _projectChecks.TryGetValue(chat.ProjectKey(), out var saved) ? saved : CheckPlan.Detect(chat.WorktreePath);
        ChecksEditor.Text = string.Join(Environment.NewLine, commands);
        ChecksError.IsVisible = commands.Length == 0;
        ChecksError.Text = "Relay found no test command in this project. Type one, for example: dotnet test";
        ChecksCard.IsVisible = true;
        ChecksEditor.Focus();
    }

    private void ApproveChecks(object? sender, RoutedEventArgs args)
    {
        if (Chat is not { } chat)
            return;
        var commands = (ChecksEditor.Text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (Problem(commands) is { } problem)
        {
            (ChecksError.Text, ChecksError.IsVisible) = (problem, true);
            return;
        }
        _projectChecks[chat.ProjectKey()] = commands;
        chat.Checks = commands;
        chat.Collaborate = true;
        SetCollaborateToggle(true);
        ChecksCard.IsVisible = false;
        SaveSettings();
    }

    /// <summary>Why the commands cannot be approved, or null. Checked here so a typo never reaches a fix job as a "failed check".</summary>
    private static string? Problem(string[] commands)
    {
        if (commands.Length == 0)
            return "Add at least one command, or Cancel.";
        var path = Environment.GetEnvironmentVariable("PATH");
        foreach (var command in commands)
        {
            if (CheckPlan.Split(command) is not { } parts)
                return $"Relay can't run \"{command}\": use one program and its arguments, without pipes, && or redirects.";
            if (CheckPlan.Resolve(command, path) is null)
                return $"Relay can't find {parts[0]} as a program (.exe) on PATH.";
        }
        return null;
    }

    private void CancelChecks(object? sender, RoutedEventArgs args)
    {
        ChecksCard.IsVisible = false;
        if (Chat is { } chat && !_projectChecks.ContainsKey(chat.ProjectKey()))
        {
            chat.Collaborate = false;
            SetCollaborateToggle(false);
        }
    }

    private void RequestReviewClicked(object? sender, RoutedEventArgs args) => RunAction(async () =>
    {
        if (Chat is { } chat)
            await Task.Run(chat.RequestReview);
    });
}
