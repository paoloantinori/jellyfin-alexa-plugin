---
id: JF-996
title: >-
  Decade drift guard: validator check that DecadeSuggestions named decades exist
  in each locale's Decade slot type
status: To Do
assignee: []
created_date: '2026-11-30 06:52'
labels:
  - tooling
  - i18n
  - nlu
dependencies: []
references:
  - JF-994
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed during the JF-994 phase-1 /simplify round (altitude reviewer finding 3): the new DecadeSuggestions locale strings name a hand-picked subset of decades (60s/70s/90s) per locale, and the load-bearing contract stated in PlayByDecadeIntentHandler's doc comment ("phrased in the model's own slot vocabulary so the follow-up utterance resolves") is enforced nowhere. A template edit to a locale's Decade slot type (a decade added, a synonym changed) silently breaks the contract in all 17 locales at once; the failure surfaces only as a device-side follow-up that does not resolve. The test pins only the en-US string content; the other 16 locales are hand-held.
DELIVERABLE: a mechanical drift guard in scripts/validate_interaction_models.py (the repo's existing cross-locale machinery): for each locale, the decade tokens named in that locale's DecadeSuggestions response string must exist as values or synonyms in the locale's Decade slot type (templates/*.yaml + regenerated model JSON as the source). Alternatively pin the subset in the template and generate the sentence; either shape fits the validator culture. Locale JSONs are the speech source and templates are the matching source (grounded split, same as the mood precedent); the guard checks consistency, not derivation.
Found during a review round: filed the same turn per the review-recommendation discipline.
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
