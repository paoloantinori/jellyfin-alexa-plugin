---
id: JF-1009
title: >-
  Convert the headed it-IT fixture row (chiedi a mia collezione di suonare
  musica dei pink floyd) to its bare tail per the tails-never-headed rule
status: Done
assignee: []
created_date: '2026-12-07 22:17'
updated_date: '2026-12-24 21:07'
labels: []
dependencies: []
references:
  - tests/integration/fixtures/it-IT.yaml
priority: low
ordinal: 3000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
PRE-EXISTING finding surfaced by the JF-1007 code-review round (2026-12-07, outside that task's diff, deliberately not drive-by fixed): the it-IT NLU fixture file contains a HEADED one-shot row that violates the tails-never-headed rule. Location: tests/integration/fixtures/it-IT.yaml around line 1528, the row 'chiedi a mia collezione di suonare musica dei pink floyd'.

THE RULE (project CLAUDE.md, profile-nlu divergence gotcha, refined 2026-11-26): invocation-HEADED one-shot phrases are OUTSIDE profile-nlu's domain in BOTH directions (whether the trainer generalizes over the head tokens is decided row by row). NLU fixtures pin BARE TAILS, never headed forms; a headed row measures trainer generalization over junk prefix tokens and flips without any model change.

THE FIX: convert the row to its bare tail ('suonare musica dei pink floyd' or 'di suonare musica dei pink floyd' depending on which wrapper form the original pin intended; the bare-infinitive and Di-infinitive tails are both legitimate pin shapes per JF-844/JF-912). If the headed form was pinning a unique behavioral question that the bare tail cannot express (check the row's comment and git blame for why it exists), document that reason in the row comment instead, or move the headed verification to the e2e suite (simulate-skill, which CAN verify headed one-shots per the nlu-debug-protocol Gate 3 rules).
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
Dispatched 2026-12-24 to the tooling-trio worker (worktree, branch jf-tooling-trio, together with JF-978 and JF-1010): probe FIRST (a recorded lab run establishing what the bare tail routes today), then the fixture conversion with the run id documented in the row comment; STOP and report if the probe shows a different winner than the headed row's pinned intent.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
gate-exempt: no C# changed; the unit's gates are the branch's (the worker's /simplify + code-review high in its transcript plus the orchestrator's independent combined review in this session's transcript, with all findings addressed across the consult round). IMPLEMENTED and MERGED (branch jf-tooling-trio, merged as 70a4b4b2): the headed it-IT fixture row 'chiedi a mia collezione di suonare musica dei pink floyd' converted to its Di-infinitive bare tail 'di suonare musica dei pink floyd' per the tails-never-headed rule, PROBE-FIRST (recorded live run 20261224-191050-jf1009-headed-vs-tail, 299 rows: the bare tail, the Di-infinitive tail, AND the headed form all route PlayArtistSongsIntent with musician='pink floyd' 3/3, so the pin records observed routing, no winner change). The Di-infinitive tail was the faithful choice (it is the tail the headed one-shot presents) and avoided a degenerate duplicate: the di-less bare tail was already pinned 8 lines below. The row comment documents the conversion and the run id; the evidence workingset is committed (its headed row kept observation-only per the jf1017tails convention). The NLU dry-run validates the merged fixture (49 passed). The residual (the headed one-shot surface lost its only automated NLU guard) is tracked as JF-1022, deliberately not expanded in this branch.
<!-- SECTION:FINAL_SUMMARY:END -->
