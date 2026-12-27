---
id: JF-1028
title: >-
  The cast/resume residuals ledger: the multi-turn confirm-flow drop, the
  post-voice-cast pause gap, the --filter flake, the displaced-token seed, the
  auto-resume gates
status: In Progress
assignee: []
created_date: '2026-12-27 08:20'
updated_date: '2026-12-27 21:46'
labels:
  - cast
  - resume
  - follow-up
dependencies: []
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The cast/resume residuals aggregator, filed per the same-turn review-recommendation discipline (the JF-1026 worker could not file backlog entries). THREE items from the JF-1026 round: (1) THE MULTI-TURN CONFIRM-FLOW DROP (the code-review's important finding, RECORDED as the designed request-only semantics playing out): a cast ask whose first answer is a multi-turn confirm flow (e.g. the JF-420.2 artist disambiguation) drops the request-scoped spoken target: the confirm turn plays locally. Follow-up shape: thread the spoken target through the disambiguation session attributes, extending the override from one request to one dialog; the maintainer's call whether the request-only semantics stays as designed. (2) THE PAUSE/STOP-AFTER-VOICE-CAST TRANSPORT GAP (the JF-1012 scope note): with no binding and no default (the maintainer's local-default state), a voice-cast playback followed by a bare 'pausa' resolves nothing (the transport commands reach the cast receiver through the dispatcher's binding+matched-target resolution; a request-time cast leaves no binding). Follow-up shape: a short-lived last-spoken-target memory (the dispatcher remembers the last request-scoped target for the transport seam), or the user re-asks with the target named; the maintainer's call. (3) THE PLUGIN-COLLECTION --FILTER FLAKE (pre-existing, verified on pristine HEAD by the JF-1026 reviewer): CastDispatcherTests combined with PluginTestBase classes in one dotnet test --filter fails on pristine HEAD too; a test-infrastructure entry so the next --filter user is not surprised. PLUS the two JF-1025 review residuals that belong in the same family ledger: (4) the displaced-token offset re-derivation (ResumeIntentHandler.cs:547-552 feeds the unconditional Played into ResolveResumeTicks: sticky-Played + displaced token + write-loss restarts at 0:00) and (5) the PlaySongIntentHandler/AplUserEventHandler auto-resume Played gates (a separate policy call). None urgent: the incident shapes are live-proofed closed by their parents' fixes; these are the named edges.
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
Item 3 (the --filter flake) dispatched 2026-12-27 to a small worker (worktree, branch jf1028-filter-flake): reproduce the minimal failing combination on HEAD first, diagnose the mechanism (the likely shared-state/fixture collision between the CastDispatcher tests and a PluginTestBase-derived class), fix the ROOT cause minimally (no retry or filter-splitting workarounds), and pin the combined filter green. Items 1 (the multi-turn confirm drop) and 2 (the post-voice-cast pause gap) remain the maintainer's calls; items 4 and 5 are the recorded JF-1025 edges.

Item 3 RESOLVED (2026-12-27 night): the --filter flake fixed at the root and merged as 6ca83fa1 (the worker's probe-proven mechanism: CastDispatcherTests carried the Plugin collection without the base, the predecessor's StreamProxyEnabled=false leaking through the EnsurePluginInstance reuse branch and silently disarming the cast launch path; nine classes gained PluginTestBase per the documented contract, the RecentAlexaDevices static-ctor shape moved to the instance ctor, and the new converse roster fact pins the contract mechanically, twice-validated by revert). The orchestrator's spot-verification: the nine inheritances grepped, the guard fact present, and the combined filter 108/108 run by the orchestrator in the branch worktree (with the incidental independent reproduction of the pre-fix 13/95 shape on unfixed main). The full suite 7069/7069 both TFMs (baseline + the guard fact). Items 1 and 2 remain the maintainer's calls; items 4 and 5 remain the recorded edges.
<!-- SECTION:NOTES:END -->
