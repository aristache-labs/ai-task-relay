# AI Task Relay 1.3.2

This update shows plan usage sooner and makes reserve-based switching easier to understand.

## Changes

- **Claude usage at startup.** Relay reads Claude Code's 5-hour and weekly usage before the first turn through `get_usage`. The published release should show both bars when a live chat opens. Codex already reads its usage at startup.
- **Clearer reserve reasons.** When Relay switches before sending, the transcript states the remaining usage and the reserve or estimated turn cost that triggered the switch.

## Known limitations

- Older Claude Code versions without `get_usage` may leave Claude's usage unknown until its first turn.
- No installer, code signing or update channel. Download the Windows x64 zip, extract it, and run the executable with `--live-chat <project folder>` for live agents.
