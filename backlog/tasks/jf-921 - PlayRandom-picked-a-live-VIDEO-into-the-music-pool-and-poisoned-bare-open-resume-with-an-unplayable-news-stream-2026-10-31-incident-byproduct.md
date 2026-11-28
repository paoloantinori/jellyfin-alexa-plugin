---
id: JF-921
title: >-
  PlayRandom picked a live VIDEO into the music pool and poisoned bare-open
  resume with an unplayable news stream (2026-10-31 incident byproduct)
status: Done
assignee: []
created_date: '2026-10-31 16:37'
updated_date: '2026-11-28 16:42'
labels: []
dependencies: []
references:
  - 'https://github.com/paoloantinori/jellyfin-alexa-plugin/issues/43'
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Discovered during the 2026-10-31 "songs broken" incident debug (root cause was the network VLAN cut, NOT the plugin; see JF-918/JF-920 context). Two product warts surfaced in the logs at 11:30:30:
1. PlayRandomIntent (it-IT, corr 4937108b) picked "100% NEWS (576p)" - a LIVE VIDEO item (zero duration) - into the random-MUSIC pool and launched it on a SCREENLESS Echo via the video-audio fallback. The /Audio/{videoId}/stream?static=true URL for that live source returns an HLS playlist (application/vnd.apple.mpegurl, 224 bytes), which an AudioPlayer device cannot play: silent playback failure.
2. Once that launch landed in the device's last-played ledger, EVERY subsequent bare open (LaunchRequest) auto-resumed the same broken live-video-as-audio, producing the observed retry loop (13:59-14:02, a LaunchRequest every ~20s, all replaying the news item, zero PlaybackStarted ever).
Fix directions: (a) the random-play pool (and any music-shaped play path) must exclude video/live items (zero-duration or Video kind) on audio-only launches, or at minimum skip items whose static-audio stream is not actually static audio; (b) the LaunchResume bare-open resume should not offer/replay a zero-duration live VIDEO item via the audio fallback (it is never playable that way on a screenless device). Priority low: the household incident was the network, but this wart will recur for any user with live/news video items in the library.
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
Worker: general-purpose (opus) in /tmp/wt-jf921, branch jf-921-liveguard, commits 7bbebd14 + 1d9b8a38 (review round). Two evidence-backed deviations from the task map's dictated predicate, both confirmed sound by the code-review round: null-runtime excluded, Movie/Episode exemption at consumption. Worktree /tmp/wt-jf921 pending removal. JF-979 (the five list-head handlers' skip-to-next-playable residual) filed same-turn.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
Landed the live-item audio-launch guard (JF-921 hardening, per the completed mechanism map). The ONE predicate IsUnplayableByAudioLaunch (PlaybackLaunchBuilder): LiveTvChannel/LiveTvProgram kinds OR explicitly zero-or-negative RunTimeTicks; a NULL runtime is deliberately NOT a signal (828 pinned fixtures and the production .strm shapes prove null-runtime Audio launches fine through the static URL: the task map's dictated "null or <= 0" was empirically refuted, 458-red suite); NOT any-video and NOT MediaType-based (the JF-950 podcast-Episode constraint). The Movie/Episode exemption lives in the ONE consumption composite IsBlockedAudioLaunch (protecting the JF-507/JF-587/JF-589 episode audio routes). Consumed at: the BuildAudioPlayerResponse chokepoint immediately before the RecordLastPlayed ledger write (UnplayableByAudioLaunchException, a SkillRefusalException subtype translated once by RequestPipeline into the EXISTING MediaTypeNotAvailable key: zero locale changes), the PlayRandom pick site (bounded skip-and-redraw, exhaustion falls to the not-found Tell with the genre-arg wording pinned), pre-commit guards on AddToQueue/PlayNext (the review round's critical F1: queue writes before the build left phantom queue state behind the refusal, violating JF-699), the PlayIntent queue-head resume arm (resolves the restart-wiped null-item shape by id), and the sleep-timer re-issue (the deploy-transition re-poisoning window; the cancel branch deliberately stays ungated on the JF-693 disarm-first stance). 19 new facts: refusal twins asserting the untouched ledger over real DeviceQueueManagers, no-overblock control twins (null-runtime Audio and zero-runtime Episode still play AND record), phantom-state pins for the queue-edit guards, the genre exhaustion wording. Review rounds: in-worker /simplify (3 agents) + orchestrator code-review high (6 findings: 5 applied, the list-head asymmetry filed as JF-979 same-turn). 6471/6471 both TFMs. Landed as merge 0057f192 (commits 7bbebd14 + 1d9b8a38), pushed.
<!-- SECTION:FINAL_SUMMARY:END -->
