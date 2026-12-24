---
id: JF-1021
title: >-
  Two stale reality-pins, maintainer calls: "metti pulp fiction" (JF-864 re-pin
  precedent) and the "pausa" row (live PauseKeepsSession=false)
status: To Do
assignee: []
created_date: '2026-12-24 16:03'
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
