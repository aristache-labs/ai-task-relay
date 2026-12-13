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
| §5 Collaboration | ◐ Partial | Read-only review finished and left the tracked diff unchanged. pytest check passed after an edit. A check that always fails reported exit 1, started fix round 1, and offered **Retry with Strong** after the fixer made no changes. pytest check restored; Collaborate turned off. |
| §6 Auto model | ✅ (one turn) | A question was routed to Claude Haiku 5.5, and the reply header showed the same model. |

## Not re-run here

Kill-mid-turn recovery, No-save, Delete history, Stop during a running check (§5.5), running a Strong retry to completion, and the performance measurements. Earlier reports have the results where those were tested (31ea557, 652ddf2, a33ae5d).

## Overall status

Combined with a33ae5d, sections 0–4 and 6–7 have passed, which clears the release bar (0–3). Section 5 is partial: Stop during a check (§5.5) has not been confirmed on this build.

## Environment notes

The walkthrough project's worktree has uncommitted fixture edits and Python cache folders. The app source checkout is unchanged.
