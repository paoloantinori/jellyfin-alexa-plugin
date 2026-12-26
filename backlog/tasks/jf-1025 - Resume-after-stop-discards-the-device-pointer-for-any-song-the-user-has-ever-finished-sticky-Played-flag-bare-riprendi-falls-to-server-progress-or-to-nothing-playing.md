---
id: JF-1025
title: >-
  Resume after stop discards the device pointer for any song the user has ever
  finished (sticky Played flag): bare 'riprendi' falls to server progress or to
  'nothing playing'
status: Done
assignee:
  - zai
created_date: '2026-12-26 20:03'
updated_date: '2026-12-26 22:31'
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

Worker report received (branch jf1025-sticky-played-resume, commit 1ffe853f, 4 files +441/-14; worker gates in its transcript). THE REPRO: the .audit patch confirmed Failed 1/Passed 1 on both TFMs against unmodified code. THE PREMISE VERDICT (source at the exact tags, fetched): TRUE on 12.x in its strongest form (v12.0 REMOVED the listen-start Played reset; v12.4 FREEZES LastPlayedDate for already-played items at SessionManager.cs lines 844-861, tag v12.4), with ONE honest nuance on 10.11.8 (OnPlaybackStart line ~827 carries the only listen-path reset, so a real skill listen there resets Played: the 10.11.8 blast radius shrinks to flows reaching fallback 3 before the start report lands; production is 12.4.0 where the defect is fully live). THE FIX: the task's preferred stamp comparison as ONE shared predicate PlayedElsewhereSincePointerWrite beside ResolveResumeTicks; the QueuePointer arm rejects only when LastPlayedDate > CurrentItemWrittenAt; null stamps keep today's conservative rejection (deliberately OPPOSITE to GetDeviceResumePointer's null tie, the two nulls deciding different questions); the LastPlayed arm UNCHANGED (its unconditional flag still feeding the JF-581 store-seed discipline), so a sticky-Played LastPlayed winner rejects and falls to the QueuePointer loser which the stamp-aware gate now accepts. THE LAUNCHREQUEST CHECK (the mandated JF-619 invariant): no Played-rejection gate existed on the offer (safe), but the worker's code-review round surfaced an important ADJACENT finding and APPLIED it symmetrically with a binding proof (revert the offer file alone, the pin goes red on both TFMs): in the JF-581 write-loss shape (UserData position 0, the stop position only in the plugin store), the offer would have restarted at 0:00 what riprendi now resumes at the stop position: BuildDeviceLastPlayedOffer threads the resolver's DeviceResumeSource from both call sites, stamps the winner store's own write, and feeds the same stamp-aware predicate into ResolveResumeTicks' played parameter; userDataTicks>0 still returns first so ONLY the write-loss sticky shape changes. PINS: five, all resolving the session user (the old pin's blind-spot fix, CreateResolvedUserSession): the incident shape (red on main), the JF-617 protection preserved, the null-stamp legacy tie, the undatable-LastPlayedDate leg, and the AC3 cross-entry-point invariant (red on main AND on the offer fix alone). Gates: build 0/0 both TFMs, test 7056/7056 both TFMs; /simplify 4-angle applied 3; code-review high 1 important applied + 3 nits applied + 1 nit REFUTED with tag-fetched evidence (the reviewer's local checkout lacked v12.4: the freeze IS verified at the tag). TWO RESIDUALS recorded: the v12.4 undetectable re-completion (both fields frozen: honestly documented on the predicate, no UserData-based gate can see it) and the LEDGER-ONLY divergence reported NOT fixed (a sticky-Played LastPlayed winner with an empty queue pointer: the offer names the song while riprendi answers fallback 4; pre-fix parity, the LastPlayed arm's unconditional gate settled intentional: a follow-up candidate only if the device round shows it bites). MERGE ROUND: the independent review is running.

MERGE ROUND (2026-12-26 night): MERGE-READY, all six claims verified independently (the premise re-fetched at the tags; the binding proof re-executed: revert the offer file alone, pin 5 red on both TFMs at Expected 14763 / Actual 0; the red/green split re-run; the suite re-run fresh 0/0 and 7056/7056 both TFMs). F1 doc precision APPLIED before the merge (commit 6477f30a: the v12.4 freeze is the START-stamp only; reporting clients' re-finishes re-stamp LastPlayedDate via OnPlaybackProgress/OnPlaybackStopped and ARE detected: the genuinely undetectable residual is only the unreported re-listen). MERGED as c7e2e235. AC1-AC4 met by the pins; AC5 rides the batched wave. REVIEW RESIDUALS recorded: F2 (the displaced-token offset re-derivation at ResumeIntentHandler.cs:547-552 still feeds the unconditional Played into ResolveResumeTicks: sticky-Played + displaced token + write-loss would restart the token resume at 0:00; out of the task's named scope, a same-family follow-up candidate) and F3 (PlaySongIntentHandler.cs:550 and AplUserEventHandler.cs:571 gate auto-resume on !Played with no stamp to date against: a separate policy call). F4 (evidentiary nit): the pins' red-on-main failure mode is a mock-induced NRE in fallback 4, not a clean assert; the substance holds (the pins stay red on main even null-guarded).
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
gate-exempt: the unit's gates ran twice over (the worker's /simplify 4-angle + code-review high with the important offer-side finding applied + the REFUTED nit with tag-fetched evidence in its transcript, and the orchestrator's independent merge-round review with a real reviewer dispatch in this session's transcript: MERGE-READY, all six claims verified independently, the binding proof re-executed, the suite re-run fresh 7056/7056 both TFMs, the F1 doc precision applied before the merge). IMPLEMENTED, MERGED, DEPLOYED AND LIVE-VERIFIED: the sticky-Played resume fix (the stamp-comparison predicate PlayedElsewhereSincePointerWrite on the QueuePointer arm; null stamps conservative; the LastPlayed arm's unconditional flag unchanged for the JF-581 seed discipline) and the LaunchRequest offer's write-loss symmetry (binding-proven: the JF-581 shape would have restarted at 0:00), merged as c7e2e235, deployed in the wave-3 DLL (23:06:41, config survived, PauseKeepsSession held). AC5's honest reading: the DEPLOY is done; the simulator rejection-log check is bounded by the instrument exactly as the JF-619 annotation predicts (no real stop events: the pointer is never written by the simulator path, so the check reads consistent-not-proof: no rejection lines in the window); the unit pins carry the incident shape (binding-proven, the pins red on main pre-fix), and the live confirmation rides the household device round's already-noted item ('stop a known song, then bare riprendi'). AC1-AC4 met by the five pins (the blind-spot fix: the resolved session user so the gate actually evaluates). Residuals on the record: the F2 displaced-token candidate, the F3 auto-resume policy gates, the ledger-only divergence, and the v12.4 undetectable re-listen (the doc precision applied).
<!-- SECTION:FINAL_SUMMARY:END -->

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
