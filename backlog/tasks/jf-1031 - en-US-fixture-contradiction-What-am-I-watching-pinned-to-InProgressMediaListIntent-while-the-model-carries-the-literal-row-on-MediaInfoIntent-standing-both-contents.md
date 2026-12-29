---
id: JF-1031
title: >-
  en-US fixture contradiction: "What am I watching" pinned to
  InProgressMediaListIntent while the model carries the literal row on
  MediaInfoIntent (standing, both contents)
status: To Do
assignee: []
created_date: '2026-12-29 16:14'
labels:
  - nlu
  - fixtures
  - triage
dependencies: []
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Found during the JF-1027 phase-2 condition-3 gate (2026-12-29): the en-US NLU fixture pins "What am I watching" to InProgressMediaListIntent (tests/integration/fixtures/en-US.yaml, the section-17 block), but the committed model carries the same phrase as a LITERAL sample on MediaInfoIntent (templates/en-US.yaml line 553; the generated model confirms). The lab measured it selecting MediaInfoIntent on BOTH the phase-1-era content (the 2026-12-29 A/A run 20261229-130802, en-US) and the final phase-2 candidate (run 20261229-164415), so it is a standing pin/model contradiction, not a phase-2 regression (the phase-3 STOP rule was adjudicated against exactly this and did not fire). DECISION NEEDED: which side is right. The literal MediaInfo row looks semantically correct ("what am I watching" asks what is currently playing, MediaInfo's job; "what's in progress" is the list question), so the likely fix is re-pinning the fixture row to MediaInfoIntent and keeping the InProgressMediaList section on its own carriers ("What's in progress"). Whichever way, one of the two sides changes; the row will otherwise keep costing one expectation failure in every en-US battery. Evidence: the two run files under scripts/nlu-lab/runs/ and the static match (specificity 4, MediaInfoIntent).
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
