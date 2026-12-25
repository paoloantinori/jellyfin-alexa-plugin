---
id: JF-1000
title: >-
  it-IT genre path unreachable by voice in NLU competition (SearchQuery genre vs
  free-text song): map real reach, then a carrier that wins, verified with
  profile-nlu before any device ask
status: Done
assignee: []
created_date: '2026-12-01 20:29'
updated_date: '2026-12-25 00:07'
labels:
  - nlu
  - search
  - i18n
dependencies: []
references:
  - JF-997
  - JF-994
  - JF-642
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed 2026-12-01 from the JF-997 device-round preparation: the genre constructive-suggestion arm is live and verified (simulator + unit tests), but reaching PlayByGenreIntent BY VOICE on it-IT could not be done with ANY test phrase. profile-nlu evidence (development stage, it-IT): "suonare la musica pippoxyz" -> PlayMoodMusicIntent; "suonare pippoxyz" -> no selection (considered radio/song/mood); "mettere genere pippoxyz" and "suonare genere pippoxyz" -> PlaySongIntent with the free-text song slot eating "genere pippoxyz"; real words too: "suona liscio" -> none, "riprodurre gospel" -> PlaySongIntent, "metti blues" -> PlayArtistSongsIntent, "suona la musica liscio/klasik/disco" -> PlayMoodMusicIntent. Structural cause: the it-IT genre slot is AMAZON.SearchQuery, so the "Suona {genre}" samples compete head-on with PlaySong's free-text song slot, and the genre path only wins where entity resolution already has a strong match (dynamic-entities genre vocabulary at turn 2+, or the catalog-backed shapes in other locales).
SCOPE: (1) map how PlayByGenre is reached TODAY on it-IT by real usage (the miss-logging now measures it: check the Skill miss log lines for NotFoundGenre over the next days; if real users reach it, capture the phrase shape from the logged slots); (2) determine whether it-IT needs a dedicated genre carrier that beats the competition (e.g. a catalog/dynamic-backed genre type like ja-JP's GenreType, or a noun-carrier verified with profile-nlu BEFORE any device ask; respect the JF-642 deferred decision on genre slot types for the other 16 locales); (3) same-day verification loop: profile-nlu on candidate tails until one selects PlayByGenre with the slot filled, only then a device round. Related: the JF-994 miss logging is the measurement layer; the nlu-debug-protocol gates any model change.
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
Dispatched 2026-12-24 (resume session) to an investigation worker (worktree, branch jf1000-genre-reach): Phase 1 the Gate-1 sample inventory + Gate-2 live state + the recorded reach battery with considered sets; Phase 2 the Gate-5 card BEFORE any lab arm, candidates on the LAB skill only (never the live skill), A/A per Gate 4, the winner landing as template+model+fixture+mirror changes in the branch with the twin discipline, STOP before any live deploy/rebuild (batched by the orchestrator). Slot-type swaps are out of scope (parked decision class); the goal is a carrier that wins SELECTION per the JF-642 lesson.

PHASE 2 COMPLETE (2026-12-24 night, the lab slot per the arbitration): the six-battery card ran clean end to end. VERDICT: H1 sample-gap survives on ALL THREE arms (each family flips exactly its own probes green, every routed sentinel identical, A/A noise floor zero, control-first/control-last agree; two transient-SMAPI-500 corpus rows disclosed as transport, not routing); H2 free-text dominance REFUTED (the anchored bare-infinitive rows beat the PlaySong free-text steal); H3 refuted. LANDED: family A only, the minimal-change completion of the existing anchored 'genere' family (5 template rows + the regenerated model + 5 bare-tail RED-UNTIL-DEPLOY fixture pins + the mirrors regenerated, commit c41bf52d on branch jf1000-genre-reach, worker gates green: build 0/0 and test 7051/7051 both TFMs, validators at baseline). ARMS B AND C NOT LANDED (both won cleanly but mint new carriers): the land-or-drop call is the maintainer's, filed as JF-1023 with the full evidence pointers (the committed card carries both arms' row lists and run ids). The SearchQuery slot-type escalation proved UNNECESSARY on this evidence (carriers win selection inside the parked decision). The merge-round review is running; then the batched deploy+rebuild carries the JF-1000 model WITH the JF-1020 fix (both red-until-deploy pin sets go green on the same rebuild), the nlu-verify live wrapper battery, and the maintainer's device ask is unblocked after it: the shape the landing repairs is the wrapper one-shot 'chiedi a mia collezione di mettere genere jazz' (verify with simulate-skill + a profile-nlu control per the locale-routing-probe discipline, then the device).
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
gate-exempt: the unit's scope is NLU investigation + template/fixture landing (no C#); the gates ran as the worker's own /simplify + code-review high (its transcript) plus the orchestrator's independent merge-round review (a real reviewer dispatch in this session's transcript, MERGE-READY with every load-bearing claim reproduced from the run artifacts and the committed model proven byte-identical to the lab-verified armA model), with all six evidence-precision nits applied before the merge. SCOPE COMPLETE: (1) the real-reach map (live, recorded, every row 4/4 stable: the genre path was reachable only through the anchored imperative rows; the one-shot tails stolen by PlaySong's free-text row; the mood/radio/song competition mapped with considered sets); (2) the winning carrier determined under the five-gate protocol (a Gate-5 card with three rival hypotheses and three one-variable arms; H1 sample-gap survives all three arms, H2 refuted, H3 refuted; the minimal-change family A landed: five template rows completing the existing anchored family, five bare-tail fixture pins, the regenerated model, the mirrors); (3) the profile-nlu verification loop DONE: after the 2026-12-25 wave deploy + it-IT rebuild, the full-corpus live battery reads 0 expectation failures (run 20261225-004755-wave1-postdeploy-verify, 313 rows, build_etag captured), with every genre pin green, the JF-585 anchors and the PodcastAdvance sentinels stable, and the two negative controls at their exact pre-rebuild shapes (the not-landed B and C families keep their steals: the minimal landing proven). Arms B and C (both lab-proven, both minting new carriers) are the maintainer's land-or-drop call, filed as JF-1023. The SearchQuery slot-type escalation proved unnecessary on this evidence. The device round (the wrapper one-shot 'chiedi a mia collezione di mettere genere jazz') is the standing follow-up, unblocked by this landing, per the task's own only-then-a-device-round sequencing.
<!-- SECTION:FINAL_SUMMARY:END -->
