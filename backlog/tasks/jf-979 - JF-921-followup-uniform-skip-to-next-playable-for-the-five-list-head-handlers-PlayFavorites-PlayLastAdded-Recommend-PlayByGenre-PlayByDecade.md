---
id: JF-979
title: >-
  JF-921 followup: uniform skip-to-next-playable for the five list-head handlers
  (PlayFavorites/PlayLastAdded/Recommend/PlayByGenre/PlayByDecade)
status: In Progress
assignee: []
created_date: '2026-11-28 16:21'
updated_date: '2026-11-28 19:20'
labels:
  - playback
  - hardening
  - tech-debt
dependencies: []
references:
  - JF-921
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed from the JF-921 code-review round (finding 5, filed same-turn per the rule): PlayRandom got skip-and-redraw for unplayable-by-audio-launch draws, but the five list-head handlers (PlayFavorites, PlayLastAdded, Recommend, PlayByGenre, PlayByDecade) launch items[0] through the now-gated BuildAudioPlayerResponse chokepoint, so a single unplayable head item (a zero-duration masquerade or live-TV kind recorded in favorites/user-data) converts the whole ask into the MediaTypeNotAvailable refusal with no queue written, instead of skipping to the next playable item in the list. The JF-921 predicate doc names this residual. Fix shape: the same skip-to-next-playable treatment PlayRandom received (filter the candidate list with the IsBlockedAudioLaunch composite, or advance the head), uniformly across the five handlers, with per-handler tests pinning both the skip and the all-unplayable exhaustion falling to each handler's existing not-found wording. Verify per handler that the not-found string fits the exhaustion case; if any handler lacks a fitting string, surface it before adding locales.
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
