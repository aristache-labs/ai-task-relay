using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using AiTaskRelay.Core;

namespace AiTaskRelay.Desktop;

/// <summary>Question cards (Claude AskUserQuestion, Codex request_user_input) and plan cards (Claude ExitPlanMode) in the approval area.</summary>
public partial class DemoWindow
{
    private ChatApproval? _questionsFor;

    private void ShowPlanAndQuestions(ChatApproval approval)
    {
        ApprovalPlanScroll.IsVisible = approval.Plan is not null;
        MarkdownText.SetText(ApprovalPlan, approval.Plan);
        ApprovalQuestions.IsVisible = approval.Questions is not null;
        // The snapshot is re-read on every change; rebuilding would drop the operator's picks.
        if (ReferenceEquals(_questionsFor, approval))
            return;
        _questionsFor = approval;
        ApprovalQuestions.Children.Clear();
        foreach (var question in approval.Questions ?? [])
            ApprovalQuestions.Children.Add(QuestionPanel(question));
    }

    private static StackPanel QuestionPanel(ChatQuestion question)
    {
        var panel = new StackPanel { Spacing = 5, Tag = question };
        if (question.Header.Length > 0)
            panel.Children.Add(new TextBlock { Text = question.Header, Classes = { "muted" }, FontSize = 11 });
        panel.Children.Add(new TextBlock { Text = question.Question, FontWeight = Avalonia.Media.FontWeight.SemiBold, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        foreach (var option in question.Options)
        {
            var content = new StackPanel { Spacing = 1 };
            content.Children.Add(new TextBlock { Text = option.Label, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
            if (option.Description.Length > 0)
                content.Children.Add(new TextBlock { Text = option.Description, Classes = { "muted" }, FontSize = 12, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
            ToggleButton choice = question.MultiSelect
                ? new CheckBox { Content = content, Tag = option.Label }
                : new RadioButton { Content = content, Tag = option.Label, GroupName = $"q-{question.Id.GetHashCode()}" };
            choice.VerticalContentAlignment = VerticalAlignment.Top;
            panel.Children.Add(choice);
        }
        panel.Children.Add(new TextBox
        {
            Watermark = question.Options.Count == 0 ? "Your answer" : "Other (optional)",
            Tag = "other",
        });
        return panel;
    }

    /// <summary>Puts the operator's answers on the request. False (and nothing sent) while a question has no answer.</summary>
    internal bool CollectAnswers(ChatApproval approval)
    {
        if (approval.Questions is null)
            return true;
        var answers = new Dictionary<string, string[]>();
        foreach (var panel in ApprovalQuestions.Children.OfType<StackPanel>())
        {
            if (panel.Tag is not ChatQuestion question)
                continue;
            var picked = panel.Children.OfType<ToggleButton>().Where(b => b.IsChecked == true).Select(b => (string)b.Tag!).ToList();
            if (panel.Children.OfType<TextBox>().FirstOrDefault()?.Text?.Trim() is { Length: > 0 } other)
                picked.Add(other);
            if (picked.Count == 0)
            {
                ActivityText.Text = $"Answer “{question.Question}” first, or press Skip.";
                return false;
            }
            answers[question.Id] = [.. picked];
        }
        approval.Reply.Answers = answers;
        return true;
    }

    /// <summary>An approved plan ends plan mode, as in the agents' own apps; the next message runs in the mode used before Plan.</summary>
    private void LeavePlanMode(LiveChatSession chat, AgentKind agent)
    {
        if (chat.Mode(agent) == PermissionMode.Plan)
            TogglePlan(chat);
    }
}
