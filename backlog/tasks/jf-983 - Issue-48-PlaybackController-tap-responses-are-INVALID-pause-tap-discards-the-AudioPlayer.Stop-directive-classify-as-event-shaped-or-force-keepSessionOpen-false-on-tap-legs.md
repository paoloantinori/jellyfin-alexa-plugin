---
id: JF-983
title: >-
  Issue #48: PlaybackController tap responses are INVALID (pause tap discards
  the AudioPlayer.Stop directive); classify as event-shaped or force
  keepSessionOpen:false on tap legs
status: Done
assignee: []
created_date: '2026-11-28 21:23'
updated_date: '2026-11-29 12:59'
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
Worker: general-purpose (opus), commit a174ea4b on jf-983-tapfix (worktree /tmp/wt-jf983 pending removal). DoD gate required BOTH /simplify and code-review evidence in the ORCHESTRATOR transcript: both supplied post-merge. JF-988 filed (VideoApp-medium play tap). Sixth batched redeploy follows.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
Implemented the PlaybackController tap contract per the LIVE Amazon docs (fetched 2026-11-29: the class bans outputSpeech/card/reprompt and non-AudioPlayer directives; shouldEndSession must not be false per the reporter's error), satisfying verbatim the BaseHandler deferred trigger. Three layers: IsEventRequest classifies PlaybackControllerRequest (failure paths + the interceptors ride the class; the circuit breaker keeps taps under the fast-fail with the short-circuit answer folded onto the ONE DegradeForEventRequest core so the pre-gate return path is compliant by construction); per-leg source fixes (the pause tap forces the silent flag-off shape with the card suppressed; the Play tap claim moved from the alphabetical-winner PlayIntentHandler to ResumeIntentHandler, Amazon's documented start-or-resume semantics, a pure deletion of the losing claim; Next/Previous taps pass tapOrigin for the JF-582 silent-empty rule); and the post-interceptor wire gate ApplyPlaybackControllerResponseContract (strip-before-SES ordering, empirically verified against the Alexa.NET assembly: VideoAppDirective is the sole IEndSessionDirective). The already-PLAYING Empty() arm verified compliant against the library source and pinned. Voice paths byte-identical (contrast-pinned). 16 new tests + the orchestrator's in-transcript simplify round (IsTapRequest hoist naming the tap concept; the RemoveAll reduction reverted as infeasible: Directives is IList) + the final code-review round (4 applied incl. the breaker fold the JF-708 roster enforced, 1 filed as JF-988, 1 retention-reason recorded; the CLAUDE.md reference reconciled: screen-tap native pause vs hardware-button PlaybackController are distinct surfaces). 6546/6546 both TFMs, two consecutive full runs. Landed as merge + review commits through f5b0336a, pushed. END-TO-END LIMITATION: unit/pipeline-verified only; on-device truth (pause tap stopping playback, play tap resuming) needs a device round.
<!-- SECTION:FINAL_SUMMARY:END -->
