# Experiment card: the 'continua' rescue, ShowMore-side arms on the N1 base (2026-12-30, the maintainer's option 1, lab-only)

## Authorization
The maintainer's '1' (via fable): try to fix it IN THE LAB, the real skill untouched, no merges, no waves. Fable's arm design: one arm at a time, one variable per arm, on the N1 base (main + the dummy intent, the killing case).

## Question (rival hypotheses)
HR1 CLUSTER-WIDENING: adding carrier-qualified neighbor rows on ShowMoreIntent ('continua pure', 'continua la lista', 'vai avanti'; Gate-1 verified ABSENT, no collision with ContinueWatching/Resume/Next/PostPlay) re-anchors the 'continua' family and restores the bare 'continua' -> ShowMoreIntent.
HR2 STEM-REINFORCEMENT: adding same-stem adverbial variants ('continua per favore', 'continua ancora') restores it by strengthening the 'continua'-stem cluster instead.
HR0 NEITHER mechanism works (the kill is structural to intent-addition and no ShowMore-side row addition lifts it).
Predictions differ on the verdict row per arm; the sentinels must stay green in ANY saving arm.

## Arms (each = N1 + exactly one variable)
- CONTROL-FIRST: redeploy the N1 model, read. Expected: 'continua' red (the killing case reproduced in-session).
- R1: N1 + three carrier-qualified neighbor rows on ShowMoreIntent.
- R2: N1 + two same-stem adverbial variants on ShowMoreIntent ('continua ancora' shares 'ancora' with an existing ShowMore literal: same intent, no steal surface).
- CONTROL-LAST: redeploy N1, read, expect zero changes vs control-first.

## Battery
The verdict row 'continua' (expected ShowMoreIntent) plus the sentinels: 'mostra di più' (ShowMore literal), 'ancora' (ShowMore literal), 'Continua a guardare' (ContinueWatching literal), 'riprendi'/'avanti' (observation rows, Resume/Next generalization forms), one PostPlay 'continuare' row ('di continuare con musica simile quando la musica finisce', expected PostPlayBehaviorIntent), loop/shuffle/radio, the catalog canary, and the N1N2 slice rows for continuity.

## Decision table
- Any arm holds 'continua' green AND breaks no sentinel: REPORT the arm (then re-try it on the REAL phase-4 and phase-5 candidates before any merge talk; merge still subject to the STOP rule and independent review).
- No arm saves it: STOP and report; publish-anyway-vs-hold returns to the maintainer.
Phases 4 and 5 stay UNMERGED throughout.

## Results
(filled after the arms)

## RESULTS (2026-12-30, the exclusive chain)
- N1 CONTROL-FIRST (123756): 'continua' no_selection; PostPlay sentinel green; 'Continua a guardare' -> PlayVideoIntent (RED ON THE N1 BASE ITSELF: the any-intent shift touches a SECOND literal row beyond 'continua'; this row was not in the phase-4/5 workingsets, so their candidates were never measured on it).
- R1 (130154): 'continua' no_selection. HR1 REFUTED.
- R2 (132320): 'continua' no_selection. HR2 REFUTED.
- N1 CONTROL-LAST (134550): 'continua' no_selection; identical to control-first (session stable).

## VERDICT: H3 CONFIRMED, no arm saves 'continua'
Both mechanisms refuted on the N1 base; the kill survives a second literal row ('Continua a guardare' also shifted on the N1 base). The publish-anyway-vs-hold choice returns to the maintainer per the decision table; the maintainer's follow-up ('in locale puoi deployare quanto vuoi', via fable) authorizes the live transfer test on minix: a phase-4-branch wave WITHOUT merging to main, the recorded --live read of 'continua' + the sentinel battery against the live control 20261230-015155, then restore main on minix in both outcomes, with the phase-4 pipeline (independent review, en/de/fr, merge under the usual rules) resuming only per the transfer result.
