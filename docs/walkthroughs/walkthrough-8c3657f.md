# Windows x64 release walkthrough — 8c3657f

13 December 2026 · Published build 1.2.6 · Zero live provider turns

The Release test suite passed all 518 tests, with zero failures and zero skips. The merge has the same file contents as the previously verified heading fix at `13c0836`. Sections 0–3 still await a fresh end-to-end live sign-off on this merge.

## §6 Model routing — open

| Real-provider check | Status |
|---|---|
| Compare the model a provider reports under Auto with the routed model | Open |
| Run Retry with Strong through completion using real providers | Open |

## §7 Performance — passed

Both p95 measurements were below the 100 ms target on the published build. Each of 60 fresh simulated `--stress` sessions loaded 5,000 messages and contributed one sample for each action.

| Measurement | p95 | Target |
|---|---:|---:|
| Typing feedback | 40.296 ms | < 100 ms |
| Stop acknowledgement | 57.147 ms | < 100 ms |

Timing started when input was posted to the foreground Relay window. Typing ended when the new glyph appeared in the composer. Stop ended when **Enter to send** reappeared. The p95 is the 57th sorted sample for each action. [Raw timings for all 60 paired trials](latency-8c3657f.csv)
