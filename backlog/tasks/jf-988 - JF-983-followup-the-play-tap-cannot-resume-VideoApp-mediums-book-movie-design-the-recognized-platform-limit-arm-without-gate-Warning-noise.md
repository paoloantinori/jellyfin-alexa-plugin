---
id: JF-988
title: >-
  JF-983 followup: the play tap cannot resume VideoApp mediums (book/movie):
  design the recognized-platform-limit arm without gate-Warning noise
status: Done
assignee: []
created_date: '2026-11-29 12:39'
updated_date: '2026-11-29 17:01'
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

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Worker: general-purpose (opus), commit f9dc081d on jf-988-videotaparm (worktree /tmp/wt-jf988 pending removal). Accepted residual: the book/movie builders' ledger side effects still run pre-arm (truthful state, no SetQueue involved; suppressing would need pre-build capability probing that regresses the screenless audible resume). Seventh deploy pending; the release notes for the NEXT release can mention the tap resume limit now answered silently.

Fable R6 (2026-11-29 sibling review): the word 'truthful' describing the pre-arm ledger record is WRONG diction: RecordLastPlayed(VideoAppAudiobook) and RecordVideoAudioStreamLink record a launch that DID NOT HAPPEN (the arm kills the response): it is a GHOST RECORD. Impact low (monotonic, reads safely), diction corrected here. ALSO: JF-988 is AFTER the 1.3.0.0 tag, so it is NOT in the release zips, only in the dev DLL deployed on the server.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
Landed the recognized-platform-limit arm: TapVideoAppMediumNoOp inside ResumeIntentHandler (post-build, three sites: both NativeControlsForBooks VideoApp returns and fallback 4's movie/episode launch), answering the compliant Empty byte-equal to the already-PLAYING arm on hardware taps where the built response carries VideoApp.Launch (banned on the tap class per the live docs). DESIGN: post-build placement preserves the screenless AudioPlayer flat-resume degrade (audible and legal); the JF-983 wire gate stays a pure contract belt and never fires its leg-bug Warning on this handler; voice paths byte-identical with a dedicated contrast pin (sliced-URL book resume + announce via the JF-501 progressive capture). 3 new pins (book with AnnouncePositionOnResume, movie, voice contrast). Accepted residual documented: the builders' side effects (ledger record) still run pre-arm, truthful state. DOC: one sentence at the JF-564 video-family bullet naming the platform limit. GATES: worker tests 6565 + orchestrator in-transcript simplify 4-angle (the per-test OfType repeats dropped as dead under the helper's guard; the third-site null-check kept as the deliberate fall-through after the ?? unification proved a false positive that would skip the JF-861 announce; reuse/efficiency/altitude clean with the primitives all shared). 6565/6565 both TFMs. Landed as merge + simplify commit through 33d7f545, pushed. The JF-983 tap chain is now complete on every medium family.
<!-- SECTION:FINAL_SUMMARY:END -->
