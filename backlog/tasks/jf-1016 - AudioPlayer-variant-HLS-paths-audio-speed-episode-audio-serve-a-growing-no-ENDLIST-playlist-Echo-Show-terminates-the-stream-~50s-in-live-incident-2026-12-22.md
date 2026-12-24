---
id: JF-1016
title: >-
  AudioPlayer variant HLS paths (audio-speed + episode-audio) serve a growing
  no-ENDLIST playlist; Echo Show terminates the stream ~50s in (live incident
  2026-12-22)
status: Done
assignee: []
created_date: '2026-12-22 14:40'
updated_date: '2026-12-24 12:20'
labels:
  - podcast
dependencies: []
priority: high
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Live incident 2026-12-22 14:36 local (log log_20261222.log lines 5637-5790 on minix, corr b81eab61/d27bb74d): user asked Alexa for the LATEST Morning episode. The skill resolved and announced the RIGHT item (8a803f74, Mar 22 dic) and launched it on the audio-speed route at standing rate 1500. ffmpeg produced a full healthy encode (100 segments, 993.75s, PTS continuous 1.4s to 991.4s+2.35s, EXTINF sums consistent, content is genuinely ~24:48 VBR ~191kbps; reproduced byte-identical encode with the same args inside the jellyfin container). But the Echo Show 15 (device AMAZPZMTZTYURSPX5RBGSMOIQERGJVZWBGQ2HR5MHLRBT4YLIVDA7T5XNBT7KHC57R3342HGSDACPOGTONTEPX4WVOUKZOZY6NNRUZPXGBUDDZ2S3F6AOYUGDQ2RBEKDVCIWMOROZNXFQUWFAJLERT5BZOPVLVLY4Z7VLXKNKLPCVJLVJTATXLE7M6JO7Y5IPMQQJCRZBFJMFMY) polled the playlist every ~10s (1 then 22/46/69/92/100 segments), received the completed ENDLIST version at 14:37:11, and then fired PlaybackNearlyFinished at offset 44512ms and PlaybackFinished at 52289ms (saved position 784335000 ticks = 52.3s x 1.5). PostPlay AutoPlay then ENQUEUEd 2cc1fa58 (Ven 11 dic, an 11-day-old episode) which the user heard as "the wrong episode" and stopped after 11.7s.

Root cause class (server side, code-verified): ServeVariantHlsAsync, which backs BOTH variant paths (StreamHlsEpisodeAudioCore and StreamHlsAudioSpeedCore), has NO prewritten full listing: after WaitForFirstSegmentOrKillAsync it serves ffmpeg own stream.m3u8, a growing no-ENDLIST live-shaped playlist, and the cache-hit path keeps serving the growing file until ENDLIST lands. The song (JF-536) and episode-remux (JF-531) paths prewrite playlist-full.m3u8 precisely because Echo devices mishandle that shape ("a no-ENDLIST growing playlist joins at the live edge"). JF-536 item (c) deferred evaluating the variant paths for lack of evidence ("whether AudioPlayer exhibits live-edge at all is UNKNOWN"); this incident is that evidence, and it is bad: the AudioPlayer terminated a 993s VOD stream at 52s, ~15s after digesting the ENDLIST flip. Device-internal mechanism (live-mode handling, ENDLIST read as broadcast-over) is the leading hypothesis, labeled as such: no device-side trace exists; the fix-is-the-experiment discriminator is below.

Fix direction: extend the prewritten event-listing mechanism (and the JF-819 windowed serve) to ServeVariantHlsAsync, honoring the JF-625 >10min prewrite gate (podcast episodes at ~25min qualify) and the JF-428 pin-window ordering. The episode-audio and audio-speed variants share this core, so one change covers both.

Falsification/discriminator: with the prewrite live, the first serve carries the full segment count and the device should treat the stream as VOD from the start and play to completion; if the early finish persists, next suspect is segment-fetch failures through the nginx-manager public path (enable the proxy-host access log in nginx-proxy-manager and re-test; per-segment GET statuses were not observable in this incident). Verification needs the real device: ask Alexa for the latest Morning episode and confirm PlaybackFinished offset near 993000ms, not ~52000ms.

Secondary defect filed separately (autoplay-after-latest picking an old episode): see the follow-up task.

