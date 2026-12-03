---
id: JF-996
title: >-
  Decade drift guard: validator check that DecadeSuggestions named decades exist
  in each locale's Decade slot type
status: Done
assignee: []
created_date: '2026-11-30 06:52'
updated_date: '2026-12-02 00:05'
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

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
["LANDED 2026-12-02: the decade drift guard is validator Phase 13 (ERROR level, CI-blocking), pushed through 6579c433 after the full gate chain (2-reviewer simplify with 8 fixes applied, code-review high with 5 findings applied: boundary-anchored phrase matching CJK-aware so the healthy ja sentence stays green, the nine-language decade-word hint table with extraction-verified provenance, the scalar-synonyms malformed-error channel, the loader reason detail restored to Phase 5, _it_markers through the shared cached loader). Batteries: validator PASS at the unchanged 315-warning baseline, locales PASS, pytest tests/scripts 530/530 (11 new cases including the three live drift probes 2050s/soixante-neuf/forties each exit-1 verified, template restored). The hidden selftest flag was DELETED in favor of the CI-wired pytest harness (test_decade_guard.py). FLAGGED FOR THE MAINTAINER (from the worker provenance pass): the ar template ships العشرينيات as the 2010s value and العشرينات as the 2020s, semantically odd, worth a look; outside this guard's scope. gate-exempt: DoD #1/#2 dotnet and #6/#7/#8 (validator script and test harness only, no plugin code, no model/locale content)."]
<!-- SECTION:NOTES:END -->
