---
id: JF-983
title: >-
  Issue #48: PlaybackController tap responses are INVALID (pause tap discards
  the AudioPlayer.Stop directive); classify as event-shaped or force
  keepSessionOpen:false on tap legs
status: To Do
assignee: []
created_date: '2026-11-28 21:23'
updated_date: '2026-11-29 08:17'
labels:
  - bug
  - playback
  - device-controls
dependencies: []
references:
  - 'https://github.com/paoloantinori/jellyfin-alexa-plugin/issues/48'
priority: high
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed from the issue #48 triage (2026-11-28, es-US reporter on 1.2.0.0 Jellyfin 12.4, screenless Echo Dot, code-confirmed with the reporter's ExceptionEncountered log): the hardware tap-pause sends PlaybackController.PauseCommandIssued; PauseIntentHandler routes it through the plain pause arm (PauseIntentHandler.cs ~168-175) and answers BuildPauseResponse(_config.PauseKeepsSession, locale), which with the default true carries OutputSpeech AND ShouldEndSession=false; Amazon rejects the WHOLE response for that request class with INVALID_RESPONSE naming exactly those two properties ("Response may not contain an outputSpeech, Response may not have shouldEndSession set to false"), discarding the AudioPlayer.Stop directive, so the tap changes nothing. Present since 1.0.0 (a0cae17c); never seen in the maintainer household because the Echo Show screen-tap pauses natively with no request. The BaseHandler.cs ~701-707 comment explicitly deferred classifying PlaybackControllerRequest as an event request until Amazon documented the rule for that class: this issue is that trigger firing (Amazon's error text is the empirical documentation). FIX SHAPE (from the triage): minimal = force keepSessionOpen:false on the tap leg (the JF-482 open-session rationale is follow-up VOICE commands, meaningless for a tap); broader per the revisit note = classify PlaybackControllerRequest in the event-aware degrade (or a response sanitizer) and sweep ALL command legs (Pause, Play/Resume incl. resolving which handler wins the Play tap between ResumeIntentHandler ~87-93 and PlayIntentHandler ~40-42, Next, Previous via ServeAdjacentQueueItem) for outputSpeech/shouldEndSession=false. Check the live Amazon docs for the documented PlaybackController response contract in the fix task; also review ResumeIntentHandler ~111-115's ResponseBuilder.Empty() on already-PLAYING (the likely shape after a failed pause tap). Tests through HandleAsync with a PlaybackControllerRequest asserting no OutputSpeech and ShouldEndSession != false; end-to-end truth needs the hassio device-test delegation (neither simulate-skill nor the plugin Simulator can send PlaybackController requests). Immediate workaround for reporters: uncheck PauseKeepsSession in settings. Keep the eventual issue reply consistent with issue #49's (same flag, different path: #49 is the voice-side window, working as designed).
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
2026-11-28 23:29 Rome reporter follow-up (comment 7246766277): the workaround (PauseKeepsSession off) CONFIRMED effective on hardware (reporter: "It effectively solves the pause."). The intermittent resume-tap failure recurred once then stopped, with "no error in the console; it just didn't play anything after successfully registering the request": consistent with the already-PLAYING Empty() arm hypothesis (after a FAILED pause tap the stream keeps playing, so the resume tap lands on the no-op branch: empty response, no directive, no error; once the pause tap works, resume works). The reporter enabled the now-playing announcement but cannot trigger it on a Dot; no further log available unless it recurs. Fold the Empty()-on-PlaybackController shape into the fix sweep: an empty response on that request class is at minimum a silent no-op (the tap does nothing), possibly invalid like its siblings.
<!-- SECTION:NOTES:END -->
