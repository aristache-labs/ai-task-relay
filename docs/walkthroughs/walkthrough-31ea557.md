# Windows x64 release walkthrough — 31ea557

13 December 2026 · Published build **31ea557** (Strong-retry fix) · Live provider turns: yes

Launch: `C:\Personal\relay-walkthrough\app\AiTaskRelay.Desktop.exe --live-chat C:/Personal/relay-walkthrough/project`  
Exe timestamp: 2026-12-13 18:42 local · Project checks: `where.exe /q no-such-program` · Collaborate on · Model = Auto

## Sign-off

| Section | Result | Notes |
|---|---|---|
| 0 Build | ✅ | Live window; Settings → General: saved on this device, encrypted; Codex + Claude ready (Setup tab). |
| 1 Start → switch → continue | — | Not re-run this session (8c3657f report still applies). |
| 2 Stop | — | Not re-run this session (8c3657f report still applies). |
| 3 History / recovery | ⚠️ partial | **3a** ✅ **3b** ✅ **3c** ⚠️ **3d** ⚠️ (detail below). |
| 4 Usage switching | — | Out of scope. |
| 5 Collaboration | ✅ (setup) | Collaborate on; always-fail check approved for §6. |
| 6 Strong retry | ✅ | Retry with Strong after **first** failed check; Opus completion; stats line present. |
| 7 Performance | — | Prior 8c3657f stress numbers unchanged. |

Build: **31ea557** · Date: 2026-12-13 · Codex CLI: signed in (**5-hour 100%** at run time) · Claude CLI: signed in

---

## §6 Strong retry ✅

**Setup:** Auto + Collaborate on. Check approved: `where.exe /q no-such-program`.

**Prompt:** Small Claude-only docstring edit on `shout` in `greet.py` (no commit).

| Checkpoint | Result |
|---|---|
| Auto change tier | **Claude Sonnet 5.5** (header matched) |
| First failed check | `where.exe /q no-such-program: failed, exit 1` |
| Fix round | **None** — Codex low on usage; handoff skipped |
| **Retry with Strong** timing | Button/pill visible ~30 s after send (first failure), **not** after two fix rounds |
| Strong UI | **Retry with claude-opus-5-5 / medium** / **Retry at Strong · claude-opus-5-5 / medium** |
| Strong run | **Claude Opus 5.5** completed (~1 min); check still fails by design |
| Worktree edit | `…\worktrees\20261213-141034-97321c\greet.py` (+docstring); project repo clean |

### `routing-stats.jsonl` (finished turns)

```json
{"At":"2026-12-13T17:29:12.8239183+00:00","Agent":1,"Model":"claude-sonnet-5-5","Effort":"low","Job":"change","Auto":true,"UsedPercent":null,"Outcome":"Completed","Checks":"failed","FixRounds":0,"NextAction":"escalate"}
{"At":"2026-12-13T17:30:39.7215639+00:00","Agent":1,"Model":"claude-opus-5-5","Effort":"medium","Job":"retry","Auto":true,"UsedPercent":2,"Outcome":"Completed","Checks":null,"FixRounds":0,"NextAction":"none"}
```

---

## §3 History and recovery

| Step | Result | Evidence |
|---|---|---|
| **3a** Close / reopen | ✅ | Transcript restored (Sonnet + Opus + interrupted ping). Banners: LIVE reopen + encrypted sidebar **Saved on this device · encrypted**. Settings → General: **History: saved on this device, encrypted**. |
| **3b** Kill mid-turn | ✅ | `ping -n 60 …` while Claude running; `Stop-Process AiTaskRelay.Desktop`. Reopen: cut-off notice; unfinished turn **not** auto-continued. Worktree `20261213-141034-97321c` kept with `greet.py` docstring. |
| **3c** No-save chat | ⚠️ | Live **+ Project → New unsaved chat (No-save)** not completed via desktop automation (context menu not reliably operable). **Core behavior:** `WalkthroughFixTests` (10/10) including unsaved does not persist/reopen. UI path: `DemoWindow.LiveChat.cs` `NewChat` → unsaved `StartChatIn(…, unsaved: true)`; expect sidebar **No-save · in memory**. |
| **3d** Delete history | ⚠️ | Settings → Privacy → **Delete history…** → confirm on **open** chat. Transcript cleared (**CHAT DELETED** / empty “Nothing has been sent”). Chat encrypted files **18 → 17**; **`routing-stats.jsonl` still present** (live handler deletes current chat via `DeleteChat`, not `RouteStats.Delete`). Other saved chats still listed. Worktree + files kept; project `git status` clean. |

**Worktree (kept after 3d):** `C:\Users\adrian.cristache\AppData\Local\AiTaskRelay\worktrees\20261213-141034-97321c`

---

## vs 8c3657f

| Item | 8c3657f | 31ea557 |
|---|---|---|
| Retry with Strong | ❌ blocked (quota reset `_round`) | ✅ after first failed check |
| `routing-stats` Strong line | missing | ✅ `claude-opus-5-5` / `retry` |
| §3 full matrix | not run | partial (3a–3b ✅) |