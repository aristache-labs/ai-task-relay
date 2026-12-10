# AI Task Relay v0.1 implementation plan (revised)

## Context

This revision of the v0.1 plan adds the fixes found in a read-only verification on 2026-12-10. Re-running the preflight confirmed the environment, PDF and cited provider claims. That pass also found gaps in Git index access, Windows interrupt handling, Job Object launch, model fallback, billing mode, the first file list and the PDF wording. Revised and added text is marked **[rev]**.

Build a standalone C#/.NET 10 desktop app in `C:\Personal\ai-task-relay`, with Windows 11 x64 as the first release target. Prove the manual handoff in a console harness before building the Avalonia shell. The acceptance scenario is one visible conversation and one task worktree. Either agent can pick up the other's uncommitted changes after the user previews and confirms the handoff. Each provider keeps its own session.

## Read-only preflight (re-verified 2026-12-10)

| Check | Result |
|---|---|
| Target folder and Git | `C:\Personal\ai-task-relay` exists and is empty, including hidden entries. It is outside any Git repository and has no `AGENTS.md` or `RTK.md`. |
| Windows and .NET | Windows 11 Pro x64, build 26300. .NET 10 SDK 10.0.405. |
| Git | 2.56.1.windows.1. |
| Codex | CLI 0.167.0. `codex app-server` defaults to `--listen stdio://`. **[rev]** Local help labels the subcommand `[experimental]`. The docs label only the WebSocket transport and some methods experimental, so pin the tested Codex version. **[rev]** Two installs are on PATH: `%LOCALAPPDATA%\Programs\OpenAI\Codex\bin\codex.exe` first, then an npm `codex.cmd` shim. |
| Claude Code | CLI 2.1.330. Local help and the CLI reference confirm `--resume`, `--model`, `--effort`, `--output-format`/`--input-format stream-json`, `--include-partial-messages`, `--no-session-persistence`, `--permission-prompt-tool` (expects `mcp__<server>__<tool>`), and `--permission-prompts host\|none`. **[rev]** Two installs are on PATH: `%USERPROFILE%\.local\bin\claude.exe` and the WinGet link. |
| Desktop reference | 7 pages of the Agent Relay desktop prototype PDF reviewed. |

Package restore, provider account readiness, effective billing modes and Avalonia support for .NET 10 remain to be verified at their respective milestones.

## Architecture and handoff

- **Solution.** Use `AiTaskRelay.slnx` with `Core`, `Console` and `Core.Tests` first. Add separate `Codex` and `ClaudeCode` adapter projects, `Platform.Windows` for process containment and key protection, and `Desktop` for Avalonia. Use the .NET base libraries for streams, JSON and storage, system Git for worktrees and status, and xUnit for tests. The core, provider event mapping and Avalonia views stay portable. Process containment, key protection, packaging and release validation are platform-specific.
- **Core seams [rev].** Core defines three interfaces so milestone 1 can test without the Windows code:
  - `IAgentAdapter` for provider runs.
  - `IWriterContainment` for launching a writer, asking it to stop gracefully, killing it, and the active-process count. Milestone 1 uses a fake that can stay alive after the adapter reports it has finished.
  - `IKeyProtector` for the history encryption key. Tests use an in-memory fake; DPAPI comes later in `Platform.Windows`.
