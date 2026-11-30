---
id: JF-993
title: >-
  PlaySong post-filter single-candidate serve bypasses every auto-play gate
  (JF-921 collapse of a multi list; the JF-992 residual)
status: Done
assignee: []
created_date: '2026-11-29 19:46'
updated_date: '2026-11-29 21:25'
labels:
  - bug
  - search
  - playback
dependencies: []
references:
  - JF-992
  - JF-921
  - JF-982
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed from the JF-992 code-review round (high). PlaySongIntentHandler filters the candidate list through PlaybackLaunchBuilder.CopyPlayableAudioLaunchItems (the JF-921 blocked-launch filter, PlaySongIntentHandler.cs:345) BEFORE the songs.Count > 1 branch (line 373), so a multi-candidate list that collapses to exactly one playable survivor is served DIRECTLY at line 441 with no auto-play gate: neither HandleFuzzyMiss's JF-508 full-coverage gate (which only runs on the multi shape) nor any other bar sees the survivor. Concrete reach: the JF-982 joined-phrase retry returns two phonetic hits (a partial-coverage candidate like "Karma" for the join "karma bodom" plus a JF-921-blocked zero-runtime Audio the song index carries unfiltered); scored.Count == 2 skips the JF-992 single-hit gate, the filter drops the blocked hit, and the partial-coverage candidate auto-plays: the wrong-play class JF-992 closes at Count == 1 is still reachable at Count == 2-then-collapse. SCOPE NOTE: this is a PRE-EXISTING PlaySong tail shape affecting EVERY source list equally (the no-musician n-gram fallback's multi list collapsing to one partial candidate direct-plays the same way today), not a JF-992 regression; the twins are unaffected (they check Count > 1 before their own single-serve tails and refuse blocked singles via UnplayableByAudioLaunchException). A fix inside the composite is not available (the JF-921 blockability predicate is a playback-layer concept the search-layer composite must not import). Likely fix shape: gate the POST-FILTER single-candidate serve at PlaySong on the same JF-508 acceptance, with its own red/green analysis across all PlaySong sources (SearchTerm results, artist-scoped fallback, n-gram fallback, joined-phrase retry).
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
Worker: general-purpose (opus), commit 705f2e27 on jf-993-collapse (worktree /tmp/wt-jf993 pending removal). The twins (AddToQueue/PlayNext) were deliberately untouched: their Count > 1 checks mean their single-serve tails already refuse blocked singles via UnplayableByAudioLaunchException; their MULTI lists collapsing to one playable would need the same analysis as a separate task if ever reported (the JF-993 final report's own scoping).
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
Landed the collapse gate: PlaySongIntentHandler's POST-FILTER single-candidate serve is now gated on the JF-508 full-coverage acceptance (the same ONE definition the multi shape uses inside HandleFuzzyMiss), closing the wrong-play class reachable at Count==2-then-collapse through the joined-phrase retry (the JF-992 gate only armed at Count==1) and through any other source's multi list collapsing to one partial survivor past the JF-921 filter. SCOPE: the gate arms ONLY on the collapse (preFilterCount > 1 then post-filter Count == 1), NOT tail-wide: the JF-384 accent-drift pin (a deliberate partial-coverage single phonetic hit from a spoken query) is the scope boundary and stayed green. AUTOPLAY: the exemption honored at the site gate (the JF-992 round left it explicitly open for this site), pinned both ways. REFUSAL: the survivor is dropped and the pre-existing zero-results branches answer per source (miss cascade + NotFoundSongByName for no-musician/retry, NotFoundSongByNameAndArtist for artist-scoped), zero new wording. 8 new facts red/green (the 3 collapse-refusal pins red on the unfixed tree = the wrong-play demonstration; the covering survivor, AutoPlay, and boundary controls green). GATES: worker TDD red-first + orchestrator in-transcript simplify 4-angle (efficiency clean; reuse clean; simplification applied the per-test OfType repeats drop and the fixture-runner suggestion declined with reason; altitude clean on all three questions). 6591/6591 both TFMs. Landed as merge abbde133 + simplify commit 62ac1753, pushed; the backlog closures in 9109922a.
<!-- SECTION:FINAL_SUMMARY:END -->
