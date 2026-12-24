---
id: JF-1019
title: >-
  Battery repair: all e2e stream-URL fixtures pin the pre-JF-950 /Audio/ shape
  (45 pins, 24 files), test_e2e.py lacks the pipe-form intent split, and the
  catalog canary probes ASR-hostile edge values
status: In Progress
assignee: []
created_date: '2026-12-24 16:02'
updated_date: '2026-12-24 16:03'
labels:
  - test
  - nlu
dependencies: []
priority: high
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
From the 2026-12-24 diagnostic triage of the JF-1017 post-deploy battery (the 346/13 run: 13 = 2 NLU + 10 e2e + 1 smoke, all named). Three mechanical repairs, all test-suite infrastructure; no model or plugin code changes. FIX 1, the stale stream-URL pins: every expected_stream_url_contains: "/Audio/" pin is the pre-JF-950 URL shape, while every AudioPlayer.Play directive since JF-950 item 2 (deployed and live-verified 2026-11-28, StreamProxyEnabled live config true) serves /alexaskill/api/stream/audio/{id}?token=...&u=... The census: 6 pins in tests/integration/fixtures/e2e_it-IT.yaml, 1 in e2e_en-US.yaml, and one each in the e2e_smoke_* family (45 pins across 24 files total). Replace each AUDIO row's pin with the live proxy shape (/alexaskill/api/stream/audio, pinned STRICTLY, never accept-both: a regression that silently falls back to /Audio/ must stay red). Leave any video-shaped rows untouched (VideoApp rows are not in this pin class). FIX 2, the pipe-form contract gap: commit 8868e309 (Nov 24) pinned expected_intent to the documented "PlaySongIntent|PlayLibrarySongIntent" pipe form (trainer-marginal carrier, both intents deliver the song since JF-901/JF-902), but tests/integration/test_e2e.py (~line 452) asserts raw string equality while tests/integration/test_nlu.py (~line 88) already splits on "|" into accepted_intents. Add the same split to test_e2e.py's intent assertion, mirroring test_nlu.py's shape and comment. FIX 3, the catalog canary probe values: the JF-971 endcap canary picks alphabetically-first edge values that are ASR-hostile and prove little for 5 of 6 catalog types (observed picks: "!!!", "...Best II", "Ada: My Mother the Architect", "10 risporte..."); make it choose a probeable value per type (letters and spaces only, length-bounded). ACCEPTANCE: a targeted live e2e rerun of the rows the diagnostic re-ran (the 11 it-IT rows minus the two maintainer-gated ones below, plus the collateral en-US and smoke rows in these classes) goes green; full output captured, quoted in the report. EXPLICITLY OUT OF SCOPE, awaiting maintainer calls tracked in their own tasks: the 'metti pulp fiction' NLU row (JF-864 re-pin precedent) and the 'pausa' e2e row (live PauseKeepsSession=false). DoD items 6/7/8 N/A (no interaction model changes); the standard checklist items 1/2 run as the e2e suite itself; /simplify and code-review apply to the test-code diff.
<!-- SECTION:DESCRIPTION:END -->

## Definition of Done
<!-- DOD:BEGIN -->
- [ ] #1 dotnet build passes with 0 errors
- [ ] #2 dotnet test passes
- [ ] #3 No new compiler warnings introduced
- [ ] #4 Session attributes use proper DTOs not raw ValueTuples for serialization
- [ ] #5 HttpClient instances are not shared across calls that modify BaseAddress
- [ ] #6 NLU test fixtures updated if interaction model changed
- [ ] #7 E2E test added for new intent or handler logic
- [ ] #8 Locale response strings added to all 17 locales
- [ ] #9 /simplify passed (no blocking cleanups remaining)
- [ ] #10 /code-review high passed (no blocking findings remaining or findings applied/tracked)
<!-- DOD:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Dispatched 2026-12-24 (resume-session orchestrator) to a repair worker (worktree, branch jf1019-battery-repair). Scope locked to the three test-infrastructure fixes; the pulp-fiction and pausa rows (JF-1021) and the di rallentare regression (JF-1020) are explicitly out of scope, gated on the maintainer. Acceptance: the diagnostic's rerun row set goes green live with full output captured.
<!-- SECTION:NOTES:END -->
