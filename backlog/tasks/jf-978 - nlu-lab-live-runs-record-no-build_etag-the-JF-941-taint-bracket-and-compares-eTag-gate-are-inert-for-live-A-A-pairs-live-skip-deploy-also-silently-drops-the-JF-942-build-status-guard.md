---
id: JF-978
title: >-
  nlu-lab --live runs record no build_etag: the JF-941 taint bracket and
  compare's eTag gate are inert for live A/A pairs (--live --skip-deploy also
  silently drops the JF-942 build-status guard)
status: Done
assignee: []
created_date: '2026-11-28 15:10'
updated_date: '2026-12-24 21:07'
labels:
  - nlu-tooling
  - bug
dependencies: []
references:
  - scripts/nlu-lab/cli.py
  - scripts/nlu-lab/tests/test_cli_run.py
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Deferred finding from JF-973's code-review high round (pre-existing, re-exposed by that touch of the live branch; explicitly out of JF-973's double-run scope).

The gap: cmd_run's --live branch (scripts/nlu-lab/cli.py, the branch at ~line 283) never captures run.build_etag. Only the --skip-deploy branch (identity capture at start) and the deploy branch (post-wait capture) set it. Consequences:
1. The JF-941 post-battery taint bracket (shared tail, ~line 352) is gated on run.build_etag and is therefore inert on every --live run: a concurrent redeploy of the LIVE skill mid-battery (plugin rebuild endpoint, catalog sync) mixes two models in one recorded run with no taint mark.
2. cmd_compare's different-builds refusal (cli.py ~623-630) cannot fire for the documented live A/A procedure (two --live runs, nlu-debug-protocol): both run files carry build_etag=null, the sha check passes (both record the same model-file sha), so build drift between the two runs misreports as row instability or trainer noise.
3. The if/elif ordering makes `--live --skip-deploy` silently drop the JF-942 build-status guard (the skip_deploy arm never runs when live wins the chain).

Suggested fix shape: the live branch captures the eTag with the same read-only get_build_entry read the skip_deploy branch already makes (SmapiError tolerated as degraded identity, sha guard unaffected). NOTE THE TRADE for the maintainer to sign off: this adds one read-only get-skill-status call to every --live run, softening JF-944's documented "profile-nlu only" live shape, and changes the live-path tests that currently assert "baseline" not in the smapi call log.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A --live run file records build_etag captured at run start (before the battery) via the same read-only smapi_ops.get_build_entry call the --skip-deploy branch makes; a read failure degrades silently (the sha guard still applies), matching the skip_deploy branch's identity-capture shape
- [ ] #2 The JF-941 post-battery eTag bracket is active on --live runs: a mid-battery eTag change marks the run tainted
- [ ] #3 compare's different-builds refusal can fire for a live A/A pair whose two runs probed different builds (currently impossible: both run files carry build_etag=null)
- [ ] #4 The --live --skip-deploy flag combination has defined semantics: either refused with a clear message or documented as to which identity/guard reads apply
- [ ] #5 Offline tests (monkeypatched smapi_ops) pin all of the above; the existing live-path tests that assert "baseline" not in the call log are updated for the added read-only build-entry read
<!-- AC:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Dispatched 2026-12-24 to the tooling-trio worker (worktree, branch jf-tooling-trio, with JF-1009 and JF-1010): the fix records the deployed model's etag on --live runs, makes compare's eTag gate functional for live pairs, and restores the JF-942 build-status guard semantics for the --skip-deploy arm; unit tests monkeypatched, no live calls.

ORCHESTRATOR MERGE GATE (added 2026-12-24, after dispatching): the task's own NOTE THE TRADE stands unresolved and gates the MERGE, not the implementation: the worker lands the code in the worktree branch (nothing deploys), but the trade (one read-only get-skill-status call on every --live run, softening the JF-944 documented profile-nlu-only live shape, plus the updated live-path test expectations) needs the maintainer's sign-off before the branch merges to main. The acceptance criteria #1-5 in the description are the implementation bar; criterion #4 (--live --skip-deploy defined semantics: refused-with-message or documented) must be explicitly resolved in the branch, not left implicit.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
gate-exempt: no C# changed (Python NLU tooling only); the gates ran twice over this unit: the worker's own /simplify 4-angle pass + code-review high (6 findings, 5 applied) in its transcript, and the orchestrator's independent combined review dispatch in this session's transcript (6 findings, all addressed across the consult round). IMPLEMENTED and MERGED (branch jf-tooling-trio commits 465a2a48 + 968a83f7, merged as 70a4b4b2): the --live arm captures the deployed build's identity via the shared _capture_deployed_build helper (the JF-941 post-battery taint bracket and compare's different-builds refusal are live for A/A pairs; the JF-942 build-status guard rides the same read; SmapiError degrades to build_etag null without aborting). The maintainer routed the trade through a Fable consultation: APPROVED with three conditions, all satisfied on the branch: (a) the trade prose states the real count, TWO read-only get-skill-status reads per --live run (the start capture plus the post-battery bracket; fixed in three places incl. a stale test docstring), (b) cmd_compare treats a null-vs-valued eTag pair as UNKNOWN build identity (a loud warning naming the run without the capture, both compare modes; both-null legacy pairs stay silent under the sha gate; +2 pins), (c) the --live --skip-deploy refusal verified already-explicit (untouched). Suites: nlu-lab 199 + tests/scripts 594, combined 793 passed. The de-DE musik spot rerun stays owed while the JF-919 simulate outage persists (clean skip recorded). The headed-one-shot e2e residual is tracked as JF-1022.
<!-- SECTION:FINAL_SUMMARY:END -->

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
