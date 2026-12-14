# Release walkthrough (Windows x64)

Run this by hand before tagging a release. It covers the v0.1 finish line ("start a real task with either agent, switch inside Relay, and carry on with the same files and context") plus the opt-in features added since. Use the **published build**, a small throwaway Git project, and real Codex and Claude sign-ins. Mark each step ✅ / ❌ and note the build and date.

Budget: about 10–15 small agent turns. Keep prompts tiny.

## 0. Build and prepare

1. `dotnet test` passes.
2. `npm run publish:win-x64`, then copy `artifacts\publish\win-x64\` to a folder outside the repo.
3. Make a throwaway project: `git init`, one source file, one passing test command (for example a `dotnet new xunit` project, or a script whose test exits 0).
4. Both CLIs are signed in (`codex` and `claude` each answer once in a terminal).
5. Launch the copied build on the project (run on its own, the exe opens Demo mode instead):
   ```powershell
   <copied folder>\AiTaskRelay.Desktop.exe --live-chat <project folder>
   ```
   **Expect:** the window titled "AI Task Relay — Live" opens without a .NET runtime prompt; Settings → Agents shows both agents ready and Codex's 5-hour/weekly usage.

## 1. Start, change, switch, continue (the v0.1 finish line)

1. Open the project. Pick **Codex**, a model and effort by hand (not Auto).
2. Send: "Add a function `Greet(name)` that returns `Hello, {name}` to <file>. Don't commit."
   **Expect:** streaming reply, tool steps, a "Changed files" card with the diff; the file is changed in the worktree; `git status` shows it uncommitted.
3. Press **⇄ Switch**. **Expect:** a handoff preview naming Claude, its model/effort, and the exact text (original request, changed files, next step).
4. Press **✎ Edit text**, delete one line, confirm. **Expect:** transcript line "Codex → Claude · confirmed handoff · edited · <model / effort>".
5. Claude continues: "Add a test for Greet." **Expect:** Claude edits without being re-told what Greet is; no commit, stash or reset happened (`git log` unchanged, `git stash list` empty).
6. Agent headers show the model that wrote each reply (for example "Claude Sonnet 5.5").
7. Switch back to Codex and send one follow-up. **Expect:** Codex resumes its own session and sees Claude's edits.

## 2. Stop and containment

1. Send a request that runs a while ("run the tests and explain the output"), press **Stop** within a few seconds.
   **Expect:** Stop is acknowledged at once; the turn ends "stopped"; sending is possible again only after Windows confirms the job empty (no orphaned `codex`/`claude`/test processes in Task Manager).

## 3. History, No-save, recovery

1. Close and reopen the app. **Expect:** the chat, its model/effort/permissions and settings are restored; Settings says "History: saved on this device, encrypted".
2. Start a turn, then kill `AiTaskRelay.Desktop.exe` from Task Manager mid-turn. Reopen.
   **Expect:** the chat reopens at its last checkpoint, the unfinished turn is marked interrupted (never "passed"), and worktree changes are still there.
3. Start a **No-save** chat, send one message, close and reopen. **Expect:** it is gone.
4. Settings → Privacy → **Delete history** → confirm. **Expect:** the open chat and `%LOCALAPPDATA%\AiTaskRelay\routing-stats.jsonl` are removed; other chats and the worktree files are kept. (Other projects' chats are deleted with right-click → **Delete chats…**.)

## 4. Usage-aware switching (opt-in)

1. Settings → Agents: turn on automatic switching. Set the active agent's 5-hour reserve **above** its current percent left (for example 95%).
2. Send a small message. **Expect:** it goes to the other agent with "switched before sending · <agent> 5-hour limit N% left, at or below its 95% reserve". If the agent's usage isn't known yet (Claude before its first turn in the chat), the first message runs on it and the second one switches.
3. If both agents are under their reserve: **Expect:** "Both agents are low on usage … Sending to <agent> anyway."
4. Set the reserves back to 5% / 3%.

## 5. Sequential collaboration (opt-in)

1. Turn on **⚑ Collaborate**. **Expect:** the checks card suggests the project's test command; approve it.
2. Ask for a small change. **Expect:** after the turn, "✓ Check <command>: passed · N s"; no second agent starts.
3. Ask for a change that breaks the test. **Expect:** "✗ Check …" with the output tail, then the other agent gets "collaboration · fix round 1"; checks run again.
4. **⋯ → Request review.** **Expect:** the other agent replies with findings and does not edit files (`git status` unchanged by the review).
5. Press **Stop** while a check runs. **Expect:** "– Check … stopped, not verified", recorded as not verified, never passed.

## 6. Model routing (opt-in)

1. Settings → Agents → Auto routing tiers: set Claude's Light to a small model (for example Haiku / low).
2. In the composer pick **Auto** as the model. **Expect:** the Effort picker hides.
3. Send a question ("what does Greet do?"). **Expect:** status "Auto: question → <Light model / effort>", and "reported model" names that model.
4. Send a change. **Expect:** "Auto: change → <Normal>".
5. Pick a model by hand. **Expect:** Auto turns off and Effort comes back.
6. With Collaborate on and a check that always fails (`where.exe /q no-such-program`), send a change on Auto and let the 2 fix rounds fail. **Expect:** a **Retry with <Strong>** button; clicking it runs the fix once more at Strong.
7. `Get-Content "$env:LOCALAPPDATA\AiTaskRelay\routing-stats.jsonl"` **Expect:** one line per finished turn, no message text.

## 7. Performance spot-check

1. Open a long chat (or the demo window's 5,000-message mode). Type in the composer, scroll, resize, and press Stop during streaming.
   **Expect:** no visible lag (target: typing feedback and Stop acknowledgement under 100 ms p95).

## Sign-off

| Section | Result | Notes |
|---|---|---|
| 0 Build | ✅ | Every run; released 1.3.1 zip launches without a .NET prompt (hash checked, 2026-12-14). |
| 1 Start → switch → continue | ✅ | Codex → Claude → Codex with an edited handoff (2026-12-12); re-run on a33ae5d by hand and on Auto; on 1.3.1 including the `edited` marker. |
| 2 Stop | ✅ | No orphaned processes (2026-12-12); "Codex stopped…" on a33ae5d; on 1.3.1 no process left from the stopped turn. |
| 3 History / recovery | ✅ | 3.1–3.2 on c074b36 and 31ea557; 3.3–3.4 on 652ddf2; sidebar title on a33ae5d; all four on 1.3.1. |
| 4 Usage switching | ◐ | 4.1–4.2 switched before sending (2026-12-12, and on 1.3.1). 4.3 both agents low: covered by tests only, not yet seen with real agents. |
| 5 Collaboration | ✅ | Check passed, fix round, read-only review, Stop during a check (2026-12-12). |
| 6 Routing | ✅ | Light/Normal on 8c3657f; Retry with Strong to completion on 31ea557; stats file on 31ea557. |
| 7 Performance | ✅ | 5,000-message demo on 8c3657f: typing p95 40.3 ms, Stop p95 57.1 ms; resize on 603bae7. |

Build: 1.3.1 (`df0c212`, exe SHA256 `F006B894…315074`) for sections 0–4; 5–7 from a33ae5d/a1d895f, unchanged code. Reports in `docs/walkthroughs/`.  Date: 2026-12-14  Codex CLI: 0.177.1  Claude CLI: 2.1.345

A release ships when sections 0–3 pass. Sections 4–7 are opt-in features: a failure there is documented under Limitations in the README or fixed before release.
