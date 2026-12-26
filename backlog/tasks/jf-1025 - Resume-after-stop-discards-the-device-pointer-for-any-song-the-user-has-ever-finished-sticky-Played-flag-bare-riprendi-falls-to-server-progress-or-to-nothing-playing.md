---
id: JF-1025
title: >-
  Resume after stop discards the device pointer for any song the user has ever
  finished (sticky Played flag): bare 'riprendi' falls to server progress or to
  'nothing playing'
status: In Progress
assignee:
  - zai
created_date: '2026-12-26 20:03'
updated_date: '2026-12-26 20:05'
labels:
  - resume
  - bug
dependencies: []
references:
  - >-
    backlog/tasks/jf-619 -
    Resume-truth-source-divergence-LaunchRequest-offer-reads-LastPlayedItemId-while-ResumeIntent-reads-queue-CurrentItemId-so-one-device-can-offer-two-different-resumes.md
  - Jellyfin.Plugin.AlexaSkill/Alexa/Handler/Intent/ResumeIntentHandler.cs
  - Jellyfin.Plugin.AlexaSkill.Tests/Handler/PauseResumeStateTests.cs
  - .audit/jf619-played-song-resume-repro.patch
priority: high
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Found 2026-12-26 by the fable consult session while probing JF-619 on the live simulator, then CONFIRMED with a unit repro (not a device observation).

THE DEFECT. ResumeIntentHandler fallback 3 (the device resume pointer, ResumeIntentHandler.cs around lines 278-310) computes `playedElsewhere = pointerData?.Played == true` and rejects the candidate whenever it is true, BEFORE the queue pointer's own position is considered. For music, Jellyfin's Played flag is sticky: it is set the first time a track is finished and never cleared by a later partial listen. So for any song the user has completed at least once in the past, the post-stop one-shot resume (null AudioPlayer token, null session item, the exact JF-617 incident shape of 2026-09-22) throws away the device pointer that PlaybackStopped saved seconds earlier and falls to fallback 4, the server-side progress query. Outcome: an unrelated in-progress item is launched, or 'nothing playing' is spoken when there is none. This is the incident class JF-617/JF-619 were built to close, still open for the most common music case (songs the household already knows).

EVIDENCE.
1. Unit repro, run on main at 22b1fece in a throwaway worktree (net10.0): the theory `Scratch_StoppedSong_PostStopOneShot_PlayedFlag` is the existing `ResumeIntent_FallsBackToDeviceQueue_WhenTokenAndSessionItemAreBothNull` shape (queue pointer at 14763 ms, empty context, session with empty PlayState) plus a resolvable session user and a UserItemData stub. With Played=false it PASSES (AudioPlayer.Play, the queue item's token, offset 14763). With Played=true, PlayCount=1, PlaybackPositionTicks=0 it FAILS: no AudioPlayer.Play for the queue item. Result line: Failed 1, Passed 1, Total 2. The patch is saved at .audit/jf619-played-song-resume-repro.patch (git-ignored, apply with git apply).
2. Why the existing pin never caught it: that test leaves session.UserId unresolved, so queueUser is null, pointerData is null and the Played gate is never evaluated.
3. Live simulator, minix, loaded DLL of 2026-12-25: every ResumeIntent on a fake device logged 'device resume candidate ... rejected (marked played elsewhere)' for both arms and then 'using server-side progress fallback: item=Il cappello parlante ... position=10m 44s', launching that unrelated episode. The two probe songs carry Played=true, PlayCount=1 for the plugin's Jellyfin user, last played 2026-05-09 and 2026-06-24. Caveat stated honestly: in the simulator the pointer ticks were 0 as well, so the live run alone would not have proven the defect; the unit repro with ticks > 0 does.

WHAT THE GATE WAS FOR. JF-617's hardening added it because the queue pointer has no aging: an item finished later on another client must not be resumed from a stale device position. That intent is sound for episodes, movies and books. It is wrong as an unconditional test for Audio, where Played says nothing about whether the item was finished after the device stopped it.

FIX DIRECTION (the implementer decides; state the choice in the notes). Preferred: make the gate mean what its name says, 'finished elsewhere SINCE the device stop'. On the QueuePointer arm, reject on Played only when the user data's LastPlayedDate is NEWER than the pointer's write stamp (queue.CurrentItemWrittenAt, which JF-619 already records; null stamps keep today's behavior). Minimal alternative: exempt BaseItemKind.Audio from the Played rejection on the QueuePointer arm. Either way the LastPlayed arm goes through DeviceQueueManager.ResolveResumeTicks with the same playedElsewhere flag, and the LaunchRequest offer (LaunchRequestHandler, BuildDeviceLastPlayedOffer and ResolveActualLastPlayed) must be checked for the same gate: JF-619's invariant is that both entry points name the same item, so a fix applied to one chain only reopens the divergence.

OUT OF SCOPE. No interaction-model change, no locale strings. Real-device confirmation is not required to merge (the unit shape is the incident shape), but the JF-619 device round should include 'stop a known song, then bare riprendi'.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A unit test with the post-stop one-shot shape (null token, null session item, queue pointer ticks > 0, resolvable session user) and UserItemData Played=true for an Audio item resumes the queue item at the pointer position; the test fails on main at 22b1fece and passes after the fix
- [ ] #2 The JF-617 protection is preserved and pinned: an item genuinely finished on another client AFTER the device stop is still not resumed from the stale device position
- [ ] #3 The LaunchRequest resume offer and bare ResumeIntent name the same item for the Played=true song shape (the JF-619 cross-entry-point invariant), pinned by a test
- [ ] #4 The existing pin ResumeIntent_FallsBackToDeviceQueue_WhenTokenAndSessionItemAreBothNull is strengthened or twinned so the Played gate is actually evaluated (a resolvable session user)
- [ ] #5 Deployed to minix and the simulator sequence play, resume on one fake device no longer logs the played-elsewhere rejection as the reason a just-launched song is skipped
<!-- AC:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Dispatched 2026-12-26 (HIGH priority, parallel with the in-flight JF-1023: disjoint code areas) to a fix worker (worktree, branch jf1025-sticky-played-resume): reproduce first from the saved repro patch (.audit/jf619-played-song-resume-repro.patch, the Failed 1/Passed 1 proof), verify the flagged premise against the Jellyfin source at the exact tag (a later partial listen must not reset Played, with file/line evidence), implement the task's preferred fix (the stamp comparison: reject on Played only when LastPlayedDate is newer than the pointer's write stamp, null stamps keeping the legacy tie; the Audio-exempt alternative only if the stamps prove unsound), check and fix the SAME gate symmetrically on the LaunchRequest offer (the JF-619 invariant), and upgrade the existing pin's blind spot (session.UserId unresolved: the new pins resolve the user so the gate is exercised: the incident shape green post-fix, the gate's real rejection still held, the null-stamp tie unchanged). No interaction-model or locale changes in scope.
<!-- SECTION:NOTES:END -->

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
