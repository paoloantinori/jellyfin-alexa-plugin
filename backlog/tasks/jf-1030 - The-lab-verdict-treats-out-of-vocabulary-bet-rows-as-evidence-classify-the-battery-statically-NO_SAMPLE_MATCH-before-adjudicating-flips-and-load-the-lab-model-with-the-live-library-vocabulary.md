---
id: JF-1030
title: >-
  The lab verdict treats out-of-vocabulary bet rows as evidence: classify the
  battery statically (NO_SAMPLE_MATCH) before adjudicating flips, and load the
  lab model with the live library vocabulary
status: To Do
assignee: []
created_date: '2026-12-29 15:08'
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
- [ ] #1 The lab compare/verdict output shows the static class of every flipped row and separates bet rows (NO_SAMPLE_MATCH) from rows with a literal sample match
- [ ] #2 The nlu-debug-protocol skill states the rule: a bet row alone neither blocks nor authorizes a merge
- [ ] #3 Every NO_SAMPLE_MATCH fixture row in it-IT and en-US carries a recorded decision (in-vocabulary value, declared generalization probe, or removed)
- [ ] #4 A lab run can deploy a model with a catalog snapshot injected as static values, and the run file records that it did
- [ ] #5 The cross-tab of point 2 is recomputed on at least one more locale and the result is written in the task, whatever it shows
- [ ] #6 The three JF-1027 rows are re-read in the snapshot-loaded lab on the phase-2 content and the outcome is recorded
<!-- AC:END -->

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
