---
id: JF-1019
title: >-
  Battery repair: all e2e stream-URL fixtures pin the pre-JF-950 /Audio/ shape
  (45 pins, 24 files), test_e2e.py lacks the pipe-form intent split, and the
  catalog canary probes ASR-hostile edge values
status: Done
assignee: []
created_date: '2026-12-24 16:02'
updated_date: '2026-12-24 17:04'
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

Worker report received (branch jf1019-battery-repair, commit e5aa1c45, 22 files +175/-59; worker gates ran in its transcript: a 4-angle /simplify agent pass and code-review high with 3 findings all applied, incl. a FOURTH stale '/Audio/' instance the review found in test code, not fixture YAML: _assert_play_or_gate_tell's play detection, same class as the census missed by grepping only YAML). CENSUS CORRECTION (recorded per the worker's request): 45 stale pins across 19 files, not the 24 the task description over-counted (the orchestrator counted the zero-count files in the original grep output). All 45 verified AudioPlayer.Play rows; zero video-shaped pins existed, so the video-untouched rule was vacuously satisfied. FIX 2 landed at ALL THREE resolved-intent comparison sites in test_e2e.py (full-chain ~460, reliability ~1089, smoke ~1589, mirroring test_nlu.py inline as pinned) plus _check_side_effects now splits the pipe (pipe rows had been silently skipping the now-playing check). FIX 3: the canary now probes a probeable snapshot value (letters+spaces, <=40 chars, >=4 letters, snapshot-order first, documented fallback to the old first-value pick per the pinned scope), live-verified against the household snapshot: 5 of 6 it-IT types flip to probeable picks, exactly the broken set; +3 unit tests (harness 594 passed, canary 52). LIVE ACCEPTANCE (full outputs /tmp/jf1019_run1-4b.log): the diagnostic's 11 in-scope red rows are 0 failed after the repair (Run 1: 7 it-IT URL rows 7 passed; Run 2: 3 pipe rows 3 passed; Run 3: collateral 8 passed 0 failed, 5 skipped). The de-DE play-or-gate row could NOT be live-verified this session: the de-DE JF-919 simulate-outage gate was ambient on two fresh-process attempts; corroborated by the same-handler PlayRandomIntent en smoke rows passing live against the proxy pin. A later session should spot-rerun -k musik when de-DE is out of the outage state. DEFERRED NOTES (both deliberately out of the pinned scope, maintainer-gated if ever taken): (a) repo-wide consolidation of the A|B pipe-split convention (7+ inline copies incl. test_nlu.py) into one helper; (b) the canary's no-probeable-value fallback probes the known-hostile first value, which voids that session's comparability via the Gate-2 failed-values rule (today: rare and pinned). OBSERVATION (no change): PlayLibrarySongIntent is absent from _check_side_effects' playback_intents set, so a pipe row delivered as the twin still skips the now-playing check (a set-coverage decision, not a pipe fix). MERGE ROUND: an independent review pass is running before the merge.

Merge round (2026-12-24): the independent review returned MERGE-READY with zero correctness defects and all five spec claims verified against the real code (uniq-count census on both sides: 45 to 45; the four split-site census complete incl. the sibling/script consumers all pipe-aware; the canary bounds and fallback defended; the pin verified against the live builder shape on main; the reviewer re-ran the harness 594 passed, the three new canary tests by name, and the e2e dry-run). FINDING 1 (docs, outside the diff) landed the same turn as commit 716a0886: the CLAUDE.md Stream-endpoints gotcha and the new-intent skill's Stream-URLs line now name the JF-950 proxy default instead of presenting the native /Audio shape as live. Findings 2-4 are bounded residuals recorded here: the strict pins double as the StreamProxyEnabled rollback tripwire by design (an operator toggling the flag off sees 45 reds that are not regressions; noted for incident triage), a mixed playback/non-playback pipe row would log a spurious now-playing warning (never an assert), and the fast-mode hardcoded PlayArtistSongsIntent literal stays pipe-free by construction. The merge landed as 552525c1 and the push went green.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
gate-exempt: unit scope is test-suite infrastructure only, no C# project changed (Python/YAML test infra; dotnet build/test N/A by this exemption), and the gates ran twice over this unit anyway. Worker gates in its transcript: a 4-angle /simplify agent pass (two scoped skips recorded with reasons) and code-review high with 3 findings all applied, incl. a 4th stale-URL instance in test code that the YAML-only census missed. Orchestrator gates in this session's transcript: the independent merge-round review dispatch returned MERGE-READY with all five spec claims verified against the real code, and it re-ran the tests/scripts harness (594 passed), the three new canary tests by name, and the e2e dry-run. IMPLEMENTED and MERGED to main (commit e5aa1c45 on branch jf1019-battery-repair, merge 552525c1, push green): the 45 stale pre-JF-950 /Audio/ stream-URL pins across 19 fixture files now pin the strict live proxy shape (a silent fallback must stay red; they double by design as the StreamProxyEnabled rollback tripwire), the pipe-form A|B intent split at all three resolved-intent comparison sites plus _check_side_effects, and the catalog canary now probes a probeable snapshot value (5 of 6 it-IT types flip away from the ASR-hostile edge picks, live-verified against the household snapshot). LIVE ACCEPTANCE: the diagnostic's 11 in-scope red rows are 0 failed after repair (full outputs captured; the de-DE play-or-gate row was blocked by the ambient JF-919 simulate outage with same-handler corroboration, spot rerun noted for a later session). The census correction is on record: 45 pins across 19 files, not 24. Doc finding landed same-turn (716a0886): CLAUDE.md and the new-intent skill no longer present the native /Audio shape as the live audio URL. Deferred notes carried on the task: the pipe-split repo-wide consolidation and the canary fallback semantics (both maintainer-gated), the mixed-pipe spurious-warning residual, and the fast-mode hardcoded literal.
<!-- SECTION:FINAL_SUMMARY:END -->
