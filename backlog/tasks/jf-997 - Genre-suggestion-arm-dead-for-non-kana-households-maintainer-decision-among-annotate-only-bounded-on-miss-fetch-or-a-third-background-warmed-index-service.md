---
id: JF-997
title: >-
  Genre suggestion arm dead for non-kana households: maintainer decision among
  annotate-only, bounded on-miss fetch, or a third background-warmed index
  service
status: In Progress
assignee: []
created_date: '2026-11-30 09:37'
updated_date: '2026-12-01 11:51'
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
MAINTAINER DECISION 2026-12-01: option C (the third background-warmed index service). Implementation notes for the dispatch: the new index DERIVES from DebouncedLibraryIndexService (never copies the lifecycle); the genre miss tail becomes an ENRICHMENT-ONLY read (warming/disabled index degrades to the plain Tell via catch, it must NOT throw SkillWarmingUpException out of a miss that already ran its queries, and therefore NO new handler warming gate is added and the WarmingGateCoverageTests roster stays unchanged); GenreVocabularyCache stays untouched for its kana purpose (ResolveKanaGenreTagAsync), only the suggestion read switches to the warm index; the picker stays GenreVocabulary.SuggestNames.
DECISION (maintainer-approved, landed 2026-12-01): option C, the third background-warmed index service.
Index shape: `GenreVocabularyIndexService` (`Jellyfin.Plugin.AlexaSkill/Alexa/GenreVocabularyIndexService.cs`) derives from `DebouncedLibraryIndexService<GenreVocabularyIndexSnapshot>` (lifecycle inherited, never copied) and is registered in `EntryPoints/Registrator.cs` right after the song n-gram block: typed singleton + `IGenreVocabularyIndex` mapping + hosted service. The interface (`Alexa/IGenreVocabularyIndex.cs`) carries `IsReady`/`IsDisabled`/`SuggestGenreNames` so the gate and the tests classify it exactly like its two siblings.
Data shape: GLOBAL load with per-request scope filter, the artist-index approximation. The load queries both genre item kinds with the kana tier's own bound (`SearchService.MaxGenreVocabulary`, made internal and single-sourced), name-deduplicates exactly like `GetGenreVocabularyAsync`'s build, and resolves each candidate's top parent into the snapshot map via the shared memoized walk. The read applies the caller's `LibraryFilter.ResolveForUser` scope through the base's `FilterByLibraryScope`, preserving the "user's visible genres" semantics without per-user loads. Genre items are items-by-name in Jellyfin (TopParentId NULL in the metadata layout), so a parentless genre self-maps and reaches only unrestricted readers, mirroring what the kana tier's TopParentIds-filtered query returns for restricted users. Phonetic codes are deliberately NOT loaded: the kana tier keeps its own cache+codes path untouched (constraint 3) and the suggestion never reads them; the scoped view carries one shared empty code map so the picker stays `GenreVocabulary.SuggestNames`.
Enrichment-only read: `IndexWarmingGate` gained a third `EnsureReady(IGenreVocabularyIndex?)` overload throwing "genre vocabulary"; `PlayByGenreIntentHandler.TryBuildIndexedGenreSuggestions` (replacing `TryBuildCachedGenreSuggestions`) catches `SkillWarmingUpException` at the read (the MediaInfo precedent) and degrades to null, so warming, disabled, absent-index, and empty-vocabulary all keep the plain NotFoundGenre Tell byte-identically. No handler warming gate added and no WarmingGateCoverageTests roster change (verified green untouched: the roster test scans only BaseHandler subclasses for gate calls, and the only EnsureReady call lives in the index service itself).
Refresh triggers: `ShouldRefreshOn = Genre or MusicGenre or Audio`; an Audio add is the reliable signal that a scan may have introduced a new genre tag (whether the genre item itself fires ItemAdded is a Jellyfin implementation detail the filter must not lean on), and the 5s debounce plus the 30s max-pending cap keep the bounded reload cheap.
Tests: `GenreMissSuggestionTests` repointed to the index (no-index, ready-empty, warming, disabled, ready-speaks arms through the REAL service over the fixture mock; picker tests unchanged), new `GenreVocabularyIndexServiceTests` (load/suggest, dedup, shared bound + both kinds, scope filter, warming throw, disabled null, failed-load recovery, Audio-event refresh, single-snapshot structural invariant, frozen snapshot), and `DispatchRoutingTests.RealRegistrator_RegistersGenreVocabularyIndex_JF997` (the JF-645/JF-876 registration-pin shape: a deleted registration would otherwise silently return the feature to its dead state while the suite stays green). Build 0 warnings 0 errors; tests 6657/6657 on BOTH TFMs (baseline 6643, +14 per TFM).
<!-- SECTION:NOTES:END -->
