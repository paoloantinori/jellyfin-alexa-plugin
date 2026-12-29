# JF-1027 phase-2 experiment card (written before the first lab deploy, Gate 5)

Worker: the JF-1027 phase-2 dispatch (branch jf1027-phase2-postplay, worktree
agent-a7fa6143ea49dfdba). Date opened: 2026-12-29. The lab slot is free
(coordinator-verified); no live-skill deploy happens from this worker.

## The question, as rival hypotheses

The phase-2 change adds, per locale: the PostPlayBehaviorIntent sample family
(the end-of-song carrier + the decision slot), TWO new value entries on the
SHARED OnOffMode vocabulary (the continue-with-similar-music family = id "on",
the stop-at-the-end family = id "off"), the slot declaration, and the dialog
entry. The bare similarity phrases of the radio families are deliberately
absent as rows; they ride only behind the carrier (the Gate-1 collision rule).

- H1 (inert-addition hypothesis): the new rows and the extended OnOffMode
  vocabulary are arbitration-neutral. Prediction: on every spot locale, all
  rows that pass on the control still pass on the candidate, the two new pins
  route PostPlayBehaviorIntent with `postplay` filled, and the radio
  sentinels keep their intents.
- H2 (steal hypothesis): a new carrier or the extended OnOffMode vocabulary
  steals an existing ask: the radio rows ("continua con musica simile" class)
  or the resume/continue sentinels flip intent or lose their fill on the
  candidate. Prediction differs from H1 on exactly those rows.
- H3 (trainer-pickup hypothesis): the trainer fails to pick up the new rows:
  the new pins read Fallback/no_selection on the candidate (the JF-1020
  `di rallentare` signature). Prediction differs from H1 on the NEW pins only.

## The arms

Per spot locale (it-IT, en-US, de-DE, fr-FR, es-ES):

- R1 control-first: deploy the HEAD model (the phase-1 landed model JSON
  extracted from git HEAD), run the workingset battery
  (workingset-jf1027p2-<locale>.yaml). Baseline. NOTE (battery deviation from
  phase 1, recorded here on purpose): the battery is the focused workingset
  (9-12 rows: the 2 new pins, the radio/resume/continue sentinels that share
  the change's surface words per Gate 1, the sibling PodcastAdvance rows, and
  the bare similarity radio rows as observation rows), not the full committed
  fixture corpus; the full-corpus choice of phase 1 costs ~15 min/run per
  locale and this phase's cross-locale 17-template surface makes the focused
  sentinel battery the discriminating set with the same A/A discipline. The
  full-corpus live confirmation rides the orchestrator's post-deploy wave.
- R2 control A/A: `--model --skip-deploy` on the same deployed control build.
  Gate-4 noise floor.
- R3 candidate: `--template` (deploys this branch's regenerated model; the
  committed fixtures now carry the new pins, but the battery is the same
  workingset, so the candidate vs R1 comparison is row-identical).
- R4 control-last: redeploy the HEAD model, run the battery again. R4 vs R1
  must be zero-changes outside nothing (the workingset carries no
  red-until-deploy rows for the control): any difference voids R3's verdict.

## The decisions each outcome leads to

- H1 observed: ship the batch; the pins land RED-UNTIL-DEPLOY on the live
  skill (green only after the orchestrator's deploy wave).
- H2 observed on locale L row R: the offending row or synonym is REPHRASED or
  DROPPED on L (the JF-965 twin-drop rule), the arm re-runs, the residual
  documented in the report.
- H3 observed on locale L: the row family is reworked per the JF-1020
  recovery record; if it still reads Fallback, the locale's family is dropped
  to it-IT-only and the residual filed.
- Any verdict on a row the A/A pair showed unstable is not evidence; re-run
  the single row once before attributing.

## Results (filled per arm as the runs land)

TBD