- **Task state and interfaces.** The coordinator owns the task record and exposes start, stop, approval response, preview and handoff confirmation. Track `Running`, `WaitingForApproval`, `Stopping`, `ReadyForHandoff`, `Completed`, `Failed` and `Interrupted`. Adapters stream normalized messages, tool events, approval requests, session identifiers and terminal results. Keep provider outcomes separate from check outcomes; a provider finishing a turn is no evidence that a check passed.
- **Executable resolution [rev].** Resolve each provider to an absolute path to the real `.exe`, never a `.cmd` or `.ps1` shim. Show that path in Settings and record it with each run. Running through a shim adds `cmd.exe` and `node` to the process tree and changes how signals and exits behave. If more than one install is found, the user chooses.
- **Worktree and writer ownership.** Create one managed worktree from a committed Git `HEAD`. For v0.1, a dirty source checkout blocks setup with a clear explanation that a new worktree starts from `HEAD`. Once the task starts, both providers use the same path and index.
  - **[rev] Git metadata location.** A linked worktree's index and metadata live in `<main>/.git/worktrees/<id>/`, outside the worktree folder. Provider sandboxes and working-folder write limits may block `git add` and other index writes. Each provider spike must prove that the agent can stage under its real permission settings. If it can't, v0.1 either grants scoped write access to that metadata folder or documents that agents don't stage, and the handoff inventory then reports unstaged changes only. Never fall back to broad full-disk write access.
  - **Writer lock.** Use an OS-backed exclusive lock keyed to the canonical worktree identity.
  - **[rev] Launch inside a Job Object.** On Windows, start each provider with P/Invoke `CreateProcess` and `CREATE_SUSPENDED`, assign it to a Job Object set to `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`, then resume it. `Process.Start` can't start a process suspended. Children join the job by default; don't permit breakaway.
  - **Lock release.** Keep the lock until the job reports zero active processes. Use an opaque recovery identifier to reconcile ownership on restart. If Relay can't prove that the previous writers stopped, block the next launch.
  - **No Git side effects.** Switching providers runs no commit, stash, reset or push. A Git worktree provides file continuity. Provider permissions and process containment are separate controls. [Windows Job Objects](https://learn.microsoft.com/en-us/windows/win32/procthread/job-objects)
- **Stopping writers [rev].** Each adapter first tries a graceful stop through its protocol, then Relay kills the job:
  - **Codex:** send `turn/interrupt` and wait for the terminal turn event.
  - **Claude:** run with `--input-format stream-json` and send the control interrupt request (what the SDK's `interrupt()` does). The headless docs say SIGTERM exits with code 143 and leaves the turn unfinished, and SIGINT can't be delivered reliably to a console-less child on Windows, so neither is the graceful path.
  - **Both:** after a bounded timeout, terminate the job. In both cases the worktree is released only after the job's active process count reaches zero.
- **Preview and confirmation.** Stop or drain the outgoing run, then build a bounded preview from the original request, latest corrections, relevant decisions, changed paths, check evidence and remaining work. Capture that information as work happens. Use Git for the current file inventory and send paths and change types by default. Keep diff contents in the local panel. Let the user remove sensitive material and send the exact reviewed text to the selected provider only after confirmation. Cancel leaves the worktree and conversation available. If a target launch has an uncertain outcome, surface it and require an explicit retry. Treat repo content, tool output and imported text as data; they can't grant permission or approve a transfer.
- **Local history.** Default to encrypted saved history and offer a per-task no-save mode. Use authenticated encryption, with the key protected through `IKeyProtector` (Windows DPAPI for the current user in `Platform.Windows`). Persist encrypted checkpoints using atomic replacement, including any temporary or recovery copy. On reopen, restore the last valid checkpoint, mark unfinished runs and checks interrupted or unverified, and reconcile writer ownership before enabling a launch. No-save keeps the conversation and handoff in memory. Keep diagnostics content-free: no raw prompts, diffs, tokens, tool streams or crash uploads from Relay. Explain that provider tools may keep their own records and that deleting Relay history removes only Relay's local copy. **[rev]** Include the PDF's **Delete history…** action. [DPAPI](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.protecteddata)

## Provider capabilities and Windows gates

| Provider | Documented capabilities (verified) | Smallest Windows spike |
|---|---|---|
| **Codex App Server** | JSONL/JSON-RPC over stdio; `thread/start` and `thread/resume`; streamed `item/*` and `turn/*` notifications; `turn/interrupt`; `item/commandExecution/requestApproval` and `item/fileChange/requestApproval` with decisions `accept`, `acceptForSession`, `decline` and `cancel`; `model/list` with supported reasoning efforts; `codexErrorInfo` `usageLimitExceeded`; separate `chatgpt` and `apikey` auth modes. | Use a dedicated stdio process launched from the absolute `.exe` inside the job. Verify initialization, effective account mode, selected model and effort, approve, deny and cancel, resume by saved ID, and `turn/interrupt` while a command child is alive. **[rev]** Verify that Git staging works in the linked worktree under the chosen sandbox. Require the terminal turn event and the job's zero active processes before releasing the worktree. |
| **Claude Code CLI** | `-p` with stream-json input and output, partial messages, `--resume <id>`, `--model`, `--effort` (`low`…`max`), `--permission-prompt-tool mcp__<server>__<tool>`, `--no-session-persistence`. The headless docs list `rate_limit` as a retry category without tying it to subscription exhaustion. | Use the official CLI from its absolute `.exe`. Prove the approval path with the permission-prompt tool over a local stdio MCP process, including deny, cancel and disconnect. **[rev]** Prove a graceful stop through the stream-json control interrupt while a child is writing, then the job kill fallback. **[rev]** Verify Git staging in the linked worktree. Also verify resume by the recorded session ID, and the effective model and effort from the init event. Keep write-enabled integration gated if the permission path or writer containment can't be verified. |

- **Authentication and billing.** Keep authentication in the official tools. Show the effective billing mode before the first live run and block an unknown mode or an unapproved change to metered usage.
  - **[rev] `--bare`:** never pass it for subscription runs. It reads only `ANTHROPIC_API_KEY` or an `apiKeyHelper`, never OAuth, so using it silently switches billing to metered.
- **[rev] Claude licensing is a release gate.** Anthropic's legal page says third-party developers may not offer Claude.ai login or route requests through plan credentials. An end user may still sign in to the unmodified CLI with their own subscription. Before enabling Claude in any distributed release, decide in writing whether Relay operates as the user's own local driver of the unmodified CLI or must require API-key auth. Until then, Claude runs stay limited to local development on the author's machine.
- **Usage limits.** Only provider-specific evidence can produce **Confirmed usage limit**. Retryable errors, generic rate limits, overload, disconnections and ambiguous output get their own status or remain unclassified. Any switch is manual.
- **Model and effort.** Validate the selected model and maximum effort on every launch and resume.
  - **[rev] No Claude fallback:** never pass `--fallback-model`, and compare the model reported in the stream's init event with the selection.
  - If an adapter can't enforce the requested setting, show the limitation and block that selection.
  - Never silently substitute a model, raise effort or change billing mode.

## Milestones and acceptance

1. **Console harness with deterministic fakes.**
   - **Fixture:** generate a disposable Git fixture from a tiny committed baseline, and run the scenario in both switch directions.
   - **Handoff:** the first fake leaves staged, unstaged and untracked changes and starts a check that gets interrupted. **[rev]** The fake `IWriterContainment` keeps a writer alive after the fake adapter reports it has finished; verify the receiver still can't start. After the writer stops and the user confirms, verify the receiver gets the reviewed payload and continues from the same directory without a new prompt.
   - **Isolation:** check the original checkout and the task index for unintended changes. **[rev]** Include the linked-worktree metadata under `.git/worktrees/<id>/`.
   - **Edge cases:** test canceled preview, duplicate confirmation, missing CLI, and **[rev]** a shim-only install that is refused. Also test crash and reopen using a test store with the fake `IKeyProtector`, confirmed quota versus transient failure, and a partial check that must never appear as passed.
2. **Windows containment and live adapter smoke.**
   - **Containment fixture:** use a local parent, child and grandchild fixture. **[rev]** Launch it suspended into the job, then exercise graceful stop, forced stop, unexpected Relay exit (kill-on-close) and a competing Relay instance.
   - **Live run approval:** after the fake milestone passes, request separate approval for a tiny live fixture run in both directions. Before running it, state the participating accounts or billing modes, expected usage, the exact fixture prompts and commands, **[rev]** and the resolved executable paths.
   - **Live run proof:** a streamed edit, a permission decision, a stop during a check, **[rev]** Git staging under each provider's sandbox, receiver continuation and same-provider resume.
   - **Quota errors:** use recorded or synthetic fixtures rather than deliberately exhausting an account.
3. **Avalonia shell and Windows release.**
   - **[rev] Package check first:** confirm that the current Avalonia release restores and runs on .NET 10.
   - **From the PDF:** the dark palette, project rail, conversation and composer, status styling, inline confirmation, handoff divider and collapsible **Changes & checks** panel. **[rev]** Also the narrow-window layout on page 7, the Settings sections (General, Agents, Privacy, Keyboard) and **Delete history…**.
   - **Added:** keyboard focus, a visible Stop action, provider model and effort settings, the saved/no-save choice, **[rev]** and the resolved provider executable paths.
   - **Scoped down from the PDF:** the PDF shows diff sharing, an optional full transcript (off by default), an **Encrypt local history** toggle, a Ctrl K shortcut (assumed to be search), and separate **Open diff** and **Rerun checks** actions. For v0.1, use a local read-only diff preview, a compact confirmed handoff, and encryption whenever Relay saves history, with no toggle to turn encryption off. Defer search, a separate diff viewer and a check runner. Use verified account models in place of the prototype labels.
4. **Responsiveness and release checks.**
   - **Threading and rendering:** keep Git, process I/O and storage off the UI thread. Batch streamed updates and use a height-constrained virtualized conversation list.
   - **Load test:** on Windows, replay roughly 5,000 synthetic messages under continuous streaming. The budget is 100 ms p95 for typing feedback and Stop acknowledgement.
   - **UI checks:** exercise scrolling, resizing and focus, and verify that the number of realized rows stays near viewport size.
   - **Timing:** measure time to writer shutdown separately from UI acknowledgement and provider latency.
   - **History:** verify encrypted crash recovery and that no-save leaves no Relay history files.
   - **Release:** package and smoke-test Windows x64 after those gates pass. [Avalonia performance](https://docs.avaloniaui.net/docs/app-development/performance)

**After v0.1:** defer macOS and Linux packaging and release tests, opt-in failover on confirmed quota exhaustion, sequential review, model routing and escalation, and parallel editing in separate worktrees.

## Exact first change after approval

Initialize the standalone local repository and add these files. The first change ends with the console harness and its automated fake-adapter tests.

```text
.gitignore
global.json
AiTaskRelay.slnx
src/AiTaskRelay.Core/AiTaskRelay.Core.csproj
src/AiTaskRelay.Core/TaskRecord.cs
src/AiTaskRelay.Core/TaskCoordinator.cs
src/AiTaskRelay.Core/AgentAdapter.cs          (IAgentAdapter + normalized events)
src/AiTaskRelay.Core/WriterContainment.cs     [rev] IWriterContainment
src/AiTaskRelay.Core/KeyProtector.cs          [rev] IKeyProtector
src/AiTaskRelay.Core/ExecutableResolver.cs    [rev] absolute .exe resolution, shim refusal
src/AiTaskRelay.Core/GitWorktree.cs
src/AiTaskRelay.Core/Handoff.cs
src/AiTaskRelay.Core/TaskStore.cs
src/AiTaskRelay.Console/AiTaskRelay.Console.csproj
src/AiTaskRelay.Console/Program.cs
src/AiTaskRelay.Console/FixtureScenario.cs
tests/AiTaskRelay.Core.Tests/AiTaskRelay.Core.Tests.csproj
tests/AiTaskRelay.Core.Tests/Fakes.cs         [rev] fake adapter, containment, key protector
tests/AiTaskRelay.Core.Tests/HandoffTests.cs
tests/AiTaskRelay.Core.Tests/RecoveryTests.cs
```

## Verification

- **Milestone 1:** `dotnet build AiTaskRelay.slnx` and `dotnet test` pass. The console harness runs both switch directions against the generated fixture and reports the assertions above.
- **Milestone 2:** the containment fixture shows zero active job processes after each stop path. The live smoke runs only after separate approval.
- **Milestones 3–4:** UI performance numbers, crash recovery and no-save file checks are recorded on Windows x64 before packaging.

**Remaining limits:** credentials, provider sessions, live model calls, NuGet restore and Avalonia/.NET 10 compatibility are still unverified. Claude licensing and writer containment are the main release gates.
