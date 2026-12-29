# Genre tag matching measurement (JF-1029, 2026-12-29)

Measurement only; no production code was changed and no model work was started. Everything downstream of the snapshot runs offline (the test harness makes no network calls; CI has no Jellyfin server).

## What was measured

The PlayByGenre handler passes the spoken genre slot to Jellyfin's `Genres` filter as one exact tag string (`Jellyfin.Plugin.AlexaSkill/Alexa/Handler/Intent/PlayByGenreIntentHandler.cs`, the `genreQuery` resolution and `GetGenreItemsAsync` site around lines 149 to 168: `Genres = new[] { genre }`). A spoken phrase therefore only plays when it equals a library MusicGenres tag verbatim (the one existing resolution tier, `ResolveKanaGenreTagAsync`, is ja-JP kana only and never runs for it-IT or en-US; the JF-997 `IGenreVocabularyIndex` currently builds only not-found suggestions). The live library carries 324 MusicGenres tags and they are dirty: compound strings ("Alternative Rock;Grunge;Rock"), spelling variants ("Hip Hop" and "Hip-Hop"), leading-space duplicates (" Rock", " Soul"), numeric artifacts ("254", "6 Grunge"), and junk ("---", "A", record labels).

Data: the full 324-tag list was fetched once, read-only, from the live server (`GET /MusicGenres`, Jellyfin 12.4.0 on minix, sorted by SortName ascending) and committed as `scripts/measurements/genre_snapshot_2026-12-29.json`. The fixture is `scripts/measurements/genre_fixture_2026-12-29.yaml`: 59 spoken genre phrases (46 en-US, 13 it-IT; the two locales the maintainer device-tests), each annotated with the expected library tag(s) and a gap annotation. The harness is `Jellyfin.Plugin.AlexaSkill.Tests/Unit/GenreTagMatchingMeasurementTests.cs`; it loads both files from the repo, computes the arms through the in-house `FuzzyMatcher`, prints the per-phrase table plus the summary, and pins the totals with assertions so the numbers are recorded in the test output.

## Fixture policy (how expectations were picked)

A tag is expected when it denotes the genre the phrase NAMES: the identical word, a case, hyphen, spacing, or ampersand variant ("hip-hop" and "Hip Hop"), a translation ("rock alternativo" names Alternative Rock), or a synonym ("musica leggera" names Pop). Tags that exist only as components of compound tags count as expected, because arm 2 splits compounds and the component is a reachable candidate (Disco, Opera, Gospel, Folk Rock, and Rock itself are component-only in this library). A longer niche tag that merely CONTAINS the phrase is not expected, because it would play a small niche subset instead of the named genre: Contemporary R&B for "r&b", General New Age for "new age", alternative hip hop for "hip hop". Where a phrase names an umbrella, the classic tag also counts ("metal" accepts Metal and Heavy metal). Every annotation is visible per row in the YAML; four phrases have an empty expectation because the library holds no correct tag for them at all.

## Arm definitions

- Arm 1 (today): case-insensitive exact equality of the spoken phrase against the raw tag list, untrimmed. This is the generous reading of the current exact query; whether Jellyfin itself trims or case-folds the `Genres` filter value is unverified, and if it trims, "rock" and "soul" would additionally hit today via the leading-space tags ' Rock' and ' Soul'.
- Arm 2 (the simple competitor): split compound tags on ';', normalize, drop junk tags, then run the in-house `FuzzyMatcher` (same defaults production uses; threshold 60, the `FuzzyMatcher.DefaultThreshold` that `GetDefaultThreshold` returns for a user without an override). The canonical entry point `FindBestMatchWithScore` is the primary number; the same class's ranking entry `RankMatches` is printed as a diagnostic because the early exit measurably changes outcomes. `RankMatches` is not a pure no-early-exit twin of `FindBestMatchWithScore`: it also drops the maxLenDiff length band and the JF-598 containment tie-break, and it returns early only on an exact 100. On this snapshot the band difference changes no rank-mode outcome (verified: zero phrases flip when the band is applied to the ranking scan).
- Arm 3 (ceiling): whether ANY expected tag for the phrase exists in the normalized universe at all; the upper bound for any matcher.

Normalization (applied to both the phrase and every tag): trim, lowercase invariant, hyphens to spaces, '&' to ' and ', collapse whitespace runs. Comma-separated compound tags ("Alternative Rock, Electronic, Pop, Rock, Synth-Pop") were deliberately NOT split (the task scoped splitting to ';'); their components stay reachable only through containment scoring, which the fixture did not need.

Junk rule (arm 2 only; stated in full because it is load-bearing):

1. Under two characters after trim. The snapshot's single-letter tag 'A' is contained in almost every spoken phrase; before this rule was added, every phrase containing the letter "a" returned 'A' at containment 90 and arm 2 measured 12/59. This one tag is the difference between a meaningless and a meaningful arm 2.
2. No letter or digit anywhere (placeholder punctuation: '---').
3. First whitespace-separated token is all digits. This drops '254' plus the numeric-prefix artifacts '6 Grunge', '17 Rock', '21 Ska', '24 Soundtrack'. The task asked what was done with tags like "6 Grunge": dropped, because each is a numeric fragment glued to a real genre that exists elsewhere in the vocabulary, and two of them ('17 Rock', '24 Soundtrack') sort BEFORE the real 'Rock' and 'Soundtrack' tags and would steal those exact queries at containment 90.
4. An explicit non-genre metadata list: Geffen Records, Heavenly Records, Columbia (record labels), The National (a band name), Bass Players, Podcast, Sound Clip, BGM, Data, Genre, Misc, Other, <Unknown>, Sconosciuto (buckets and placeholders). None of them is a genre a spoken phrase can name.

