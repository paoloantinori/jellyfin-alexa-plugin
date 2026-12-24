---
id: JF-1010
title: >-
  nlu-lab battery ignores fixture skip_reason: 'pleia matrix' is a permanent
  expectation-failure count in every run
status: Done
assignee: []
created_date: '2026-12-08 08:23'
updated_date: '2026-12-24 21:07'
labels:
  - nlu-tooling
  - tech-debt
dependencies: []
references:
  - scripts/nlu-lab/runs/20261207-225113-jf1007-postdeploy-live.json
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Finding from the 2026-12-08 release-readiness triage. The lab battery (scripts/nlu-lab/battery.py + runs.py expectation_failure_count) does not read the fixture row's `skip_reason` field, while the E2E suite does (tests/integration/test_e2e.py:403-412: a row with skip_reason is skipped from judgment, and the reason must be a non-empty string). Consequence: the it-IT fixture row 'pleia matrix' (expected_intent FallbackIntent, skip_reason documenting the deterministic NO_SELECTION re-pinned 2026-09-18 under JF-585) is counted as an expectation failure in EVERY lab run: 12/12 recorded runs since 2026-11-22 show it red, including stock-model baselines, so the summary line "expectation failures: N" can never read 0 on a clean battery and trains count-blindness (a real regression would hide behind the standing 1).

Fix shape: when loading fixture rows into the battery, treat a row carrying a non-empty skip_reason the way the E2E suite does: exclude it from expectation judgment (or count it in a separate 'skipped' bucket reported in the summary). Do NOT delete the row or change its expectation: the skip_reason is the durable record of the documented NO_SELECTION behavior (JF-684 catalog-gate class; profile-nlu cannot express a no-selection expectation). Verification: re-run the battery dry (or --dry-run equivalent) and confirm 'pleia matrix' no longer increments expectation_failure_count while a genuinely red row still does; unit test in scripts/nlu-lab/tests/ mirroring the test_cli_run.py pattern.
<!-- SECTION:DESCRIPTION:END -->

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

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Dispatched 2026-12-24 to the tooling-trio worker (worktree, branch jf-tooling-trio, with JF-1009 and JF-978): battery.load_battery honors skip_reason mirroring the pytest path's semantics, with a unit test pinning that a skip_reason row is excluded from the expectation-failure count and reported as skipped.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
gate-exempt: no C# changed (lab-harness Python only); the unit's gates are the branch's (the worker's /simplify + code-review high in its transcript plus the orchestrator's independent combined review in this session's transcript, all findings addressed across the consult round). IMPLEMENTED and MERGED (branch jf-tooling-trio, merged as 70a4b4b2): the nlu-lab battery honors the fixture skip_reason field with the exact pytest battery semantics (truthy non-string or whitespace-only refuses at preflight via WorkingsetRefused; falsy behaves as absent), carries skip_reason through BatteryRow -> RowResult -> the run-file schema (backward-compatible load for old files), excludes such rows from expectation_failure_count (a separate skipped: N summary bucket partitioned from the error rows), and diffs a skip_reason row with a changed selection as amber while an unchanged one stays same (an A/A pair never counts the skipped row as changed). LIVE PROOF: the recorded 299-row run reads 'expectation failures: 2, skipped: 3' with 'pleia matrix' out of the failure count for the first time (the two remaining failures are the known maintainer-gated rows, since resolved or tracked). Nine new tests pin the semantics across battery loading, run records, the failure-count exclusion, the amber diff, the roundtrip, and the error-bucket partition.
<!-- SECTION:FINAL_SUMMARY:END -->
