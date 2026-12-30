# Experiment card: JF-1034, the 'continua' kill root cause (2026-12-30; the maintainer's investigation authorization via fable; investigation ONLY)

## Question (the three hypotheses from the task, each predicting a different outcome on the arms)
HA SLOT-SYNONYM COLLISION: the bare 'continua'/'continuare' synonyms on the shared OnOffMode/PodcastAdvanceMode 'attivare' value compete with the ShowMore literal, and each added intent tips the balance. Predicts: N1 minus the bare synonyms (phrases kept) restores 'continua' green.
HB MODEL SIZE: it-IT (1928 samples, 2 to 4x the other spot locales) sits at a trainer limit where single-word literals degrade on intent addition. Predicts: N1 minus a material redundant-sample block (synonyms unchanged) restores 'continua' green, and the kill tracks counts.
HC NEITHER: both arms leave it dead.
The three live-shift rows with no 'continua' token (rapsodia, dark side, matrix) are sentinels in every arm: HA alone may not explain them.

## Arms (each = the N1 base + exactly one variable; ONE lab chain; control first and last)
- CONTROL-FIRST: redeploy N1 (the killing case), read. Expected: 'continua' red, sentinels per the 141629-class shifts where they apply (note: on the N1 base the earlier reads showed only 'continua' and 'Continua a guardare' shifted; the rapsodia/dark-side/matrix shifts appeared on the PHASE-4 content; record what this base does).
- ARM-A: N1 with the bare 'continua' and 'continuare' synonyms REMOVED from OnOffMode and PodcastAdvanceMode (the phrase forms 'continua con musica simile'/'continuare con musica simile' kept).
- ARM-B: N1 with a documented redundant sample block removed, NO synonym change (the block chosen: the WRAPPER-TWIN REDUNDANCY LAYER, every 'di '-infinitive twin and every headed 'chiedi a mia collezione' row across the model: 702 samples, 1930 to 1228, a 36.4 percent cut; the fixtures pin BARE TAILS so the battery rows keep their bare carriers; the exact families printed by the build: il/la/un/una-article carriers, musica/album/disco noun carriers).
- CONTROL-LAST: redeploy N1, read, expect zero changes vs control-first.

## Battery
The JF-1034 sentinel workingset: 'continua' (verdict), 'Continua a guardare', the PostPlay pin ('di continuare con musica simile quando la musica finisce'), the PodcastAdvance pin, 'di mettere la canzone rapsodia', "Suona l'album dark side of the moon", 'c'e un film che si chiama matrix', 'mostra di piu'', 'ancora', loop/shuffle/radio, the catalog canary. The full it-IT fixture battery rides every run.

## Decision table
- A saves 'continua' and breaks nothing: HA stands (the remedy path: re-test on the real phase-4/5 candidates, then the recorded --live transfer test with restore; ALL still subject to the maintainer's decision, no merge).
- B saves it: HB stands (same remedy path).
- Both save: run the discriminating pair if cheap, else report both with the caveat.
- Neither: HC; the ruled-out ledger grows; report.

## Also owed (fable): the 'mescola la coda' live re-read (the SMAPI error row of run 144853), folded into the next recorded --live run.

## Results
(filled after the arms)

## RESULTS (2026-12-30, the exclusive chain)
- CONTROL-FIRST (163025): FAILED on the recurring build-wait timeout (0 rows); the control readings for the SAME content (the same /tmp/n1n2/model_n1.json, sha f475cfbf3692) exist in this same session: N1N2 111552, rescue 123756 and 134550, all 'continua' no_selection, and the in-session CONTROL-LAST below.
- ARM-A, bare synonyms removed (164033): 'continua' -> ShowMoreIntent. SAVED. The setter pins green (PostPlayBehaviorIntent; the podcast row reads PlayPodcastIntent, same as the N1 controls), rapsodia PlayLibrarySongIntent, dark side PlayAlbumIntent, matrix Fallback. Minimal collateral.
- ARM-B, wrapper twins removed 36.4 percent (170228): 'continua' -> ShowMoreIntent. ALSO SAVED. But heavy collateral: the PostPlay pin misroutes to AnnounceAudioPlaysIntent, the podcast row to Fallback (the wrapper-tail rows lost their twins), matrix Fallback.
- CONTROL-LAST (172358): 'continua' no_selection, matching every prior N1 control: the session is stable and the base kills the row.

## VERDICT: BOTH factors are individually sufficient to restore the literal
The kill requires BOTH the bare 'continua'/'continuare' slot-synonyms present (H-A's factor) AND the model at scale (H-B's factor): removing either one restores the bare word. H-A and H-B are BOTH partially right; H-C is refuted. The JOINT mechanism: the trainer's arbitration for the single-word literal tips when the word is simultaneously a slot-synonym value AND the model sits at 1928 samples; either relief valve restores it.
THE REMEDY CANDIDATE (cheap, minimal collateral): the ARM-A shape, removing the bare 'continua'/'continuare' synonyms from the two shared types while keeping the phrase forms. Measured cost on ARM-A: the setter pins stay green; the unpinned spoken form 'quando finisce continua' (bare word behind the carrier) would lose its slot fill. Per the decision table, the remedy now goes through the re-test sequence on the REAL phase-4 and phase-5 candidates in the lab, then the recorded --live transfer test on minix with restore; NO merge and NO main model change without a new maintainer decision.
ARM-B is not a remedy (its collateral breaks the wrapper-tail rows), but it stands as the size evidence.
