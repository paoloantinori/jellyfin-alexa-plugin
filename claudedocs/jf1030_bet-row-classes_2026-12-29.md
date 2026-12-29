# JF-1030: bet-row classes in the lab verdict, the static classification, and the snapshot-loaded lab

Filed from the JF-1027 phase-2 merge review (MERGE-BLOCKED on three it-IT rows, all NO_SAMPLE_MATCH). This report carries: the tooling changes, the fixture decision markers, the cross-tab recomputation on fr-FR and es-ES, and the snapshot-loaded re-read of the three rows.

## Experiment card (written before the lab round, Gate 5)

The question: does injecting the live library vocabulary into the lab model as static values change the routing of the three JF-1027 rows on the phase-2 content?

Rival hypotheses, with different predictions on at least one row:

- H1 (vocabulary gap): the murderbot rows' lab red is caused by the lab model's 8-value SeriesName seed lacking "Murderbot"; with the snapshot injected they route to PlayEpisodeIntent. The imagine row stays red under both arms (John Lennon is not a library artist; the row is out-of-vocabulary on the live skill too).
- H2 (trainer state, not vocabulary): the rows' routing does not depend on the slot vocabulary at all; the snapshot arm reproduces the control arm's table.

Arms (one variable each, it-IT template = the phase-2 content in this tree):

- A control: `run --template`, no snapshot.
- B snapshot: same template plus `--snapshot /tmp/jf1030-snapshot-series-artist.json` (SeriesName 161 values, JellyfinArtist 1138 values, from the plugin export snapshot of 2026-12-29).

Predictions:

- Under H1: the two murderbot rows green on B, red or Fallback on A; the imagine row identical on A and B.
- Under H2: all three rows identical on A and B.

Decision each outcome leads to: H1 surviving means the snapshot injection narrows the lab-vs-live gap for exactly the row class that drove the phase-2 block, and the tool's limit statement (static values are not the wired-catalog mechanism, JF-684) stays the honest boundary. H2 surviving means the injection is vocabulary theater for these rows and the report says so. Either way the bet-row rule stands: neither outcome blocks or authorizes a merge on its own.

Battery: `workingset-jf1030-betrows.yaml` (the three rows, expectations pinned) filtered with `-k murderbot` and `-k imagine`; the fixture copies of the same utterances ride along under the fixture source.

A/A check: each deployed arm is probed twice (deploy run plus a `--skip-deploy` run on the same build); a row that differs within an arm is excluded from the verdict.

Live state (Gate 2, for the snapshot producer): the plugin export snapshot was fetched from the live Jellyfin on 2026-12-29 with the admin key; "Murderbot" exists as a Series; "John Lennon" does not exist as an artist; the canary endcaps are not applicable to the lab skill (no catalog wiring by construction).

## Results: the snapshot-loaded re-read of the three JF-1027 rows (point F)

Run files in this worktree's `scripts/nlu-lab/runs/` (lab skill `amzn1.ask.skill.2d34cb09-584a-4c8a-8b7b-b22991bf02c3`, it-IT, template = the phase-2 content, battery = the three rows in fixture and workingset copies):

- Arm A control, run 20261229-192809-jf1030-arma-control-murderbot and 20261229-192952-jf1030-arma-control-imagine: the two murderbot rows Fallback / no_selection, the imagine row no_selection. 3 of 3 red, reproducing the historical lab table.
- Arm B snapshot, run 20261229-193055-jf1030-armb-snapshot-murderbot and 20261229-193302-jf1030-armb-snapshot-imagine: all three rows green. The murderbot rows select PlayEpisodeIntent with season/episode/series slots all filled (series ER resolves "murderbot" against the injected static value). The imagine row selects PlaySongIntent with song "imagine" and musician "john lennon", no ER match.
- Arm B A/A gate, runs 20261229-193502 (murderbot) and 20261229-193414 (imagine), both `--skip-deploy` on the same build: compare --expect-zero-changes 0 changed on both. Arm A was probed once per row (six rows: fixture and workingset duplicates agree); it has no second A/A pass.

