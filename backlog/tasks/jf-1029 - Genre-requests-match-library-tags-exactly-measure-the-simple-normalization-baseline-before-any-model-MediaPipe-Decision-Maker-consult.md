---
id: JF-1029
title: >-
  Genre requests match library tags exactly: measure the simple-normalization
  baseline before any model (MediaPipe Decision Maker consult)
status: To Do
assignee: []
created_date: '2026-12-28 15:01'
labels:
  - genre
  - research
  - measurement
dependencies: []
references:
  - Jellyfin.Plugin.AlexaSkill/Alexa/Handler/Intent/PlayByGenreIntentHandler.cs
  - Jellyfin.Plugin.AlexaSkill/Alexa/GenreVocabularyIndexService.cs
  - ~/coordinator-inbox/research_mediapipe-decision-maker_2026-12-28.md
  - ~/coordinator-inbox/spike-decision-maker.md
  - >-
    https://developers.google.com/edge/mediapipe/solutions/decision/decision_maker
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
MEASUREMENT task, no shipping code. Origin: the maintainer asked (2026-12-28, via the book-scanner coordinator's MediaPipe Decision Maker research) for an application scope in this project; fable-jf's survey found ONE plausible scope, the spoken genre, and recommended measuring a no-model competitor first. The maintainer approved filing this.

THE GAP (verified 2026-12-28): PlayByGenreIntentHandler queries `Genres = new[] { genre }`, an EXACT tag match (PlayByGenreIntentHandler.cs around :150-160). The live library has 324 MusicGenres tags (read via /MusicGenres on minix), and they are dirty: compound tags ("Alternative Rock;Grunge;Rock"), spelling variants ("Hip Hop" and "Hip-Hop"), junk ("254", "6 Grunge", "---"). A spoken "musica classica" or "colonne sonore" cannot hit "Classical" or "Soundtrack". On a miss the spoken suggestions come from GenreVocabularyIndexService.SuggestGenreNames(), which takes no argument: they do not depend on what the user said.

WHAT TO MEASURE: build a fixture of about 50 spoken genre phrases (it-IT and en-US, the two locales the maintainer device-tests), each with the expected library tag(s) from the live 324. Score three arms on it: (1) today's exact match; (2) the simple competitor: split compound tags on ';', normalize case/hyphens/whitespace, drop junk tags, then the in-house FuzzyMatcher against the cleaned vocabulary; (3) the CEILING: how many phrases have any correct tag in the library at all. Report hits per arm and list the phrases arm 2 still misses, classified (translation gap such as "colonne sonore", synonym gap, no tag exists).

DECISION RULE: a model is considered ONLY if arm 2 leaves a material residue that is semantic (translation or synonym), not absent-tag. If so, the candidate is MediaPipe Decision Maker ChoiceQuestion on EmbeddingGemma 2 text (165 MB), whose 90 percent prediction set would also decide when to ask "intendevi X?" instead of playing. Known costs to weigh then, not now: no .NET package (a Python sidecar; re-checked on Google's page 2026-12-28), the plugin ships to other users from the catalog so a model can only be an optional extra with a clean degrade, no source measures Italian quality, nothing was run with the model here. If arm 2 closes the gap, the follow-up is a plain normalization fix in the genre path, filed as its own task.

UNKNOWN: how often genre requests miss in real use. The server logs held no countable genre requests on 2026-12-28. Do not present a frequency.

REJECTED scopes, for the record so they are not re-proposed: intent routing and settings-command recognition (the plugin never receives the utterance, only Amazon's intent and slots); mood to genres (the Mood slot type admits only listed words); confirm-vs-act thresholds (numeric scores, not text; confirmation outcomes are not logged today); cancel/question word lists (work as they are).
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A fixture of about 50 it-IT and en-US spoken genre phrases with expected library tags exists and is committed
- [ ] #2 Hits are reported for the three arms: exact match today / split+normalize+FuzzyMatcher / ceiling
- [ ] #3 The phrases the simple arm misses are listed and classified (translation / synonym / no tag exists)
- [ ] #4 A written verdict applies the decision rule: normalization fix task filed or model spike justified or neither
- [ ] #5 No model dependency and no production code change lands in this task
<!-- AC:END -->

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
