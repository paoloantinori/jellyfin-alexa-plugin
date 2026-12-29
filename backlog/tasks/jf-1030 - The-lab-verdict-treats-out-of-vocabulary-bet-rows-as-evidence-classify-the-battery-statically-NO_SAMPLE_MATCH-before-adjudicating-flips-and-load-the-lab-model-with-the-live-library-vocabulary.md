---
id: JF-1030
title: >-
  The lab verdict treats out-of-vocabulary bet rows as evidence: classify the
  battery statically (NO_SAMPLE_MATCH) before adjudicating flips, and load the
  lab model with the live library vocabulary
status: To Do
assignee: []
created_date: '2026-12-29 15:08'
updated_date: '2026-12-29 19:03'
labels:
  - nlu
  - lab
  - tooling
dependencies: []
references:
  - scripts/nlu_static/cli.py
  - scripts/nlu-lab/cli.py
  - .claude/skills/nlu-debug-protocol/SKILL.md
  - claudedocs/handoff_2026-12-28_phase1.md
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed by fable-jf on 2026-12-29 at the maintainer's request, from the JF-1027 phase-2 merge review (MERGE-BLOCKED on three it-IT rows: "Suona imagine di john lennon" and the two "mettere la stagione ... di murderbot" rows).

WHAT WAS OBSERVED (all from files, nothing re-run on Amazon):

1. The three rows have no literal sample match on the committed it-IT model. `python3 scripts/nlu_static/cli.py match --locale it-IT "suona imagine di john lennon"` lists only "Suona {genre}" (PlayByGenreIntent) and "Suona {title}" (PlayVideoIntent); the murderbot row lists only "mettere {song}" (PlaySongIntent). The rows that should own them exist ("Suona {song} di {musician}", "mettere la stagione {season_number} episodio {episode_number} di {series_name}") but depend on a catalog-backed type (JellyfinArtist, SeriesName) whose committed vocabulary is an 8-value seed that contains neither "john lennon" nor "murderbot". The trainer must generalize an out-of-vocabulary value against a literal bare-carrier rival.

2. `classify-fixtures --locale it-IT` cross-tabulated against the selected-intent changes over four content changes (runs 20261227-084151 vs 082009; 082009 vs 20261228-094315; 101330 vs 115349; 20261229-122446 vs 135741 in the phase-2 worktree): UNCONTESTED 177 rows, 1 ever flipped; CONTESTED 97 rows, 2 flipped; NO_SAMPLE_MATCH 60 rows, 11 flipped (18 percent). Eleven of the fourteen fixture rows that ever flipped are NO_SAMPLE_MATCH, including all three blocking rows. Small sample (four content changes, one locale); a predictor worth using, not a law.

3. The flips are content-determined, not same-content noise: every same-content rebuild reproduced the same outcome (phase-1 content green six of six across two eTags; the JF-1026 control red three of three).

4. The lab skill has no wired catalog, the live skill has the user's library. Checked on the live Jellyfin on 2026-12-29: "Murderbot" exists as a Series; "John Lennon" does not exist as an artist; "Norah Jones" exists as an artist. INFERENCE, not measured: the murderbot rows are in-vocabulary on the live skill and their lab red probably does not transfer; the imagine row is out-of-vocabulary live as well and is precarious on any model.

THE TWO CHANGES:

A. The verdict step of a lab round (and the triage of a live suite) reads the static class of every flipped row first. A NO_SAMPLE_MATCH row is reported as a bet row: listed, with the reason (which slot type, which missing value), but it can neither block nor authorize a merge on its own. The existing fixtures get the class recorded so the 60 it-IT bet rows are visible, and each one gets a decision: make it in-vocabulary (use a seed value), keep it as a declared generalization probe, or remove it.

B. The lab run gains a mode that injects a catalog snapshot (the `snapshot` subcommand already exports one; `classify-fixtures` already accepts `--snapshot`) as static values of the catalog-backed types before deploying to the lab skill, so the lab measures a vocabulary close to the live one. Limits to state in the result: static values are not the same mechanism as a wired catalog (JF-684: catalog types gate intent selection), so this narrows the gap and does not close it.