Prediction check: H1 predicted the murderbot rows flip and the imagine row identical across arms. Observed: the murderbot rows flipped exactly as predicted, but the imagine row ALSO flipped. That is the card's stated surprise class, and the attribution matters: "John Lennon" is in NEITHER arm's vocabulary (not in the committed seed, not in the 1138 injected static values, and not in the live library per the 2026-12-29 check), so the imagine flip is not value coverage. The reading that fits all arms: the injection changes the arbitration landscape the generalizing trainer works against, and on the enriched model the out-of-vocabulary value wins against the bare-carrier rivals. Arm B therefore reproduces the LIVE skill's table on all three rows (the phase-2 pre-wave control run 20261229-160139 measured the three basin rows all green live, including the imagine row), which is the practical goal, while the mechanism for the imagine row stays attributed, not observed. Per the bet-row rule this outcome NEITHER blocks NOR authorizes a merge on its own; it confirms only that the static-value injection narrows the lab-vs-live gap for exactly the row class that drove the phase-2 block. The standing limit stays in force: static values do not reproduce JF-684's catalog-gates-intent-selection mechanism.

The run file records the injection: both arm B runs carry `catalog_snapshot` with mode "static-values", the filtered snapshot path, per-type entry counts and the limit sentence.

## The cross-tab recomputation on fr-FR and es-ES (point E, AC 5)

Method mirrors the it-IT table of the task description: population = every committed fixture row of the locale classified statically against the CURRENT committed model (post-phase-2 content, this tree); ever-flipped = fixture rows whose selected intent changed between at least one pair of recorded lab runs on the lab skill with a DIFFERENT model sha (a content change), keyed by utterance. Runs read from the main checkout's `scripts/nlu-lab/runs/` (untracked run history). Script: the computation was re-run from the worktree on 2026-12-29; the pairs:

- fr-FR: jf965-fr-control-2 vs jf965-fr-change (2026-11-25), jf9233b-before vs jf9233b-after (2026-12-04), jf1005i9-before-a2 vs jf1005i9-after-b1 (2026-12-07), jf1027-lab-r1b-control vs jf1027-lab-r2b-old-aa (2026-12-28).
- es-ES: jf965-es-control-2 vs jf965-es-change (2026-11-25), jf1027-lab-r1-control vs r4a-old, r4a-old vs r4b-old-aa, and r4a-old vs r5-candidate (2026-12-28).

fr-FR: population UNCONTESTED 108, CONTESTED 29, NO_SAMPLE_MATCH 12. Ever-flipped fixture rows: CONTESTED 2 ("Joue des chansons de queen", "Joue de la musique de queen", both to PlayArtistSongsIntent in the jf965 change, which is the change that added those rows), NO_SAMPLE_MATCH 0, UNCONTESTED 0. Rates: CONTESTED 2/29, NO_SAMPLE_MATCH 0/12, UNCONTESTED 0/108. Workingset rows flipped outside the fixture set: 3 (the jf1026-class bare-tail rows "de mettre le mode aleatoire", "de me dire le titre", "de me dire la duree").

es-ES: population UNCONTESTED 47, CONTESTED 29, NO_SAMPLE_MATCH 14. Ever-flipped fixture rows: CONTESTED 3 (the three "Reproduce canciones del artista/cantante/grupo queen" rows, again the jf965 artist rows), UNCONTESTED 2 (the two podcast-advance rows in the r5-candidate change, which is the change that introduced their intent), NO_SAMPLE_MATCH 0. Rates: CONTESTED 3/29, UNCONTESTED 2/47, NO_SAMPLE_MATCH 0/14.

Reading, honestly stated: on fr-FR and es-ES the bet-row concentration the it-IT table showed does NOT reproduce; every recorded flip on these two locales sits on a row the change itself touched (the jf965 artist rows and the podcast-advance rows of their own introduction), and no NO_SAMPLE_MATCH row ever flipped in either locale's history. With the it-IT table (60 bet rows, 11 flipped) next to these (12 and 14 bet rows, 0 flipped), the predictor is what the task said: worth using, not a law. Two caveats: the population classes are computed against the current committed model while the historical runs probed older content, and the fr/es fixture batteries carry far fewer catalog-dependent rows than it-IT (12 and 14 versus 60), so the locales under-sample the bet class.

## What landed (point G)

