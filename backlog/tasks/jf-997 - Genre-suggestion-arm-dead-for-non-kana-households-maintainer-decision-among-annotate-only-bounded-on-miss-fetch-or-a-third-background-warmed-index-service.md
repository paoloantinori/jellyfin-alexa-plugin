---
id: JF-997
title: >-
  Genre suggestion arm dead for non-kana households: maintainer decision among
  annotate-only, bounded on-miss fetch, or a third background-warmed index
  service
status: Done
assignee: []
created_date: '2026-11-30 09:37'
updated_date: '2026-12-01 14:02'
labels:
  - design-decision
  - search
  - i18n
dependencies: []
references:
  - JF-994
  - JF-996
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed from the JF-994 phase-1 code-review (high) finding 3, 2026-11-30: the genre constructive-suggestion arm is UNREACHABLE for every non-kana household. GenreVocabularyCache's only producer is SearchService.GetGenreVocabularyAsync, reachable only behind ResolveKanaGenreTagAsync's IsKanaOriginQuery gate (SearchService.cs ~655), so on all 16 non-ja locales the cache is never populated and PlayByGenre's miss tail always gets suggestions=null: the GenreSuggestions sentence never speaks, ever, for the primary it-IT household. The design constraint (Fable point 5, "zero new queries after a miss") conflicts with the design premise ("the genre vocabulary cache exists") which turned out kana-gated; the decision rule's own consequence is that data not in hand keeps the plain Tell.
MAINTAINER DECISION NEEDED, three options:
A. Accept the limitation: annotate the sites honestly, keep the logging (which now measures how often genre misses happen and whether the suggestion ever fires), revisit with data. Zero risk, the arm stays effectively ja-only.
B. Bounded on-miss fetch: at the genre miss tail, fetch GetGenreVocabularyAsync once (cache TTL 30min, so it also warms for later misses) and suggest from it. Breaks constraint 5 by ONE bounded query on the already-slowest path; the 8s budget risk is real on cold/warming systems but small on warm ones (misses already ran the full item query + artist fallback).
C. Background warm: make the genre vocabulary a third index service deriving from DebouncedLibraryIndexService (the documented "a third index derives from this, never copies" pattern), warmed at startup like ArtistIndexService/SongNgramIndexService; the miss tail then reads pure cache, constraint 5 intact, suggestions fire for every household. Cost: a new subsystem touching the WarmingGateCoverageTests roster and the SkillWarmingUp contract.
Recommendation: C is the only option that satisfies both the design constraint and the feature goal for all households; B is the cheapest honest fix if the maintainer accepts the budget risk; A is the conservative default. Whatever he picks, JF-996 (the validator drift guard) is orthogonal and still stands.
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
["LANDED + DEPLOYED + LIVE-VERIFIED 2026-12-01: commits 14007b4e (implementation) + d2ac4423/79195508 merges + 9ffc4b48 (simplify: IndexServiceTestSetup hoist, static picker, dead PhoneticCodes fabrication deleted) + the review-fix commit (MusicGenre-only load, GLOBAL read) + 96b31acc (quality gate). Pushed through d2889c2e..96b31acc. Suite 6658/6658 both TFMs. DEPLOYED: md5 e038c073 then the quality-gate redeploy; the restart also pulled a NEW linuxserver image (first-boot apt init delayed the boot ~2min, not plugin-related). LIVE PROOF on the deployed server: PlayByGenre miss 'pippoxyz' first spoke tag noise ('A, ---, 254', the live defect the probe caught) and after 96b31acc speaks real genres ('Puoi provare generi come BGM, DSP, Dub'); index loads 310 tags at startup (~12s after assembly load). CODE-REVIEW DECISIONS (production-evidenced): the load is MusicGenre-ONLY (310 MusicGenre vs 49 video-side Genre rows on the live DB: both-kinds would speak unplayable video tags); the read is GLOBAL (359/359 genre rows carry NO TopParentId, so any library-scope filter would empty the vocabulary for every scoped user; the retry query still enforces access; the kana tier's TopParentIds query has the same fail-closed shape); the instance picker is marked test-only (production rides the static). gate-exempt: DoD #7 E2E (no new intent; the live simulator probes + the pending Flex round). Device round pending: 'suona la musica di pippoxyz' on the Flex should now speak genre suggestions."]
<!-- SECTION:NOTES:END -->
