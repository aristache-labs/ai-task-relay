# ai-task-relay

## 1.2.6

### Added

- add offline launch gates for executable, model, effort and provider facts (605d7cf)
- add version-scoped Codex ChatGPT route policy (427cdd7)
- add read-only Codex route preflight and stricter config checks (0428e7d)
- classify Codex backend endpoint and report all config checks at once (c8f22f0)
- add opt-in one-turn Claude diagnostic through the adapter and Job Object (327967d)
- enhance CodexAdapter with optional diagnostic support and improved config checks (4920b99)
- enhance ClaudeCodeAdapter with tool-use observation and improve pre-launch checks (81eab6f)
- implement live handoff testing and enhance session management (4d7d68c)
- enhance CodexAdapter and DemoWindow with model reporting and diagnostics (2ad9d66)

### Fixed

- drop a pending Claude approval on a matching control_cancel_request (524496d)



## 1.2.5

- fix: stop selecting chat rows and name them Author: message (00bc9e2)
- ci: add dev branch to CI and changeset base (9af0abb)


## 1.2.4

- fix: make chat message text selectable for copy (d117519)


## 1.2.3

- feat: validate --history-dir and stop on a bad path (b1999c7)
- test: signal after child write to fix Release race in disconnect test (c48d972)


## 1.2.2

- feat: add --history-dir option to the demo app (234996f)
- docs: add AI Task Relay v0.1 implementation plan (caeb567)


## 1.2.1

- fix: update automatic versioning to always bump patch version (9622b86)


## 1.2.0

- feat: enhance task management in EncryptedTaskStore and DemoHistory (51f07f2)


## 1.1.0

- feat: automate version and changelog updates on master (9adecff)


## 1.0.0

### Major Changes

## Added
- Avalonia desktop demo for Windows 11 x64, with a shared conversation, project sidebar, active-agent indicator, message composer, Stop control, and collapsible Changes & Checks panel.
- Manual handoff between simulated Codex and Claude agents, with an exact-context preview and explicit Confirm or Cancel actions.
- Git worktree continuity, preserving staged, unstaged, and untracked changes across handoffs while keeping the original checkout and index intact.
- Windows Job Object containment, with suspended process launch, child and grandchild tracking, hard shutdown, and independent writer-exit verification.
- Handoff protection that blocks the receiving agent while a writer remains active or shutdown cannot be confirmed.
- Offline Codex App Server adapter, covering initialization, streaming, approval and denial, interruption, disconnects, and quota-error classification through a fake stdio server.
- Offline Claude Code adapter, covering streaming, approval and denial, interruption, disconnects, and the distinction between exhausted subscription usage and transient rate limits.
- Approval invalidation after disconnect, including protection against late replies and races between approval responses and transport closure.
- Encrypted local-history implementation, reusing AES-GCM checkpoints with Windows DPAPI CurrentUser key protection, encrypted recovery copies, and a confirmed Delete Relay history action.
- Per-task No-save mode, keeping Relay conversation history in memory.
- Recovery state handling that marks unfinished runs Interrupted and unfinished checks Unverified.
- Changesets release tooling, with automatic changelog generation and synchronization of package, lockfile, and .NET application versions.
- Project documentation covering setup, demo usage, architecture, privacy, testing, and release preparation.
## Performance and verification
- Added a 5,000-message stress mode with virtualized conversation rendering.
- Verified typing, scrolling, resizing, and Stop during simulated streaming on Windows.
- Measured 50.7 ms p95 typing latency and 71.2 ms p95 visible Stop acknowledgement, meeting the 100 ms p95 UI target.
- Measured 2.69 seconds p95 from Stop to process-tree exit, including the demo’s intentional 2.5-second writer-shutdown delay.
- Expanded the offline suite to 33 passing tests covering orchestration, Git preservation, process containment, provider protocol fixtures, recovery, and desktop interactions.

### Patch Changes

- Add Changesets release metadata and project setup documentation.
