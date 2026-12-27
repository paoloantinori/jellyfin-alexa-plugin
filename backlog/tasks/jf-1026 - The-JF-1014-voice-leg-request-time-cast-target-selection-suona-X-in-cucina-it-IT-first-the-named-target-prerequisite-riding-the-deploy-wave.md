---
id: JF-1026
title: >-
  The JF-1014 voice leg: request-time cast target selection ('suona X in
  cucina'), it-IT first, the named-target prerequisite riding the deploy wave
status: In Progress
assignee: []
created_date: '2026-12-27 06:01'
updated_date: '2026-12-27 06:02'
labels:
  - cast
  - nlu
  - feature
dependencies: []
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The maintainer's go (2026-12-27, 'Fai 1014'): build the request-time cast target selection by voice, the optional leg of the JF-1014 design that never shipped (the shipped JF-1014 round was config-first only: named targets + the default tiers + the PATCH/UI surfaces; the voice slot 'suona X in cucina' was left unbuilt and verified absent from every template). CURRENT LIVE STATE (just changed at the maintainer's ask): all cast bindings cleared (both rows: the Show 15 and the simulator device), the lower tiers empty, CastEnabled still true: the DEFAULT is now local playback on the invoking Echo, verified live (the pink floyd probe answers AudioPlayer.Play + APL with zero cast lines). THE GOAL: an explicit voice opt-in to cast at request time ('suona la musica di X in cucina' casts to the NAMED target; the plain ask stays local), with the named-target prerequisite (the Nest must exist as a NAMED CastTargets entry for the spoken name to resolve: the live CastTargets table is currently EMPTY; the config add of the named Nest target lands with the deploy wave). DESIGN QUESTIONS THE WORKER SETTLES (write the Gate-1/design card BEFORE building): (a) the slot shape: a free-text slot matched at request time against CastTargets in the handler (works on the FIRST ask, any user-defined name) vs a custom slot type vs the DynamicEntities push (turn-2+ only: the JF-96.2 table; a first-ask voice surface probably needs free text + handler-side matching with the fuzzy/phonetic machinery as the fallback); weigh the JF-684 catalog-gate lesson (a catalog-backed type constrains selection: a free-text slot does NOT gate intent selection the same way); (b) the locale scope: it-IT FIRST per the JF-1017 PodcastAdvance precedent (single-locale deliberate, the 16-locale gap tracked on the task, never silently shipped); (c) the twin discipline (JF-965: every new imperative row ships its wrapper twin, a losing twin is dropped and documented); (d) the arbitration risk (the new carrier must not steal the existing music asks: the Gate-1 carriers lookup + the lab A/B per the five-gate protocol). PREREQUISITE CONFIG (lands at the deploy wave, not before the code): the Nest re-added as a NAMED CastTargets entry (e.g. name 'cucina', host 192.168.21.149, kind chromecast, label 'Kitchen Nest') via the validated PATCH; NO binding rows and NO default re-added (the maintainer's just-made local-default stands). The cast transport (JF-1012's pause/stop reaching the receiver) already ships. DoD: the standard checklist; the model change needs the FULL dotnet battery (the model JSONs are embedded resources: never the C# N/A exemption); the live verification rides the deploy wave (the fixture pins red-until-deploy per the standing convention).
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
Dispatched 2026-12-27 to a worker (worktree, branch jf1026-voice-cast-selection) with the design card FIRST (the slot-shape comparison: free-text vs custom-static vs dynamic-entities, the SearchQuery coexistence law constraining the carrier rows), the it-IT-first scope per the PodcastAdvance precedent (the 16-locale gap tracked), the request-time override semantics (no persistence: the plain ask stays local; the JF-1014 terminal rule for unknown names), the threading through the ONE dispatcher resolution site, and the FULL dotnet battery mandated (the model JSONs are embedded resources). The named-target config add (the Nest as 'cucina') and the deploy land with the orchestrator's wave, NOT in the worker branch.
<!-- SECTION:NOTES:END -->
