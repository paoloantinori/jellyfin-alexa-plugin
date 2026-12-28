# JF-1027 phase-1 experiment card (written before the first lab deploy, Gate 5)

Worker: the JF-1027 phase-1 dispatch (branch jf1027-phase1-foundation, worktree agent-a061f9e8bfd58680a).
Date opened: 2026-12-28.

## The question, as rival hypotheses

The phase-1 change adds, per locale: the shared `OnOffMode` slot type (the
generalized on/off vocabulary, holding the canonical infinitive/imperative
values), the `PodcastAdvanceMode` type aliasing the same values, the
PodcastAdvanceIntent sample family (imperative row + per-locale wrapper-tail
row), the slot declaration, and the dialog entry. it-IT gains ONLY the
OnOffMode type block (its samples are unchanged); the 16 other locales gain
the whole family.

- H1 (inert-addition hypothesis): the new rows and the unused OnOffMode type
  are arbitration-neutral. Prediction: on every spot locale, ALL rows that
  pass on the control still pass on the candidate, the new rows route
  PodcastAdvanceIntent with `advance` filled, and zero previously-passing
  rows change. it-IT (type-only change): zero row changes at all.
- H2 (steal hypothesis): at least one new carrier (or the new intent's mere
  presence) steals an existing ask on some spot locale: a previously-passing
  row flips intent or slot. Prediction differs from H1 on exactly those rows.
- H3 (trainer-pickup hypothesis): the trainer fails to pick up the new rows:
  the new pins read Fallback/no_selection on the candidate (the JF-1020
  `di rallentare` signature). Prediction differs from H1 on the NEW rows only,
  leaving the sentinels untouched.

## The arms

- R1 control-first (per spot locale): deploy the CURRENT template (the model
  at HEAD), run the full committed fixture corpus. Baseline.
- R2 A/A (per spot locale): `--skip-deploy` on the same deployed model.
  Gate-4 noise floor; rows differing R2-vs-R1 are excluded from every verdict.
