# Experiment card: P4b, the QuerySettings sample rephrase on the live skill (2026-12-30 night, the night constraint in force: profile-nlu only)
## Question
Does the three-row live shift (rapsodia dead air, dark side to PlayNextEpisode, matrix to Fallback) depend on the SHAPE of the QuerySettings sample heads? P4a (the floor pair 'Quali sono le mie impostazioni' + 'dirmi le mie impostazioni', content identical to the 203430 test lineage) leaves them shifted. H-P4b: rephrasing both rows away from the 'Quali' question head and the 'di dirmi' wrapper head changes the arbitration enough to unshift them. H0: the shift is invariant to the sample wording (then the phase-4 cost stands as measured and the choice is publish-with-cost or hold).
## Arm (one variable: the two sample texts, nothing else; the remedy stays applied)
P4b tree = the phase-4 worktree with the two it-IT QuerySettings samples replaced by: 'dimmi le mie impostazioni' (the plain imperative; the Di twin rides by construction per the family rule) and 'elenco delle mie impostazioni' (a noun head, the shape the phase-5 rooms rows use). Control: the P4a content (the recorded 203430 live read is its control reading; this session's 215636 is the main-content control).
## Battery
The remedy-livetest workingset (continua, the four shift rows, pesci, the pins, loop/radio, canary). Read --live, recorded, compared against 203430 (P4a) and 215636 (main).
## Decision table
- The three rows unshift AND the pins stay green AND continua green: H-P4b stands; the rephrase becomes the phase-4 shape candidate (still NO merge without the maintainer).
- The rows stay shifted: H0; the measured cost stands; report.
## Results
(filled after)

## RESULTS (2026-12-30 night, run 20261230-223145, etag F3VZqcETdePWBwnl/rHd0Q==)
- 'continua' -> ShowMoreIntent (green; the remedy holds with the rephrased samples).
- rapsodia -> no_selection, dark side -> PlayNextEpisodeIntent, matrix -> AMAZON.FallbackIntent: ALL THREE STILL SHIFTED, identical to P4a/203430.
- pesci green. Notably BOTH old-head pin utterances ('Quali sono le mie impostazioni' and 'dirmi le mie impostazioni') still route to QuerySettingsIntent: the trainer generalizes the intent's coverage beyond the literal sample texts.
- Battery 341/350 ('metti la radio' a transient error row; 'attiva la radio' -> TurnRadioOnIntent is the standing behavior, the workingset expectation wrong).

## VERDICT: H0. The three-row shift is INVARIANT to the QuerySettings sample wording.
The rephrase arm changed exactly one variable and the shift did not move: the phase-4 publishing cost (the three rows) stands as measured regardless of sample shape. P4a and P4b together close the phase-4-content-shape lever: the shape does not matter. The maintainer's phase-4 choice reduces to: publish with the remedy accepting the three measured shifts, or hold. The old-head pin coverage generalization is a positive secondary finding (the intent routes both the question and imperative heads even when the samples carry neither).
