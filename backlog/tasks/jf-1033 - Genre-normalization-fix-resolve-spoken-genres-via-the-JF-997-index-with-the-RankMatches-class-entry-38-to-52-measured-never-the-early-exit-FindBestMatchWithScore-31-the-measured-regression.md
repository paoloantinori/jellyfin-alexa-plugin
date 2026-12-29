---
id: JF-1033
title: >-
  Genre normalization fix: resolve spoken genres via the JF-997 index with the
  RankMatches-class entry (38 to 52 measured), never the early-exit
  FindBestMatchWithScore (31, the measured regression)
status: To Do
assignee: []
created_date: '2026-12-29 18:05'
labels:
  - genre
  - fix
  - handler
dependencies: []
references:
  - Jellyfin.Plugin.AlexaSkill/Alexa/Handler/Intent/PlayByGenreIntentHandler.cs
  - Jellyfin.Plugin.AlexaSkill/Alexa/GenreVocabularyIndexService.cs
  - Jellyfin.Plugin.AlexaSkill.Tests/Unit/GenreTagMatchingMeasurementTests.cs
  - claudedocs/measurement_genre-tag-matching_2026-12-29.md
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The maintainer's directive (2026-12-29 evening, via fable): after JF-1029's measurement merged, open this task for the plain normalization fix. NO model (the spike is not taken). THE MEASURED STATE (JF-1029, commit 65a011e3): PlayByGenre matches spoken genres against the 324 MusicGenres tags EXACTLY today, 38/59 on the committed fixture; a normalized vocabulary with the RankMatches-class FuzzyMatcher entry reaches 52/59 against a 55/59 ceiling; the residue below ceiling is 2 translation gaps (colonne sonore/colonna sonora, expected Soundtrack) and 1 synonym gap (musica leggera, expected Pop), which this fix does NOT address (they were the model-spike fixture and stay unaddressed by decision), plus 4 no-tag asks (ceiling limits). THE FIX SITE: the genreQuery resolution in PlayByGenreIntentHandler.cs (around lines 149-168), resolving the spoken value against the existing JF-997 IGenreVocabularyIndex instead of the exact Genres = new[] { genre } match. THE LOAD-BEARING CONSTRAINT: do NOT use FindBestMatchWithScore (the early-exit containment entry measured 31/59, BELOW today: its score-90 containment early exit lets longer containing tags steal exact matches, 'pop' returns 'alternative pop', and the JF-342 exemption hands short contained tags the win, 'alt rock' returns 'rock'); use the RankMatches-class entry (no early exit; the worker verified the band and tie-break differences inert on this snapshot, zero phrases flip) so the fix lands 38 to 52. THE JUNK RULE (load-bearing: without the under-two-chars rule the single-letter tag 'A' alone drops the normalized arm to 12/59): drop tags under two characters, non-alphanumeric tags ('---'), tags with a leading pure-digit token ('254', '6 Grunge', '17 Rock', '21 Ska', '24 Soundtrack', the numeric-prefix artifacts), and the explicit non-genre metadata list (labels, band, buckets; the full rule in scripts/measurements/genre_fixture_2026-12-29.yaml header). THE NORMALIZATION: split compound tags on ';', lowercase, collapse hyphens/whitespace, normalize '&' to 'and'. CAUTION: keep the handler's miss path semantics (SuggestGenreNames and the not-found flow) working; the pinned harness (GenreTagMatchingMeasurementTests) must keep passing unchanged (it measures the FIXTURE ARMS, not the handler). A follow-up device check of a previously-missing genre (e.g. 'colonne sonore' still not-found speaks the suggestions) closes the task.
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