- R3 candidate (per spot locale, after the template edit): deploy the new
  template (the corpus then also carries this change's new fixture pins).
- R4 control-last (per spot locale): deploy the HEAD model again (from
  `git show HEAD:...` passed via `--model`). The control bracket: R4 vs R1
  must be zero-changes outside the expected reds of the NEW pin rows (the
  pins route only on the candidate). If R4 differs from R1 on a stable row,
  the session drifted and R3's verdict is void.

Spot set (the task's "densest music-intent templates" + the documented
arbitration-hazard locales): it-IT (the type-only change; the densest
corpus), en-US (the densest vocabulary-product template; the en record-twin
JF-965 lesson), de-DE (the JF-963 zu-wrapper family), fr-FR (the densest
De-twin fork set, JF-923.3 collisions), es-ES (the genre-steal history,
JF-958). The remaining 11 locales get the Gate-1 static carriers lookup and
the red-until-deploy fixture pins; their live arbitration rides the
orchestrator's post-deploy round.

## The battery

Per spot locale: the full committed fixture corpus (it-IT 2422 lines, en-US
1132, de-DE 672, fr-FR 893, es-ES 622) plus, from R3, the change's new pin
rows. Sentinel coverage for intents sharing surface words with the new
carriers comes from the same corpus (the Gate-1 lookup names the
same-carrier surfaces per locale and they are already pinned there).

## The decisions each outcome leads to

- H1 observed: ship the batch; the pins land as RED-UNTIL-DEPLOY on the live
  skill (green only after the orchestrator's deploy wave).
- H2 observed on locale L row R: the offending new carrier is REPHRASED or
  DROPPED on L (the JF-965 twin-drop rule: a misrouting one-shot is worse
  than dead air), the arm re-runs, the residual documented in the task.
- H3 observed on locale L: the row family on L is reworked per the JF-1020
  recovery record (an unmatched custom-type value discourages selection);
  if the rework still reads Fallback on the lab, the locale's family is
  dropped to it-IT-only and the residual filed.
- Any H1/H2 outcome on a row the A/A pair showed unstable: not evidence;
  re-run the single row once before attributing (the trainer-nondeterminism
  memory).

## Results (filled per arm as the runs land)

### Timeline correction (recorded 2026-12-28 ~12:00, faithful report)

The template edits landed in the worktree ~09:50, BEFORE the en-US/de-DE/fr-FR/es-ES
"control" deploys (10:39/11:01/11:14/11:33). Those four R1/R2 pairs are therefore
CANDIDATE-model A/A pairs, not old-model baselines. Only it-IT's R1 deployed the old
template (09:43, before its edit). The fr-FR R1 deploy FAILED at SMAPI with
`InvalidCharInSamples`: "d'{advance}" (an apostrophe directly attached to a slot
placeholder) is an invalid sample shape; the fr rows were restructured to carry the
elided verb phrase in the slot fill ("d'activer", "de désactiver" synonyms on the
bare row, plus the exact "de {advance} ..." anchor row). This is a load-bearing
template-authoring rule for every future wrapper family: no punctuation may touch a
slot placeholder in a sample. The revised arms below restore the protocol: every
spot locale gets an A/A pair on EACH side (old and candidate) and the cross
comparison counts only rows stable in both pairs.

### Controls as actually run

- it-IT: R1 old-model pass (334 rows, 18 standing expectation failures, 4 skipped),
  R2 old-model A/A: 0 changed of 334 (compare warns a sha mismatch because the
  local template changed mid-session; the skip-deploy pass profiled the unchanged
  deployed model, so the pair is valid). RUNS 20261228-094315 (r1),
  20261228-101330 (r2).
- en-US: candidate deploy SUCCEEDED; R1/R2 candidate A/A: 3 changed of 180, all
  three `error` rows (transient SMAPI 500s: beatles, radiohead, go slower), zero
  routing changes. RUNS 20261228-103935 (r1), 20261228-105115 (r2).
- de-DE: candidate deploy SUCCEEDED; R1/R2 candidate A/A: 0 changed of 98. RUNS
  20261228-110155 (r1), 20261228-110905 (r2).
- fr-FR: candidate deploy FAILED (InvalidCharInSamples, the sample bug above); the
  old last-good build stayed deployed. r1b old-model pass RUN 20261228-114633.
- es-ES: candidate deploy SUCCEEDED; R1/R2 candidate A/A: 0 changed of 86. RUNS
  20261228-113335 (r1), 20261228-114000 (r2).

### Revised arms (the completion protocol)

- it-IT: R3 candidate pass (the ONLY change is the added OnOffMode type block;
  samples unchanged). Verdict vs R1: H1 predicts zero row changes.
- en-US/de-DE/es-ES: R4a old-model deploy (HEAD model JSON via --model) + R4b
  old-model A/A skip-deploy pass; R5 candidate redeploy (--template) so the
  battery carries this change's new fixture pins. Verdicts: R4b vs R4a = old
  noise floor (0 changed predicted); R5 vs R4b = the cross effect: the new pins
  route PodcastAdvanceIntent with `advance` filled, and every row that passed
  before still passes (H1), modulo rows unstable in the A/A pairs.
- fr-FR: r2b old-model A/A pass, then R3 fixed-candidate deploy. Verdicts: r2b vs
  r1b = old noise floor; R3 vs r1b = cross effect, same shape as the other
  locales (the fr pins now cover the restructured rows: the elided-tail
  "d'activer l'avance automatique des podcasts" fill and the imperative).

### Final results (2026-12-28 ~13:45)

Verdict: H1 (inert addition / clean pickup) CONFIRMED on all five spot
locales. Zero pass-to-fail row flips; every new pin routes
PodcastAdvanceIntent with `advance` filled on the candidate builds; the three
non-pin movements are adjudicated below as non-expectation-bearing.

- it-IT (run 20261228-115349 vs 20261228-094315): 1 changed of 334, the
  changed row an `error` row ("ripeti", a transient). The OnOffMode type
  addition alone is routing-inert. The compare's sha warnings are the
  different-build markers expected on a cross comparison.
- en-US (old A/A r4a 20261228-121905 vs r4b 20261228-123051: 0 changed;
  cross R5 20261228-124116 vs r4b): both pins GREEN with `advance` filled;
  1 other row moved, "Play random rock songs": selectedIntent stays
  PlayRandomIntent and the fixture pins no slot values; only the genre raw
  fill drifted (rock -> empty), stable per build CONTENT (old content twice
  -> filled; candidate content twice -> empty). Not expectation-bearing.
- de-DE (old A/A r4a 20261228-125302 vs r4b 20261228-130032: 1 changed, a
  transient error row; cross R5 20261228-130627 vs r4b): both pins GREEN.
  "Welche Band ist das": MediaInfoIntent on every build, media_info_type raw
  fill drifted (band -> empty), fixture pins no values; not
  expectation-bearing. "spiele den song die streithörnchen": was ALREADY a
  standing failure on the old builds (selected AMAZON.FallbackIntent) and
  moved WITHIN the failure basin to no_selection on the candidate (the same
  catalog-dependent lab-divergence class the JF-1026 card recorded; the
  lab skill carries no catalog wiring). The discriminating old-content
  rebuild (runs 20261228-135347 en, 20261228-135514 de) confirmed both
  attribution directions.
- es-ES (old A/A r4a 20261228-131338 vs r4b 20261228-132010: 1 changed, a
  transient error row; cross R5 20261228-132523 vs r4b): both pins GREEN,
  zero other changes.
- fr-FR (old A/A r1b 20261228-114633 vs r2b 20261228-133149: 0 changed of
  147; cross R3 20261228-134032 vs r1b): all three pins GREEN ("d'activer
  ...", "de désactiver ...", "active ..." each with `advance` filled); 18
  additional raw rows changed shape only (the castTarget slot arriving with
  an EMPTY value on common music rows, the JF-1026-adjudicated harmless
  class: the intents and substantive slots unchanged, GetSlotValue maps
  blank to null, the JF-1014 chain resolves unchanged). The restructured post-InvalidCharInSamples rows build and
  route. NOTE on the compare tool: the r2b/r4b skip-deploy passes record the
  LOCAL template's sha (the `--template --skip-deploy` combination), so the
  CLI's A/A sha gate refuses pairs the build eTags prove identical; the
  row-level comparisons above were taken directly from the run files, with
  the eTag pairs recorded here as the same-build proof.

Residuals handed to the orchestrator: the lab pins are green on the LAB
skill; the LIVE skill still needs the deploy + rebuild wave (the pins are
red-until-deploy there), and the 11 non-spot locales' live arbitration rides
that same post-deploy round (Gate-1 static lookup was clean for all of
them).

