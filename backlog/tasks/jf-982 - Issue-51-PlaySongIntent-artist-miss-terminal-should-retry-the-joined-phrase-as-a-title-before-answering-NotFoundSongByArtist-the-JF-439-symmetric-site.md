---
id: JF-982
title: >-
  Issue #51: PlaySongIntent artist-miss terminal should retry the joined phrase
  as a title before answering NotFoundSongByArtist (the JF-439 symmetric site)
status: To Do
assignee: []
created_date: '2026-11-28 21:18'
labels:
  - bug
  - nlu-tolerance
  - search
dependencies: []
references:
  - 'https://github.com/paoloantinori/jellyfin-alexa-plugin/issues/51'
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed from the issue #51 triage (2026-11-28, de-DE reporter on 1.2.0.0, code-confirmed): when the device ASR splits an English title like "up from the bottom" onto the German von-carrier (song="up", musician="the bottom"; intermittent, Amazon-side, not reproducible via profile-nlu), PlaySongIntentHandler's musician leg returns the terminal NotFoundSongByArtist Tell (MultiValueErDisambiguation.cs ~954-961 through PlaySongIntentHandler.cs ~206-209) WITHOUT ever trying the song title or the joined phrase; the song search, the JF-383/JF-384 title fallbacks, and RunSongMissCascadeAsync are unreachable on that leg. The inverse direction (artist-intent miss falling back to song search) was already judged a defect and fixed in JF-439: this is the symmetric site. Feasibility is already in the machinery: KeywordMatcher.Tokenize strips "von" (de stop word) and "the"/"from" (en stop words since JF-384), so the joined phrase "up von the bottom" tokenizes to {up, bottom} and the n-gram index matches the real title. FIX SHAPE: the retry should live in or behind the shared TryArbitrateOrSearchAsync contract so all three song+musician sites (PlaySong, AddToQueue, PlayNext twins) get it consistently per the JF-715 one-definition doctrine; the join can use the locale's carrier word or rely on stop-word stripping; decide whether a joined-phrase miss falls through to the title-only cascade or keeps the current Tell. Tests: the split-slot shape (musician miss, joined phrase matches a real title) through the public seam, plus the true-artist-miss still answering the Tell.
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
