---
id: JF-1016
title: >-
  AudioPlayer variant HLS paths (audio-speed + episode-audio) serve a growing
  no-ENDLIST playlist; Echo Show terminates the stream ~50s in (live incident
  2026-12-22)
status: To Do
assignee: []
created_date: '2026-12-22 14:40'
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