Not in scope: any change to the interaction model samples; the JF-1027 phase-2 decision itself (the maintainer's).
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 The lab compare/verdict output shows the static class of every flipped row and separates bet rows (NO_SAMPLE_MATCH) from rows with a literal sample match
- [x] #2 The nlu-debug-protocol skill states the rule: a bet row alone neither blocks nor authorizes a merge
- [x] #3 Every NO_SAMPLE_MATCH fixture row in it-IT and en-US carries a recorded decision (in-vocabulary value, declared generalization probe, or removed)
- [x] #4 A lab run can deploy a model with a catalog snapshot injected as static values, and the run file records that it did
- [x] #5 The cross-tab of point 2 is recomputed on at least one more locale and the result is written in the task, whatever it shows
- [x] #6 The three JF-1027 rows are re-read in the snapshot-loaded lab on the phase-2 content and the outcome is recorded
<!-- AC:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
2026-12-29 night (orchestrator transcription from claudedocs/jf1030_bet-row-classes_2026-12-29.md, branch jf1030-bet-row-evidence commit c9107369): ALL SIX AC LANDED. A: compare annotates every flipped row with its static class; NO_SAMPLE_MATCH rows print [BET NO_SAMPLE_MATCH] plus a bet-reason line (expected intents, catalog-type coverage, literal rivals); ja-JP gets the mandated SKIP line; verified on the historical it-IT pair 082009 vs 20261227-084151 (6 of 9 flips bet rows, all three JF-1027 rows among them). B: the skill gains Gate 1b (a bet row neither blocks nor authorizes a merge). C: all 60 it-IT + 8 en-US bet rows carry machine-generated decision markers verified against the classifier by the code-review round; 4 in-vocabulary-value decisions, the rest declared generalization probes; NO utterance text changed. D: run --snapshot FILE injects the snapshot as STATIC values of the declared catalog-backed types (one injection path, 140-char cap, refuses zero-value/malformed entries, refuses with --live); the run file records the catalog_snapshot block with the standing limit sentence (static values are not the wired catalog, JF-684; narrows, does not close). E (the cross-tab recomputed on BOTH fr-FR and es-ES): fr-FR UNCONTESTED 0/108, CONTESTED 2/29, NO_SAMPLE_MATCH 0/12; es-ES 2/47, 3/29, 0/14; EVERY flip on both sits on a row its own change introduced. The it-IT bet-row flip concentration does NOT reproduce on either locale; caveats recorded (classes computed against the current model, and fr/es carry far fewer catalog-dependent rows: 12/14 vs it-IT's 60). The predictor stands as it-IT-concentrated evidence, not a law. F (the snapshot-loaded re-read of the three JF-1027 rows on phase-2 content, lab): arm A control reproduces the historical lab table (3/3 red); arm B snapshot-loaded (SeriesName 161 + JellyfinArtist 1138 static values) ALL THREE GREEN with ER-resolved slots, matching the live skill's table (pre-wave control 160139); A/A gates 0-changed; the imagine surprise investigated and honestly attributed (John Lennon is in NO vocabulary on either arm, so the flip is arbitration-landscape, not value coverage; mechanism attributed, not observed); the lab restored to the plain template afterwards (run 195650). Gates in the worker transcript: build 0/0 both TFMs, tests 7083 both TFMs, dry-run 49, models PASS, python suites green except the pre-existing jf-820 raw-tail red (surfaced to the orchestrator, fixed by the orchestrator in the same window).
<!-- SECTION:NOTES:END -->

## Definition of Done
<!-- DOD:BEGIN -->
- [ ] #1 dotnet build passes with 0 errors
- [ ] #2 dotnet test passes
- [ ] #3 No new compiler warnings introduced
- [ ] #4 Session attributes use proper DTOs not raw ValueTuples for serialization
- [ ] #5 HttpClient instances are not shared across calls that modify BaseAddress
- [ ] #6 NLU test fixtures updated if interaction model changed
- [ ] #7 E2E test added for new intent or handler logic
- [ ] #8 Locale response strings added to all 17 locales
- [ ] #9 /simplify passed (no blocking cleanups remaining)
- [ ] #10 /code-review high passed (no blocking findings remaining or findings applied/tracked)
<!-- DOD:END -->
