# Next run request — 8c3657f (real agent turns)

For the session that already drove `walkthrough-8c3657f.md` and has working Avalonia composer input.

Build is open: `C:\Personal\relay-walkthrough\app\AiTaskRelay.Desktop.exe --live-chat C:/Personal/relay-walkthrough/project` (window **AI Task Relay — Live**). Do **not** relaunch unless it died.

Last run used **zero** live provider turns. This run needs a few real ones.

## Do these, then update the report

1. **§6 Auto routing** — Model = Auto. Confirm Settings → Agents Claude tiers: Light `claude-haiku-5-5/low`, Normal `claude-sonnet-5-5/low`, Strong `claude-opus-5-5/medium`. Send a short question; record status `Auto: question → …` and the **reported model** header; they must match Light. Send a tiny change; record `Auto: change → …` vs Normal.
2. **§6 Strong retry** — Collaborate on, check that always fails (`where.exe /q no-such-program`). Send a change on Auto, let 2 fix rounds fail, click **Retry with Strong**, wait until that turn finishes. Record outcome.
3. **§0–3 sign-off** — Quick live re-run on this merge (start → switch → continue, Stop, history/No-save/recovery). Tiny prompts; spend the turns.

Also check: `%LOCALAPPDATA%\AiTaskRelay\routing-stats.jsonl` gets one line per finished turn (no message text). It was **missing** before this run.

## Write-back

Update `docs/walkthroughs/walkthrough-8c3657f.md` (and the copy under `C:\Personal\relay-walkthrough\` if you keep both in sync). Mark §6 open/pass/fail with evidence. Fill the §0–3 sign-off table.

Paste the finished report into the other Cursor chat that asked for this run.
