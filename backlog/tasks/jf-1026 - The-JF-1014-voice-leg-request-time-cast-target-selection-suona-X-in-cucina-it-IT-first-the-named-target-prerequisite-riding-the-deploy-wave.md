---
id: JF-1026
title: >-
  The JF-1014 voice leg: request-time cast target selection ('suona X in
  cucina'), it-IT first, the named-target prerequisite riding the deploy wave
status: In Progress
assignee: []
created_date: '2026-12-27 06:01'
updated_date: '2026-12-27 08:34'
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

Worker report received (branch jf1026-voice-cast-selection, commit 23308a8a; worker gates in its transcript). THE DESIGN CARD committed BEFORE the arms: the slot shape is a FREE-TEXT custom STATIC slot type named CastTarget (20 generic Italian room words as training guidelines, the SongTitle precedent), handler-side matching (exact via FindCastTargetByName, then fuzzy at the auto-play-grade bar composed with the user threshold); the constraint evidence: the names are per-install admin data (a pre-populated static is impossible for a first ask), the play responses are session-ending (JF-299: NO turn 2, so DynamicEntities is rejected even as secondary), the SearchQuery coexistence law blocks PlayByGenreIntent entirely (its genre slot IS SearchQuery: the genre gap RECORDED, not silently skipped), and a catalog-backed type would gate selection (JF-684). THE MODEL: 30 it-IT rows across four intents (every row with Di + bare-infinitive twins, every pre-tail prefix existing), the CastTarget type + slot + dialog entry riding ALL 17 templates by the JF-613 lockstep necessity (the dead-slot precedent; the 16 locales' sample counts byte-unchanged), Gate-1 all 30 ABSENT. THE PLUMBING: the dispatcher's tier 0 (the spoken name beats every config tier for THAT request only, no persistence), the unknown name TERMINAL (the graceful session-ending error naming the configured targets or the no-targets line, never a different speaker), the transport seam passing spokenCastTarget: null by documented design. THE LAB A/B (four runs, all recorded): R2 A/A 0/354; R3 candidate flipped ALL 17 corpus pins + 13 probes green with castTarget='cucina' AND clean content fills, failures 24->18, ZERO previously-passing rows broke, 6 standing failures gone green (the 3 mood repairs, the murderbot pair, the imagine row), 3 in-basin movements, the trailing-junk probe clean, the out-of-seed 'in tinello' probe degrading to the plain local row (the JF-1022 unmatched-custom-value class CONFIRMED); R4 control-last 0 changed on the same eTag. PINS: 17 red-until-deploy corpus pins + 12 dispatcher facts + 2 elicit slot-set updates. GATES: build 0/0, test 7068/7068 both TFMs (the C# battery run, no exemption), validators PASS at the pristine 354 baseline (the all-17 scaffold: zero new warnings), /simplify 3 applied, code-review high (1 important finding RECORDED as the designed request-only semantics: the multi-turn confirm-flow drop, now filed in JF-1028 with the threading follow-up shape; the blank-host guard applied; the filter flake verified pre-existing on pristine HEAD, also filed in JF-1028). FOR THE WAVE (not the worker's): the DLL deploy + the it-IT rebuild + the NAMED-TARGET config add (the Nest as 'cucina', host 192.168.21.149; until then every cast ask answers the spoken not-found error naming the empty targets). MERGE ROUND: the independent review is running.

MERGE ROUND (2026-12-27): MERGE-READY, all five claims verified by independent recomputation (the lab shas reproduced from both models, the regen byte-identical from all 17 templates, the missed-one sweep clean, the anti-pattern sweep clean, the session shapes conformant, the DynamicEntities interplay clean, the gates re-run fresh 0/0 and 7068/7068 both TFMs). MERGED as 131812e1 (63 files, +4277/-40: the CastTarget scaffold in all 17 templates, the 30 it-IT rows, the dispatcher tier-0, the locale keys, the tests, the card and workingset). FOUR informational notes recorded: (1) the SEED-WORD CONSTRAINT on the config add (an admin name outside the 20-word static seed is not voice-addressable: the out-of-seed ask degrades to the plain local row, never the error; the planned 'cucina' IS in the seed: the constraint is satisfied by the planned name); (2) the empty-slot dict artifact (the candidate model puts a castTarget slot dict on most selections of the four intents, usually empty: expected, harmless through the IsNullOrWhiteSpace guard, pinned); (3) the count nits (13 probes not 14 in a header comment, 11 dispatcher facts not 12 in the prose: every named coverage item present); (4) the prefix-product nuance (9 of 30 rows use wrapper-tail products rather than explicit rows: the claim holds in the product sense, the 354-row A/B retired the risk empirically). The wave-4 (the DLL deploy + the it-IT rebuild + the named-target config add as 'cucina' + the verification) follows the combined-state battery.
<!-- SECTION:NOTES:END -->
