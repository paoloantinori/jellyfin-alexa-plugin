---
id: JF-979
title: >-
  JF-921 followup: uniform skip-to-next-playable for the five list-head handlers
  (PlayFavorites/PlayLastAdded/Recommend/PlayByGenre/PlayByDecade)
status: Done
assignee: []
created_date: '2026-11-28 16:21'
updated_date: '2026-11-28 20:06'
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

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Worker: general-purpose (opus) in /tmp/wt-jf979, branch jf-979-skiphead, commit db81daba. Orchestrator spot-checks: the helper doc, the PlayFavorites whole-set filter, the predicate doc's scoped closure claim. JF-980 filed same-turn (PlayMoodMusic pick, YesIntent album/artist confirm arms, PlaySong songs head, SearchMedia audio arm still refuse a blocked head). Backlog hygiene from the same review round fixed: the herdr research doc committed (was untracked 8 days); the jf-921 stale worktree note corrected via this session's records. Worktree /tmp/wt-jf979 pending removal.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
Landed skip-to-next-playable for the five list-head handlers (PlayFavorites, PlayLastAdded, Recommend, PlayByGenre, PlayByDecade) via the ONE shared filter PlaybackLaunchBuilder.CopyPlayableAudioLaunchItems (a whole-set copy consuming the IsBlockedAudioLaunch composite, guarded skip debug line, never mutating the caller's list), fed to BOTH the queue build and the head launch before any JF-699 commit; an all-blocked list falls to each handler's existing zero-results wording. Two documented judgment calls, both accepted by the orchestrator: PlayByGenre's all-blocked path rides the unchanged zero-results tail INCLUDING the JF-463 artist fallback (parity with a genuinely empty draw), and Recommend's filter sits after the fallback derive (the minimal shape; an all-blocked genre pool does not re-trigger the recent-unplayed fallback). 11 new facts in ListHeadUnplayableSkipTests incl. the poison-at-track-2 ordered-queue pin (PlayFavorites [playable, blocked, playable]) and the all-playable no-op control; TestHelpers.CreateBlockedSong hoisted as the fourth-copy fixture. Review rounds: in-worker /simplify 4-angle (3 applied, 2 reasoned skips) and code-review high (re-scoped after a mis-targeted first pass; doc scoping, Recommend log reword, three test-contract upgrades applied; the same-class residual findings filed as JF-980 same-turn). 6482/6482 both TFMs, re-run by the orchestrator. Landed as merge + doc commit 16909cdc (worker commit db81daba), pushed.
<!-- SECTION:FINAL_SUMMARY:END -->
