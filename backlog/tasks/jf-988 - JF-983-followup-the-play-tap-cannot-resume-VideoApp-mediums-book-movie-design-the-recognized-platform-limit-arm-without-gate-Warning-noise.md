---
id: JF-988
title: >-
  JF-983 followup: the play tap cannot resume VideoApp mediums (book/movie):
  design the recognized-platform-limit arm without gate-Warning noise
status: To Do
assignee: []
created_date: '2026-11-29 12:39'
labels:
  - playback
  - device-controls
  - tech-debt
dependencies: []
references:
  - JF-983
  - '48'
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed from the JF-983 final code-review round (finding 1, same-turn landing rule): the hardware Play tap's new sole owner (ResumeIntentHandler) builds VideoApp.Launch responses on the NativeControlsForBooks book-resume arms and fallback 4's movie/episode launch; the JF-983 wire gate correctly strips VideoApp.Launch (banned on the tap class per the live docs), so a play tap on a paused BOOK or MOVIE becomes a compliant-but-silent no-op and the pipeline logs a Warning calling it a handler leg bug when it is a platform-unavoidable shape (there is NO compliant directive that can resume a VideoApp medium: the class allows only AudioPlayer directives). Design needed, not a drop-in: options include (a) ResumeIntentHandler answering a documented compliant empty for VideoApp-medium taps WITHOUT the gate-Warning noise (a recognized-platform-limit arm, like the video-family stop handling), (b) re-checking the live docs for whether the play tap can carry anything on those mediums, (c) deciding the honest user-facing behavior (the tap cannot resume a book: document it next to the JF-564 video-family notes). Also fold in the accepted residual from the same review: the controller's pre-ExecuteAsync raw-Tell paths (signature failure ~316, unlinked account ~359) bypass the wire gate; unreachable for genuine taps today (a real tap carries a valid signature), accepted unless a real shape appears.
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
