# Next run request — 1.3.0 release bar (sections 0–3)

Every section of [release-walkthrough.md](../release-walkthrough.md) passed on the 1.2.6 build (a1d895f; see [walkthrough-followup-a1d895f.md](walkthrough-followup-a1d895f.md)). Since then only the version number, the `package.json` description and `.gitignore` changed, and no source files did. The version is compiled into the executable, so the 1.3.0 build has a different hash and needs the release bar re-confirmed.

## Build under test

- The released zip, not a local build: `gh release download v1.3.0 -p *.zip`, then extract it to a folder outside the repo (for example `C:\Personal\relay-walkthrough\1.3.0`).
- Record its hash, and confirm the version is 1.3.0:
  ```powershell
  Get-FileHash .\AiTaskRelay.Desktop.exe -Algorithm SHA256
  (Get-Item .\AiTaskRelay.Desktop.exe).VersionInfo.ProductVersion
  ```
- The tag `v1.3.0` should point at `beb6af3` or later on `master`.

## Preconditions

- Clean throwaway project (`git status` empty, no `__pycache__` left over), for example `C:\Personal\relay-walkthrough\project`.
- Codex and Claude CLIs both signed in. Note their versions (`codex --version`, `claude --version`).
- Task Manager on the **Details** tab.

## Run

Sections 0–3 of [release-walkthrough.md](../release-walkthrough.md), as written there:

| § | Covers |
|---|---|
| 0 | `dotnet test`; launch the released exe with `--live-chat`; no .NET prompt; both agents ready |
| 1 | Codex edit → Switch with ✎ Edit text → Claude continues → back to Codex; no commit, stash or reset |
| 2 | Stop mid-turn; no orphaned `codex`/`claude`/test processes |
| 3 | Reopen restores the chat; kill mid-turn recovers as interrupted; No-save chat is gone after reopen; **Delete history…** removes the chat and `routing-stats.jsonl` |

Sections 4–7 don't need re-running: no source changed since they passed on a1d895f.

## Afterwards

Restore the project to clean (`git status`).

## Write-back

1. New report `walkthrough-1.3.0.md` with the exe hash, the CLI versions, and §0–3 rows marked ✅/❌ with evidence.
2. If it passes, update the sign-off line in `release-walkthrough.md` to build 1.3.0 (`beb6af3`), keeping the a1d895f references for §4–7.
3. If anything fails, record what was seen and add a Limitations bullet to the README until it's fixed.
