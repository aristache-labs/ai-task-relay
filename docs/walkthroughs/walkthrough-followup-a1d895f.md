# Walkthrough follow-up — a1d895f

Focused follow-up on the checks left open by [walkthrough-a33ae5d.md](walkthrough-a33ae5d.md). **Not a new full sign-off.**

- Build: published Windows x64 build. The executable hash matches the build signed off in walkthrough-a33ae5d.md (a1d895f only adds docs).
- Date: 2026-12-13
- Run by hand on the Windows walkthrough machine. Full notes: `C:\Personal\relay-walkthrough\walkthrough-followup-a1d895f.md`.

## Results

| Check | Result | Notes |
|---|---|---|
| §1 ✎ Edit text | ✅ | Handoff editor opened; the confirmed handoff was recorded as **edited**; Codex completed the request. Closes the gap from a33ae5d (skipped there because a click missed on a scaled display). |
| §4 Usage switching | ✅ | Switched Codex → Claude before sending once Codex was below its reserve. With both reserves high: "Both agents are low on usage", sent to Claude. Both reserves set back to 5%. |
| §5 Collaboration | ✅ | Read-only review finished and left the tracked diff unchanged. pytest check passed after an edit. A check that always fails reported exit 1, started fix round 1, and offered **Retry with Strong** after the fixer made no changes. Stop during a check passed (see §5.5 below). pytest check restored; Collaborate turned off. |
| §6 Auto model | ✅ (one turn) | A question was routed to Claude Haiku 5.5, and the reply header showed the same model. |

## §5.5 Stop during check

Run 2026-12-14 on the same executable (SHA256 `B9E74180…FFC2`), Codex on Model Auto, Collaborate on. Check: `powershell -NoProfile -Command "Start-Sleep -Seconds 60"`. Request: "add a one-line comment to greet.py. Don't commit." Stop was pressed while the check's `powershell.exe` was confirmed running (PID 42688), about 29 s into the check rather than 3 s.

| Row | Result | Observed |
|---|---|---|
| a Check line | ✅ | `– Check powershell -NoProfile -Command "Start-Sleep -Seconds 60": stopped, not verified · 29 s` |
| b Status bar | ✅ | `Checks stopped, not verified. Send a follow-up or switch agent.` |
| c No fix round / handoff | ✅ | No fix round started and Claude did not start. |
| d Processes gone | ✅ | Within about 2 s of Stop, no `Start-Sleep` `powershell.exe` and no `codex`/`claude` process started by this turn was left. The "could not confirm" line did not appear. |
| e Composer | ✅ | The send button came back once the processes were gone (under about 3 s). |
| f Follow-up | ✅ | "reword that comment slightly" ran its check from round 0, and it ended `passed · 1 min 1 s`. |
| g Worktree | ✅ | `greet.py` is still modified, HEAD is still `initial`, and there is no stash. |
| h Stats | ✅ | The stopped run's line is `"Outcome":"Completed","Checks":"stopped","FixRounds":0`, so no passed check was recorded for it. |

The optional early-stop repeat (Stop in the first second) was not run.

## Not re-run here

Kill-mid-turn recovery, No-save, Delete history, running a Strong retry to completion, and the performance measurements. Earlier reports have the results where those were tested (31ea557, 652ddf2, a33ae5d).

## Overall status

Combined with a33ae5d, sections 0–7 have passed, including Stop during a check (§5.5).

## Environment notes

The walkthrough project's worktree has uncommitted fixture edits and Python cache folders. The app source checkout is unchanged.
