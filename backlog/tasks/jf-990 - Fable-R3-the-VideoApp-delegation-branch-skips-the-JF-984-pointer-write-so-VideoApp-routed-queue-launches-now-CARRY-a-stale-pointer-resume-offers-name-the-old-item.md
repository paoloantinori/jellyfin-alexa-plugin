---
id: JF-990
title: >-
  Fable R3: the VideoApp delegation branch skips the JF-984 pointer write, so
  VideoApp-routed queue launches now CARRY a stale pointer (resume offers name
  the old item)
status: To Do
assignee: []
created_date: '2026-11-29 17:00'
labels:
  - bug
  - playback
  - queue-state
dependencies: []
references:
  - JF-984
  - JF-983
priority: high
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed from Fable's sibling review of the 2026-11-28/29 orchestrator run (reservation R3; its analysis verbatim): the JF-984 directive-time pointer write (RecordLaunchCurrentItem) lands at the BuildAudioPlayerResponse chokepoint, but the NATIVE-CONTROLS VIDEOAPP DELEGATION returns (PlaybackLaunchBuilder, the return of BuildVideoAppAudioResponse) BEFORE RecordLastPlayed/RecordLaunchCurrentItem, so on queue launches ROUTED to VideoApp (album seek-mode JF-625, book with NativeControlsForBooks via AudiobookPlayResolver.ApplyBookPlaybackState, AlbumPlayService:1009) nobody writes the pointer AND the subsequent SetQueue now CARRIES the stale pointer triple of the previous queue where pre-JF-984 it zeroed it. Reader hit (derived from code reading, not yet reproduced): LaunchRequestHandler.ResolveActualLastPlayed (~line 229): the stale token X matches the carried pointer X, the staleness control reads 'not stale', and the bare-open resume offer names the OLD song instead of the just-launched album/book. Pre-JF-984 the shape 'X already stopped, then a VideoApp queue launch' saw a NULL pointer and offered the right item. FIX DIRECTION (Fable's smallest): write or CLEAR the pointer on the VideoApp delegation branch too (a clear is honest: the delegation branch has no AudioPlayer queue identity to advance; JF-984's own true-premise doctrine says directive-time writes belong on every launch path, and the VideoApp path is a launch). TESTS: the pin Fable demands: single 'X stopped, VideoApp queue launch of album/book, SetQueue, bare open' asserting the resume offer names the LAUNCHED item (or the pointer is null/cleared); keep the existing carry pins green (the Audio-path carry is the JF-984 win and must survive).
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
