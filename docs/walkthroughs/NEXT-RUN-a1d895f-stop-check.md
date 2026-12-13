# Next run request — §5.5 Stop during a check (a1d895f)

This is the only release-walkthrough step not yet verified on the published build. The README's Limitations section lists it until it passes. Run it on the same published Windows build as [walkthrough-followup-a1d895f.md](walkthrough-followup-a1d895f.md); its executable hash matches the a33ae5d sign-off.

## Preconditions

- Copied published build, launched as `AiTaskRelay.Desktop.exe --live-chat <project folder>` (for example `C:\Personal\relay-walkthrough\project`).
- Start from a clean project. The last run left uncommitted fixture edits and `__pycache__` folders there: `git status` should be clean before you start.
- One agent signed in is enough. Use a tiny prompt.
- Task Manager open on the **Details** tab, sorted by name.

## Steps

1. Turn on **⚑ Collaborate**. In the checks card, replace the suggested command with a slow one that passes on its own, and approve it:
   ```powershell
   powershell -NoProfile -Command "Start-Sleep -Seconds 60"
   ```
   It has to run long enough to press Stop mid-check, and it would pass if left alone. A pass would therefore be visible if Stop were ignored.
2. Ask for a tiny change ("add a one-line comment to <file>. Don't commit.").
3. Once the agent's turn ends and the check line shows it running, wait about 3 s, then press **Stop**.
4. Note the time from pressing Stop until Stop is acknowledged, and until you can send again.

## Expect

| # | Check | Expect |
|---|---|---|
| a | Check line | `– Check … stopped, not verified` (never `✓ … passed`, never `✗ … failed` / `timed out`) |
| b | Status bar | `Checks stopped, not verified. Send a follow-up or switch agent.` |
| c | Fix round | No "collaboration · fix round" starts and the other agent does not start |
| d | Processes | Within ~10 s, no `powershell.exe` from the check is left in Task Manager (and no `codex`/`claude` from the turn). Fail if the line reads `Windows could not confirm the check's processes ended` |
| e | Sending | The composer is usable again only after (d) |
| f | Next turn | Send one small follow-up. Its check starts at round 0 and runs normally. Let it pass (about 60 s) to confirm the Stop left no stale state |
| g | Worktree | The agent's edit is still in the worktree (`git status`); no commit, stash or reset |
| h | Stats | `Get-Content "$env:LOCALAPPDATA\AiTaskRelay\routing-stats.jsonl" -Tail 3` — no line records this check as passed |

Optional: repeat once with the stop timed in the first second of the check, to catch a race when the check is just starting.

## Afterwards

- Restore the project's normal check command and turn Collaborate off.
- Leave the project clean (`git status`).

## Write-back

1. Add a "§5.5 Stop during check" section, with rows a–h marked ✅/❌ and evidence, to `walkthrough-followup-a1d895f.md`, or put it in a new report keyed to the build.
2. If it passes, set §5 to ✅ in the sign-off and remove the "Stopping during a collaboration check is not yet verified" bullet from the README's Limitations section.
3. If it fails, keep the README bullet and record what was seen, including the check line text, the status bar text and any leftover processes.
