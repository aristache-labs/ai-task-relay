using System.ComponentModel;
using AiTaskRelay.Core;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace AiTaskRelay.Desktop;

/// <summary>The Checks section of the Changes panel: one expandable card per distinct check.</summary>
public partial class DemoWindow
{
    private const int MaxCheckCards = 6, HistoryRuns = 5, OutputLines = 14;
    private readonly HashSet<string> _openChecks = [];

    /// <summary>
    /// One card per distinct check, showing its latest result and how many times it ran, newest last; with Collaborate on, the same
    /// check runs after every turn and would otherwise add a card each time. <paramref name="runs"/> carry the detail (summary, reason,
    /// output); <paramref name="open"/> remembers which cards the user expanded across refreshes.
    /// </summary>
    internal static IReadOnlyList<CheckRow> GroupChecks(IReadOnlyList<TaskCheck> checks, IReadOnlyList<CheckRun>? runs = null, ISet<string>? open = null)
    {
        var rows = checks.GroupBy(check => check.Name).Select(group => new CheckRow(group.Key, group.Last().Status, group.Count(),
            [.. (runs ?? []).Where(run => run.Name == group.Key)], open));
        return [.. rows.OrderBy(row => checks.ToList().FindLastIndex(check => check.Name == row.Name)).TakeLast(MaxCheckCards)];
    }

    private void ClearChecksClicked(object? sender, RoutedEventArgs args) => ClearChecks(null);

    private void RemoveCheckClicked(object? sender, RoutedEventArgs args)
    {
        if ((sender as Control)?.DataContext is CheckRow row)
            ClearChecks(row.Name);
    }

    private void ClearChecks(string? name) => RunAction(async () =>
    {
        if (Chat is not { } chat)
            return;
        if (!await Task.Run(() => chat.ClearChecks(name)))
            await Add("Relay", "Wait for the running check to finish, then clear.");
        if (name is null)
            _openChecks.Clear();
        else
            _openChecks.Remove(name);
        await Refresh();
    });

    internal sealed class CheckRow : INotifyPropertyChanged
    {
        private static readonly IBrush PassedBrush = new SolidColorBrush(Color.Parse("#A3B49A"));
        private static readonly IBrush FailedBrush = new SolidColorBrush(Color.Parse("#F2A3A3"));
        private static readonly IBrush UnverifiedBrush = new SolidColorBrush(Color.Parse("#8FA3D6"));

        private readonly ISet<string>? _remember;
        private bool _open;

        public CheckRow(string name, CheckStatus status, int runs = 1, IReadOnlyList<CheckRun>? details = null, ISet<string>? remember = null)
        {
            (Name, Status, Runs, _remember) = (name, status, runs, remember);
            _open = remember?.Contains(name) == true;
            var last = details is { Count: > 0 } ? details[^1] : null;
            if (last is null)
                return;
            Subtitle = string.Join(" · ", new[]
            {
                CheckSummary.From(last.Result.Output) ?? last.Result.Detail,
                last.Result.Elapsed > TimeSpan.Zero ? CheckRunner.Describe(last.Result.Elapsed) : "",
            }.Where(part => part.Length > 0));
            if (status != CheckStatus.Passed)
            {
                Reason = CheckSummary.Reason(last.Result.Output) ?? "";
                Output = last.Result.Output.Trim().Length == 0 ? "" : CheckSummary.Tail(last.Result.Output, OutputLines);
            }
            History = string.Join('\n', details.Reverse().Take(HistoryRuns).Select(run =>
                $"{(run.Result.Status switch { CheckStatus.Passed => "✓", CheckStatus.Failed => "✗", _ => "–" })} {run.At:HH:mm}  {run.Result.Detail}"
                + (run.Result.Elapsed > TimeSpan.Zero ? $" · {CheckRunner.Describe(run.Result.Elapsed)}" : "")));
        }

        public string Name { get; }
        public CheckStatus Status { get; }
        public int Runs { get; }
        public bool Repeated => Runs > 1;
        public string RunsText => Repeated ? $"  · {Runs} runs" : "";

        /// <summary>"532 tests · 2 min 30 s", or the exit detail when the output is not a known test runner's.</summary>
        public string Subtitle { get; } = "";
        public bool HasSubtitle => Subtitle.Length > 0;

        /// <summary>For a check that did not pass: the line of its output that says why.</summary>
        public string Reason { get; } = "";
        public bool HasReason => Reason.Length > 0;

        public string Output { get; } = "";
        public bool HasOutput => Output.Length > 0;
        public string History { get; } = "";
        public bool HasHistory => History.Length > 0;

        public bool Open
        {
            get => _open;
            set
            {
                if (_open == value)
                    return;
                _open = value;
                if (value)
                    _remember?.Add(Name);
                else
                    _remember?.Remove(Name);
                PropertyChanged?.Invoke(this, new(nameof(Open)));
            }
        }

        /// <summary>The chip text: a check that did not finish is "Needs rerun", like the design.</summary>
        public string Label => Status switch
        {
            CheckStatus.Passed => "✓ Passed",
            CheckStatus.Failed => "✗ Failed",
            CheckStatus.Unverified => "Needs rerun",
            _ => "Running…",
        };

        public IBrush StatusBrush => Status switch
        {
            CheckStatus.Passed => PassedBrush,
            CheckStatus.Failed => FailedBrush,
            CheckStatus.Unverified => UnverifiedBrush,
            _ => Brushes.LightGray,
        };

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
