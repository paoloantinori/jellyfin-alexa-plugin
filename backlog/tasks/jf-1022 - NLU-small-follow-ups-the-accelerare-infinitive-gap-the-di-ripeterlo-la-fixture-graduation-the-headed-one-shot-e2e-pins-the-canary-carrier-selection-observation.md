---
id: JF-1022
title: >-
  NLU small follow-ups: the accelerare infinitive gap, the di-ripeterlo/la
  fixture graduation, the headed one-shot e2e pins, the canary carrier-selection
  observation
status: Done
assignee: []
created_date: '2026-12-24 21:05'
updated_date: '2026-12-25 11:52'
labels:
  - nlu
  - tech-debt
dependencies: []
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Four small NLU guard gaps surfaced by the 2026-12-24 evening workers, recorded per the same-turn rule; each is a one-file-to-few-lines follow-up, none blocking. (1) THE ACCELERARE INFINITIVE GAP (from the JF-1020 worker's lab arms, pre-existing since round 8 and now more visible): with the new explicit 'di {speed}' row, 'di accelerare' SELECTS SetPlaybackSpeedIntent but resolves nowhere (accelerare is not a synonym on the più-veloce value; the handler answers the graceful DidNotCatchSpeed elicit). Fix shape: one template synonym line on the più-veloce value + regen, when wanted. (2) THE DI RIPETERLO/LA FIXTURE GRADUATION (from the JF-1020 review): the 2-token di-compositions 'di ripeterlo'/'di ripeterla' (RepeatSingleOnIntent) have no permanent fixture pin; their workingset pin was task-scoped while the 2-token arbitration hazard the new row entered is permanent. Fix shape: graduate them to tests/integration/fixtures/it-IT.yaml. (3) THE HEADED ONE-SHOT E2E PINS (from both the JF-1009 review residual and the JF-1020 review): converting the headed fixture rows to tails left two headed one-shots with zero automated coverage: 'chiedi a mia collezione di suonare musica dei pink floyd' (probe-verified routing today, run 20261224-191050) and 'chiedi a mia collezione di rallentare' (2/2 Fallback live, device-probe candidate). Gate 3 keeps headed forms out of profile-nlu fixtures by design; the instrument that CAN verify them is simulate-skill (e2e) per the nlu-debug-protocol. Fix shape: e2e_it-IT simulate-skill rows for both. (4) THE CANARY FIXED-CARRIER OBSERVATION (from the JF-1000 worker's Gate-2): five of six canary-picker probes failed because their FIXED carriers ('Riproduci l'album X', 'riproduci il libro di X' etc.) did not select their expected intents on the live skill, so the armed endcaps systematically under-report catalog liveness (the probe measures carrier selection, not catalog death). Fix shape: the picker should also verify its carrier row routes on the live model before arming, or use a carrier-verified set.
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
Fifth item recorded 2026-12-24 (from the JF-1000 worker's live observations, not investigated, worth a look if radio misroutes ever surface): 'suona jazz' routes PlayRadioIntent with an EMPTY station slot 4/4 live, a surprising winner: the radio family has NO bare 'suona {station}' row, so this is trainer generalization claiming a genre-shaped bare ask. If it ever surfaces as a user-facing radio misroute, the same anchored-carrier discipline applies.

Sixth item recorded 2026-12-25 (from the JF-1018 device round's natural finish): the position-composition guard fired a FALSE POSITIVE at PlaybackFinished (the composed 1669.4s exceeded the item's METADATA runtime 1620s because the real media is ~1672s: stale IlPost runtime metadata), so the guard mislabeled a legitimate composition a stale launch scope and persisted the conservative rate-adjusted 810.775s without the launch base: the finished episode is marked at 13:31 instead of played. Benign for the daily flow (the next day moves to the new episode); the residual is a re-resume of that item starting ~14 minutes back. Fix shape: trust the composition when the token IS the current launch scope (the serve ends at the real EOF, so a legitimate composition can exceed only stale metadata, never stale state); the guard keeps its stale-scope protection for foreign tokens.

Dispatched 2026-12-25 (post-device-round continuation): items 1, 2, 3, 4, and 6 to a worker (worktree, branch jf1022-small-followups): the accelerare synonym + regen + its red-until-deploy pin, the di-ripeterlo/la fixture graduation, the headed one-shot e2e pins (marked instrument-owed: the it-IT simulate outage persists, the JF-919 class; the device evidence stands for rallentare), the canary carrier-verification fix, and the position-composition guard fix (trust the composition when the finishing token IS the current launch scope; keep the conservative branch for foreign tokens; +3 unit tests). Item 5 (the 'suona jazz' radio observation) deliberately stays an observation.

WAVE-2 DEPLOYED AND LIVE-VERIFIED (2026-12-25 midday): the batched deploy carried the guard fix and the accelerare synonym (config survived, PauseKeepsSession held through the hot-swap), the it-IT rebuild SUCCEEDED on the retry (the first attempt raced the scheduled CatalogSyncTask's concurrent SMAPI builds and returned NEVER_BUILT: the transient class, resolved by one retry after observing the sync in flight), and the legacy removal's live proof landed (the unique-shape m3u8 route answers 404; the segment-URL 401 hits the KEPT shared segment route of the episode/audiobook families, consistent with the removal). THE PIN IS GREEN: the targeted live run (20261225-123357-jf1022-accelerare-postrebuild, 306 rows, 0 expectation failures, build_etag captured) reads 'di accelerare' -> SetPlaybackSpeedIntent twice (workingset + corpus) with 'di rallentare' stable, and the full wave-2 battery (20261225-122705, 316 rows, 0 errors) confirms every sentinel and the negative controls exactly at their designed shapes. The accelerare chain is complete: selects AND resolves (the synonym landed with the pin).
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
gate-exempt: the unit's gates ran twice over (the worker's /simplify with a finding applied + code-review high with 3 findings all applied incl. the important slack bound in its transcript; and the orchestrator's independent merge-round review with a real reviewer dispatch in this session's transcript: MERGE-READY, all five claims CONFIRMED with re-runs, the model regen byte-identical, the C# filtered tests 48/48 both TFMs, the missed-one sweep clean). IMPLEMENTED and MERGED (branch jf1022-small-followups commits fe5686c0, merged as 1fe9a97f): (1) the accelerare synonym on the più-veloce value with the red-until-deploy pin 'di accelerare' -> SetPlaybackSpeedIntent (premise CORRECTED on live evidence: the tail never selected on the live model, 4/4 NO_SELECTION, the JF-684 discouragement; the select-then-elicit shape was lab-trainer-only; the live numbers rest on the worker's probe, not a repo artifact); (2) the di-ripeterlo/la permanent pins graduated (live-verified green post-deploy 2/2); (3) the two headed one-shot e2e rows (pink floyd, rallentare) marked Gate-3 e2e-only and INSTRUMENT-OWED (the it-IT simulate outage persists); (4) the canary extraction fix: the premise REFUTED by the worker's live probes (all six carriers select and resolve ER_SUCCESS_MATCH: the 5/6 false reds were the canary's extraction blind spot on confident selections, consideredIntents reading empty) -> smapi_client.selected_hypothesis + _evaluate_probe scanning both sources, live-verified 6/6 through the patched module, JF-1019 semantics untouched, zero added SMAPI calls; (5) the position-composition guard fix (the device round's finding): trustComposition only from Real non-displacement finishes with the metadata-drift slack (10% of runtime, 2-minute floor), the JF-447 relaunch race keeping the conservative branch, displacement finishes never trusting, and every other ComposeItemAbsolutePosition caller byte-identical (the missed-one sweep verified). dotnet test 7058/7058 both TFMs; validators at baseline. Item 5 (the 'suona jazz' observation) deliberately stays an observation. The batched deploy note: the accelerare pin and the model's new synonym go live on the next rebuild; the guard fix and the canary fix go live on the next DLL deploy.
<!-- SECTION:FINAL_SUMMARY:END -->
