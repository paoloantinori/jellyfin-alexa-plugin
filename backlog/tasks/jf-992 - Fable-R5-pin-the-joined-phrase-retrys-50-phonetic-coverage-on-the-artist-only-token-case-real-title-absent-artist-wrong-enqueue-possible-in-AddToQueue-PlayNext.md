---
id: JF-992
title: >-
  Fable R5: pin the joined-phrase retry's 50% phonetic coverage on the
  artist-only-token case (real title + absent artist: wrong enqueue possible in
  AddToQueue/PlayNext)
status: To Do
assignee: []
created_date: '2026-11-29 17:01'
labels:
  - bug
  - search
  - verification-first
dependencies: []
references:
  - JF-982
  - '51'
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed from Fable's sibling review (reservation R5, framed as a RISK to pin with a test, not a proven defect): the JF-982 joined-phrase retry's phonetic stage admits candidates at 50% keyword coverage, and in the COMMON case (a REAL title + an ABSENT artist, not the ASR split) half the tokens are the artist's name: a candidate enters the retry on the artist word alone. At PlaySong the JF-508 full-coverage gate (queries up to 2 tokens) should turn the hit into a question rather than a play; whether AddToQueue and PlayNext tails have the same gate is UNTRACED, so a wrong enqueue is possible there. TASK: (1) write the pinning test first (real title + absent artist whose name shares half the tokens, hit only on the artist token, through AddToQueue and PlayNext: observe whether a wrong enqueue happens); (2) if a wrong enqueue is real, either raise the acceptance to the full-coverage gate on the retry hit (mirroring JF-508) or add the question flow, per the site's existing patterns; (3) PlaySong's shape: verify the JF-508 gate actually fires on the retry-hit path (the composite's adoption adopts the joined query as the effective songQuery: confirm the gate sees it). The de-DE split-slot shape (the issue #51 case: the join tokenizes to title words only) is unaffected and must stay green.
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
