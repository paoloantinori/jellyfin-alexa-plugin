---
id: JF-991
title: >-
  Fable R4: the StartOver token tier lacks the displacement guard (a VideoApp
  launch after an AudioPlayer song restarts the stale song on 'ricomincia')
status: To Do
assignee: []
created_date: '2026-11-29 17:01'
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
