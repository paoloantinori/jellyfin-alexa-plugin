---
id: JF-995
title: >-
  Free-text emulation program: greedy-slot intuition (data-driven via JF-994
  logging) + offline RVH mining loop for unmatched phrases; runtime
  FallbackIntent guessing walled pending docs check
status: Done
assignee: []
created_date: '2026-11-30 05:58'
updated_date: '2026-12-02 00:20'
labels:
  - enhancement
  - nlu
  - research
dependencies: []
references:
  - JF-684
  - JF-965
  - JF-987
  - JF-994
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed 2026-11-30 from the maintainer: "non esclude la mia richiesta iniziale di emulare un comportamento da free text, che intuisce il significato della possibile richiesta, anche se non mappa su nessuna utterance template". The goal: when a spoken request matches NO trained utterance, the skill should still intuit the meaning instead of dead-ending.
THE PLATFORM WALL (first thing to verify against current Amazon docs, then design around): when the NLU matches nothing, Amazon delivers AMAZON.FallbackIntent WITHOUT the spoken transcript. Our FallbackIntentHandler receives only the intent name; there is no raw-text field on IntentRequest (codebase-grounded: the handler never sees words; docs check pending because this claim is load-bearing). If confirmed current, RUNTIME intuition over unmatched phrases is impossible at the endpoint: there are no words to interpret.
THE TWO REACHABLE FORMS OF THE EMULATION:
1. GREEDY-SLOT INTUITION (partly built, data-driven extension): when a WRONG template captures the words (mood/genre slots eating artist queries, MusicRecording free-text eating anything title-shaped), the handler-side recovery chains already intuit meaning (TryEntityFallbackAsync, song-to-album cascade, JF-684 PartialNameSynonyms, JF-965 wrapper twins). JF-994's per-miss Information logging is the measurement layer that tells us WHERE users' words land on wrong templates, so extensions to these chains become data-driven instead of speculative.
2. OFFLINE COVERAGE LOOP (the true "free text emulator"): mine the Alexa voice history (RVH) for phrases that matched nothing or were stolen, cluster the recurring shapes, and turn them into new model rows/carriers/synonyms. The household already has the tooling: the hassio agent's alexa_rvh_query pyscript transcribes what was ACTUALLY said even when it never reached the skill (plugin logs are blind to unmatched phrases by construction). Cadence idea: a periodic pull, cluster, and a proposed-rows list for maintainer review before any model change. Model-side changes follow the nlu-debug-protocol gates (lab rounds first, never live-skill experiments).
OUT OF SCOPE: any runtime guessing on FallbackIntent (nothing to guess from), session-opening free-form follow-up turns (JF-987/JF-387 evidence), SearchQuery-only catch-all samples (Alexa requires a carrier token).
FIRST STEP: verify on current Alexa docs that FallbackIntent still carries no transcript (and check whether any newer mechanism, e.g. an NLU hypothesis field, has appeared); only then commit to the offline-loop design.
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
MAINTAINER CONSTRAINT 2026-11-30: the RVH dependency is a HOUSEHOLD asset, not a user prerequisite. No Jellyfin user may need any external integration for any core feature of this program. Consequences for the design: (1) v1 of the mining loop is maintainer-side tooling only: a script under scripts/ plus docs, reading whatever history source is available (the hassio RVH pull for us, or a manually exported/pasted history file for anyone else) and producing the proposed-rows report; ZERO plugin footprint, nothing ships to regular users. (2) If the mining loop ever grows a plugin surface (history upload/paste), it lands in an EXTRA/ADVANCED section of the config page, strictly opt-in, documented as optional, and must support MANUAL history provision, never only the hassio integration. (3) The greedy-slot intuition arm and the JF-994 miss logging remain dependency-free for every user.

FIRST STEP COMPLETE 2026-12-02 (the docs check): the platform wall is CONFIRMED against current official Amazon docs, report at claudedocs/research_alexa-fallbackintent-transcript_2026-12-02.md. (1) The IntentRequest schema carries exactly requestId/timestamp/dialogState/locale/intent{name, confirmationStatus, slots}: the user's words arrive ONLY when a slot captured them, no raw-text or hypothesis field. (2) AMAZON.FallbackIntent arrives intent-name-only; the documented handler contract is GENERIC guidance (reorient), the words never leave the NLU layer. (3) No newer mechanism found: considered-intents live only in test tooling, voice history is customer-side, SMAPI metrics aggregate intents not utterances (confidence MEDIUM on this negative). CONSEQUENCE: the program commits to the two reachable arms as designed: greedy-slot intuition (measured by the JF-994 logging) + the offline RVH mining loop (maintainer-side tooling only, per the recorded constraint). NEXT: the mining loop's v1 script spec (a scripts/ tool reading whatever history source is available, producing the proposed-rows report; no plugin footprint).

V1 DISPATCH 2026-12-02: the mining-loop script (scripts/rvh_mine.py) starts now per the orchestrator loop. Scope per the recorded constraint: maintainer-side tooling, zero plugin footprint, input-agnostic (any history dump), output = proposed-rows report for review, never auto-model-changes.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
Delivered: the v1 offline RVH mining loop (scripts/rvh_mine.py + tests + docs section), maintainer-side tooling with zero plugin footprint. Shapes: jsonl/json-list (the hassio RVH pull) and text/headered-CSV (manual provision), auto-detected, unknown skipped with warnings; fallback and steal filters (the steal floor scoped to transport intents only, review-fixed); deterministic head-stripped clustering with start-anchored head patterns (chained heads compose; interior words never stripped, review-fixed); the proposed-rows markdown report with per-class correct totals. Rounds: implementation (f03171fe), the csv-import regression caught at merge (6a6f87df), simplify round applied, code-review high with 5 execution-verified findings applied (f147ec9a). Pushed through f147ec9a, pytest tests/scripts 567/567, CI green. The first REAL mining run over the household dump is the next usage step (the report feeds the maintainer-review then the nlu-debug-protocol gates for any model change). gate-exempt: DoD dotnet items and #6/#7/#8 (maintainer-side python tooling, zero plugin/model/locale content).
<!-- SECTION:FINAL_SUMMARY:END -->
