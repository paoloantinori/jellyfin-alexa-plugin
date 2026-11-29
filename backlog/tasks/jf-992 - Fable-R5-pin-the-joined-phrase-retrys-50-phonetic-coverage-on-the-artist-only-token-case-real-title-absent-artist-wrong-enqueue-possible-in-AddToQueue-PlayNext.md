---
id: JF-992
title: >-
  Fable R5: pin the joined-phrase retry's 50% phonetic coverage on the
  artist-only-token case (real title + absent artist: wrong enqueue possible in
  AddToQueue/PlayNext)
status: Done
assignee: []
created_date: '2026-11-29 17:01'
updated_date: '2026-11-29 21:14'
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

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Worker: general-purpose (opus), commit 56df22e2 (worktree /tmp/wt-jf992 pending removal). JF-993 filed for the collapse-bypass residual. The dead tuple member skip recorded (symmetry over the inline capture). The shared hoist (SongNgramIndexTestFakes) landed post-merge per the third-copy trigger.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
Closed Fable R5 with the verification-first discipline: the wrong enqueue/play was REAL at all three sites (the pinned pre-fix observation: song 'karma' + absent artist 'bodom' played/enqueued 'Bodom After Midnight' on the artist word alone at exactly 50% phonetic coverage, because every site tail serves a single candidate directly and HandleFuzzyMiss's JF-508 gate only guards the multi-candidate shape). FIX: the single-hit JF-508 full-coverage gate at the composite's ONE acceptance point (TryJoinedPhraseTitleRetry, after the kana bar: a single post-bar candidate must pass HasFullKeywordCoverage or the retry returns null and the site answers the byte-identical artist-not-found Tell); multi-hit lists flow unchanged to the sites' ask (the question flow preserved and pinned at all three sites: the adoption feeds the joined tokens to the gate); 3+ token joins stay ungated (the JF-508 short-query boundary, now pinned). Deliberate documented trades: the retry is stricter than the no-musician leg (single accent-drifted recoveries differing beyond diacritics now Tell: phonetic equality is not coverage, JF-526) and there is no FuzzyMatchBehavior.AutoPlay exemption (the doctrine divergence named at the altitude round's request). 9 new facts incl. the real-matcher 50% admission grounding fact and the full-coverage split-slot control; the JF-982 de-DE wall stayed green throughout. JF-993 filed for the pre-existing post-filter collapse single-serve (unfixable in the search-layer composite). GATES: worker simplify + code-review high (4 dispositioned, the gate red-verified) + orchestrator in-transcript simplify 4-angle (the rationale trim + the AutoPlay line applied). 6583/6583 both TFMs. Landed through e1434220, pushed; the final batch deploy includes this and the JF-990 legacy fix.
<!-- SECTION:FINAL_SUMMARY:END -->
