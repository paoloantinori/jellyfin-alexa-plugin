---
id: JF-1018
title: >-
  Architecture B: replace the audio-speed HLS pipeline with a paced progressive
  MP3 serve (the AudioPlayer TS stack breaks at 4-5 segments; the consult
  endorsed the direction with six mandatory changes)
status: In Progress
assignee: []
created_date: '2026-12-23 21:30'
updated_date: '2026-12-24 17:04'
labels:
  - podcast
  - architecture
dependencies: []
references:
  - 'https://github.com/paoloantinori/jellyfin-alexa-plugin/issues/52'
  - claudedocs/research_alexa-audioplayer-hls-stalls_2026-12-23.md
  - >-
    backlog/tasks/jf-1016 -
    AudioPlayer-variant-HLS-paths-audio-speed-episode-audio-serve-a-growing-no-ENDLIST-playlist-Echo-Show-terminates-the-stream-~50s-in-live-incident-2026-12-22.md
priority: high
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The final architecture decision for podcast playback at non-1x speeds, after 8 device rounds proved that the Echo AudioPlayer's HLS/MPEG-TS stack breaks at 4-5 segments on every listing shape (full evidence table and the research report are linked). The independent consult (fresh session, full evidence review) returned ENDORSE-WITH-CHANGES: the direction (progressive paced MP3, no HLS) is right, and these SIX changes are mandatory before/while building:

