using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using AiTaskRelay.Core;

namespace AiTaskRelay.Desktop;

/// <summary>
/// Question cards (Claude AskUserQuestion, Codex request_user_input), one question at a time like the agents' own apps, and plan cards
/// (Claude ExitPlanMode) that ask which mode to continue in.
/// </summary>
public partial class DemoWindow
{
    private ChatApproval? _questionsFor;
    private int _questionIndex;

    private void ShowPlanAndQuestions(ChatApproval approval)
    {
        var plan = approval.Plan is not null;
        ApprovalPlanScroll.IsVisible = plan;
        MarkdownText.SetText(ApprovalPlan, approval.Plan);
        PlanAcceptEditsButton.IsVisible = PlanAskButton.IsVisible = plan && approval.Agent == AgentKind.Claude;
        ApprovalQuestions.IsVisible = QuestionSteps.IsVisible = approval.Questions is not null;
        if (plan && approval.Agent == AgentKind.Claude)
            ApproveButton.Content = "Approve · auto mode";
        // The snapshot is re-read on every change; rebuilding would drop the operator's picks.
        if (ReferenceEquals(_questionsFor, approval))
        {
            ShowQuestion(); // the button labels were just reset by the caller
            return;
        }
        _questionsFor = approval;
        _questionIndex = 0;
        ApprovalQuestions.Children.Clear();
        foreach (var question in approval.Questions ?? [])
            ApprovalQuestions.Children.Add(QuestionPanel(question));
        ShowQuestion();
    }

    private IReadOnlyList<StackPanel> QuestionPanels => [.. ApprovalQuestions.Children.OfType<StackPanel>()];

    private void ShowQuestion()
    {
        var panels = QuestionPanels;
        QuestionCounter.IsVisible = panels.Count > 1;
        if (panels.Count == 0)
        {
            BackQuestionButton.IsVisible = false;
            return;
        }
        QuestionCounter.Text = $"{_questionIndex + 1}/{panels.Count}";
        for (var i = 0; i < panels.Count; i++)
            panels[i].IsVisible = i == _questionIndex;
        var last = _questionIndex == panels.Count - 1;
        ApproveButton.Content = last ? "Submit answers" : "Next";
        BackQuestionButton.IsVisible = _questionIndex > 0;
        QuestionSteps.Children.Clear();
        if (panels.Count == 1)
            return;
        for (var i = 0; i < panels.Count; i++)
        {
            var question = (ChatQuestion)panels[i].Tag!;
            var answered = Picked(panels[i]).Count > 0;
            var step = new Border { Classes = { "step" }, Child = new TextBlock
            {
                Text = (answered && i != _questionIndex ? "✓ " : "") + (question.Header.Length > 0 ? question.Header : $"Question {i + 1}"),
                FontSize = 11.5, Foreground = i == _questionIndex ? Brushes.White : new SolidColorBrush(Color.Parse("#A8A39B")),
            } };
            if (i == _questionIndex)
                step.Classes.Add("current");
            QuestionSteps.Children.Add(step);
        }
    }

    private static StackPanel QuestionPanel(ChatQuestion question)
    {
        var panel = new StackPanel { Spacing = 7, Tag = question };
        panel.Children.Add(new TextBlock { Text = question.Question, FontSize = 14, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 3) });
        if (question.MultiSelect)
            panel.Children.Add(new TextBlock { Text = "Pick any that apply", Classes = { "muted" }, FontSize = 11.5 });
        var number = 0;
        foreach (var option in question.Options)
        {
            var grid = new Grid { ColumnDefinitions = new("26,*") };
            grid.Children.Add(new TextBlock { Text = $"{++number}.", Classes = { "choiceNumber" }, Foreground = new SolidColorBrush(Color.Parse("#8F8B84")), FontSize = 13 });
            var text = new StackPanel { Spacing = 2, [Grid.ColumnProperty] = 1 };
            text.Children.Add(new TextBlock { Text = option.Label, FontSize = 13.5, Foreground = new SolidColorBrush(Color.Parse("#ECE8E1")), TextWrapping = TextWrapping.Wrap });
            if (option.Description.Length > 0)
                text.Children.Add(new TextBlock { Text = option.Description, Classes = { "muted" }, FontSize = 12, TextWrapping = TextWrapping.Wrap });
            grid.Children.Add(text);
            var choice = new ToggleButton { Content = grid, Tag = option.Label, Classes = { "choice" } };
            AutomationProperties.SetName(choice, option.Label);
            // One answer unless the agent allows several: picking a row clears the others.
            if (!question.MultiSelect)
                choice.IsCheckedChanged += (_, _) =>
                {
                    if (choice.IsChecked != true)
                        return;
                    foreach (var other in panel.Children.OfType<ToggleButton>().Where(b => b != choice))
                        other.IsChecked = false;
                };
            panel.Children.Add(choice);
        }
        panel.Children.Add(new TextBox { Watermark = question.Options.Count == 0 ? "Type your answer" : "Something else…", Tag = "other", MinHeight = 34 });
        return panel;
    }

    private static List<string> Picked(StackPanel panel)
    {
        var picked = panel.Children.OfType<ToggleButton>().Where(b => b.IsChecked == true).Select(b => (string)b.Tag!).ToList();
        if (panel.Children.OfType<TextBox>().FirstOrDefault()?.Text?.Trim() is { Length: > 0 } other)
            picked.Add(other);
        return picked;
    }

    /// <summary>
    /// Next/Submit on a question card. Returns true once every question has an answer and they are on the request; false while the
    /// operator is still stepping through (nothing is sent).
    /// </summary>
    internal bool CollectAnswers(ChatApproval approval)
    {
        if (approval.Questions is null)
            return true;
        var panels = QuestionPanels;
        if (panels.Count > 0)
        {
            if (Picked(panels[_questionIndex]).Count == 0)
            {
                ActivityText.Text = "Pick an answer or type one, or press Skip.";
                return false;
            }
            if (_questionIndex < panels.Count - 1)
            {
                _questionIndex++;
                ShowQuestion();
                return false;
            }
        }
        // Claude keys answers by question text, so two identical questions share one answer rather than throwing.
        var answers = new Dictionary<string, string[]>();
        foreach (var panel in panels)
            answers[((ChatQuestion)panel.Tag!).Id] = [.. Picked(panel)];
        approval.Reply.Answers = answers;
        return true;
    }

    private void BackQuestion(object? sender, RoutedEventArgs args)
    {
        if (_questionIndex == 0)
            return;
        _questionIndex--;
        ShowQuestion();
    }

    private void ApprovePlanAcceptEdits(object? sender, RoutedEventArgs args) => ApprovePlan(PermissionMode.AcceptEdits);
    private void ApprovePlanAsk(object? sender, RoutedEventArgs args) => ApprovePlan(PermissionMode.Ask);

    /// <summary>An approved plan ends plan mode in the mode the operator picked, for this turn and the next messages.</summary>
    private void ApprovePlan(PermissionMode next)
    {
        if (Chat is not { Snapshot.Approval: { Plan: not null } approval } chat)
            return;
        approval.Reply.NextMode = next;
        _modeBeforePlan = null;
        ApplyMode(chat, new ModeChoice(approval.Agent, next), null);
        DecideApproval("", true);
    }
}
