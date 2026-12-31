# Experiment card: the TWIN + R-C arm (2026-12-31; fable's GO; the verdict is LIVE on minix, the lab only controls the build)
## Question
H-TWIN: giving the discovered carriers to the free-text twins lands the out-of-catalog titles on the twins with the phase-4 content in ('Di mettere la canzone {song}' on PlaySongIntent; 'c'e un film che si chiama {movie}' on PlayMovieIntent = R-C with the slot-cleanliness measure).
H-STEAL: the twin also steals IN-catalog titles from the same carrier.
## Arm (ONE live arm; album OUT)
Content = P4a + remedy + the two sample rows. Control = run 20261231-091922 (the SAME content minus the two samples, same day, etag +0YR0imG).
## Predictions WRITTEN FIRST
- 'di mettere la canzone forza' -> PlayLibrarySongIntent (ANY other outcome, specifically PlaySongIntent, = H-STEAL fires).
- 'di mettere la canzone rapsodia' -> PlaySongIntent with song='rapsodia' (H-TWIN holds; the containment-resolved value delegates to the free-text twin).
- 'suona la canzone pesci di latta' -> PlayLibrarySongIntent unchanged.
- 'c'e un film che si chiama matrix/john wick 4/jurassic park' -> PlayMovieIntent with movie = the CLEAN title (no 'che si chiama' carrier): R-C's slot measure.
- The 24 sampled movie rows + the battery: unchanged vs the control.
- 'continua' -> ShowMoreIntent; 'Quali sono le mie impostazioni' -> QuerySettingsIntent.
## Decision table
- H-TWIN holds and H-STEAL does not fire: the twin carriers are the road-3 fix for song and movie (still NO merge without the maintainer).
- H-STEAL fires (Forza to PlaySongIntent): the same-carrier rule holds; the twin needs a distinct carrier, not the discovered one; report.
- The movie rows fail the slot measure (carrier still swallowed): R-C needs the strip-side fix too (the JF-469 'che si chiama' entry in LeadingMediaNounPrefixes); report.
## Results
(filled after)

## RESULTS (2026-12-31, run 20261231-140236, etag fLauNmhNAikDO5ZahMhipw==)
- H-STEAL DOES NOT FIRE: 'di mettere la canzone forza' -> PlayLibrarySongIntent (MATCH, the in-catalog value stays on the catalog intent despite the twin carrying the same carrier).
- H-TWIN FAILS FOR THE CONTAINMENT VALUE: 'di mettere la canzone rapsodia' -> no_selection (the twin carrier did NOT rescue the containment-resolved value; it stays dead).
- COLLATERAL DAMAGE NEW: 'suona la canzone pesci di latta' -> no_selection (was GREEN on the control content 091922: adding the twin carrier KILLED the pesci row).
- R-C IS A FULL WIN ON THE FILM: all three 'c'e un film che si chiama X' rows -> PlayMovieIntent with movie = the CLEAN TITLE (matrix, john wick 4, jurassic park: no carrier swallowed). The slot measure passes completely.
- NEW COLLATERAL ON THE FILM: 'metti il film matrix' -> PlayVideoIntent (was PlayMovieIntent on the control): the R-C anchor shifted one sampled movie row to the sibling intent (semantically equivalent: PlayVideo plays the same; still a diff).
- 'continua' green (remedy holds), the p4 pin green, the canary green. Battery 342/348.

## VERDICT (CORRECTED per fable's read of the same run)
- R-C FILM: FULL WIN, confirmed: all three 'c'e un film che si chiama X' rows -> PlayMovieIntent with the CLEAN title. The slot measure passes completely.
- TWIN SONG: FAILED AND HARMFUL: rapsodia stays no_selection (H-TWIN refuted on this row), Forza holds (no H-STEAL), and 'suona la canzone pesci di latta' went no_selection while it was GREEN on the P4a control (091922): NEW collateral. The song twin sample must be REMOVED (it does not belong in any candidate).
- SURPRISE TO INVESTIGATE: 'Suona l'album dark side of the moon' came back to PlayAlbumIntent on this arm without the arm touching the album. Two variables changed together (the song twin + the R-C film sample): WHICH brought it back is unknown, or it is build noise. THE NEXT ARM IS R-C ONLY (without the song twin), same rows: if dark side stays green and pesci comes back green, R-C alone is the candidate.
- 'metti il film matrix' -> PlayVideoIntent: the workingset EXPECTATION was wrong (it reads the same on main): not a regression.
## POST-ARM STATE (2026-12-31)
restore-verify-11-v2 (run 20261231-143513): etag Ka53BbPQ (main content), ZERO failures, pesci and dark side back green on main. Minix is on main, proven.
