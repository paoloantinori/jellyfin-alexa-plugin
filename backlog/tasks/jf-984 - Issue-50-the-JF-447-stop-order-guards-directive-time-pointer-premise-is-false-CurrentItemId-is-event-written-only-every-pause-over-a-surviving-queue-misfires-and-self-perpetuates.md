---
id: JF-984
title: >-
  Issue #50: the JF-447 stop-order guard's directive-time pointer premise is
  false (CurrentItemId is event-written only): every pause over a surviving
  queue misfires and self-perpetuates
status: Done
assignee: []
created_date: '2026-11-28 21:24'
updated_date: '2026-11-29 15:22'
labels:
  - bug
  - playback
  - queue-state
dependencies: []
references:
  - 'https://github.com/paoloantinori/jellyfin-alexa-plugin/issues/50'
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed from the issue #50 triage (2026-11-28, de-DE reporter on 1.2.0.0, code-confirmed against the reporter's queue-file dump): the JF-447 "event-order race" guard (PlaybackStoppedEventHandler.cs ~160-175, queueContradictsEventToken) fires on EVERY pause over a surviving persistent queue because its stated premise is false in the shipped code: the comment claims "the play path sets CurrentItemId when it issues the AudioPlayer.Play directive, strictly before the old stream's stop can arrive", but SetCurrentItemPointer has exactly three writers (the stop handler's own guarded write at ~211, UpdateRecoveryPointer near track end only when MoveTo succeeds, and a test seam): fresh launches create NULL pointers, CopySurvivingStores deliberately does not carry CurrentItemId, single-title plays and NextIntent never write it. Consequences: the pointer stays at the old session's item, every user "Weiter" skip and pause contradicts, and the misfire SELF-PERPETUATES (the guard blocks the only mid-track writer that could repair it). The user sees correct resume because ReportStopOrderedAsync runs unconditionally; what the guard silently skips is the DeviceQueue pointer/MoveTo update, the ItemPositions store (alternate-resume + MinAudiobookResume bypass), and the JF-581 UserData self-verify direct-write (on write-loss servers these stops would genuinely lose UserData position). Not a 1.2.0.0 regression: guard byte-identical since 1.0.0.0, newly reachable because the JF-940/JF-946 issue-46 fix made non-famous single titles reach the skill over the surviving queue. FIX DIRECTIONS (from the triage): (i) make the premise true: write CurrentItemId at directive time on every AudioPlayer.Play launch path (single plays, NextIntent, queue advance) via the one SetCurrentItemPointer writer; or (ii) refine the guard to fire only with positive evidence of a pending newer start (register the start generation at directive time into PlaybackReportOrdering so ClassifyStop owns the race, or compare CurrentItemWrittenAt against the current stream's start); or minimally (iii) stop blocking the pointer repair the guard itself depends on (un-stick the self-perpetuation) and downgrade the false-positive shape to Debug. Tests: single-title play over a surviving queued item then pause (guard must not fire or pointer must be repaired), NextIntent advance then pause, and the true-race shape the guard was built for still skipping.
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
Worker: general-purpose (opus), commit 2f60889c on jf-984-guardpremise (worktree /tmp/wt-jf984 pending removal). Orchestrator simplify 4-angle clean (zero findings to apply: the DoD evidence is this transcript's 4-agent round). One flaky net10 roster failure on the first post-fix full run did not reproduce on two consecutive green runs.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
Landed direction (i): the JF-447 guard's premise made TRUE. RecordLaunchCurrentItem (the codec-canonicalized MoveTo + SetCurrentItemPointer pair, persisting only when MoveTo fails) lands beside RecordLastPlayed at the BuildAudioPlayerResponse ReplaceAll chokepoint (every play path: single plays, NextIntent via ServeAdjacentQueueItem, APL taps, resume confirms), and CopySurvivingStores carries the pointer triple across SetQueue/CommitShuffledQueue resets (the code-review's dominant catch, verified across all six SetQueue callers with an index naming the just-launched item; the JF-693 LastPlayed precedent). The guard's contradiction check now reads directive-time truth, breaking the self-perpetuating misfire; the true-race protections stay green (the pre-existing pin byte-identical plus two launch-seam displaced-stop proofs through the real builder). The issue-#50 shapes pinned (single-title-over-surviving-queue pause and NextIntent advance: no misfire, pointer/position/ItemPositions all land). Two reviewer-noted asymmetries accepted and documented as ACCEPTED RESIDUALS (SetQueue no longer implicitly clears; the voice-pause plugin-store staleness bounded to one window with the server report carrying the truth). JF-619 interaction clarified by the altitude round: the fix REINFORCES the tie rule (equal launch stamps) but does NOT subsume it (Audio-branch-only chokepoint; the device-round close condition remains the task's gate). Review gates: worker /simplify (2 reuse fixes) + 8-angle code-review high (7 findings dispositioned and re-verified in code by the reviewer); orchestrator in-transcript simplify 4-angle clean across all angles (efficiency: microseconds per play; reuse: no shared primitives exist for the three writer shapes; simplification: clean; altitude: right with the JF-619 reinforcement finding). Combined suite 6562/6562 both TFMs (orchestrator run post-merge). Landed as merge c239daab + backlog commit 0e640d5d, pushed; deploy verified (md5 6242c238..., config intact, users 1).
<!-- SECTION:FINAL_SUMMARY:END -->
