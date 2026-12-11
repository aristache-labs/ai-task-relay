using AiTaskRelay.Core;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace AiTaskRelay.Desktop;

/// <summary>
/// Opt-in automatic switch after a confirmed usage limit: the quota notice counts down, then hands off with the saved share
/// defaults. Cancel or Review now stops it; it runs at most once per operator message (see <see cref="LiveChatSession.CanAutoSwitch"/>).
/// </summary>
public partial class DemoWindow
{
    internal static int AutoSwitchSeconds = 10;
    private DispatcherTimer? _autoSwitchTimer;
    private Guid? _autoSwitchRun;
    private int _autoSwitchLeft;

    /// <summary>Called while the quota notice is shown; starts the countdown once per run, then keeps the notice's text current.</summary>
    private bool ShowAutoSwitch(LiveChatSession chat, AgentKind from)
    {
        if (_record?.RunId is not { } run || !chat.CanAutoSwitch())
        {
            StopAutoSwitch();
            return false;
        }
        if (_autoSwitchRun == run && _autoSwitchTimer?.IsEnabled != true)
            return false; // cancelled or reviewed for this run: the manual buttons stay
        if (_autoSwitchRun != run)
        {
            (_autoSwitchRun, _autoSwitchLeft) = (run, AutoSwitchSeconds);
            _autoSwitchTimer ??= NewAutoSwitchTimer();
            _autoSwitchTimer.Start();
        }
        var to = from == AgentKind.Codex ? AgentKind.Claude : AgentKind.Codex;
        QuotaTitle.Text = $"{from} reached its usage limit · switching to {to} in {_autoSwitchLeft} s";
        WaitForAgent.Content = "Cancel";
        ContinueAfterQuota.Content = "Review now";
        return true;
    }

    private DispatcherTimer NewAutoSwitchTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => AutoSwitchTick();
        return timer;
    }

    private void AutoSwitchTick()
    {
        if (_closing || Chat is not { } chat || !QuotaNotice.IsVisible || _record?.RunId != _autoSwitchRun)
        {
            StopAutoSwitch();
            return;
        }
        if (--_autoSwitchLeft > 0)
        {
            ShowAutoSwitch(chat, chat.Snapshot.Active);
            return;
        }
        _autoSwitchTimer?.Stop();
        _dismissedQuotaRun = _autoSwitchRun;
        QuotaNotice.IsVisible = false;
        RunAction(async () =>
        {
            if (!await Task.Run(chat.AutoConfirm))
                ActivityText.Text = "The automatic switch could not start. Use Switch agent to review the handoff.";
        });
    }

    private void StopAutoSwitch() => _autoSwitchTimer?.Stop();

    private void AutoSwitchChanged(object? sender, RoutedEventArgs args)
    {
        if (Chat is { } chat)
            chat.AutoSwitch = AutoSwitchOnQuota.IsChecked == true;
    }

    private UsageReserve SelectedReserve(AgentKind kind) => kind == AgentKind.Codex
        ? new((double)(CodexFiveHourReserve.Value ?? 5), (double)(CodexWeeklyReserve.Value ?? 3))
        : new((double)(ClaudeFiveHourReserve.Value ?? 5), (double)(ClaudeWeeklyReserve.Value ?? 3));

    private void ApplyReserves(LiveChatSession chat)
    {
        chat.SetReserve(AgentKind.Codex, SelectedReserve(AgentKind.Codex));
        chat.SetReserve(AgentKind.Claude, SelectedReserve(AgentKind.Claude));
    }

    private void ShowReserves(ChatSettings settings)
    {
        foreach (var kind in new[] { AgentKind.Codex, AgentKind.Claude })
        {
            // Older settings files have one reserve for both agents.
            var reserve = settings.Reserves?.GetValueOrDefault(kind) ?? new UsageReserve(settings.FiveHourReserve, settings.WeeklyReserve);
            var (fiveHour, weekly) = kind == AgentKind.Codex ? (CodexFiveHourReserve, CodexWeeklyReserve) : (ClaudeFiveHourReserve, ClaudeWeeklyReserve);
            fiveHour.Value = (decimal)reserve.FiveHour;
            weekly.Value = (decimal)reserve.Weekly;
        }
    }

    private void ReserveChanged(object? sender, NumericUpDownValueChangedEventArgs args)
    {
        if (Chat is { } chat)
            ApplyReserves(chat);
    }
}
