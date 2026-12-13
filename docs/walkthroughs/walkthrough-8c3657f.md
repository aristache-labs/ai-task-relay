# Windows x64 release walkthrough — 8c3657f

13 December 2026 · Published build 1.2.6 · Live provider turns: yes (Claude + Codex attempts)

Published build already open: `C:\Personal\relay-walkthrough\app\AiTaskRelay.Desktop.exe --live-chat C:/Personal/relay-walkthrough/project` (not relaunched). Project checks: `where.exe /q no-such-program`. Collaborate on. Model = Auto.

## Sign-off

| Section | Result | Notes |
|---|---|---|
| 0 Build | ✅ | Published 1.2.6 live window; Settings → History: saved on this device, encrypted; both agents ready. |
| 1 Start → switch → continue | ✅ | Real turns on Auto. Switch Claude→Codex handoff confirmed (`Auto: question → gpt-5.6-luna / low`). Codex at 92% 5-hour → ConfirmedQuota → automatic handoff back to Claude; Claude resumed with same worktree/`greet.py` context. |
| 2 Stop | ✅ | `ping -n 90 127.0.0.1` mid-run; transcript: `Claude stopped. Its changes so far are kept in the folder.` Send re-enabled. |
| 3 History / recovery | ⚠️ partial | History encryption banner verified. Close/reopen, kill mid-turn, No-save, and Delete history **not** run (session kept open per “don’t relaunch”). |
| 4 Usage switching | — | Not in this run’s scope. |
| 5 Collaboration | ✅ (setup) | Collaborate on; always-fail check approved; failed check UI shown; fix rounds exercised under §6. |
| 6 Routing | ⚠️ partial | Auto question/change **pass**. Retry with Strong **blocked** (see below). |
| 7 Performance | ✅ | Prior published-build stress: typing p95 40.3 ms, Stop p95 57.1 ms (both < 100 ms). |

Build: 1.2.6 · Date: 2026-12-13 · Codex CLI: signed in (5-hour ~92%) · Claude CLI: signed in (5-hour ~12%)

## §6 Model routing

Settings → Agents Claude tiers (confirmed in `%LOCALAPPDATA%\AiTaskRelay\settings.json`):

| Tier | Value |
|---|---|
| Light | `claude-haiku-5-5 / low` |
| Normal | `claude-sonnet-5-5 / low` |
| Strong | `claude-opus-5-5 / medium` |

| Real-provider check | Status | Evidence |
|---|---|---|
| Auto question → Light vs reported header | ✅ | Status / stats: `question` → `claude-haiku-5-5` / `low`. Header: **Claude Haiku 5.5**. |
| Auto change → Normal vs reported header | ✅ | Status / stats: `change` → `claude-sonnet-5-5` / `low`. Header: **Claude Sonnet 5.5**. Handoff pills also showed `Auto: fix → …`. |
| Retry with Strong through completion | ❌ blocked | Collaborate + always-fail check ran. Fix attempts hit **Codex ConfirmedQuota** (~92% 5-hour). After quota handoff back to Claude, `_round` reset so the **Retry with Strong** offer never appeared in the Relay window. Cannot complete Strong retry until Codex 5-hour quota recovers. |

### `routing-stats.jsonl`

Present at `%LOCALAPPDATA%\AiTaskRelay\routing-stats.jsonl` (was missing before). One JSON object per finished turn; no message text. Sample outcomes from this run:

- `question` / `claude-haiku-5-5` / `Completed`
- `change` / `claude-sonnet-5-5` / `Completed` (and `Checks: failed` → `NextAction: fix`)
- `fix` / `gpt-6.2-astra` / `ConfirmedQuota` → switch
- `fix` / `claude-sonnet-5-5` / `Completed`
- Switch path: `question` / `gpt-5.6-luna` / `ConfirmedQuota`

## §7 Performance — passed

| Measurement | p95 | Target |
|---|---:|---:|
| Typing feedback | 40.296 ms | < 100 ms |
| Stop acknowledgement | 57.147 ms | < 100 ms |

[Raw timings](latency-8c3657f.csv)
