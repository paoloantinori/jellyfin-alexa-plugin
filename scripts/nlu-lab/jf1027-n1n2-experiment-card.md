# Experiment card: N1/N2, is the 'continua' kill specific to ANY new intent or to ANY change? (2026-12-30, fable's proposal)

## Question (rival hypotheses predicting different outcomes)
H1 ANY-INTENT: the lab model (control 71103ba86cab, run 034011) sits in a state where ADDING ANY NEW INTENT moves 'continua' (ShowMoreIntent literal) to no_selection. Prediction: N1 (dummy intent) kills it; N2 (one extra sample row on an existing unrelated intent) does NOT.
H2 ANY-CHANGE: the state is unstable under ANY content change. Prediction: BOTH N1 and N2 kill it.
H3 SPECIFIC: something shared by phases 4/5 causes it. Prediction: NEITHER kills it.
Each arm differs from the control in ONE variable. The control arm runs FIRST and LAST; if the two control runs differ, the session drifts and the middle arms are void.

## Arms
- CONTROL: the committed it-IT model (71103ba86cab), deployed fresh, full battery.
- N1: control + ONE minimal dummy intent (2 literal samples, no slots, neutral nonsense words 'brevvolo'/'brevello' that tie to nothing).
- N2: control + ONE extra literal sample row ('vai al brevvolo') on an unrelated existing intent (MediaInfoIntent), NO new intent.
- CONTROL-LAST: redeploy the control model (cached build; recorded), battery, expect zero changes vs control-first.

## Battery
The full it-IT fixture battery (338 rows) + a workingset pinning 'continua' explicitly as the sentinel (observation row) plus the loop/shuffle/radio family. The verdict row is 'continua' alone; the row-SET comparison against the phase-4/5 shift is secondary evidence.

## Decision table
- N1 kills, N2 spares: H1 -> the block holds for EVERY future it-IT phase; the lever is on the ShowMore side (MAINTAINER decision, not the orchestrator's).
- Both kill: H2 -> the lab STOP rule on this row is uninformative without a --live read; the live model must arbitrate (recorded --live runs before any merge decision).
- Neither kills: H3 -> examine what phase 4/5 share.
The STOP rule stands regardless: no phase 4/5 merge with 'continua' red in the lab.

## Results
(filled below after the arms)
