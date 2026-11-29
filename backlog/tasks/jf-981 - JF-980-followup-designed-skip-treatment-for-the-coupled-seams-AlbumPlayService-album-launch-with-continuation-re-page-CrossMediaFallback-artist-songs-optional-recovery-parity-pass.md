---
id: JF-981
title: >-
  JF-980 followup: designed skip treatment for the coupled seams
  (AlbumPlayService album launch with continuation/re-page, CrossMediaFallback
  artist songs) + optional recovery-parity pass
status: Done
assignee: []
created_date: '2026-11-28 20:57'
updated_date: '2026-11-29 08:17'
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

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Worker: general-purpose (opus) in /tmp/wt-jf981, branch jf-981-coupledseams, commit 9cff5acf (worktree removed after merge). The design-first mandate paid: the raw-space discipline is the task's real deliverable and survived review. Third batched redeploy verified 2026-11-28 late evening.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
Landed the coupled-seam skip treatment under the raw-space index discipline: every COUNT/OFFSET/TOTAL reaching the QueueContinuationStore or a DB query stays in RAW database space; every LIST reaching a queue, launch, resume decision, or runtime-prefix walk is the filtered playable view (CopyPlayableAudioLaunchItems). Blocked rows keep their DB slot, so no offset ever shifts and no continuation page re-serves or skips a row (the filter-at-source alternative was rejected with the reason: the store's StartIndex is consumed as a DB offset, and filtered-space offsets would address wrong rows without unpaged head fetches that would kill the JF-797 progressive fast start). Album seam: head filter with page-by-page advance on all-blocked first pages (the code-review round's F1/F2 head-asymmetry fix), deep-resume re-page through the PlayableRowsWithRawIndexes bridge keeping RAW indices on both legs (UserData + seek-mode tracker), continuation triple in raw space via the new MoreRawRowsRemain. Artist seam: playable copy feeds sort/shuffle/queue/launch, raw StartIndex/SortOrder seed. Continuation tails loop past all-blocked batches (bounded by the empty-raw-batch exit; two accepted costs documented at the site: uncapped per-batch queries beat silent truncation, and the terminal batch rides the literally-true zero-page WARN). Playlist/audiobook arms deliberately untouched (registry-recorded exclusions). 15 new coupling facts (no-resurface, no-shift with exact queue ids, deep-resume raw-index with blocked rows before and inside the window, blocked-progress never lands, all-playable no-op byte-identical). Recovery-parity pass NOT done, reason tracked (no shared seam; skipped legs re-derive titles the primary arm already matched). Review gates run in-worker; orchestrator verified the two accepted costs at the code and re-ran the 6511/6511 suite. Landed as merge + doc commit 16a4646f (worker commit 9cff5acf), pushed. JF-985 filed same-turn (PlayArtistSongs inline head, direct playlist flow heads + CachedTracks + shuffle derive, FetchPlaylistItems).
<!-- SECTION:FINAL_SUMMARY:END -->
