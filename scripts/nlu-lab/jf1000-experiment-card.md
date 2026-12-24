# JF-1000 Gate 5 experiment card (written BEFORE the lab arms; control R1 is the card's first step)

## Question

Can it-IT genre asks win NLU SELECTION on the shapes that lose today (live run 20261224-190741: bare-infinitive tails stolen by PlaySongIntent 4/4; "musica del genere" stolen by PlaySongIntent 4/4; "il genere" no-selection 4/4) via anchored carrier rows alone, without any slot-type change (the it-IT SearchQuery genre slot is the parked JF-642/JF-823 decision class)? Which family wins?

## Rival hypotheses (each predicts a DIFFERENT table on at least one row set)

- H1 (sample-gap, the JF-844 class): each losing shape loses only because no sample covers it; adding a family's rows flips exactly that family's probe rows to PlayByGenreIntent, with every sentinel and every other family's rows unchanged. Predicts: arm A flips the 5 A rows only; arm B flips the 7 B rows only; arm C flips the 6 C rows only.
- H2 (free-text dominance): the trainer keeps awarding any "<bare_infinitive> <multi-word span>" tail to PlaySongIntent's "{bare_infinitive} {song}" free-text row regardless of anchored genre rows (the span "genere jazz" is exactly the class PlaySong's free-text slot eats); only carriers whose imperative surface has no free-text competitor (the B noun form "Musica del genere {genre}" and the C article form) can win. Predicts: arm A's bare tails ("mettere genere jazz" etc.) STAY PlaySongIntent while its Di rows ("di suonare genere jazz") may flip; arm B and C flip all their rows.
- H3 (no carrier wins): selection for genre-shaped asks is owned by the competitors' statistics (radio/song/mood/artist), and no anchored row family can beat them; every arm's probe rows read as the control did (steal or no-selection). Decision then: land nothing, report the slot-type question to the maintainer.

## Arms (one family per arm; each family carries its full landing set: imperative/core + anti-pattern-#12 Di twin + JF-844 bare-infinitive remainder twin)

- Control: template HEAD as-is (PlayByGenre 8 samples).
- Arm A (5 rows): Riprodurre genere {genre}, Suonare genere {genre}, Mettere genere {genre}, Di suonare genere {genre}, Di mettere genere {genre}. Completes the EXISTING anchored genere family (JF-585) to full twin discipline.
- Arm B (7 rows): Musica del genere {genre}, Suona musica del genere {genre}, Metti musica del genere {genre}, Di suonare musica del genere {genre}, Di mettere musica del genere {genre}, Suonare musica del genere {genre}, Mettere musica del genere {genre}.
- Arm C (6 rows): Suona il genere {genre}, Metti il genere {genre}, Di suonare il genere {genre}, Di mettere il genere {genre}, Suonare il genere {genre}, Mettere il genere {genre}.

Static predictions (nlu_static matcher, run before the arms): each arm adds PlayByGenreIntent spec-1 coverage ONLY to its own family's probes; no sentinel's static match changes in any arm. All 18 candidate rows are Gate-1 ABSENT (cli.py carriers, output quoted in the report).

## Battery

scripts/nlu-lab/workingset-jf1000-phase2.yaml (26 rows: 18 candidate probes, 6 sentinels: PlayMoodMusic "musica rilassante", PlaySong "mettere magnolia", PlayArtistSongs "suona pink floyd", PlayMovie "suona il film ada", and the two EXISTING PlayByGenre anchored rows "metti genere jazz"/"riproduci genere jazz" the arms must not dislodge; 2 observation rows "suona jazz"/"metti blues" judged on stability only) + the full it-IT fixture corpus (296 rows) rides every run as additional sentinels.

## Run order (Gate 5: control FIRST and LAST; Gate 4: A/A on the same deployed model before attributing)

