# ai-task-relay

## 1.3.3

### Added

- support nested git repositories in worktrees and improve model menu UI (300ef23)
- add 1.5x speed toggle and fast-mode support for Claude and Codex models (c5d3c33)
- add update checks and upgrade actions for Codex and Claude CLIs in setup (b89265c)
- add collapsible chat forks and sections in sidebar (613f2fb)
- allow clicking entire section header row to toggle sidebar sections (bf8db1f)
- add manual check rerun, diff file export, and UI improvements in Changes panel (88f4882)
- group repeated check runs into single collapsible cards and add clear check functionality (01cb04b)

### Fixed

- allow any agent passing chat preflight to be marked OK in setup (ceb8870)
- improve Codex update command selection based on installation method (c85fdc8)
- correctly extract paths for new and deleted binary files in patch parser (0c944d5)

### Changed

- redesign chat picker and agent pill styles in DemoWindow (5a5634c)
- redesign model selection flyout and add UI tests (f91b87a)



## 1.3.2

### Added

- fetch usage limits on startup via get_usage request (4136c0a)

### Changed

- improve usage-aware switching reasons and update tests (85dc9ce)



## 1.3.1

### Fixed

- handle missing task parameters in relay service (ce82dbd)
- handle paid extra usage (overage) in rate limit detection (0fcace3)
- offer manual agent switch on transient failures without auto-switching (049c6b0)



## 1.3.0

### Added

- implement edit-verify command for enhanced diagnostic testing (2e30432)
- record the controlled edit-verify diagnostic (63acb52)
- add Demo model and effort selectors to the handoff preview (78e7b8d)
- add settings panel to DemoWindow with multiple sections (9ce1beb)
- implement follow-up turn functionality and update DemoWindow with model option changes (e90b2d3)
- enhance live chat functionality with session management and model refresh capabilities (d6ca2bb)
- enhance AgentProbe with Windows sandbox readiness check and update AgentStatus (a7459d5)
- add setup tab and enhance agent status messaging in DemoWindow (b377c97)
- enhance ChatSmoke with session resumption and improved prompt handling (241d2a3)
- enhance chat functionality with permission mode management and UI updates (93e84cb)
- enhance CodexAdapter with review change functionality and update chat approval logic (c05ec9d)
- enhance ChatSmoke and Handoff with permission mode and latest request handling (1caf222)
- enhance Git worktree management and chat functionality (485ade0)
- improve chat message handling and UI updates in DemoWindow (f93c7e8)
- improve message handling in ClaudeCodeAdapter and update UI styles in DemoWindow (8fec681)
- enhance usage reporting in ClaudeCodeAdapter and CodexAdapter (9083248)
- enhance Handoff and MarkdownText for improved message handling and table support (1b830be)
- enhance Handoff and DemoWindow with improved file change descriptions and UI updates (adab565)
- introduce HandoffShare for customizable sharing options in task handoffs (b9508cf)
- enhance DemoWindow layout and styling for improved user experience (465bf7d)
- add title bar drag functionality and improve sidebar visibility logic in DemoWindow (7a1b80b)
- implement window movement handling and resizing adjustments in DemoWindow (bd8cc6d)
- enhance DemoWindow with new composer styles and button functionality (3de13f0)
- update AgentStatus and SetupCheck for enhanced version handling and chat readiness (eeda11b)
- enhance DemoWindow with new ComposerMenu and improved chat selectors (2dc2bb8)
- enhance ComposerMenu and DemoWindow with new styles and functionality (e34f5b6)
- enhance CodexAdapter and DemoWindow with detailed file change descriptions and message handling (31b5c09)
- enhance ClaudeCodeAdapter and DemoWindow with tool step handling and UI improvements (5849acf)
- enhance DemoWindow and LiveChatSession with undo functionality and improved change tracking (c790b89)
- improve MarkdownText class with link styling and baseline alignment adjustments (4d24dad)
- enhance DemoWindow styles and TranscriptItem behavior for improved UI interaction (26f9a5e)
- refine Composer behavior in DemoWindow for improved message handling (0f417c0)
- enhance MarkdownText and DemoWindow with improved link handling and session management (9eac9e6)
- enhance ToolStep and MarkdownText for improved command handling and diff processing (b07d8d4)
- enhance undo/redo functionality in DemoWindow and LiveChatSession (290c485)
- add diff functionality and improve change tracking in LiveChatSession (753e2db)
- implement provider session management and enhance chat history handling (0928d60)
- enhance chat management in DemoWindow and ChatHistory (63d950e)
- enhance diff functionality and UI in DemoWindow (e7acaf5)
- implement worktree removal and project management features (19b3130)
- add auto-switch functionality for agent management in chat sessions (0f0e249)
- implement usage window management and reserve settings for agent switching (31f794d)
- enhance usage window management in ClaudeCodeAdapter and improve DemoWindow functionality (abdc0e9)
- enhance agent status and usage reporting in AgentProbe and LiveChatSession (5a8e07c)
- add usage view settings and UI enhancements in ChatSettings and DemoWindow (1d0a41e)
- add support for agent-specific usage reserves and enhance preview editing in DemoWindow (d1678cf)
- add timestamp and action buttons to chat messages in DemoWindow (ec5fa27)
- enhance message copying functionality and add text selection support (7bb23fc)
- refactor chat handling and enhance conversation continuity (95a0f5e)
- enhance chat navigation and UI in DemoWindow (2f742ea)
- improve button styling and layout in DemoWindow (e03d58f)
- update action buttons in DemoWindow with new icons and improved layout (f7e196a)
- enhance chat control behavior in DemoWindow (6dad32d)
- enhance DemoWindow with terminal toggle and improved message handling (a983772)
- implement terminal functionality in DemoWindow (8253118)
- enhance terminal functionality and settings in DemoWindow (d22a650)
- update TerminalShell to include environment variables and enhance Git Bash prompt (f6260a9)
- add collaborative check running, automated fix rounds, and code reviews (7357168)
- include model names in task messages and transcript headers (08fe025)
- integrate auto-routing option into model selector and update UI (e97c1a1)
- move Request review and Edit checks into one composer menu (95288bf)
- persist agent executable choices and handle interrupted sessions (773157b)
- add no-save chat mode and support self-contained fixture execution (c074b36)
- color agent names in reply headings with the palette (5f62322)
- add context menu option to delete all chats for a project (93a18a6)

### Fixed

- update permission mode response for 'Ask' option in Codex (0980ee0)
- improve drain handling in ClaudeCodeAdapter and CodexAdapter (312832a)
- improve view selection handling and update chat visibility logic (01817ea)
- update DiffBranch text and tooltip in DemoWindow (c379d4f)
- refine usage estimation logic and update DemoWindow text (e566837)
- address release walkthrough rerun findings (603bae7)
- show uncommitted changes in the panel before a chat's first turn (b679801)
- refine dark theme palette, add agent-specific colors, and expand core tests (ec7576a)
- offer Retry with Strong when the fixer is unavailable; keep fix round across usage-limit handoff (31ea557)
- Live Delete history also removes routing stats; correct walkthrough step (7eab3c8)
- refresh sidebar title after Delete history (ac86aaa)

### Changed

- update DemoWindow layout and add usage card visibility logic (f8ca0ab)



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
