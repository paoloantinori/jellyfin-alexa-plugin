---
id: JF-1022
title: >-
  NLU small follow-ups: the accelerare infinitive gap, the di-ripeterlo/la
  fixture graduation, the headed one-shot e2e pins, the canary carrier-selection
  observation
status: In Progress
assignee: []
created_date: '2026-12-24 21:05'
updated_date: '2026-12-25 09:55'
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
<!-- SECTION:NOTES:END -->
