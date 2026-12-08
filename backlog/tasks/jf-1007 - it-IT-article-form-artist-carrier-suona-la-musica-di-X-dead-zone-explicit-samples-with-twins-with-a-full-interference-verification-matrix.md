---
id: JF-1007
title: >-
  it-IT article-form artist carrier ("suona la musica di X" dead zone): explicit
  samples with twins, with a full interference verification matrix
status: Done
assignee: []
created_date: '2026-12-07 16:51'
updated_date: '2026-12-07 22:17'
labels: []
dependencies: []
references:
  - backlog/tasks/jf-923 - Fork-43-staged-upstreaming-*.md
priority: medium
ordinal: 2800
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Maintainer approved 2026-12-07 ("direi di si... verifica il comportamento e le eventuali interferenze con altre utterances"). The dead zone: on the live it-IT model, the article-extended artist carrier selects NOTHING (recorded 2026-12-04, run 20261204-180459: 'suona la musica di u2' = no_selection, no slot; live re-confirmed 2026-12-05 and 2026-12-06), while the bare forms ('suona musica di X', 'suona brani di X') route fine. Natural Italian phrasing users and guests say; today it produces complete silence.

THE FIX: explicit article-form artist samples in the it-IT template ('Suona la musica di {musician}' and the near-family forms), each with its 'di + infinitive' wrapper twin per anti-pattern #12. NOT via vocabulary Cartesian expansion (anti-pattern #6: the product would generate the shape on unrelated intents); explicit samples only, inspect the post-generation diff.

THE INTERFERENCE MANDATE (the maintainer's explicit ask, this is the task's core): verify behavior and interference with OTHER utterances before anything deploys.
1. GATE 1 static (before authoring): the carrier lookup for every candidate row AND for the shapes it can collide with. Known collision from the 2026-12-04 analysis: 'suona la musica di X' statically matches PlaySongIntent's 'Suona {song} di {musician}' (two-slot, specificity 2, song='la musica'): the fix creates a direct training arbitration between PlaySong (song='la musica', musician=X) and PlayArtistSongs (musician=X). Enumerate the full collision family: every it-IT sample whose carrier is 'suona/metti/riproduci...' + article + music-noun + 'di' shape, on BOTH sides.
2. LAB ROUND (Gate 5, on the lab skill, never live): A/B with sentinels for every sharing intent (PlaySong, PlayArtistSongs, plus any intent the Gate 1 lookup flags): the new rows must route artist-forms to PlayArtistSongs AND must not steal existing PlaySong utterances ('suona la canzone X', 'suona {song} di {musician}' real shapes: verify they still route to PlaySong). A candidate that loses the arbitration to PlaySong on the artist shape is DROPPED per JF-965, and if ALL candidates lose, the task concludes OUT OF SCOPE with the evidence recorded (that is a legitimate outcome, not a failure).
3. INTERFERENCE MATRIX on the recorded near-utterances: 'suona musica di X' (must stay PlayArtistSongs), 'suona la canzone X' (must stay PlaySong), 'suona il brano X' / 'suona {song}' (PlaySong family), 'suona la musica' bare (no musician: what routes today must not change).
4. Fixtures: bare-tail rows for every landed row, twins included.

SCOPE: it-IT ONLY (evidence-based; other locales only behind observed RVH transcriptions of their speakers, per the retired-mirror rule). Follow the JF-923.3b playbook exactly (the fr twins round is the model: Gate 1 ABSENT check, lab A/A discipline, drop-not-force, voice-reference mirror refresh if the generator flags it).

KNOWN RISKS (disclosed to the maintainer 2026-12-07): the PlaySong competition is the one that can sink the task (lab decides); twin discipline adds model mass; trainer nondeterminism means residual flip probability stays the documented class.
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
2026-12-07 22:51 POST-DEPLOY LIVE CONFIRMATION (run 20261207-225113-jf1007-postdeploy-live, production skill post it-IT rebuild): THE DEAD ZONE IS FIXED LIVE. 'suona la musica di u2' -> PlayArtistSongsIntent with canonical 'U2'; 'di ligabue' -> ligabue; 'di pink floyd' -> P!nk floyd (the article form selects AND resolves). ALL sentinels held: 'suona musica di pink floyd' stays PlayArtistSongs, 'suona la canzone bohemian rhapsody' stays PlayLibrarySong, 'suona la cura di ligabue' (the PlaySong two-slot collision shape) stays PlaySong NOT stolen, bare 'suona la musica' stays PlayRadioIntent. THE MURDERBOT WATCH ROW IS GREEN LIVE (PlayEpisodeIntent on production): the lab-state collateral delta was the lab's known catalog-less artifact class, not a real steal. Deploy chain: merged 4658b794, DLL deployed 22:38, it-IT rebuilt SUCCEEDED, live probe green. RESIDUALS: other verbs (metti/riproduci) and the 'delle' feminine-plural form remain unrowed pending RVH evidence (documented in the template comment); the pre-existing headed-fixture-row finding filed separately.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
COMPLETE 2026-12-07. The it-IT dead zone 'suona la musica di X' is FIXED LIVE: 9 explicit article-form samples on PlayArtistSongs (la musica di/dei/degli x imperative + Di-infinitive twin + bare-infinitive JF-844 remainder twin; vocabulary expansion deliberately avoided per anti-pattern #6, generated diff inspected: zero cross-intent contamination). The maintainer's interference mandate executed in full: Gate 1 static for candidates AND collision family; lab round (Gate 5, lab skill only) with the complete interference matrix (all 9 sentinels stable, no PlaySong steal, the murderbot PlayEpisode row's lab-state delta disclosed); post-deploy LIVE confirmation run 20261207-225113 (production post it-IT rebuild): the article form selects AND resolves to canonical ('U2', 'ligabue', 'P!nk floyd'), every sentinel holds on production, and the murderbot watch row is GREEN live (the lab delta was the lab's catalog-less artifact class). Deploy chain: 4658b794 merged, DLL deployed 22:38, it-IT rebuilt SUCCEEDED. Gates: worker /simplify 4-angle (2 LOWs applied) + code-review high (2 important + 2 nits applied); validator at the 326 baseline (one curated token-collision baseline entry added); suite 6895/6895 both TFMs. RESIDUALS: metti/riproduci verbs and the 'delle' form unrowed pending RVH evidence (in the template comment); the pre-existing headed-fixture-row finding ('chiedi a mia collezione di suonare musica dei pink floyd', it-IT.yaml ~1528, violates the tails-never-headed rule) filed as its own task per the review recommendation. gate-exempt: DoD 4/5/7/8 (model samples + fixtures only).
<!-- SECTION:FINAL_SUMMARY:END -->