R1 control deploy + battery; R2 control A/A (--skip-deploy, same model, expect-zero-changes); R3 arm A; R4 arm B; R5 arm C; R6 control redeploy + battery (drift check: must agree with R1 on all rows stable in the R1/R2 A/A pair).

## Decisions

- Exactly one arm flips its family's rows with sentinels stable: land that family.
- Multiple arms win their own rows: land the family whose shapes are live-evidenced failures (A: the 4/4 PlaySong steal of the wrapper tails; B: the 4/4 PlaySong steal of "suona musica del genere jazz"; C: the 4/4 no-selection), preferring the family that also REPAIRS a wrapper-tail steal (the JF-844 class is the one with device-reachable consequences); document the rest as available follow-ups, NOT landed (minimal-change discipline).
- A sentinel or observation row changes in an arm: that arm is interference-void for the landing decision; investigate before the next arm.
- H3 survives (no arm flips): land NOTHING; the report states that no carrier wins inside the parked slot-type constraint and escalates the slot-type decision to the maintainer.
- Wrapper-twin rows that lose arbitration to another intent are DROPPED, not forced (JF-965), with the residual documented.

## Results (filled in after the runs; predicted vs observed per arm)

- R1 control-first (20261224-220216; supersedes the first attempt 20261224-194305, TAINTED by the concurrent JF-1020 card's mid-battery eTag flip and correctly refused by the JF-978 bracket): the lab reproduces all three live failure families on the core shapes (A tails: 'mettere/riprodurre/suonare/di suonare genere jazz' PlaySongIntent steal, 'di mettere genere jazz' no_selection; 'musica del genere jazz' no_selection; all six C rows no_selection). Lab-vs-live divergences recorded, not armed: 'metti blues' no_selection on lab (live: PlayArtistSongsIntent raw fill; the artist catalog is absent on the lab skill) and 'mettere magnolia' no_selection on lab (a workingset-authored sentinel row: no live artifact exists for it; the earlier 'live: PlaySongIntent' attribution was unsourced and is withdrawn per the merge-round review).
- R2 control A/A (20261224-222455): 0 changed of 322 rows. Noise floor zero; every row is usable evidence.
- R3 arm A (20261224-224432): observed = H1's prediction exactly. All 5 A probes flipped green with genre="jazz" filled; every routed row outside the family identical to control; one corpus-riding row ('Riproduci il podcast serial') errored on a transient SMAPI 500 (transport class, JF-406; not a routing change; investigated before arm B per the surprise rule). H2 refuted for A: the anchored bare-infinitive rows DID beat PlaySongIntent's free-text row.
- R4 arm B (20261224-230506): observed = H1's prediction. All 7 B probes green ('di suonare musica del genere jazz' flipped from the PlayMoodMusicIntent steal on control); zero rows outside the family changed.
- R5 arm C (20261224-232512): observed = H1's prediction. All 6 C probes green; zero rows outside the family changed.
- R6 control-last (20261224-234459): agrees with R1 control-first on every routed row (one transient-500 ERROR row, 'suona la band radiohead', the same transport class). No session drift; the arms stand.
- Verdict: H1 survives on all three arms; H2 and H3 refuted. Multiple families won their own rows with clean sentinels, so the card's preference rule decides: family A lands (the only family repairing the device-reachable wrapper-tail steal, completing the existing JF-585 anchored family to full twin discipline); families B and C are NOT landed (minimal-change discipline) and their lab results are recorded here for the maintainer's follow-up-or-drop call: B = 7 rows ('Musica del genere {genre}', 'Suona/Metti musica del genere {genre}', their Di and bare-infinitive twins), arm 20261224-230506, 7/7 flips, live-evidenced shape 'suona musica del genere jazz' (PlaySong steal, live 4/4); C = 6 rows ('Suona/Metti il genere {genre}', Di and bare twins), arm 20261224-232512, 6/6 flips, live-evidenced shape 'suona il genere jazz' (no_selection, live 4/4).
