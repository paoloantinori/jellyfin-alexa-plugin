---
id: JF-980
title: >-
  JF-979 followup: skip-to-next-playable for the remaining same-class sites
  (PlayMoodMusic pool pick, YesIntent album/artist confirm arms, PlaySong songs
  head, SearchMedia audio arm)
status: To Do
assignee: []
created_date: '2026-11-28 20:00'
labels:
  - playback
  - hardening
  - tech-debt
dependencies: []
references:
  - JF-979
  - JF-921
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed from the JF-979 code-review round (findings 1 and 2, same-turn landing rule): the five handlers JF-979 covered now skip blocked heads, but the same-class sites still refuse one: PlayMoodMusicIntentHandler ~491 (Audio+Genres pool, Random pick, unfiltered launch through the gated chokepoint), YesIntentHandler's confirmed album arm ~585 (rides the JF-625 concat) and artist arm ~630, PlaySongIntentHandler's songs head ~418, and SearchMediaIntentHandler's audio arm ~667. Each needs the CopyPlayableAudioLaunchItems treatment (or the single-pick variant) with the same per-site tests: a skip fact and an all-blocked exhaustion fact against each site's existing not-found wording. Judgment point to check per site: whether the site queues a full list (filter the whole set, the poison-at-track-2 lesson) or launches a single head. The JF-979 builder doc's closure claim is already scoped to 'closed for the five handlers it named', naming these sites as still-refusing.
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
