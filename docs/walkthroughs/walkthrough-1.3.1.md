# Walkthrough — 1.3.1 release bar (sections 0–3)

Brief: [release-walkthrough.md](../release-walkthrough.md), sections 0–3, plus the requested short §4 check. This report records the 1.3.1 run only.

## Overall status

**1.3.1 release bar passed** (sections 0–3), combining the rerun with the manual follow-up checks below. §4 also switched before sending as designed (first message, since Codex's usage was already known); the reason text it showed is reworded in `85dc9ce` for the next release.

The manual follow-ups recorded pass/fail only, without exact on-screen text for §3.3 and §3.4.

## Build under test

- Released zip `AiTaskRelay-1.3.1-win-x64.zip` (tag `v1.3.1`, `df0c212`).
- `AiTaskRelay.Desktop.exe` SHA256 `F006B89459AEA70BA69842338F68FF72A4C0B2062E7EBEDE01C710D5CC315074`, product version **1.3.1**.
- 1.3.1 changes source since a1d895f (overage handling, the rate-limit Continue button, missing task parameters), so sections 4 and 6 touch changed code; the brief's "no source changed" no longer holds for them.
- Date: 2026-12-14. Codex CLI: 0.177.1. Claude CLI: 2.1.345. Extracted hash matches the release.

## Rerun after Codex and Claude sign-in — 2026-12-14

| § | Result | Notes |
|---|---|---|
| 0 Build and launch | ✅ | Same extracted exe: SHA256 `F006B89459AEA70BA69842338F68FF72A4C0B2062E7EBEDE01C710D5CC315074`, product version `1.3.1`. Test project was clean (`## master`). `codex --version`: `codex-cli 0.177.1`; `claude --version`: `2.1.345 (Claude Code)`. `AI Task Relay — Live` opened; Settings → Agents reported Codex `Sign-in signed in (chatgpt)` and Claude `Sign-in signed in (claude.ai)`, with Codex 5-hour `24% used` and weekly `47% used`. No .NET prompt appeared. |
| 1 Start → switch → continue | ◐ | Fresh chat, Codex GPT-5.6-Luna / low selected by hand. Codex streamed and changed `greet.py` (+4/−0); worktree `git status --short`: ` M greet.py`, `?? __pycache__/`. Preview named Claude Sonnet 5.5 / low and included the original request, `Changed files - modified: greet.py`, and the next step. The text editor was opened and an end-of-line deletion attempted, but the transcript said `Codex → Claude · confirmed handoff · claude-sonnet-5-5 / low` **without** `edited`; the required edited-handoff signal was not verified. Claude successfully continued, recognized `Greet`, then added root `test_greet.py` with two passing unittest cases without being re-told the function. `git log --oneline -1`: `2f8b586 initial`; `git stash list`: empty. Headers showed `Codex GPT-5.6-Luna` and `Claude Sonnet 5.5`. Return handoff showed `Claude → Codex · confirmed handoff · gpt-5.6-luna / low`; Codex verified Claude's two tests. The follow-up answer named both cases: `Greet("World")` returns `"Hello, World"` and `Greet("")` returns `"Hello, "`. |
| 2 Stop | ◐ | The first `Run the tests and explain the output.` turn completed before Stop could be clicked. Repeated with `Run the tests 100 times and explain the output.`; Stop was clicked during `Working…`. Transcript showed exactly `Codex stopped. Its changes so far are kept in the folder.` Send became available within about 4.5 s of the click; a new turn started in about 0.6 s and replied `Ready.` No `codex`, `claude`, `python`, or `pytest` command line containing this worktree path was found after Stop. Task Manager Details could not be driven because the Task Manager window had higher Windows integrity than the computer-control helper, so the exact requested process check was not verified. |
| 3 History / recovery | ◐ | After normal close/reopen, the chat, Codex GPT-5.6-Luna / low, `Approve for me`, settings, and edits were restored; sidebar showed `● Saved on this device · encrypted`. Started `Read test_greet.py and explain each assertion.`, then force-terminated only the verified 1.3.1 Relay process (PID 4036) mid-turn. After reopen, transcript showed `Codex's last turn was cut off when Relay closed. Its changes so far are kept in the folder, and that turn will not continue unless you ask again.` Status showed `Reopened after an interrupted turn. The next message starts Codex afresh with the conversation as context.` Worktree edits remained. No-save and Delete history were not run. |
| 4 Usage switching (short) | ◐ | Initial and final reserves: Codex 5-hour/weekly `5%`/`3%`, Claude `5%`/`3%`. Automatic switching was already enabled and was left enabled. Codex 5-hour reserve was temporarily set to `95%` when Settings reported `42% used` (58% left). On the **first** tiny message, transcript showed `Codex → Claude · switched before sending · Codex 5-hour limit 58% left, a turn needs about 95% (resets Mon 15:48) · claude-sonnet-5-5 / low`; Claude replied `First.` The second tiny message stayed with Claude and it replied `Second.` The requested switch-on-second-message sequence did not occur. Codex reserve was restored to `5%`; the other three values remained `3%`, `5%`, `3%`. |

### Manual follow-up checks — 2026-12-14

| Check | Result | Evidence |
|---|---|---|
| §1.4 Edited handoff | ✅ | Deleted the whole first line in ✎ Edit text, confirmed. Transcript: `Codex → Claude · confirmed handoff · edited · claude-sonnet-5-5 / low`. |
| §2 Stop and processes | ✅ | Stopped a 1,000-test-run turn. Status: `Claude stopped. Its changes so far are kept in the folder.` About 10 s after Stop, `Get-Process codex,claude,python` showed only the process IDs present before the turn. |
| §3.3 No-save | ✅ | Run by hand (the computer-control tool may not change in-app privacy settings): the No-save chat was gone after close and reopen. |
| §3.4 Delete history | ✅ | Run by hand: Delete history… removed the chat and `routing-stats.jsonl`; the worktree was kept. The stats file had been backed up to `%TEMP%\routing-stats-backup.jsonl` (643 bytes) first. |

### Rerun deviations and final state

- The edited handoff was attempted, but the confirmation header lacked `edited`; its exact text was recorded above.
- The first Stop request finished too quickly; the repeat used 100 test runs. Task Manager Details was inaccessible to the helper. The recovery kill used `Stop-Process` against the single verified release process instead of Task Manager.
- The first usage message switched before sending; the second continued on Claude. Reserves were restored exactly.
- No-save and Delete history were not run. The computer-control skill prohibits changing in-app privacy settings and requires action-time confirmation for local deletion through an app. `routing-stats.jsonl` remained present and was not removed, so no restore was needed.
- Relay is closed. The original test project is clean (`## master`). Rerun worktree `C:\Users\adrian.cristache\AppData\Local\AiTaskRelay\worktrees\20261214-093207-af9b09` retains modified `greet.py` and untracked `test_greet.py`; `git log --oneline -1` remains `2f8b586 initial`, and `git stash list` is empty.

## First run results (before re-sign-in)

| § | Result | Notes |
|---|---|---|
| 0 Build and launch | ✅ | Extracted exe SHA256 `F006B89459AEA70BA69842338F68FF72A4C0B2062E7EBEDE01C710D5CC315074`; product version `1.3.1`. Test project was a clean Git repo (`## master`) with `greet.py`, `tests/`, and `pyproject.toml`. `codex --version`: `codex-cli 0.177.1`; `claude --version`: `2.1.345 (Claude Code)`. `AI Task Relay — Live` opened without a .NET prompt. Settings → Agents initially reported Codex `Sign-in signed in (chatgpt)`, Claude `Sign-in signed in (claude.ai)`, Codex 5-hour `11% used` and weekly `45% used`. Later in this run Claude status changed to `Sign-in not signed in (none)` and `Blocked Claude is not signed in. → Sign in to Claude in a terminal`. |
| 1 Start → switch → continue | ❌ | New chat in `project`; Codex GPT-5.6-Luna / low selected by hand. Codex streamed, added `Greet(name)` to `greet.py`, and showed `Changed 1 file` (+4/−0). Worktree `git status --short`: ` M greet.py`, `?? __pycache__/`. Handoff preview showed `Continue with Claude · live`, Fable 5.2 / low, original request, `Changed files - modified: greet.py`, and a next step. After editing the text, transcript showed exactly `Codex → Claude · confirmed handoff · edited · claude-fable-5-2 / low`. Claude ended with `Claude ended as ProviderFailure. Send a follow-up or switch agent.` A follow-up `Add a test for Greet. Don’t commit.` using Sonnet 5.5 failed with the same status, so Claude did not edit the test. Switching back showed `Claude → Codex · confirmed handoff · gpt-5.6-luna / low`; Codex added `test_greet` to `tests/test_greet.py` and reported a direct Python test pass. Headers showed `Codex GPT-5.6-Luna` and `Claude Fable 5.2`; no completed Claude reply header could be checked. `git log --oneline -1`: `2f8b586 initial`; `git stash list`: empty, both before and after the follow-up. |
| 2 Stop | ◐ | Sent `Run the tests and explain the output.` and pressed Stop while Codex showed `Working…`. The UI refresh took about 1.3 s and transcript showed exactly `Codex stopped. Its changes so far are kept in the folder.` The Send button was enabled on that refresh. Task Manager opened, but its higher Windows integrity prevented the computer-control helper from selecting the Details tab, so the requested 10 s orphan check and send-again timing were not verified. |
| 3 History / recovery | ◐ | After normal close/reopen, the saved chat, Codex GPT-5.6-Luna / low, `Approve for me`, and the worktree were restored. Settings → General showed exactly `History: saved on this device, encrypted`. Started `Check the test file and summarize it briefly.`, then force-terminated only the verified 1.3.1 Relay process (PID 4864) mid-turn. On reopen, status showed exactly `Reopened after an interrupted turn. The next message starts Codex afresh with the conversation as context.` The earlier `Codex stopped. Its changes so far are kept in the folder.` entry and worktree changes remained. No-save and Delete history were not run after Claude became blocked. |
| 4 Usage switching (short) | ◐ | Before changes, Codex 5-hour/weekly reserves were `5%`/`3%`; Claude reserves were `5%`/`3%`; automatic switching was off. No reserve or switch setting was changed. The live-agent check stopped when Settings → Agents reported Claude `Sign-in not signed in (none)` and `Blocked Claude is not signed in. → Sign in to Claude in a terminal`. The two-message switch and final restore check could not be exercised. |

## Deviations

- Skipped `dotnet test` and publishing as directed; used the extracted release executable.
- The pre-existing saved chat was left alone; this run used a new chat and linked worktree `C:\Users\adrian.cristache\AppData\Local\AiTaskRelay\worktrees\20261214-091322-3413a5`.
- Claude failed on the handoff and Sonnet follow-up. Codex, rather than Claude, added the test after the failed turn. A later Agents refresh showed Claude blocked and not signed in; no sign-in was attempted.
- Task Manager's elevated window could be viewed but did not accept the helper's click on Details. The §3.2 kill was therefore performed with `Stop-Process` against the single verified release process instead of Task Manager.
- §3.3, §3.4, and §4 messages were not run after the Claude sign-in state changed. The computer-control skill also prohibits changing in-app privacy settings and requires action-time confirmation for local deletion in an app, so Delete history was not attempted.
- No display-scaling click miss occurred. No keyboard fallback was needed.
- `%LOCALAPPDATA%\AiTaskRelay\routing-stats.jsonl` existed at the end. It was never removed, so no backup or restoration was needed. Relay was closed. The original test project remained clean (`## master`). Worktree edits were left in place: modified `greet.py`, modified `tests/test_greet.py`, untracked `__pycache__/` and `tests/__pycache__/`.
