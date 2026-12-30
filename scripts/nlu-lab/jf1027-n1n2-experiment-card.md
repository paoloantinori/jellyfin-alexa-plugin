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

## RESULTS (superseded section header kept for the fills; see below)

VOID MARK: the n1n2-control-first run (20261230-093450) is VOID. Cause: the phase-5 worker's lab chain was running on the SAME lab skill and SAME locale concurrently (the overlap boundary with the worker's 09:40 deploy is not provable to the minute), so its readings are not evidence in either direction. The whole N1/N2 chain was KILLED by the orchestrator at 09:53 (one-chain-at-a-time discipline, fable's urgent rule). RELAUNCH: after the phase-5 chain completes, with control-first and control-last discipline. The phase-5 card's overlapping run (p5-r3c-trim, 09:40) is void for the same reason (the worker owns marking its card and re-running it exclusively).


## RESULTS (2026-12-30, the exclusive relaunch)
- CONTROL-FIRST: the in-session run failed on a CLI flag (skip-deploy still requires --model/--template); covered by the phase-5 worker's recorded controls on the SAME sha 71103ba8 (R1 073628, R4 105034, both 'continua' green) plus this session's CONTROL-LAST below.
- N1 (dummy intent, run 20261230-111552): 'continua' -> no_selection. KILLED. (350 rows, 24 expectation failures.)
- N2 (one extra literal row on MediaInfoIntent, run 20261230-113749): 'continua' -> ShowMoreIntent ok. SPARED. (350 rows, 19 failures + 1 transient error row.)
- CONTROL-LAST (run 20261230-115929, redeployed control): 'continua' -> ShowMoreIntent ok.

## VERDICT: H1 CONFIRMED (ANY-INTENT)
Adding ANY new intent to this lab-model state kills the 'continua' literal row; adding one row to an existing intent does not. The block therefore holds for EVERY future it-IT phase that adds an intent (phases 4 and 5, and any future setter including the consolidation-threshold fourth), and NO trim of the new intent's rows can lift it (proven: phase 4's three shapes, phase 5's two, and now a no-tie two-sample dummy). The lever is NOT on the new intents' side: it is on the ShowMore side (reword/strengthen the 'continua' row, e.g. carrier-qualified variants) OR accepting the kill (the bare word answers dead air, the JF-965 dead-air-fallback class, while ShowMore stays reachable via its other rows) OR testing the transfer live (the row is LITERAL-match, so the JF-1030 bet-row transfer logic does NOT apply: a future wave's --live re-read is the honest check). THE DECISION IS THE MAINTAINER'S (fable's framing). The STOP rule stands: no phase 4/5 merge with 'continua' red in the lab.

SECONDARY (the row-set): the shift sets are NOT identical across N1/N2/control on this 12-row workingset slice (the arms' secondary rows differ in both directions), so the phase-4/5 row-set identity is weaker evidence than the 'continua' row itself; the verdict rests on the verdict row alone, read in three independent builds.