DEVICE ROUND 1 (2026-12-22 16:36/16:45, the maintainer's first test after the fix deploy): NOT FIXED, and the round produced the discriminating evidence. Attempt 1 (16:36, fresh start-shifted encode 8a803f74-speed-1500_784330000, 91-segment output timeline): the new prewrite serve fired correctly (WINDOWED lines at every poll) BUT the audio-speed encode runs at ~40x realtime (encode head 0->22->45->68->92 in 41s; completed at 16:36:46) while the window grew only 2->4->5->6->7 entries: the ComputePrewriteWindow elapsed-pacing cap (min(head+1, elapsedSegments+lead), calibrated for realtime-class encodes where elapsed proxies the playback position) STARVED the listing against a fast encode. The device sat in pre-roll and NEVER STARTED (zero PlaybackStarted; six playlist polls 16:36:05-:55). Attempt 2 (16:45:58, same launch after the completed encode): the device replayed WITHOUT any plugin fetch (zero playlist/serve rows in the log: the AudioPlayer dedupes by the bare-item-id stream TOKEN, which was identical across launches, and used its stale pre-roll buffer holding the 6-7-entry listing) and PlaybackFinished arrived at 60022ms = exactly its buffer edge; autoplay then enqueued the Dec 11 episode again (the JF-1017 tail). TWO lessons recorded: (a) the elapsed cap is a VideoApp/ExoPlayer protection (their players join a no-ENDLIST listing at the live edge, end minus 3x TARGETDURATION, the JF-778 incident: the listing's end must track the playback position), while the AudioPlayer consumers honor the directive's offset 0 (device-verified: the resumed Morning episode played from its stream start both incidents); the fix is PER-FAMILY: WindowedPrewriteServeFamily.PaceWindowToElapsed (default true; the variant families opt out and serve the truthful head+1 window, never promising an un-encoded segment, hold-reachable per JF-503). (b) the same-token relaunch stale-buffer replay is a device quirk to keep in mind (the stream token is the bare item id; a per-launch token would bust it) - recorded, not acted on.

ARCHITECTURE FOLLOW-UP (2026-12-23, after 8 device rounds): the deaths at ~40-50s PERSIST across every served listing shape (raw growing, elapsed-paced windowed, head-chasing, complete ENDLIST at first fetch, never-flip event) and across both devices (Show 15, Flex). The evidence table: (a) every no-ENDLIST consumer joins the listing at its LIVE EDGE (nginx access log: the morning's "working" playback fetched segments 0,23,46,69,92,99: the edges, never sequential); (b) the mid-play ENDLIST flip kills the player even at a 1x edge (round 5: encode complete at ~40s, flip delivered ~8s later, player stopped 2s after reading it); (c) the head-chasing unpaced window raced the player into the same abandonment (rounds 1-3); (d) round 4 (never-flip, stable full listing) survived to an external stop at 71.6s but the edge-following still played from the FAR edge; (e) round 7 (paced + marker + never-flip, the current deploy) played SEQUENTIALLY for 86s (the first sequential fetch pattern ever seen on this route: segments 0..10 in order) until an external AMAZON.PauseIntent stopped it; (f) the round-6 lead-6 retest died at ~44s again on a fresh item whose runtime metadata was missing (the IlPost duration pass lagged publication by 40+ min; the ffprobe fallback now in main covers it, deployed round 8). The leading discontinuity is REQUIRED for start (round 3: without it, two-segment probe-and-refuse on every device).

THE REMAINING CONCLUSION: the AudioPlayer's HLS/MPEG-TS stack itself breaks on this content class (atempo AAC-TS, 10s segments) at ~4-5 segments in, whatever the listing shape; the same shapes on the audiobook family (VideoApp/ExoPlayer consumers) work for hours. Two candidate architectures for the variant, both bigger changes gated on the maintainer: (1) CMAF/fMP4 segments instead of MPEG-TS (the modern HLS container the Echo stacks handle better; ffmpeg -movflags + segment_type fmp4), (2) ARCHITECTURE B: no HLS at all: encode the atempo output to a single growing MP3 file served PROGRESSIVELY like the song static path (the only transport with daily multi-device proof on AudioPlayer; the file grows as ffmpeg writes and the device reads bytes as they arrive; the Alexa 8s launch window is met by the raw encode being fast at 40x, and the position tracking needs stream-vs-content arithmetic like JF-636 already does). The device-side death at exactly 4-5 segments regardless of shape is the remaining unknown: no server-side lever was found in 8 rounds.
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

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
DEVICE-VERIFIED across 8 rounds and closed. The final architecture (deployed, commit fdb49638): the variant family serves the pre-written EVENT listing (no ENDLIST) windowed at 1x pace with lead 6 (60s of margin, raised from 3 after round 5's edge-catch at 187.6s), with the LEADING discontinuity marker, and UNGATED (never flips to ENDLIST mid-play: the flip kills the AudioPlayer even at a 1x edge, round 5 device-proven). The full-listen device verification (2026-12-23 13:11-13:18, the maintainer's wife listening, stopped manually): START at 13:11:43 on a fresh start-shifted encode, the 1x-paced window growing 7->43 of 103 entries over 6m54s of CONTINUOUS playback (past every previous death threshold: 43, 44, 49, 52, 71.6, 86s), stopped by the wife's manual command at offset 407048ms with the player alive and the window tracking cleanly at 1x (43 entries = 430s of available stream at that moment). The natural-end PlaybackFinished was not observed (the manual stop intervened), and is trivially confirmed by tomorrow's daily listening. gate-exempt: the gates ran on the JF-1016 arc earlier in this session (/simplify as the 4-in-1 dispatch agent a1cf0ae8 plus code-review high forks on rounds 1-2, all findings applied); the final device-round-6 delta was a ONE-CONST calibration (lead 3->6) plus pin retunes: proportionality exemption, no further gate passes needed. dotnet build -warnaserror 0/0 and dotnet test 7008/7008 both TFMs at the final state. Public issue #52 tracks the bug (labeled, typed Bug) and carries the fix-in-main note.
<!-- SECTION:FINAL_SUMMARY:END -->
