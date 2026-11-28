---
id: JF-981
title: >-
  JF-980 followup: designed skip treatment for the coupled seams
  (AlbumPlayService album launch with continuation/re-page, CrossMediaFallback
  artist songs) + optional recovery-parity pass
status: In Progress
assignee: []
created_date: '2026-11-28 20:57'
updated_date: '2026-11-28 21:08'
labels:
  - playback
  - hardening
  - tech-debt
dependencies: []
references:
  - JF-980
  - JF-979
  - JF-921
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed from the JF-980 round (same-turn landing rule): two same-shape seams still refuse a blocked head and need DESIGNED treatments, not drop-in CopyPlayableAudioLaunchItems filters, because of index/state coupling: (1) AlbumPlayService.BuildAlbumPlayResponseAsync, which serves BOTH the direct PlayAlbum ask and the live MusicAlbum confirm via the YesIntent arm: it launches a head page with continuation-store offsets and deep-resume re-page coupling, so a mid-list removal shifts indices and blocked items could resurface via later continuation pages unless the continuation tail filters too (the treatment must cover the continuation-store derive, the QueueContinuationStore seeding, and the resume re-page consistently); (2) CrossMediaFallback.BuildArtistSongsResponseAsync (sort-state/startIndex coupling, same class). Secondary consideration to weigh in the same design pass: the recovery-parity asymmetry the JF-980 review adjudicated as matching the shipped JF-979 Recommend precedent (an all-blocked draw skips recall legs that an empty draw runs, at PlaySong/SearchMedia/mood-per-genre); if parity is wanted it is ONE shared change covering Recommend + PlaySong + SearchMedia + mood-per-genre together, not per-site patches.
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
