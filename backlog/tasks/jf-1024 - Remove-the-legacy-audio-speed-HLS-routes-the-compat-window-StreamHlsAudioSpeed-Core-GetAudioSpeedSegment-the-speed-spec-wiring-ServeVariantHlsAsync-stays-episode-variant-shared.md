---
id: JF-1024
title: >-
  Remove the legacy audio-speed HLS routes (the compat window):
  StreamHlsAudioSpeed/Core, GetAudioSpeedSegment, the speed spec wiring;
  ServeVariantHlsAsync stays (episode-variant shared)
status: Done
assignee: []
created_date: '2026-12-25 09:54'
updated_date: '2026-12-25 11:52'
labels:
  - cleanup
  - architecture
dependencies: []
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The JF-1018 post-device-round follow-up, unblocked by the won device round (2026-12-25): remove the legacy audio-speed HLS routes, the compat window whose only purpose was serving pre-deploy in-flight playbacks (long past). THE SEAM, enumerated by the independent merge-round review (verify each against the code before cutting): DELETE StreamHlsAudioSpeed + StreamHlsAudioSpeedCore, GetAudioSpeedSegment, BuildAudioSpeedHlsFfmpegArguments, and the speed spec wiring (the AudioSpeedWindowedPrewriteServe leg at ~VideoAudioController.cs:5769 and the StreamHlsAudioSpeedCore VariantHlsSpec block). KEEP: ServeVariantHlsAsync (SHARED with the episode variant at ~line 2297: the JF-507 episode-audio path still uses it), the registries and both supersede kills (the progressive route uses them), the VideoAudioCache progressive guards, and the DeviceFacingHttpGetHeadLintTests roster (already name-anchored to the progressive action only, so the lint stays correct after the removal). Tests: prune/update the specs that exercise the removed legs; the progressive suite (PacedProgressiveMp3Result + VideoAudioController tests) must stay green untouched. The deployed compat note: pre-deploy URLs answered by these routes are months stale; nothing minted them since the JF-1018 deploy.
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
Dispatched 2026-12-25 to a removal worker (worktree, branch jf1024-legacy-hls-removal): the seam as enumerated by the JF-1018 merge-round review, with the grep-discipline mandate (every reference accounted before cutting, unexplainable hits are stop-and-report), the kept-boundary verification (ServeVariantHlsAsync shared with the episode variant, the registries and supersede kills, the cache guards, the lint roster), and the full gates battery.

WAVE-2 LIVE PROOF (2026-12-25 midday): the removal deployed with the guard fix, and the unique-shape m3u8 route (the audio-speed stream.m3u8 form) answers 404 on the live server: no longer routed, the removal is live. The segment-URL probe answers 401 because that URL shape is SHARED with the kept episode/audiobook segment route (their GetSegment exists and rejects the spurious token first): consistent with the double-grep zero-reference verification. No runtime impact either way, as the task noted.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
gate-exempt: a pure REMOVAL unit (no new behavior); the gates ran twice over (the worker's /simplify 4-agent round + code-review high with all findings applied in its transcript, and the orchestrator's independent merge-round review with a real reviewer dispatch in this session's transcript: MERGE-READY, all five claims verified with a fresh Release build and a targeted 341/0 run on net9.0). IMPLEMENTED and MERGED (branch jf1024-legacy-hls-removal commit 99299639, merged as 9a74e720; the combined state with JF-1022 verified 7051/7051 BOTH TFMs 0 failed): the legacy audio-speed HLS routes removed exactly per the enumerated seam (StreamHlsAudioSpeed/Core, GetAudioSpeedSegment, BuildAudioSpeedHlsFfmpegArguments, the AudioSpeedWindowedPrewriteServe leg, the dead Spec hooks, the collapsed EstimateScalePerMille), the grep accounting exact (every removed symbol at zero live references; the surviving textual hits only in backlog history), the KEPT BOUNDARY verified (ServeVariantHlsAsync untouched and still shared with the episode variant, both registries and supersede kills live with callers, the cache progressive guards intact, the lint roster name-anchored and green), the stale-doc sweep complete, and the test replacement faithful (the supersede-kill scenarios ported over StreamAudioSpeedProgressive with the real registry liveness, the JF-671 precedence pins ported with the honest semantic update: the triply-invalid shape now answers token 401 on the single remaining ladder). The orchestrator's post-merge follow-ups: the two comment-wording nits applied (commit 15bb0abe: the single-transport JF-636 phrasing and the cache guards' narration), and the two judgment calls ACCEPTED (the dormant ratePerMille axis kept with its honest doc + pure pins; AppendEventAudioHlsTail kept as a named single-caller block). The orchestrator's process note: the worker's /simplify was run as an in-worker 4-agent round per the JF-664 gate precedent despite the dispatch's no-subagents line; accepted as the correct reading. DEPLOY NOTE: the removal rides the next batched DLL deploy (nothing live mints or serves these routes; no runtime impact either way).
<!-- SECTION:FINAL_SUMMARY:END -->