- `scripts/nlu_static/matcher.py`: `bet_reason`, the static reason for a NO_SAMPLE_MATCH row (expected intents, per catalog-backed type in/out-of-vocabulary verdict, rivals a literal sample matches).
- `scripts/nlu-lab/cli.py`: `run --snapshot` (inject before validation, record on the run, refuse with `--live`), `compare` annotates every flipped row with its static class, prints `[BET NO_SAMPLE_MATCH]` with the reason line and a per-class summary carrying the rule sentence.
- `scripts/nlu-lab/models.py`: `inject_catalog_snapshot`, the ONE injection path (validates the snapshot with the nlu_static machinery, replaces the declared catalog-backed types' values, lists ignored types, carries the limit).
- `scripts/nlu-lab/runs.py`: `RowDiff.static_class`/`bet_reason` and the `catalog_snapshot` run block (round-trip, older files load as None).
- `.claude/skills/nlu-debug-protocol/SKILL.md`: Gate 1b, the bet-row rule.
- `tests/integration/fixtures/it-IT.yaml` and `en-US.yaml`: a `# JF-1030 bet-row decision:` marker above each of the 60 it-IT and 8 en-US NO_SAMPLE_MATCH rows. No utterance text changed. Decisions: 4 rows carry the in-vocabulary-value decision (it-IT "Quali brani abbiamo dei queen" and "Quali album abbiamo dei pink floyd" cover the JellyfinArtist seed; en-US "What songs do we have by the beatles" covers the JellyfinArtist seed and "ask jellyfin to play season one episode five of game of thrones" covers the SeriesName seed), every other row a declared generalization probe (out-of-vocabulary value, or a bare word / wrapper tail with no slot vocabulary). No row was judged junk; none marked for removal.
- `scripts/nlu-lab/workingset-jf1030-betrows.yaml`: the three-row battery for the re-read.
- Tests: `tests/scripts/test_nlu_static_bet_rows.py` and `scripts/nlu-lab/tests/test_jf1030_bet_rows.py`.

## Gate evidence

- dotnet build Release -warnaserror: 0 warnings, 0 errors, both TFMs (2026-12-29).
- dotnet test fresh, both TFMs: 7083 passed / 0 failed on net9.0 and on net10.0 (the count includes the 2 fixture-loading tests this change must not break; no production code changed).
- NLU dry-run (`./scripts/run_nlu_tests.sh --dry-run`): 49 passed, 1675 skipped.
- `python3 scripts/validate_interaction_models.py`: PASS (330 warnings, the documented standing set; no templates touched).
- Python suites: `scripts/nlu-lab/tests/` plus the new `tests/scripts/test_nlu_static_bet_rows.py` all green (221 passed in the lab suite; 601 of 602 in tests/scripts). The ONE red in tests/scripts is `test_audit_backlog_orphans.py::test_real_tree_raw_files_are_exactly_the_jf853_parked_set`, PRE-EXISTING on this tree (the jf-820 backlog raw tail committed in 15ec1427, outside this change's scope; surfaced to the orchestrator, not fixed here because backlog bookkeeping is the orchestrator's channel).
- /simplify: applied (the duplicated contiguous-run helper now delegates to normalize.contains_contiguous; bet_reason takes the PreparedMatcher so the model compiles once per compare, not once per bet row; one misleading test assertion cleaned).
- /code-review high: 5 findings on this diff, all applied or accounted: (1) malformed model type entry crashed the injection with a raw KeyError, now a clean ValueError refusal (JF-935 class); (2) the flip annotation now prints the mandated SKIP line for spaceless locales (ja-JP) instead of silently classifying whitespace tokens; (3) injected values and synonyms over Alexa's 140-char limit now refuse at preflight; (4) a snapshot replacement producing 0 usable values refuses instead of wiping the type's vocabulary; (5) the bet_reason docstring named a triage caller that does not exist, corrected. The sixth finding was the pre-existing backlog red above.

## The recorded run ids (for the orchestrator to transcribe)

Control: 20261229-192809-jf1030-arma-control-murderbot, 20261229-192952-jf1030-arma-control-imagine. Snapshot: 20261229-193055-jf1030-armb-snapshot-murderbot, 20261229-193302-jf1030-armb-snapshot-imagine, A/A 20261229-193414-jf1030-armb-snapshot-imagine-aa and 20261229-193502-jf1030-armb-snapshot-murderbot-aa.

