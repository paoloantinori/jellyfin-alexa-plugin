---
id: JF-973
title: >-
  nlu-lab --live deploy fall-through double-runs the battery (JF-944 regression
  class)
status: Done
assignee: []
created_date: '2026-11-25 17:59'
updated_date: '2026-11-28 15:22'
labels:
  - nlu-tooling
  - bug
dependencies: []
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Deferred finding from the JF-971 code-review round (pre-existing, out of that task's scope by its own contract): the nlu-lab CLI's --live path (scripts/nlu-lab/cli.py, the JF-944 fall-through) runs the battery TWICE when a deploy fall-through occurs: double SMAPI cost and the recorded results come from pass 2 while pass 1's rows are discarded. The JF-971 worker left the behavior untouched (run_battery_rows row semantics were out of scope) and corrected its nearby comment to name it as pre-existing. Fix shape: the fall-through should re-run only what the failed deploy invalidates (or reuse pass 1's identity-verified rows when the model sha is unchanged), with a test pinning the single-pass cost. Low urgency (cost, not correctness: results are coherent with pass 2), but it doubles live probe spend on every fall-through.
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
Worker: general-purpose (opus) in /tmp/wt-jf973, branch jf-973-skip-redo, commits d33f9db7 + 5e0aacf2. The worker ran its own /simplify and /code-review rounds in-thread (documented in d33f9db7; its first code-review fork mis-targeted the main checkout's untracked claudedocs doc and was correctly excluded from gate evidence, the re-run on absolute worktree paths is the real round); the orchestrator re-ran code-review high on the final diff in the main session (5 findings, all applied) and re-ran the 182-test suite personally. Worktree /tmp/wt-jf973 pending removal.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
Fixed the nlu-lab --live double-run at its root. Scope finding: the "JF-944 fall-through" named by the JF-971 comment was pure CONTROL FLOW, not a deploy fall-through: the live branch sat atop cmd_run's if/elif/else, ran its OWN battery pass, and fell through to the unconditional shared pass whose run.results assignment overwrote pass 1's rows; the live path performs NO sha check and NO deploy (read-only by design; both live only in the mutually exclusive else arm), so EVERY --live run double-billed SMAPI spend (the memory note's ~40 min full-battery runtime was the double pass; corrected to ~20 min). Fix: the live branch runs no private pass; the shared tail is the ONE pass; canary brackets preserved. Invariant: one battery pass per run, recorded rows are that pass's rows, run-file sha is the measured model's (recorded-run truthfulness). Tests: the single-pass cost pin (counting wrapper delegating to the real runner; verified RED pre-fix via stash dance), tightened ==2 profile counts that had masked the double run, the canary ORDER pin (bracket strictly encloses the single pass), the live_probe_isolation fixture (also fixing the ambient-snapshot dependence of the not_run test), and the --live+--skip-deploy mutual-exclusion guard refusing at entry. Side filings from the review round: JF-978 (the pre-existing live build_etag blind spot: live runs never identity-check the deployed model) and the corrected memory note. 182 nlu-lab tests passed. Landed as merge 499cba6d (worker commit d33f9db7 + review commit 5e0aacf2), pushed.
<!-- SECTION:FINAL_SUMMARY:END -->
