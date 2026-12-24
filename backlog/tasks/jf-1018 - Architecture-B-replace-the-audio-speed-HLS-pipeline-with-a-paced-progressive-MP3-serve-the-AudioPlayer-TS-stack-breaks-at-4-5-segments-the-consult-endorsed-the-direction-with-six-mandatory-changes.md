---
id: JF-1018
title: >-
  Architecture B: replace the audio-speed HLS pipeline with a paced progressive
  MP3 serve (the AudioPlayer TS stack breaks at 4-5 segments; the consult
  endorsed the direction with six mandatory changes)
status: In Progress
assignee: []
created_date: '2026-12-23 21:30'
updated_date: '2026-12-24 15:05'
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
<!-- SECTION:NOTES:END -->
