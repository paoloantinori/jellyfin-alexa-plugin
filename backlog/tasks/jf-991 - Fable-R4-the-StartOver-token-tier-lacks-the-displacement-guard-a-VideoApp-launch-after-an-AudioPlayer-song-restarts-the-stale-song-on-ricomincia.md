---
id: JF-991
title: >-
  Fable R4: the StartOver token tier lacks the displacement guard (a VideoApp
  launch after an AudioPlayer song restarts the stale song on 'ricomincia')
status: Done
assignee: []
created_date: '2026-11-29 17:01'
updated_date: '2026-11-29 17:39'
labels:
  - bug
  - playback
  - device-round
dependencies: []
references:
  - JF-986
  - JF-918
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed from Fable's sibling review (reservation R4): the JF-986 fill-only AudioPlayer-token tier in StartOver lacks the DISPLACEMENT guard that PlaybackLaunchBuilder.ResolveCurrentPlayingItem already carries (ledger with a non-Audio launch route and an id differing from the token: the ledger wins). Open shape (derived from code reading, not reproduced): a device WITH A SCREEN, song X played via AudioPlayer in the past (context token X), then a book or movie launched via VideoApp, empty session, bare 'ricomincia': the token tier fills X and restarts the STALE SONG instead of the VideoApp medium that displaced it. The existing preservation test covers only the VideoApp shape WITHOUT a token; the Flex validation (screenless) never touched this branch. FIX DIRECTION: add the displacement leg to the token tier (consult the ledger's launch route: a non-Audio route naming a different item means the token is the lagging echo of a displaced stream; decline the fill and let the existing ladder resolve), mirroring ResolveCurrentPlayingItem's guard shape without dragging its DTO/ledger-tail arms. TESTS: the screen shape above (book via VideoApp after song X, bare ricomincia, asserts the book or the honest not-found, NOT the stale song); the undisplaced pause shape stays green (the live-validated Flex case).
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
Worker: general-purpose (opus), commit 4138b49b on jf-991-displacement (worktree /tmp/wt-jf991 pending removal). Known log-only imprecision documented (the decline Information fires even when the token would have failed the kind gates anyway: triage-only).
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
Landed the displacement guard on the StartOver token tier (Fable R4): TokenTierWasDisplaced declines the JF-986 fill when the device ledger names a VideoApp-family launch route (IsVideoAppRoute, the ONE JF-894 predicate) with an item id DIFFERING from the token's, mirroring ResolveCurrentPlayingItem's cheap data-in-hand guards reduced to the spec (no ledger-item resolve, no ClassifyLedgerItemKind: the decline falls through to the handler's own ladder, which resolves the ledger item or answers the honest not-found). The ledger read rides the ONE ReadLastPlayingSnapshot null contract via Launch.ReadLastPlayedSnapshot (RateItemIntentHandler's idiom; the orchestrator simplify round replaced the worker's inline null contract with it, keeping the JF-627 one-customer invariant intact). 3 new facts with RED PROOF (displaced-by-movie: the ladder resolves B not the stale song X; displaced-by-book: honest not-found; same-id Audio route: the token still fills, the undisplaced Flex pin). The route-only decline documented (a VideoApp-routed plain-Audio ledger entry declines too: correct direction, the resolver classifies that shape non-Audio as well). 6568/6568 both TFMs. Landed as merge + simplify commit through f5873cb0, pushed. Deploy batches with JF-990 when it lands.
<!-- SECTION:FINAL_SUMMARY:END -->
