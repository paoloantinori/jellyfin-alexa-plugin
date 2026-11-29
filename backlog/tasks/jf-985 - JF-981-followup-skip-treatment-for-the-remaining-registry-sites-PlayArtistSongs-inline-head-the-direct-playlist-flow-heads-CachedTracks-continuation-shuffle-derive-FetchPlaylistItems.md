---
id: JF-985
title: >-
  JF-981 followup: skip treatment for the remaining registry sites
  (PlayArtistSongs inline head, the direct playlist flow heads + CachedTracks
  continuation + shuffle derive, FetchPlaylistItems)
status: Done
assignee: []
created_date: '2026-11-28 22:20'
updated_date: '2026-11-29 08:17'
labels:
  - playback
  - hardening
  - tech-debt
dependencies: []
references:
  - JF-981
  - JF-927
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed from the JF-981 review round (F8, same-turn landing rule): the consumer walk discovered three more same-class sites that still refuse a blocked head, named in the IsBlockedAudioLaunch registry's residual list: (a) PlayArtistSongsIntentHandler's INLINE head (the verbatim twin of the now-treated CrossMediaFallback.BuildArtistSongsResponseAsync head; its TAIL is already covered by the shared FetchArtistSongs filtered loop, so only the head refuses); (b) the direct playlist flow: BuildPlaylistPlayResponseAsync's head page + its CachedTracks continuation seeding + BuildAlbumShufflePlayResponseAsync's shuffle derive (the JF-927 arms were verified to share no machinery with the album seam, which is why they missed this round); (c) QueueContinuationFetcher.FetchPlaylistItems (serves the cached playlist slices unfiltered). Treatment follows the JF-981 raw-space index discipline: counts/offsets stay raw, served lists are the filtered playable view, blocked rows keep their DB slot; the JF-927 playlist-shuffle invariants (dedup first-occurrence, first-match index resolution, the continuation lifecycle) must be re-read before touching the derive (CLAUDE.md Key Gotchas) and the all-playable path must stay byte-identical (no-op control).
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
Worker: general-purpose (opus) in /tmp/wt-jf985, branch jf-985-registry, commit 0dea7769. Worktree /tmp/wt-jf985 pending removal. Fourth batched redeploy follows this closure.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
Closed the registry residuals. (a) PlayArtistSongsIntentHandler's inline head: the one FetchArtistPageAsync twin (the exact pre-existing query kept verbatim: topParentIds reuse, GetItemList, JF-358 IncludeItemTypes), playable copy feeding sort/resume/shuffle/queue/launch, RAW page-count seed with the offset-aware MoreRawRowsRemain gate, all-blocked-first-page advance, the uncapped-walk accepted cost documented at the site. (b) The direct playlist flow: BuildPlaylistPlayResponseAsync filters ONCE into playableTracks (ordered window, queue, session mirror, shuffle derive source, and the CachedTracks seed all consume it; totalCount = filtered); BuildAlbumShufflePlayResponseAsync same treatment (derive, in-hand first-item lookup, pre-seed, queueSize log). (c) FetchPlaylistItems: the cached leg serves the pre-filtered cache by documented contract (SliceCachedTracks untouched, preserving the audiobook exclusion); the defensive no-cache fallback leg gets the album-slice discipline (raw advance, playable batch, all-blocked loop, empty-raw-slice exit). TWO DESIGN DECISIONS documented at their sites: cache-SEED filtering (the CachedTracks continuation pages a private in-memory list the mint owns, so its slot space is the filtered list by construction and the window-edge re-seed can never disagree) and shuffle-snapshot filtering BEFORE the derive (a post-derive filter would leave committed order and FirstItemId holding a blocked id; removing never-playable rows is not a window); the JF-927 invariants restated and each preserved (full-list derive over the playable sequence, dedup first-occurrence unchanged for every surviving id, both arms Remove unconditionally, only the ordered arm re-seeds from its filtered window edge, never a windowed derive). 13 new facts with red-proof (11/13 red with production stashed; only the two no-op controls green). Review gates run in-worker; orchestrator verified the decision sites in the diff and re-ran the 6524/6524 suite. Landed as merge + doc commit 1988527d (worker commit 0dea7769), pushed. Residuals tracked: the all-blocked wording question (existing zero-results strings say empty for unplayable-but-present content; a future 17-locale task would say it honestly) and the artist-page fetch shape now in three places (the recorded hoist trigger).
<!-- SECTION:FINAL_SUMMARY:END -->
