# AI Task Relay 1.3.0

The first release that runs **Live chat with the real agents**, Codex and Claude Code, on your own project. The release walkthrough passed on the published Windows build (a33ae5d, with the follow-up on a1d895f). See [release-walkthrough.md](release-walkthrough.md) and the reports in [walkthroughs/](walkthroughs/).

## Download and run

Windows 11 x64. No installer and no .NET runtime needed: unzip the folder anywhere.

```powershell
.\AiTaskRelay.Desktop.exe --live-chat C:\code\my-project
```

Run it with no arguments for Demo mode with simulated agents. Codex needs a ChatGPT sign-in, and Claude Code needs a claude.ai subscription.

## New

**Live chat**
- One conversation per task, in its own Git worktree. Codex and Claude Code take turns on the same files, including staged, unstaged and untracked changes.
- **Switch agent** shows a handoff you can review, edit (✎ Edit text) and confirm before the other agent starts.
- Choose the model and effort per turn. **Auto** routes a request to Light, Normal or Strong, and the reply header names the model that answered.
- Permission modes for each agent, follow-up turns and session resume.

**Usage-aware switching (opt-in)**
- Shows each agent's 5-hour and weekly usage, with a reserve per agent.
- Switches before sending when an agent is at or below its reserve. After a confirmed usage limit, it switches following a 10-second countdown you can cancel.

**Collaborate**
- Runs your check command after each turn. On a failure it starts a fix round with the other agent. If the fixer can't make a change, it offers **Retry with Strong**.
- **Request review** asks the other agent for a read-only review. **Edit checks** is in the same composer menu.
- Pressing Stop during a check records it as *stopped, not verified*, never as passed, and ends the check's processes.

**Changes, history and recovery**
- The Changes panel shows uncommitted changes, including before a chat's first turn, with diff, undo and redo.
- Chat history is saved per project. A chat interrupted by a crash or kill is recovered. Agent executable choices are remembered.
- **No-save** chats keep nothing on disk. **Delete history…** also removes routing stats, and you can delete all chats for a project from the sidebar.

**App**
- Settings panel, Setup tab with agent readiness checks (including the Windows sandbox), a built-in terminal, a dark theme with agent colors, and copy and select for messages.
- Handles long chats smoothly: in a 5,000-message test, typing p95 was 40 ms and Stop p95 was 57 ms.

## Fixes since 1.2.6

- Sidebar title refreshes after Delete history.
- The fix round is kept when a usage-limit handoff happens partway through it.
- Uncommitted changes show before a chat's first turn.
- More reliable output draining from both agents, and the correct "Ask" permission response for Codex.
- Findings from the release walkthrough reruns.

## Known limitations

- Automatic switching never triggers on rate limits or overload, only on usage windows.
- An agent's usage is known only after its first turn in a chat. Codex also reads it at startup.
- No installer, code signing or update channel. The publish folder is the package.
- Pressing Stop in the very first second of a collaboration check has not been tested by hand.

## Verified with

Codex CLI 0.177.1 · Claude CLI 2.1.345 · Windows 11 x64
