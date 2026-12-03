---
id: JF-1003
title: >-
  rvh_mine v1.1: wake-word noise filter, domain+intent routing classifier
  (skillName always empty in RVH v2), native RVH nested shape as first-class
  input
status: Done
assignee: []
created_date: '2026-12-02 15:37'
updated_date: '2026-12-02 16:49'
labels:
  - tooling
  - nlu
dependencies: []
references:
  - JF-995
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed from the FIRST REAL mining run (2026-12-02, dump /tmp/rvh_dump_30d.jsonl: 780 RVH rows over the nominal 30-day window, 254 with transcripts after flattening). The pipeline works end-to-end (dump -> flatten -> rvh_mine -> report) but the run surfaced three data-shape findings the v1 tool does not handle:
1. WAKE-WORD NOISE: 232 of 254 transcript-bearing rows are the bare word "alexa" (plus 8 "echo"): false wakes/wake-only captures. They drown the report as one giant fallback cluster. The miner needs a noise filter (transcripts that normalize to exactly a wake word: alexa/echo/amazon/computer, case-insensitive, alone) reported as a count, not clusters.
2. skillName IS ALWAYS EMPTY in RVH v2 dumps (verified: ALL 254 rows carry skillName=''): routing identity lives in domain+intent, NOT skillName. The v1 fallback classifier (empty skillName = never reached a skill) is WRONG for this shape: rows with a non-null intent (CaldaiaIntent, LavatriceIntent, etc., domain Echo.SDK) DID reach a skill (another household skill, utteranceType ROUTINES_OR_TAP_TO_ALEXA). The classifier must become: matched-nothing = intent null/Unknown OR AMAZON.FallbackIntent under Echo.SDK; other-skill traffic = any non-null non-Fallback intent, and needs a --skill-scope filter (default: exclude other skills' rows from the interesting set, report them as a one-line count) so the household's mixed dump does not pollute.
3. NATIVE RVH SHAPE not understood: the transcript lives nested at conversionDetails.ASR_REPLACEMENT_TEXT[].transcriptText (this run needed a manual flatten). Make the native shape a first-class input (extract the first non-null transcriptText; timestamp from creationTimestamp ms; intent/skillName from the top level) so the hassio dump feeds the miner directly. Minor polish: render timestamps as ISO dates in the report (the current raw epoch millis are unreadable); rows carry no locale field (accept unknown-locale, no action).
SUBSTANTIVE RESULT of the run (with the caveats): after excluding wake noise and other-skill traffic, ZERO Jellyfin-skill unmatched utterances in the covered window; coverage was only ~7 days of 30 (server-side RVH hole: mid-November windows return 0 rows even for voice-certain routines; sub-day windows of past days often empty: the puller must query whole days and cut locally, and the hassio pyscript now paginates with continuation tokens, commit 53747b1 in the hassio repo, page cap 10 records).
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

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
Delivered rvh_mine v1.1 through the full gate chain: wake-word noise filter (240 false wakes counted, never clustered), the intent-based routing classifier (skillName always empty in RVH v2; a non-empty skillName on flattened rows is routing evidence, intent primary otherwise; other-skill excluded by default with --skill-scope), the native RVH v2 nested shape as first-class input (no flatten step), magnitude-bounded epoch detection, ISO timestamps, locale exclude-everything warning. Rounds: implementation 94c18c0c (worker), review-fix 50225e4f (worker, substitute reviewer), code-review disposition f1589dc3 (worker, the fork verdict), orchestrator rounds reconciled and applied in-session (the skill-evidence regression my own code-review caught, case-normalized classifier, the doctrine prose sweep across all six sites, the final simplify findings: lowercase literals in place, single intent-key threading). Pushed through 74e13039, suite 591/591, real-dump probe exact (254 parsed / 240 wake / 14 other-skill / 0 interesting / 526 no-transcript). gate-exempt: DoD dotnet items (stdlib maintainer-side tool, zero plugin code).
<!-- SECTION:FINAL_SUMMARY:END -->
