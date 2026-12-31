# Experiment card: the catalog-MEMBERSHIP test for the three-row shift (2026-12-31; the maintainer's road-3, the night rules in force)

## Facts on the record before the arms
- ALL THREE victim slot types are WIRED live (get-interaction-model it-IT: SongTitle, AlbumName, MovieTitle all valueSupplier=True with EMPTY values lists; the static seeds are gone from the live model).
- The song wiring gate is ON (CatalogSongSyncEnabled=true in the on-disk XML).
- Determinism datum: restore-verify-2 vs restore-verify-5 (SAME etag 5f7WP): 333 rows compared, ZERO changes. The fresh-etag rebuilds (restore-verify-7, Ka53BbPQ) also read zero failures.
- The pesci wrinkle stands as a wrinkle (not in the library, SongTitle wired, green live; the card records it unexplained).

## Question (one variable: the SLOT VALUE's catalog membership; the utterance shape held to the shift-row forms)
Does the three-row live shift track whether the slot value resolves in the wired catalog?
- HC-YES (fable's hypothesis class): in-catalog/seed values hold the routing, out-of-catalog values die. The lever becomes the catalog/synonyms.
- H-INV: the shift is value-independent (the intent's presence shifts those ROWS for any value). The lever is not the catalog.
## Arms (ONE run on the P4a content: the phase-4 branch + remedy, position 21, the P4a sample pair)
Workingset rows, per victim slot: one IN-LIBRARY value (album 'Takk...', song 'Forza', movie 'John Wick 4'; all 1-3-word pronounceable titles verified present), one SEED value where the committed seed has titles (album 'Thriller', movie 'Jurassic Park'; the SongTitle live model has no static seed, so the song control is the real value only, noted), the three out-of-catalog shift rows as-is, 'continua', the two phase-4 pin utterances, pesci, loop/radio, the canary.
## Decision table
- In-catalog rows green + out-of-catalog rows dead: HC-YES; the lever is the catalog/synonyms (a fix path exists: verify the remedy+catalog behavior on the real candidates).
- Everything green: H-INV; the shift is value-independent; the publishing cost stands as three rows regardless of values.
- Mixed: record per row honestly (the membership of each value may differ).
## Results
(filled after)

## RESULTS (2026-12-31 morning, run 20261231-091922, etag +0YR0imGz8jr2rrlwEJcjQ==, the P4a content redeployed)
- album REAL 'Live Through This' -> PlayAlbumIntent GREEN; album SEED 'Thriller' -> PlayAlbumIntent GREEN: the album slot NEVER shifts, either value.
- song REAL 'Forza' -> PlayLibrarySongIntent GREEN.
- movie REAL 'John Wick 4' -> FindSongByArtistIntent (not PlayMovieIntent); movie SEED 'Jurassic Park' -> AMAZON.FallbackIntent: the movie slot shifts for BOTH values.
- The three out-of-catalog shift rows: STILL SHIFTED identically (rapsodia no_selection, dark side PlayNextEpisode, matrix Fallback).
- 'continua' green (the remedy holds), the p4 pin green, pesci green. Battery 344/354.

## VERDICT (CORRECTED per fable's review of the run): HC-YES HOLDS for album and song (two of three slots).
- Album slot: VALUE-DEPENDENT exactly like the song, on the SAME carrier 'Suona l'album {album}': Thriller (seed) and Live Through This (library) GREEN while dark side of the moon (ABSENT from the library) goes to PlayNextEpisodeIntent. The first card draft wrongly called the album value-independent: the run's own rows refute it.
- Song slot: VALUE-DEPENDENT ('Forza' green vs 'rapsodia' dead, same shape). 'rapsodia' resolves only by ER containment against the longer 'Rapsodia su un tema di Paganini': the candidate mechanism is that containment-resolved values die under the phase-4 arbitration. NOT PROVEN, recorded as the candidate.
- Movie slot: INCOMPLETE VERDICT, THE MAIN CONTROL IS MISSING (fable's second correction): John Wick 4 and Jurassic Park die on the P4a build, but NO recorded run reads those two rows on main, and PlayMovieIntent has no 'c.e un film che si chiama {movie}' sample (pure generalization): they might be red on main too. THE CONTROL RUN (membership-main-control, the four rows + the three shift rows on main) is in flight.
The practical consequence if the control confirms: the real publishing cost lands only on titles NOT in the library (requests that would be not-found anyway) plus the containment case, and the R-C lever on the movie remains to test.
HC-YES and H-INV are both refuted in their simple forms; the shift is a per-slot phenomenon with at least two behaviors (value-dependent for the song, value-independent for the movie, immune for the album). The research, the membership data, and the ruled-out ledger go to the maintainer together with the unchanged decision: publish with the remedy accepting the measured shifts (now per-slot known: the album command is UNAFFECTED, the song command dies on containment-resolved values, the movie command dies on all values), or hold. THE REMEDY STILL HOLDS everywhere (continua, pesci, the pins green on every arm).

## THE MAIN CONTROL (run 20261231-131657, etag Ka53BbPQ, solo after the state proof)
ALL SEVEN ROWS GREEN ON MAIN: album REAL PlayAlbumIntent, song REAL PlayLibrarySongIntent, movie REAL John Wick 4 -> PlayMovieIntent, movie SEED Jurassic Park -> PlayMovieIntent, and the three shift rows on their main behaviors.

## THE COMPLETE MEMBERSHIP PICTURE (main vs P4a, every cell measured)
- ALBUM: value-dependent, HC-YES holds. In-library (Live Through This) and seed (Thriller) GREEN on P4a; absent (dark side) green on main, PlayNextEpisode on P4a.
- SONG: value-dependent, HC-YES holds. Exact in-library (Forza) GREEN on P4a; containment-only (rapsodia) green on main, no_selection on P4a.
- MOVIE: value-INDEPENDENT shift. John Wick 4 (in-library) and Jurassic Park (seed) BOTH green on main (PlayMovieIntent, the control's finding) and BOTH dead on P4a (FindSongByArtist / Fallback): the movie slot dies regardless of value. R-C (real anchors on PlayMovieIntent) is its lever, still to test.

## THE PRACTICAL COST, REFINED
The publishing cost of phase 4 is NOT three broken commands: the ALBUM and SONG commands keep working for every in-library and seed value (the real user requests); they die only for out-of-library or containment-only asks (requests that would be not-found or containment-guessed anyway). The MOVIE command dies for all values (the R-C lever pending). The original three-row framing overstated the cost for album and song.
