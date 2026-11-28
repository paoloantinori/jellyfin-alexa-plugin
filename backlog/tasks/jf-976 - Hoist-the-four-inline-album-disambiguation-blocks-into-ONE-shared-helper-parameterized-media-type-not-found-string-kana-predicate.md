---
id: JF-976
title: >-
  Hoist the four inline album-disambiguation blocks into ONE shared helper
  (parameterized: media type, not-found string, kana predicate)
status: Done
assignee: []
created_date: '2026-11-26 20:54'
updated_date: '2026-11-28 14:28'
labels:
  - refactor
  - album-disambiguation
  - tech-debt
dependencies: []
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed from the JF-974 code-review round (2026-11-26, same-turn landing rule): the ~90-line multi-match disambiguation block (kana-bar narrowing with refusal logging, FuzzyMatch pre-check + HasFullKeywordCoverage gate, the _handleFuzzyMiss composition delegate, AskFirstMatch fallback) now exists as FOUR near-verbatim inline copies: the PlayAlbum title path, TryAlbumFallbackAsync, the playlist shuffle arm, and the new album-shuffle arm (AlbumPlayService.cs ~1532). This is subtle acceptance logic, not boilerplate; a fix to the kana refusal shape, the coverage gate, or the miss-outcome handling applied to one copy silently misses the others (the exact "missed one" class). The hoist threshold the project uses (second copy = hoist point) is long passed. Deeper change: one shared helper parameterized over media type, not-found string, and kana acceptance predicate, consumed by all four sites. Do it as its own change with its own gate round: the block is subtle enough that the hoist must not ride a feature diff.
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
Worker: general-purpose (opus) in /tmp/wt-jf976, branch jf-976-hoist, commit b544a59f. Orchestrator verification: rebuild invariant read at source (AlbumPlayService ~1119, JF-456 unconditional rebuild); both exclusions read directly (PlayAlbumIntentHandler.cs:745+, AlbumPlayService.cs:440+). Residual watch-item (from the altitude round, no action): a tail-level helper on DisambiguationHelper could eventually serve the ~9 handler tail sites; the moment a third arm adopts JF-976's helper is the extraction point.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
Hoisted the album-family multi-match disambiguation block into ONE shared helper (ResolveMultiMatchDisambiguationAsync on AlbumPlayService). Scope finding: only TWO of the four review-named sites carry the canonical block (the playlist arm and the album-shuffle arm, both in AlbumPlayService); PlayAlbum's title path (JF-427/JF-743 exact-rank policy) and TryAlbumFallbackAsync (single-best walk) are excluded with file:line evidence, verified independently by the orchestrator and the code-review round. The two hoisted copies were behaviorally identical (statement-by-statement comparison; the TotalRecordCount/Items.Count equivalence at the playlist arm rests on the unconditional JF-456 rebuild, verified at source). AskFirstMatch census re-weighed per its own protocol (14 sites, call paths unchanged, re-weigh note in FirstMatchStateCap doc). New pin AlbumShuffle_KanaTitle_ServerMultiMatchAllBait_HonestAlbumNotFound closes the album arm's notFoundKey + kana-threading gap. Review rounds: /simplify 4-angle (call-site comment reduction applied; kanaAcceptance kept as documented divergence seam) and /code-review high (3 findings applied: pin coverage comment corrected, zero-candidates guard at the choke point, kanaAcceptance identical-expression doc note). Landed as merge 9cd0635f + review commit edbaaded, pushed; 6444/6444 both TFMs; CI green on 97599a25 push watched, the edbaaded push rides the same pipeline (next push gated on its CI per ci-status-push-gate).
<!-- SECTION:FINAL_SUMMARY:END -->
