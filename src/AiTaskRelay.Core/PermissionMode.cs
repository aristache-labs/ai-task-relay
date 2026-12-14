namespace AiTaskRelay.Core;

/// <summary>How much an agent may do without asking. Each agent offers its own subset and labels.</summary>
public enum PermissionMode { Ask, AcceptEdits, Plan, Auto, FullAccess, ReadOnly }

public static class PermissionModes
{
    public static IReadOnlyList<PermissionMode> For(AgentKind agent) => agent == AgentKind.Claude
        ? [PermissionMode.Ask, PermissionMode.AcceptEdits, PermissionMode.Plan, PermissionMode.Auto, PermissionMode.FullAccess]
        : [PermissionMode.Ask, PermissionMode.AcceptEdits, PermissionMode.ReadOnly, PermissionMode.Plan, PermissionMode.FullAccess];

    public static string Label(AgentKind agent, PermissionMode mode) => agent == AgentKind.Claude
        ? mode switch
        {
            PermissionMode.Ask => "Manual · ask every time",
            PermissionMode.AcceptEdits => "Accept edits",
            PermissionMode.Plan => "Plan · read only",
            PermissionMode.Auto => "Auto",
            _ => "Bypass permissions",
        }
        : mode switch
        {
            PermissionMode.Ask => "Ask for approval",
            PermissionMode.AcceptEdits => "Approve for me · edits in the worktree",
            PermissionMode.ReadOnly => "Read only",
            PermissionMode.Plan => "Plan",
            _ => "Full access",
        };

    /// <summary>True for the modes that let the agent act without any approval and outside the worktree.</summary>
    public static bool Unrestricted(PermissionMode mode) => mode == PermissionMode.FullAccess;

    /// <summary>Claude Code's --permission-mode value.</summary>
    public static string ClaudeFlag(PermissionMode mode) => mode switch
    {
        PermissionMode.Ask => "manual",
        PermissionMode.AcceptEdits => "acceptEdits",
        PermissionMode.Plan => "plan",
        PermissionMode.Auto => "auto",
        _ => "bypassPermissions",
    };

    /// <summary>
    /// Codex sandbox and approval policy. Ask runs read-only with on-request, so every change must be approved; Read only and Plan never
    /// escalates (Plan also turns on Codex's plan collaboration mode); Approve for me lets Codex edit inside the worktree without asking.
    /// </summary>
    public static (string Sandbox, string Approval) Codex(PermissionMode mode) => mode switch
    {
        PermissionMode.Ask => ("read-only", "on-request"),
        PermissionMode.Plan or PermissionMode.ReadOnly => ("read-only", "never"),
        PermissionMode.FullAccess => ("danger-full-access", "never"),
        _ => ("workspace-write", "on-request"),
    };
}
