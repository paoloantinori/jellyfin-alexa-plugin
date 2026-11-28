---
id: JF-980
title: >-
  JF-979 followup: skip-to-next-playable for the remaining same-class sites
  (PlayMoodMusic pool pick, YesIntent album/artist confirm arms, PlaySong songs
  head, SearchMedia audio arm)
status: Done
assignee: []
created_date: '2026-11-28 20:00'
updated_date: '2026-11-28 21:02'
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

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Worker: general-purpose (opus) in /tmp/wt-jf980, branch jf-980-restsites, commit e3488ad5. The sixth site (YesPlaylist) accepted: same switch, same shape, same treatment, tested. JF-981 filed same-turn. Worktree /tmp/wt-jf980 pending removal. The batched redeploy of JF-979+JF-980 to minix follows this closure.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
Completed the audio-launch skip treatment across every known drop-in site: PlayMoodMusic (both draw arms: genre pool and artist-genre fallback), the THREE YesIntent confirm arms (album, artist, and the SIXTH site PlayPlaylist, found by the worker's altitude review off the same live mediaType switch and accepted by the orchestrator as within intent), PlaySong's songs head (filter after all JF-383 derive arms and before the zero-results branches, so a blocked candidate also never enters the disambiguation prompt), and SearchMedia's deduped mixed-kind list feeding every launch arm (plus the early MediaNotFound branch so an all-blocked set does not fall into the misleading JF-777 kana-bar refusal log). All filters are CopyPlayableAudioLaunchItems before any JF-699 commit. 14 new facts in RemainingSiteUnplayableSkipTests incl. the artist-arm queue-purity pin (which caught the worker's own first-cut unfiltered FullNowPlayingItem read), the mixed-kind no-overblock control (null-runtime MusicAlbum survives while blocked audio drops), and the all-playable ordered-queue twin. The composite's doc now carries the ONE canonical consumer-site registry naming the still-refusing coupled seams. Review rounds run in-worker (both gates; findings applied). 6496/6496 both TFMs, re-run by the orchestrator. Landed as merge + doc commit 5e4e4e41 (worker commit e3488ad5), pushed. JF-981 filed same-turn for the two coupled seams needing designed treatments (AlbumPlayService continuation/re-page coupling, CrossMediaFallback sort-state) plus the optional recovery-parity pass (adjudicated as matching the JF-979 Recommend precedent, tracked not patched).
<!-- SECTION:FINAL_SUMMARY:END -->
