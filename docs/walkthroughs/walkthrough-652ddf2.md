# Windows x64 release walkthrough — 652ddf2

13 December 2026 · Published build **652ddf2** (Delete history + routing-stats) · Live provider turns: yes

Launch: `C:\Personal\relay-walkthrough\app\AiTaskRelay.Desktop.exe --live-chat C:/Personal/relay-walkthrough/project`  
This run: **§3c + §3d only** (remaining from 31ea557). §6 / 3a / 3b stay on walkthrough-31ea557.md.

PID after reopen: **38160** (closed previous Live window, relaunched for 3c).

## Sign-off

| Section | Result | Notes |
|---|---|---|
| 0 Build | ✅ | Copied exe; Live on walkthrough project. |
| 3c No-save | ✅ | See below. |
| 3d Delete history | ✅ | Confirm mentions routing stats; stats file gone; transcript empty; other chats + worktrees kept. Sidebar title leftover (cosmetic). |
| 1 / 2 / 4 / 5 / 6 / 7 | — | Not re-run. |

---

## §3c No-save ✅

1. **+ Project → New unsaved chat (No-save)**.
2. Sidebar: **Unsaved chat (No-save)** · footer **No-save · in memory, nothing saved**.
3. Sent `Reply with only: ping` → **Claude Haiku 5.5** replied `ping`.
4. Closed the window (title-bar X).
5. Relaunched same command. Sidebar: **New chat** idle. Transcript empty. Footer: **Saved on this device · encrypted**. Unsaved chat **not** restored. Chat folder count stayed **3** (no extra persist).

---

## §3d Delete history ✅

Setup: sent one saved message on the reopened chat (`Reply with only: ping` / Haiku `ping`) so an open conversation existed.

1. Settings → **Privacy** → **Delete history…**
2. Confirm copy: **Delete the saved conversation, its recovery copies and the routing stats? The worktree and its files are kept.**
3. Confirmed **Delete history**.

| Check | Result |
|---|---|
| Confirm mentions routing stats | ✅ |
| `%LOCALAPPDATA%\AiTaskRelay\routing-stats.jsonl` | ✅ gone (`Test-Path` False) |
| Open transcript | ✅ pane: **Nothing has been sent** |
| Other chats | ✅ still 3 project folders (`197948C13FD9B277`, `7964456F153FDB7A`, `B673759379C5FF01`); other folders’ jsons unchanged (16:55 / 16:56) |
| Worktrees | ✅ still **10** dirs; `worktrees\20261213-141034-97321c\greet.py` present |
| Project git | ✅ `git status` clean |
| Sidebar | ⚠️ row still titled **Reply with only: ping** (idle) after delete; pane empty |

---

## vs 31ea557

| Item | 31ea557 | 652ddf2 |
|---|---|---|
| 3c No-save UI | not completed via desktop | ✅ gone after close/reopen |
| 3d confirm text | (prior) | ✅ includes **routing stats** |
| `routing-stats.jsonl` after delete | still present | ✅ removed |
