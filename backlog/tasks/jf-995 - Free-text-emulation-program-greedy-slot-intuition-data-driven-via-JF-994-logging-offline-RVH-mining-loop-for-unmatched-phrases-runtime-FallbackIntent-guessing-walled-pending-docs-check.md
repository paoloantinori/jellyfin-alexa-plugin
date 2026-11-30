---
id: JF-995
title: >-
  Free-text emulation program: greedy-slot intuition (data-driven via JF-994
  logging) + offline RVH mining loop for unmatched phrases; runtime
  FallbackIntent guessing walled pending docs check
status: To Do
assignee: []
created_date: '2026-11-30 05:58'
updated_date: '2026-11-30 06:06'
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
<!-- SECTION:NOTES:END -->
