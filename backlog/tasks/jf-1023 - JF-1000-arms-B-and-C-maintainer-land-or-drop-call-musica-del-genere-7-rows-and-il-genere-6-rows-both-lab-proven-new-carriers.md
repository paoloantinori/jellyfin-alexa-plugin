---
id: JF-1023
title: >-
  JF-1000 arms B and C, maintainer land-or-drop call: 'musica del genere' (7
  rows) and 'il genere' (6 rows), both lab-proven new carriers
status: In Progress
assignee: []
created_date: '2026-12-24 23:21'
updated_date: '2026-12-26 19:35'
labels:
  - nlu
  - decision
dependencies: []
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
From JF-1000's Gate-5 lab card (2026-12-24 evening, the full evidence in scripts/nlu-lab/jf1000-experiment-card.md with run ids): the genre investigation's arms B and C both WON their lab rows cleanly but were deliberately NOT landed (the minimal-change rule picked family A, which completes rows the live model already routes 4/4; B and C mint NEW carriers). The maintainer's call: LAND or DROP each family. ARM B, the 'musica del genere' family (7 rows, arm run 20261224-230506, 7/7 green with zero outside-family changes): the live-evidenced shape it repairs is 'suona musica del genere jazz', today stolen by PlaySongIntent song='musica del genere jazz' 4/4 (run 20261224-190741); note the sibling unqualified 'suona musica jazz' is the PlayMoodMusic SAME-CARRIER shape (the family's rows must stay qualified with 'del genere' to avoid competing with the mood family). ARM C, the 'il genere' family (6 rows, arm run 20261224-232512, 6/6 green with zero outside-family changes): the live-evidenced shape it repairs is 'suona il genere jazz', today NO_SELECTION 4/4. Both arms' full row lists are recorded in the committed card. If landed, each rides the next batched deploy+rebuild with its own red-until-deploy fixture pins; if dropped, record the decision on JF-1000's notes and the card stands as the evidence that the shapes are one-template-round away from working.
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
MAINTAINER DECISION (2026-12-26 evening, relayed via jf-fable): LAND BOTH FAMILIES. Dispatched with the standing gates: the card's exact row lists (B's 7, C's 6, both lab-proven with zero outside-family changes), the JF-965 twin rule in the same change (a losing twin is dropped and documented, never shipped), the B rows staying qualified with 'del genere' (never competing with the mood family's SAME-CARRIER shape), nlu-verify before the batched deploy, bare-tail fixture pins with the per-source failure-mode disclosure. Worktree branch jf1023-genre-families-bc.
<!-- SECTION:NOTES:END -->
