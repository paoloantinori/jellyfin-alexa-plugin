---
id: JF-1021
title: >-
  Two stale reality-pins, maintainer calls: "metti pulp fiction" (JF-864 re-pin
  precedent) and the "pausa" row (live PauseKeepsSession=false)
status: Done
assignee: []
created_date: '2026-12-24 16:03'
updated_date: '2026-12-25 00:08'
labels:
  - test
  - decision
dependencies: []
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Two stale reality-pins surfaced by the 2026-12-24 battery triage; both land only on a maintainer call, neither may be edited autonomously. (1) "metti pulp fiction" (it-IT NLU row, expected PlayArtistSongsIntent): deterministic catalog-gate NO_SELECTION, 4/4 probes today; the PlayArtistSongsIntent hypothesis fills musician="pulp fiction" against the JellyfinArtist authority returning ER_SUCCESS_NO_MATCH, the JF-684 selection gate kills the selection; the whole family is dead ("suona pulp fiction", "pleia pulp fiction" read NO_SELECTION too, same run). The library genuinely contains nothing matching "pulp fiction" (live Jellyfin queries: the artist "Pulp" exists; no album, audio, or movie matches), so the gate cannot clear. Recorded history: green on the live skill Dec 4-7 (seven runs, last 20261207-225113-jf1007-postdeploy-live), and green as PlaySongIntent on the lab skill Nov 22 (a different winner: the row is trainer-marginal across models); the death window Dec 7 to Dec 24 contains two it-IT rebuilds plus weekly catalog syncs and no recorded probe inside it, so the death point is unknowable from disk evidence and NOT established as a JF-1017 regression. DECISION: re-pin per the JF-864 "suona matrix" precedent (a comment-recorded skip documenting the library reality, because profile-nlu cannot express a no-selection expectation) or remove the row. (2) The "pausa" e2e row: pins the JF-989 stored-true opt-in shape (speech "Pausa", open session, no reprompt; its comment says "deployment keeps the stored true"), but the live response today is the PauseKeepsSession=OFF shape (empty speech, AudioPlayer.Stop, shouldEndSession=true; observed on the wire from three PauseIntent requests in the diagnostic window) and the live plugin XML reads PauseKeepsSession false (verified read-only 2026-12-24). The flip is not datable from disk: the skill id amzn1.ask.skill.33dfacd5... is unchanged since at least Oct 19, which rules out any config wipe in the window (a wipe mints a new skill id), so the flip came from an explicit config save or a serialization rewrite at some deploy; every DLL hot-swap since Nov 29 is a candidate. USER-FACING IMPACT: the household has lost the open-session pause window the JF-989 note recorded them keeping. DECISION: re-enable the per-user opt-in (config PATCH via the user-skills endpoint, then the row passes unchanged) or re-pin the row to the default OFF shape.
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
RESOLUTION (a) pausa, 2026-12-24: the maintainer answered directly (AskUserQuestion): they did NOT turn it off; the flip was unintended drift. RESTORED by the orchestrator via the partial config PATCH (PATCH /alexaskill/api/config, PauseKeepsSession=true; the XML re-reads <PauseKeepsSession>true), and verified behaviorally: the live e2e pausa rows go green again (run: -k pausa, 2 passed, the open-session shape with spoken Pausa and no reprompt). WATCH recorded for the next DLL hot-swap (the JF-1020 batched deploy): if the flag flips back to false at that deploy, the serializer-rewrite hypothesis is caught in the act; if it survives, a one-off explicit save remains the likely cause. (b) metti pulp fiction: STILL AWAITING the maintainer's re-pin-or-remove call.

Decision recorded 2026-12-24 (maintainer, AskUserQuestion): JF-1020 RECOVER approved (the recommended path); dispatched with the full twin discipline.

RESOLUTION (b) metti pulp fiction, 2026-12-24: the maintainer answered directly (AskUserQuestion): RE-PIN COME SKIP per the JF-864 precedent. LANDED by the orchestrator inline (a single fixture row annotation, no executable change): the row carries a dated comment block documenting the library reality (nothing matches 'pulp fiction'; the JellyfinArtist authority reads ER_SUCCESS_NO_MATCH and the JF-684 gate kills the family) plus skip_reason, with the expected_* fields kept as the record of the shape the row used to guard; the NLU dry-run validates (49 passed, the row excluded from judgment). BOTH HALVES OF THIS TASK ARE NOW RESOLVED.

WATCH RESOLVED (2026-12-25 00:44): the wave-1 DLL hot-swap PRESERVED PauseKeepsSession=true (the config API and the on-disk XML both read true after the deploy, config Users:1 intact). The serializer-rewrite-at-deploy hypothesis is WEAKENED by direct observation: a verified hot-swap did not re-flip the flag; a one-off explicit config save remains the likely cause of the original drift. No further watch needed unless the flag ever flips again, in which case the next hot-swap observation becomes the discriminating datum.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
gate-exempt: both halves resolved by maintainer decisions landed inline; no executable code changed (a live config PATCH and a single fixture-row annotation with its validating dry-run). (a) PAUSA: the maintainer confirmed they did NOT turn PauseKeepsSession off; the flag was restored via the partial config PATCH (PATCH /alexaskill/api/config) and verified behaviorally live (the e2e pausa rows green again, the open-session shape with spoken Pausa); a watch is recorded for the next DLL hot-swap to discriminate the serializer-rewrite hypothesis from a one-off save. (b) METTI PULP FICTION: the maintainer chose the re-pin-as-skip per the JF-864 precedent; the fixture row now carries the dated comment documenting the library reality (nothing matches 'pulp fiction'; the JellyfinArtist catalog gate kills the family deterministically) plus skip_reason, validated by the NLU dry-run (49 passed). The task's framing rule held: neither reality-pin was edited autonomously; both waited on the recorded maintainer calls.
<!-- SECTION:FINAL_SUMMARY:END -->