After junk filtering, splitting, normalization, and deduplication the 324 raw tags produce 232 candidate values.

## Results

| Arm | Hits |
| --- | --- |
| Arm 1 exact (today) | 38/59 |
| Arm 2 normalize + FuzzyMatcher `FindBestMatchWithScore` | 31/59 |
| Arm 2 diagnostic: same normalization, `RankMatches` top-1 (no early exit) | 52/59 |
| Arm 3 ceiling (a correct tag exists) | 55/59 |

The headline surprise: arm 2 through the canonical matcher entry is BELOW today's exact match. The cause is mechanical, not semantic. `FindBestMatchWithScore` returns as soon as a candidate reaches containment 90, and in a universe built from a dirty library some longer tag containing the query almost always sorts before the exact match: "pop" returns "alternative pop", "funk" returns "funk rock", "metal" returns "alternative metal", "r&b" returns "contemporary r and b", "new age" returns "general new age". The reverse shape steals too: the JF-342 containment exemption keeps a short contained tag at 90, so "alt rock", "indie rock", "punk rock", "italian pop", "rhythm and blues" all lose to the bare "rock", "pop", "punk", "blues" entries that sort earlier. The ranking entry of the same class (see the arm definition above for its other differences from the canonical entry) resolves every one of these: 52/59, three points below the ceiling.

## Classification of every arm 2 miss (24 below ceiling, plus 4 with no ceiling)

Ranked steal, 21 phrases (the expected tag is the top-ranked candidate once the early exit is removed; all 21 resolve under the rank-mode diagnostic):

| Phrase | Arm 2 winner (score) | Expected top |
| --- | --- | --- |
| rock | acoustic rock (90) | rock |
| pop | alternative pop (90) | pop |
| hip hop | alternative hip hop (90) | hip hop |
| hip-hop | alternative hip hop (90) | hip hop |
| alt rock | rock (90) | alt rock |
| indie rock | rock (90) | indie rock |
| indie pop | pop (90) | indie pop |
| post rock | rock (90) | post rock |
| post-punk | punk (90) | post punk |
| synth pop | pop (90) | synth pop |
| r&b | contemporary r and b (90) | r and b |
| rhythm and blues | blues (90) | rhythm and blues |
| rythm and blues | blues (90) | rhythm and blues |
| punk rock | rock (90) | punk rock |
| metal (en) | alternative metal (90) | metal |
| funk | funk rock (90) | funk |
| new age | general new age (90) | new age |
| italian pop | pop (90) | italian pop |
| rock alternativo | rock (90) | rock alternativo |
| punk (it) | acid punk (90) | punk |
| metal (it) | alternative metal (90) | metal |

Translation gap, 2 phrases (the right tag exists but in the other language; the best scorer is below threshold, so the arm refuses cleanly rather than playing something wrong): "colonne sonore" (best "art song" at 50; expected Soundtrack) and "colonna sonora" (best "chanson" at 57; expected Soundtrack).

Synonym gap, 1 phrase: "musica leggera" (best "world music, altra" at 42; expected Pop).

No tag exists, 4 phrases: "chillout" (best "soul" at 50, clean refuse), "musica celtica" (best "acoustic" at 50, clean refuse), "swing" and "reggaeton" (both accepted a WRONG tag at containment 90: "new jack swing" and "reggae"; any fuzzy fix must keep a guard for this false-positive class).

Fragile hits worth naming honestly: "musica classica" (hits Classical at 77 only because classica and classical differ by one letter), "musica elettronica" (hits Electronic at 90 only through the elettronic/electronic window), and "musica dance", "musica rock", "musica soul" (hit at 90 only because the containment exemption keeps the genre word that rides the Italian carrier noun "musica"). These are orthographic luck, not translation handling; an Italian genre name sharing no stem with the English tag ("colonne sonore") still misses.

## Verdict (decision rule applied)

Arm 2, run through the canonical matcher entry as specified, leaves BOTH residues: a mechanical one (21 ranked steals, all resolved by the ranking entry of the same FuzzyMatcher class, 52/59) and a semantic one (2 translation gaps plus 1 synonym gap). The rule's second branch therefore fires: a model spike is justified to consider. The spike's fixture is the semantic residue, exactly: "colonne sonore" and "colonna sonora" (expected Soundtrack) and "musica leggera" (expected Pop); the 4 no-tag asks are ceiling limits, not spike material.

Two riders the maintainer should have when deciding. First, the plain fix is justified regardless of the spike and should not use the early-exit entry point: a normalization plus rank-style (or exact-first) resolution takes today's 38/59 to 52/59 with zero model work, and it would land at the `genreQuery` site in `PlayByGenreIntentHandler.cs` (around lines 149 to 168), naturally resolving the spoken phrase against the existing JF-997 `IGenreVocabularyIndex` vocabulary before the exact `Genres` query; per the task scope this was NOT written. Second, the measured arm 2 regression (31 versus 38) is a property of `FindBestMatchWithScore`'s containment early exit interacting with a dirty vocabulary, and any future fuzzy adoption anywhere a large normalized candidate list exists will hit the same mechanic. No usage frequency is reported anywhere in this document: the logs hold none, and none was inferred.

Reproducibility: `dotnet test Jellyfin.Plugin.AlexaSkill.Tests --filter "FullyQualifiedName~GenreTagMatchingMeasurementTests"` prints the full per-phrase table and asserts every number above.
