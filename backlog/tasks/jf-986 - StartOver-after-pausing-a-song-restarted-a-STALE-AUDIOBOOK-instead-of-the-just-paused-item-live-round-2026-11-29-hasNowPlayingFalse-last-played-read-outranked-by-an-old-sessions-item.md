---
id: JF-986
title: >-
  StartOver after pausing a song restarted a STALE AUDIOBOOK instead of the
  just-paused item (live round 2026-11-29: hasNowPlaying=False + last-played
  read outranked by an old session's item)
status: Done
assignee: []
created_date: '2026-11-29 09:15'
updated_date: '2026-11-29 11:29'
labels:
  - bug
  - playback
  - device-round
dependencies: []
priority: high
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed live during the 2026-11-29 PauseKeepsSession A/B round (corr f93d365f pause, 5c31392c startover, device AMAVOOVM... the Flex): pausing a song (Not Too Late, 5013be2e) at 10:15:03 (position card written, AudioPlayer.Stop directive), then saying bare 'ricomincia' inside the open session window at ~+6s routed correctly to the skill as AMAZON.StartOverIntent (sessionNew=false, same sessionId: the window's routing value is real), but the handler logged 'StartOver: entered, hasNowPlaying=False' and resolved the last-played item to 'Una guerriera speciale' (9b54448d, an AUDIOBOOK from an earlier session, 23m37s), answering 'Riprendo Una guerriera speciale dall'inizio' with a REPLACE_ALL AudioPlayer.Play of the WRONG item. The just-paused song was the most recent play for this device (played 10:14:45, RecordLastPlayed runs at the play-build chokepoint), so the StartOver fallback read either the wrong ledger key or a stale ordering. INVESTIGATE: (1) why session FullNowPlayingItem was False at StartOver (the pause response carries no session now-playing write: is the session attr expected to survive the pause turn?); (2) which source the 'last-played item' read used and why the audiobook outranked the song played 25 seconds earlier (check the ledger write at 10:14:45's play build actually recorded 5013be2e for this device; check per-device keying and any audiobook-verdict-aware key leaking into the generic read); (3) the correct behavior: StartOver after a pause should restart the paused item (AudioPlayer.Token survived the pause: the Stop directive leaves the token readable). Tests: pause-then-in-window-StartOver through the seam asserting the paused item restarts.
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
Worker: general-purpose (opus), commit 615f1f68 on jf-986-startover (worktree removed). The DoD gate required the /simplify evidence in the ORCHESTRATOR transcript (worker gates don't count for the hook): the post-merge 4-angle round supplies it. Altitude round independently confirmed: no hoist due (ResumeIntent's token arm is offset-only, not a second pure gated consumer) and FindLastPlayedItemWithProgress stays untouched (its other three consumers' contracts are correct).
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
Fixed the live-round StartOver bug. Root cause chain: (1) hasNowPlaying=False is STRUCTURAL (core SessionManager.OnPlaybackStopped nulls the session now-playing on the pause's stop report); (2) the stale pick was FindLastPlayedItemWithProgress's user-scoped query: core's UpdatePlayState marks a sub-MinResumeDuration (300s) paused song Played=true with position zeroed, so the IsPlayed=false filter excluded it and the in-progress audiobook won; (3) StartOver never read context.AudioPlayer.Token, the one thing that survives the pause. FIX: the fill-only token tier (StreamTokenCodec parse, GetItemById, ItemKindLadder + content-access gates, source-naming log) between the session tier and the fallback; fill-only because the JF-918 split-device doc shows the context token is the lagging group echo (the worker's code-review round surfaced this; accepted deviation from the dispatch's token-first order). 6 new facts incl. the red-proofed pause-shape regression and the JF-918 precedence pin. Gates: worker /simplify 4-angle + code-review high (5 findings landed) AND the orchestrator's own in-transcript /simplify 4-angle round post-merge (clean; the one convergent nit applied: unqualified StreamTokenCodec via the Playback using, 26/26 handler tests re-run green). 6530/6530 both TFMs (orchestrator re-run). Landed as merge 816f5b14 + the simplify commit, pushed. Device-round check pending the maintainer: pause a <5min song, bare 'ricomincia', expect the same song from 0 with the 'from the AudioPlayer token' log line.
<!-- SECTION:FINAL_SUMMARY:END -->
