---
id: JF-1024
title: >-
  Remove the legacy audio-speed HLS routes (the compat window):
  StreamHlsAudioSpeed/Core, GetAudioSpeedSegment, the speed spec wiring;
  ServeVariantHlsAsync stays (episode-variant shared)
status: In Progress
assignee: []
created_date: '2026-12-25 09:54'
updated_date: '2026-12-25 09:55'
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
<!-- SECTION:NOTES:END -->
