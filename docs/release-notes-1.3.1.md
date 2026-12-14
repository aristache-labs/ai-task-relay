# AI Task Relay 1.3.1

A fix release on top of [1.3.0](release-notes-1.3.0.md). Download, unzip and run it the same way.

## Fixes

- **Claude on paid extra usage counts as a limit reached.** When Claude's plan runs out and it continues on paid extra usage (overage), the usage card shows the limit as full. With automatic switching on, the next message goes to Codex. If extra usage is also refused, it is treated as a confirmed usage limit, with the 10-second countdown.
- **Rate limits and overload offer the other agent.** A turn that ends on a rate limit, overload or dropped connection now shows **Continue with <other agent>** next to Retry. It opens the reviewed handoff and never switches on its own.
- Missing task parameters in the relay service are handled.

## Known limitations

Unchanged from 1.3.0, except that rate limits and overload now offer a switch (still never automatic).

- An agent's usage is known only after its first turn in a chat. Codex also reads it at startup.
- No installer, code signing or update channel.
- The overage handling follows Claude Code's documented usage fields. It has not yet been seen with a real overage event.
