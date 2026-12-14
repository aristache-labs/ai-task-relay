# Prompt for Codex (with computer control): 1.3.1 release-bar walkthrough

Paste everything below the line into Codex.

---

You are running a manual release check of a Windows desktop app, **AI Task Relay 1.3.1**, by driving the real desktop: screenshots, clicks, typing, and Task Manager. The repository is `C:\Personal\ai-task-relay`. Read `docs/release-walkthrough.md` first. You run **sections 0–3** exactly as written there, plus the short §4 check below. Then you write the results into `docs/walkthroughs/walkthrough-1.3.1.md`.

## Build and project

- Build under test: the extracted 1.3.1 release in `C:\Personal\ai-task-relay\1.3.1\AiTaskRelay.Desktop.exe`. Its SHA256 must be `F006B89459AEA70BA69842338F68FF72A4C0B2062E7EBEDE01C710D5CC315074` and its product version 1.3.1. Check both before you start, and stop if either differs.
- Test project: `C:\Personal\relay-walkthrough\project`. It must be a Git repo with a clean `git status`. If it has leftover changes from earlier runs, show me `git status` and ask before cleaning anything. Never run the app with `--live-chat` on the ai-task-relay repo itself.
- Codex CLI 0.177.1 and Claude CLI 2.1.345 are already signed in. Don't sign in, sign out, or type any credentials. If a sign-in screen appears, stop and tell me.

## Rules

- Don't commit, push, stash or reset in any repository. The only file you edit is `docs/walkthroughs/walkthrough-1.3.1.md`.
- Keep agent prompts tiny. The whole run should take about 10–15 small agent turns.
- Only kill processes the steps ask for: `AiTaskRelay.Desktop.exe` in §3.2. Don't touch other `codex` or `claude` processes. I may be running other sessions.
- §3.4 **Delete history** deletes Relay's saved chats for the open project and `%LOCALAPPDATA%\AiTaskRelay\routing-stats.jsonl`. That's expected for this test. Before running it, copy `routing-stats.jsonl` to `%TEMP%\routing-stats-backup.jsonl` so it can be restored.
- If a click misses because of display scaling, use keyboard navigation (Tab, Enter) instead of guessing, and say so in the report.
- For every step, record exact on-screen text where the brief gives an expected text: the status bar, transcript lines and the handoff header. Don't paraphrase it.

## What to run

1. **§0 Build and prepare:** skip `dotnet test` and publishing, because the release zip is the build. Do 0.3 (project ready), 0.4 (both CLIs answer `--version`) and 0.5:
   ```powershell
   C:\Personal\ai-task-relay\1.3.1\AiTaskRelay.Desktop.exe --live-chat C:\Personal\relay-walkthrough\project
   ```
   Expect: the "AI Task Relay — Live" window opens with no .NET prompt. Settings → Agents shows both agents ready, and Codex's 5-hour and weekly usage.
2. **§1 Start, change, switch, continue:** steps 1.1–1.7 as written. Use a real file in the project for `<file>`. After 1.5, run `git log --oneline -1` and `git stash list` in the chat's worktree and record the output.
3. **§2 Stop:** 2.1. With Task Manager on the Details tab, confirm that no `codex`, `claude` or test process from the turn is left within about 10 s, and record roughly how long Stop and send-again took.
4. **§3 History and recovery:** 3.1–3.4 as written.
5. **§4 Usage switching (short):** this covers code changed in 1.3.1. Do 4.1–4.2: set the active agent's 5-hour reserve above its current percent left, then send two tiny messages. Expect the second to go to the other agent with "switched before sending · <reason>". Then do 4.4 and set the reserves back to 5% / 3%. Record the reserves before you change them, and restore exactly those values.

## Afterwards

- Restore `routing-stats.jsonl` from `%TEMP%\routing-stats-backup.jsonl` if 3.4 removed it.
- Close the app. Leave the test project as you found it, but don't delete the agents' edits in the chat worktree. List them instead.

## Write-back

Fill in the Results table in `docs/walkthroughs/walkthrough-1.3.1.md`: one row per section (0, 1, 2, 3, plus a new row for 4), marked ✅, ❌ or ◐, with evidence such as exact texts, timings and `git` output. Add a "Deviations" list for anything you did differently from the brief, and anything you couldn't check. Don't touch `release-walkthrough.md` or the README. I'll do the sign-off after reviewing your report.

Finish with a short summary: each section's result, any ❌ with the exact text seen, and whether the test project and `routing-stats.jsonl` were restored.
