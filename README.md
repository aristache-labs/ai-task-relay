<div align="center">

<img src="docs/logo.png" width="76" alt="AI Task Relay">

# AI Task Relay · One task, one conversation

<em>Continue a coding task between agents, with a reviewed handoff and the same working files.</em>

<br />

<a href="https://github.com/aristache-labs/ai-task-relay/releases/latest">Download for Windows 11</a>

<br /><br />

<img src="docs/relay-window.png" width="100%" alt="AI Task Relay window: a project sidebar, the shared conversation with a Codex to Claude handoff, the composer with Stop and Switch agent, and the Changes &amp; Checks panel">

<sub>Preview from Demo mode with simulated agents.</sub>

<br />

![CI](https://shields.io/github/actions/workflow/status/aristache-labs/ai-task-relay/ci.yml?branch=master&style=flat-square&label=CI&labelColor=0f6e68)
![Release](https://shields.io/github/v/release/aristache-labs/ai-task-relay?style=flat-square&label=Release&labelColor=0f6e68&color=76f5e1)
![Stars](https://shields.io/github/stars/aristache-labs/ai-task-relay?style=flat-square&labelColor=0f6e68&color=76f5e1)
![Contributors](https://shields.io/github/contributors/aristache-labs/ai-task-relay?style=flat-square&labelColor=0f6e68&color=76f5e1)
![Last commit](https://shields.io/github/last-commit/aristache-labs/ai-task-relay?style=flat-square&labelColor=0f6e68&color=76f5e1)
![Issues](https://shields.io/github/issues/aristache-labs/ai-task-relay?style=flat-square&labelColor=0f6e68&color=76f5e1)
![Watchers](https://shields.io/github/watchers/aristache-labs/ai-task-relay?style=flat-square&labelColor=0f6e68&color=76f5e1)

<strong>C# &middot; .NET 10 &middot; Avalonia &middot; Windows 11 x64</strong><br>
<sub>Live chat runs Codex and Claude Code on your own project, each task in its own Git worktree. A Demo mode with fake agents needs no sign-in. Offline tests exercise task handoffs, Windows process containment, provider protocol fixtures, encrypted checkpoints, and desktop interactions.</sub>

<br />

[Stack](#stack) &middot; [The app](#the-app) &middot; [Local setup](#local-setup) &middot; [Install](#install) &middot; [Privacy](#privacy) &middot; [FAQ](#faq)

<br />
</div>

---

## Overview

AI Task Relay is a standalone desktop prototype for continuing coding tasks between Codex and Claude Code. Each task keeps one visible conversation and one Git worktree, including staged, unstaged, and untracked changes.

Switching agents presents a compact handoff for review and confirmation. Each provider has its own session. The receiving agent gets task context and access to the existing files.

Run it with `--live-chat <project folder>` to work with the real agents. The release walkthrough ([docs/release-walkthrough.md](docs/release-walkthrough.md)) passed on the published Windows build. Run it without arguments for **Demo mode**, which uses fake agents and needs no sign-in.

## Table of Contents

- [Overview](#overview)
- [Stack](#stack)
- [The app](#the-app)
  - [Shared conversation](#shared-conversation)
  - [Manual handoff](#manual-handoff)
  - [Changes and checks](#changes-and-checks)
  - [History and recovery](#history-and-recovery)
- [Architecture overview](#architecture-overview)
- [Prerequisites](#prerequisites)
- [Local setup](#local-setup)
- [Commands](#commands)
- [Install](#install)
- [Supported provider modes and limitations](#supported-provider-modes-and-limitations)
- [Quick start](#quick-start)
- [Uninstall](#uninstall)
- [Privacy](#privacy)
- [FAQ](#faq)
- [Contributing](#contributing)
- [Contributors](#contributors)
- [License](#license)
- [Support the project](#support-the-project)
- [Connect](#connect)

---

## Stack

| Layer | Technology |
| --- | --- |
| Runtime | .NET 10 |
| Language | C# with nullable reference types |
| Desktop UI | Avalonia 11.3.23 with Fluent theme |
| Working files | Git linked worktrees and per-worktree indexes |
| Writer containment | Windows Job Objects and suspended native process launch |
| History | AES-GCM checkpoints with Windows DPAPI CurrentUser key protection |
| Provider protocols | Codex App Server and Claude Code stdio adapters, tested offline |
| Tests | xUnit and Avalonia headless UI tests |
| Release metadata | Changesets, Node.js, and npm |
| First target | Windows 11 x64 |

---

## The app

### Shared conversation

Each chat shows one conversation, the active agent and its model, a composer, and Stop. Typing and scrolling stay available while the agent streams. The sidebar lists the project's chats. Model and effort are chosen per turn, or **Auto** picks Light, Normal or Strong.

### Manual handoff

- Stop the current run, then select **Switch agent**.
- Review the bounded context and choose **Confirm handoff** or **Cancel**.
- The receiver continues in the same worktree, preserving staged, unstaged, and untracked changes.
- Windows must independently confirm writer exit before the receiver starts. A terminal provider event leaves handoff blocked while a writer remains active.
- A disconnect removes the pending approval. Late replies cannot authorize the disconnected run.

### Changes and checks

The collapsible **Changes & Checks** panel shows changed paths and check status. An interrupted check stays **Unverified** through handoff and recovery.

With **⚑ Collaborate** on, your check command runs after each turn. A failure starts a fix round with the other agent. If the fixer can't make a change, the app offers **Retry with Strong**. **Request review** asks the other agent for a read-only review. Pressing Stop during a check records it as *stopped, not verified*.

### History and recovery

Saved tasks use encrypted local checkpoints. **New no-save task** selects an in-memory conversation. **Delete history…** asks for confirmation before removing saved conversation and recovery copies.

A chat interrupted by a crash or kill is recovered on the next launch. **Delete history…** also removes routing stats.

---

## Architecture overview

| Project | Responsibility |
| --- | --- |
| Core | Task lifecycle, handoff context, Git snapshots, encrypted checkpoint storage |
| Platform.Windows | Job Objects, native process stdio, DPAPI key protection |
| Codex | App Server protocol adapter |
| ClaudeCode | Claude Code protocol adapter |
| Console | Deterministic fake adapters and disposable Git fixtures |
| Desktop | Avalonia demo |
| Core.Tests | Offline core, process, protocol, and headless UI tests |

The coordinator owns task state and writer ownership. Git and process work run away from the UI thread, and the conversation uses virtualized rows.

The core and Avalonia UI are structured for portability. Windows process containment and DPAPI currently provide the platform implementation. macOS and Linux packaging remain future work.

---

## Prerequisites

- Windows 11 x64.
- .NET SDK 10.0.405, as pinned in global.json.
- Git available on PATH.
- Node.js and npm for Changesets release tooling. Changesets 3 supports Node.js ^22.11, ^24, or >=26 and npm >=10.9.

The fake-agent desktop and offline tests run without provider sign-in.

---

## Local setup

### 1. Clone and restore

~~~powershell
git clone https://github.com/aristache-labs/ai-task-relay.git
cd ai-task-relay
dotnet restore .\AiTaskRelay.slnx
~~~

For release tooling, also run npm ci.

### 2. Build

~~~powershell
dotnet build .\AiTaskRelay.slnx -c Release
~~~

### 3. Run

~~~powershell
dotnet run --project .\src\AiTaskRelay.Desktop\AiTaskRelay.Desktop.csproj -c Release --no-build
~~~

Without arguments the window is labeled **Demo mode** and creates a disposable Git fixture. For Live chat, add `-- --live-chat <project folder>`.

### 4. No-save or stress mode

~~~powershell
dotnet run --project .\src\AiTaskRelay.Desktop\AiTaskRelay.Desktop.csproj -c Release --no-build -- --no-save
dotnet run --project .\src\AiTaskRelay.Desktop\AiTaskRelay.Desktop.csproj -c Release --no-build -- --stress
~~~

Stress mode seeds 5,000 messages in a No-save task.

---

## Commands

Pushing commits to master automatically bumps the version and prepends changelog
entries from commit subjects. Ordinary commits select a patch bump, feat: or
feat(scope): selects minor, and a conventional breaking-change marker selects
major. Each run includes all unversioned non-merge commits and uses the highest
bump. The bot commits synchronized npm and .NET versions directly to master.
GitHub must permit the Actions token to write to master, including any branch rules.
Publishing downloadable releases remains manual.

The automatic workflow uses .changeset/last-versioned-commit as its baseline.
Manual changesets are optional and are separate from this automatic workflow.

| Command | Description |
| --- | --- |
| dotnet build .\AiTaskRelay.slnx | Build all projects |
| dotnet test .\AiTaskRelay.slnx | Run the full offline suite |
| dotnet test .\AiTaskRelay.slnx --filter FullyQualifiedName~DesktopDemoTests | Run focused headless desktop tests |
| dotnet run --project .\src\AiTaskRelay.Desktop\AiTaskRelay.Desktop.csproj | Run the desktop demo |
| npm run publish:win-x64 | Publish a self-contained Windows x64 build to artifacts\publish\win-x64 |
| dotnet run --project .\src\AiTaskRelay.Console\AiTaskRelay.Console.csproj -- codex-to-claude | Exercise the fake Codex-to-Claude handoff |
| dotnet run --project .\src\AiTaskRelay.Console\AiTaskRelay.Console.csproj -- claude-to-codex | Exercise the reverse fake handoff |
| npm ci | Restore release tooling from the lockfile |
| npm run changeset | Describe a release-worthy change |
| npm run changeset:status | Review pending version bumps |
| npm run changeset:version | Consume changesets and synchronize release versions |
| npm run version:sync | Synchronize .NET properties and the lockfile with package.json |

Changesets updates package.json and generates CHANGELOG.md. The version command then synchronizes package-lock.json and Directory.Build.props. All .NET projects inherit the package version. Assembly and file versions use major.minor.patch.0, and InformationalVersion retains the complete package version.

Review the generated diff before releasing. If synchronization fails after Changesets updates files, correct the error and rerun npm run version:sync. The Changesets base branch is dev, where day-to-day work happens. The release-metadata package is private.

See the [Changesets getting-started guide](https://changesets.dev/guide/getting-started).

---

## Install

Download `AiTaskRelay-<version>-win-x64.zip` from the [latest release](https://github.com/aristache-labs/ai-task-relay/releases/latest) and unzip it anywhere. Or build and run from source using [Local setup](#local-setup), or publish a self-contained Windows x64 build (no .NET runtime needed on the target machine):

```powershell
dotnet publish .\src\AiTaskRelay.Desktop\AiTaskRelay.Desktop.csproj -p:PublishProfile=win-x64
```

`npm run publish:win-x64` runs the same command. The output lands in `artifacts\publish\win-x64\`; copy that folder anywhere. Run `AiTaskRelay.Desktop.exe` on its own for Demo mode (simulated agents), or give it a project folder for Live chat with the real agents:

```powershell
.\AiTaskRelay.Desktop.exe --live-chat C:\code\my-project
```

There is no installer, MSIX or auto-update: the publish folder is the package. Before a release, run the manual checks in [docs/release-walkthrough.md](docs/release-walkthrough.md).

---

## Supported provider modes and limitations

- **Codex** runs through its App Server with ChatGPT sign-in.
- **Claude Code** runs with a claude.ai subscription.
- **Automatic switching is opt-in.** When enabled, the relay switches agents:
  - after a confirmed usage limit, following a 10-second countdown you can cancel; or
  - before sending a message, when the 5-hour or weekly window is at or below its reserve, or has less left than 1.5x a typical recent turn (that estimate is capped at 10%).
- **Both agents read their usage at startup**, so the reserve check works before the first turn. Claude does this through Claude Code's `get_usage` request; an older Claude Code without it leaves Claude's usage unknown until its first turn.
- **Rate limits and overload never switch on their own.** The turn ends as a temporary failure with **Retry** and **Continue with <other agent>**, which opens the reviewed handoff.
- **No packaging beyond the publish folder** — no installer, signing or update channel.

---

## Quick start

1. Launch the desktop demo and wait for the fixture worktree to be ready.
2. Type a correction in the shared conversation while the fake agent streams.
3. Press **Stop**. The app shows why handoff is blocked while Windows still sees a writer.
4. Once shutdown is confirmed, select **Switch agent** and review the context.
5. Confirm the handoff to continue with the other fake agent, or cancel to keep the current task.
6. Open **Changes & Checks** to inspect file status and interrupted checks.

---

## Uninstall

Close the app, then delete the publish folder. Relay keeps its data in two places under `%LOCALAPPDATA%`:

- `AiTaskRelay\` holds Live chat: `chats\` (saved chats), `worktrees\` (each chat's linked worktree), `folder-history\` (history for plain, non-Git folders), `codex-profile\`, `settings.json`, `last-agent.txt` and `routing-stats.jsonl`.
- `AI Task Relay Demo\History\` holds Demo mode history.

**Delete history…** removes saved chats and routing stats from inside the app.

Before deleting `AiTaskRelay\worktrees\`, commit or copy any agent edits you want to keep: uncommitted changes live only there. Afterwards, run `git worktree prune` in each project so Git forgets the removed worktrees.

---

## Privacy

- Saved conversation checkpoints are encrypted with AES-GCM. Windows DPAPI protects the key for the current user.
- No-save tasks keep Relay conversation history in memory.
- Handoffs use a bounded, reviewed payload and require confirmation.
- Live chat sends your prompts and project files to Codex or Claude Code under your own account. Demo mode and the offline tests use local fake agents.
- Deleting Relay history concerns Relay's local records. Provider-side retention is controlled by each provider.

---

## FAQ

**Does it use my Codex or Claude account?**

Demo mode doesn't: it uses fake agents. Live chat (`--live-chat <project folder>`) uses your own Codex (ChatGPT sign-in) and Claude Code (claude.ai subscription) accounts and counts against their usage.

**Why is Switch agent disabled after Stop?**

Windows still reports a writer, or shutdown has not been confirmed. Relay holds the worktree until ownership is reconciled.

**Why does an interrupted check show Unverified?**

An interrupted run has no completed successful check result. The receiving agent must rerun the check to establish its outcome.

**Can I try a long conversation?**

Launch with --stress to seed 5,000 messages in a No-save task.

**Can I install it on macOS or Linux?**

The current demo targets Windows 11 x64. Platform containment, key protection, packaging, and release validation for other systems remain future work.

---

## Contributing

GitHub Actions runs the Release build and offline suite on Windows for pull
requests and pushes to master or dev. It checks that npm and .NET versions agree.
Automatic version commits use the built-in GitHub token with contents write access.
Branch protection must permit that bot to push version metadata to master.

Work happens on dev, and dev is merged into master manually when a release is
ready. The automatic version workflow runs only on master, so version and
changelog files change in one place and merging dev never conflicts with them.
Merge master back into dev after a release to pick up the bumped version.
GitHub Release creation and distribution stay manual.

Report problems and suggest improvements through [Issues][issues], or submit a pull request.

Run the offline suite before submitting code changes. Keep fake-provider tests deterministic and preserve the distinction between provider completion and writer exit. Write descriptive commit subjects, since they become changelog entries automatically.

## Contributors

Project contributions are listed in the [contributor history][contributors].

## License

A repository license has yet to be added. Dependencies retain their respective licenses.

## Support the project

A star on [the repository][repo] helps others find AI Task Relay. Bug reports and reproducible offline test cases help improve the app.

## Connect

<div align="center">

**Adrian Cristache** · [aristache.dev](https://www.aristache.dev)

<a href="https://github.com/aristache-labs"><img src="https://img.shields.io/badge/GitHub-181717?style=for-the-badge&logo=github&logoColor=white" alt="GitHub" /></a>
<a href="https://www.aristache.dev"><img src="https://img.shields.io/badge/Site-0f6e68?style=for-the-badge&logo=googlechrome&logoColor=white" alt="aristache.dev" /></a>

</div>

[repo]: https://github.com/aristache-labs/ai-task-relay
[issues]: https://github.com/aristache-labs/ai-task-relay/issues
[contributors]: https://github.com/aristache-labs/ai-task-relay/graphs/contributors