1. PACE THE SERVE: never burst the file at 40x encode speed. Serve at ~1x content bitrate with an initial burst head-start of a few tens of seconds (the Alexa 8s launch window), then throttle; the write head must always lead the paced read, never exposing a premature EOF (the EOF-as-end-of-stream failure is the same class as device round 1's 60s buffer-edge finish).
2. RANGE AND HEAD EXPLICITLY on the growing file: a Range request past the write head must block-wait, never 416; HEAD must be implemented (project memory: Echo HEAD-probes stream URLs, a GET-only route dies with 405 and zero logs). Length story: no Content-Length (radio-style, plausibly fine on Echo) vs chunked: decide and probe deliberately; if Alexa proves to need a length, the (item, rate) cache of change 5 makes repeat plays a complete static file.
3. PROXY LAYER CHECK (the consult's new finding, partially verified on minix): nginx-proxy-manager's jellyfin host (proxy_host/20.conf) already has proxy_buffering off, but proxy_read_timeout is UNSET (nginx default 60s). For the new paced route set it high (e.g. 300s+); and note the existing HLS deaths at 40-70s are suspiciously close to that default: when implementing, verify whether the old HLS failures were partly proxy-caused.
4. FLUSH AT MP3 FRAME BOUNDARIES at the write head; never emit a truncated final frame except at true EOF.
5. CACHE COMPLETED ENCODES PER (ITEM, RATE): a finished encode is a plain static MP3 (the only transport with daily multi-device proof); first play rides the paced growing serve, every subsequent play is the proven static shape; also de-risks change 2 and gives an A/B probe design (cached static vs live growing, same episode).
6. MEASURE, DON'T ASSUME: the 40x figure is AAC-measured; verify libmp3lame ~192k stereo holds well above ~1.2x realtime on minix before pinning the launch budget (the paced design tolerates slower encodes but the margin must be measured). Keep the JF-636 stream-vs-content offset arithmetic and a per-launch stream token (round 1's same-token stale-buffer replay quirk). The ffprobe fallback for runtime-less fresh episodes (in main) sizes the paced serve.

Design questions resolved by the consult: publish-time pre-encoding is the wrong layer (rate is per-request, resume bakes seek into the encode start, and it crosses the IlPost plugin boundary); the useful residue is the encode cache of change 5. fMP4 was ranked down: unverified on Echo AudioPlayer and it keeps the broken playlist model.

Scope: the audio-speed route (all non-1x rates) replaces its HLS pipeline; the episode-audio variant (JF-507 screenless video audio) MAY follow if this proves out. Rate 1000 (normal speed) keeps the static proxy path (proven daily, no change).

DoD note: items 6/7/8 of the standard checklist are N/A when no interaction model changes; the paced serve needs its own unit tests (Range past write head, pacing throttle, frame-boundary flush) plus a live device round on the Flex.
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
Orchestrator dispatch started 2026-12-24 (resume session after clear). Execution order per the maintainer: point 6 (libmp3lame ~192k stereo measurement on minix, well above 1.2x realtime) runs BEFORE any code; the worker stops and reports if it does not hold. Implementation per the consult's six mandatory changes. Parallel workstream: the three JF-1017 battery tails. Side finding this session: CI on main is red since 2026-12-23 (validate-backlog orphan on jf-1017 + validate-models elicit checker); being fixed inline before any push.

CI red resolved (2026-12-24): the bookkeeping+fix push 6d3465c9 went green (run 51610004518, success), ending the 7-run red streak on main that had been failing on the JF-1017 raw-tail orphan in both validate-backlog and the tests/scripts orphan guard; the five Chromecast arc task files (jf-1011..1015) are committed in the same push. Main is unblocked for this task's merge round.

Worker report received (branch jf1018-archb-paced-mp3, commit ee5dfa64; worker gates ran in its transcript). PHASE 0 MEASUREMENT (the point-6 gate, PASSED decisively): ffmpeg inside the jellyfin container (/usr/lib/jellyfin-ffmpeg/ffmpeg, 8.1.3-Jellyfin, libmp3lame enabled), real pipeline shape (the JF-1016 incident's own item 8a803f74 via the localhost static proxy input the plugin uses; ffprobe duration=1488.50s, the ~24:48 VBR ~191kbps content). Four timed runs: atempo=1.5 wall 12.77-12.79s = 116.5x realtime (3 runs, byte-identical output 23,864,522); atempo=0.7 wall 26.81s = 55.5x content-realtime (worst run; output-space throughput ~79x is constant across rates, wall scales with OUTPUT duration at fixed bitrate). Byte arithmetic verified by the orchestrator: 992.3s output x 24000 B/s = 23.8MB and 2126.4s x 24000 B/s = 51.0MB, matching the observed files. Worst measured margin ~55x vs the 1.2x bar. The burst constant (45s of output) cites these numbers.

IMPLEMENTATION (all six changes; 16 files +2452/-98): the new GET+[HttpHead] route ~/alexaskill/api/audio-speed/{itemId}/{ratePerMille}/audio.mp3 on VideoAudioController.SpeedMp3.cs with the JF-671 validation ladder and the JF-309 signed token; PacedProgressiveMp3Result.cs (burst-then-throttle, frame-boundary flush, Range block-wait never 416, no Content-Length on the growing serve, HEAD headers-only hoisted above the ffprobe, monotonic per-serve clock); the completed-encode cache (.part atomic rename to speed.mp3, static PhysicalFile replays with real Content-Length, sweep/stub-cleanup spare progressive generations); PlaybackLaunchBuilder mints a fresh |launch:N token unconditionally on every rate != 1000 directive (the round-1 stale-buffer replay quirk); JF-636 arithmetic untouched; legacy m3u8 routes kept as a compat window (removal is the post-device-round follow-up). Worker code-review round: 7 findings, 6 applied (F1 the UTC-midnight clock wrap, F2 the 503-in-the-rename-window, F3 HEAD-pays-ffprobe, F4 liveness soundness, F5 the 6h unknown-duration ceiling, F7 the rename log race), F6 recorded (the live-Range 206 end-bound overclaim: closing at the visible head would be the premature-EOF class; strict-client behavior is device probe item 1). Gates: build -warnaserror 0/0 both TFMs; dotnet test 7045/7045 BOTH TFMs (baseline 7022, +23 tests, run 3 times); validate_versions + voice-reference PASS. NGINX (read-only finding): the jellyfin proxy host has proxy_buffering off and NO proxy_read_timeout (nginx default 60s); the old HLS deaths are NOT consistent with the 60s default as cause (inter-read idle bound vs the ~10s poll pattern; round-7 ran 86s through the same proxy), but the NEW paced route's block-waits could idle upstream reads, so proxy_read_timeout 300s on the jellyfin host is the RECOMMENDED defensive change, routed to the maintainer (server config, not code). MERGE ROUND: an independent combined review pass is running; deploy + device round follow per the checklist.

Merge round (2026-12-24, independent review, opus): MERGE-BLOCKED on three contained findings, handed back to the author worker the same turn (resumed via SendMessage with the exact specs). B1: the segment between RegisterAndMarkEncodeActive and RegisterLiveSpeedEncode (SpeedMp3.cs:355-369) is unguarded; an exception there strands the generation mark (permanent same-key 503 until restart) with an unowned ffmpeg holding a gate slot; the legacy core guards exactly this window (VideoAudioController.cs:2928-2950) and the fix mirrors that try/catch. B2: .part-only directories are invisible to the sweep (validity gate requires stream.m3u8 or speed.mp3) and spared by cleanup; supersede kills, nonzero-exit, and stall kills leave dead .parts (~86MB/hour content each) reclaimable only by a fresh same-key encode; a regression class vs main (legacy debris was sweep-visible); fix: count .part-carrying dirs in the sweep collection (pins protect live ones) or reap dead .parts post-encode, and fix the inverted transient-root comment. B3: the first-frames success bar (full 45s burst within 10s = a 4.5x output-realtime floor) is 9x tighter than the legacy one-segment-in-20s bar; under a >10s source stall it kills a healthy encode and 500s the launch, defeating the design's own slow-writer tolerance; fix: at deadline, serve anyway if the process is alive and any complete frames exist, kill only on zero bytes, PLUS the pinning test for the chosen shape (the arm is unexercised today). VERIFIED BY THE REVIEW: the six mandatory changes all satisfied, F1-F7 all genuinely in (per-serve monotonic clock, completed-cache re-probe, HEAD-above-probe, registry-first liveness, 6h ceiling, byte-count-before-move), the invariants intact (no skill-response byte-shape drift, JF-299/JF-387 untouched, ConfigureAwait everywhere, encode-gate semantics untouched), the compat window real (legacy routes intact, no launch mints them, clean removal seam enumerated), test quality genuine (fake ffmpeg injected, no latency asserts, lint roster name-anchored), and a clean rebuild both TFMs plus targeted runs 69/69 + 141/141. F6 ADJUDICATED: recorded-not-applied was RIGHT (closing at the declared end would reproduce the round-1 premature-EOF class; no cheap change reduces the overclaim; the device probe is the arbiter, with the 200-for-Range-past-head sibling folded into the same probe item). RECORDED non-blocking: N1 the completion-race FileNotFoundException logged as a Debug mid-write (self-heals), N2 the GET-on-completed-runtime-less ffprobe cost (optional reorder handed to the worker), N3 the duplicated output-seconds arithmetic (a one-helper consolidation), N4 the unexercised arms (stuck-mark refusal, growth-watch fallback, stall kill, ceiling expiry) as follow-ups.
<!-- SECTION:NOTES:END -->
