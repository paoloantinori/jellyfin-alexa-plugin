---
id: JF-972
title: >-
  Consolidate the five synthetic-model test builders into one
  tests/scripts/conftest.py helper
status: Done
assignee: []
created_date: '2026-11-25 16:45'
updated_date: '2026-11-28 15:29'
labels:
  - nlu-tooling
  - cleanup
dependencies: []
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Follow-up filed from the JF-970 /simplify round (reuse reviewer's finding 5, not a blocker for that change): tests/scripts/ now holds FIVE per-file copies of the tiny synthetic-model builder (subsumption _model/_write_and_build at tests/scripts/test_nlu_static_subsumption.py:39,60; foundation _write_model:45; tokens _write_model:26; selection _model:38; carriers _synthetic_model from JF-970). A synthetic-model schema change must be replicated in five places. Fix: one shared builder in tests/scripts/conftest.py (a fixture or plain helper importing build_effective_model), each file's private copy replaced by the shared one. Mechanical, do it opportunistically when a test file is next touched for other reasons or in a quiet batch; do NOT churn all five files in the same commit as unrelated work.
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
Worker: general-purpose (sonnet) in /tmp/wt-jf972, branch jf-972-builder, commit 475c824a. Worktree /tmp/wt-jf972 pending removal.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
Consolidated the five synthetic-model test builders into tests/scripts/conftest.py: build_synthetic_language_model(intents, types, invocation), write_synthetic_model(models_dir, locale, model), write_and_build_synthetic_model(models_dir, locale, model). Drift handled honestly, nothing silently unified: foundation/tokens' byte-identical write helpers merged (models_dir parameter name, the more general form); selection's invocation parameter kept (used at real call sites); carriers' tuple-shaped fused builder stays as a thin local wrapper preserving its call style and fixed x-x locale; subsumption's write+build merged. Per-file import-time aliases preserve each file's local helper names, so zero call sites changed. Verification: tests/scripts 515 passed before and after (re-run by the orchestrator), py_compile clean on all six touched files, zero network/SMAPI. Trivial-fix gate exemption invoked and justified (mechanical Python test-infra dedup, no C# source, no deploy); the orchestrator read the full diff line-by-line against the removed originals in lieu of agent review rounds. Landed as merge 2c4049eb, pushed. Follow-up candidates noted by the worker, deliberately NOT touched (quiet-batch rule): foundation _series_model and selection _model_raw.
<!-- SECTION:FINAL_SUMMARY:END -->
