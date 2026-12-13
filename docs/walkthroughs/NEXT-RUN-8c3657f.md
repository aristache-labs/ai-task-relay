# Next run request — 31ea557 (desktop-control session)

**For the session with working Relay composer input** (this chat has no desktop control).

## Preconditions

- Build from commit **31ea557** (`fix: offer Retry with Strong when the fixer is unavailable; keep fix round across usage-limit handoff`).
- Window already open: **AI Task Relay — Live** (reported PID **33000**).
- Path: `C:\Personal\relay-walkthrough\app\AiTaskRelay.Desktop.exe --live-chat C:/Personal/relay-walkthrough/project`
- Project: `C:\Personal\relay-walkthrough\project`
- **Do not relaunch** for the first two tests unless the window died; §3 will require close/kill/reopen as written.

Prior run on 8c3657f/1.2.6: Auto routing ✅; **Retry with Strong ❌** (Codex ConfirmedQuota reset `_round` so the button never appeared). **31ea557 is meant to fix that.**

---

## 1. §6 Strong retry

1. **Auto** + **Collaborate** on.
2. Approve check: `where.exe /q no-such-program` (always fails).
3. Send a **small change** to **Claude** (tiny edit, no commit).
4. After the **first failed check**, **Retry with Strong** should appear (do not wait for two fix rounds).
5. Click **Retry with Strong** and let that turn run **to completion**.
6. Record: when the button appeared, routed Strong tier (expect Claude `claude-opus-5-5 / medium` per settings), reported model header, transcript outcome, and any `routing-stats.jsonl` lines for the Strong attempt.

If the button still does not appear, capture transcript/status through the first failed check and any quota/handoff lines (compare to old blocked run).

---

## 2. §3 History and recovery

On the **same** published build (relaunch from copied folder as needed after kills):

| Step | Action | Expect |
|---|---|---|
| 3a | Close app normally, reopen on same project | Chat, model/effort/permissions restored; Settings → History: saved on this device, encrypted |
| 3b | Start a turn, **kill** `AiTaskRelay.Desktop.exe` mid-turn, reopen | Chat at last checkpoint; unfinished turn marked interrupted (not passed); worktree changes kept |
| 3c | **No-save** chat: one message, close, reopen | Chat gone |
| 3d | **Delete Relay history** → confirm | Saved chats + `%LOCALAPPDATA%\AiTaskRelay\routing-stats.jsonl` removed; worktree files kept |

Use small prompts; confirm with `git status` / file on disk where relevant.

---

## Write-back

1. Update `docs/walkthroughs/walkthrough-8c3657f.md` (or add `walkthrough-31ea557.md` if you prefer a new report keyed to this build).
2. Set §6 Strong retry and §3 rows in the sign-off table with ✅/❌ and evidence.
3. Sync `C:\Personal\relay-walkthrough\walkthrough-*.md` if you keep a copy there.
4. **Paste the full report** into the Cursor chat that requested this run (no desktop control).