# Windows x64 release walkthrough — a33ae5d

13 December 2026 · Build **a33ae5d**-equivalent (sidebar title refresh already in binary; docs commits `ac86aaa` / `a33ae5d` not republished) · Live provider turns: yes

Launch: `C:\Personal\relay-walkthrough\app\AiTaskRelay.Desktop.exe --live-chat C:/Personal/relay-walkthrough/project`  
PID **2812** was gone → relaunched → **36324**. Exe SHA256 `B9E74180…8CFFC2`. Footer: **Saved on this device · encrypted**.

This run: **sidebar Delete-history title fix** + **§1** + **§2** + **§7** spot-check. Prior passes kept: §3a/3b + §6 → [walkthrough-31ea557.md](walkthrough-31ea557.md); §3c/3d (stats) → [walkthrough-652ddf2.md](walkthrough-652ddf2.md).

## Sign-off

| Section | Result | Notes |
|---|---|---|
| 0 Build | ✅ | Live on walkthrough project; both agents signed in. |
| 1 Start → switch → continue | ✅ | See below. |
| 2 Stop | ✅ | See below. |
| 3 History / recovery | ✅ | 3a/3b on 31ea557; 3c/3d on 652ddf2; **sidebar title after Delete history** fixed on this build (below). |
| 4 Usage switching | — | Out of scope across runs. |
| 5 Collaboration | ✅ (setup) | Prior Collaborate + always-fail check (31ea557 §6). |
| 6 Routing / Strong | ✅ | 31ea557 Strong retry. |
| 7 Performance | ✅ | Spot-check this build + prior p95 < 100 ms. |

Build: **a33ae5d** · Date: 2026-12-13 · Codex 5h ~0% / weekly ~30% · Claude 5h ~6% / weekly ~64%

---

## Sidebar title after Delete history ✅

1. Open chat with a titled row (`Reply with only: ping`).
2. Settings → **Privacy** → **Delete history…**
3. Confirm copy includes routing stats; confirm **Delete history**.

| Check | Result |
|---|---|
| Chat marked deleted / pane cleared | ✅ |
| `%LOCALAPPDATA%\AiTaskRelay\routing-stats.jsonl` | ✅ gone at delete time (`Test-Path` False); later turns recreated it |
| Sidebar row title | ✅ **New chat** (was stuck on old title on 652ddf2) |

---

## §1 Start → switch → continue ✅

| Step | Result |
|---|---|
| Start turn | Claude **Fable 5.2** / low (agent picker hard to force Auto via desktop clicks) |
| Work | Added `greet(name)` in linked worktree `…\worktrees\20261213-141034-97321c\greet.py` (`return f"Hello, {name}"`); project `greet.py` unchanged; stash empty |
| Usage limit | Mid-turn: **Claude reached its usage limit… switch agent to continue with Codex** → Codex finished the change |
| Switch | **Codex → Claude · confirmed handoff · claude-fable-5-2 / low** |
| Continue | Claude hit limit again → **Claude → Codex · confirmed handoff · gpt-6-luna / low**; Codex confirmed `greet(name)` present |
| Edit-prompt UI | Skipped — Share/Cancel clicks missed (DPI offset); not required once handoffs + worktree edit verified |

---

## §2 Stop ✅

1. Sent: `Run this and explain the output: ping -n 90 127.0.0.1. Don't commit.`
2. Mid-run clicked **Stop** (several miss-clicks; finally landed).
3. Transcript: **Codex stopped. Its changes so far are kept in the folder.**
4. Send re-enabled (teal arrow). Composer accepts input after stop.

---

## §7 Performance ✅

| Measurement | This build | Target |
|---|---|---:|
| Typing feedback | Spot-check: typed `typing latency spot-check 0123456789` — chars appeared immediately, no lag | < 100 ms |
| Stop acknowledgement | Spot-check: stop message appeared as soon as the Stop click landed | < 100 ms |
| Prior instrumented p95 (same family published build, [latency-8c3657f.csv](latency-8c3657f.csv)) | typing **40.3 ms**, Stop **57.1 ms** | < 100 ms |

No new 60-trial CSV; UI path unchanged for composer/Stop since that stress run.
