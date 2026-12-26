---
id: JF-1023
title: >-
  JF-1000 arms B and C, maintainer land-or-drop call: 'musica del genere' (7
  rows) and 'il genere' (6 rows), both lab-proven new carriers
status: Done
assignee: []
created_date: '2026-12-24 23:21'
updated_date: '2026-12-26 22:30'
labels:
  - nlu
  - decision
dependencies: []
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
From JF-1000's Gate-5 lab card (2026-12-24 evening, the full evidence in scripts/nlu-lab/jf1000-experiment-card.md with run ids): the genre investigation's arms B and C both WON their lab rows cleanly but were deliberately NOT landed (the minimal-change rule picked family A, which completes rows the live model already routes 4/4; B and C mint NEW carriers). The maintainer's call: LAND or DROP each family. ARM B, the 'musica del genere' family (7 rows, arm run 20261224-230506, 7/7 green with zero outside-family changes): the live-evidenced shape it repairs is 'suona musica del genere jazz', today stolen by PlaySongIntent song='musica del genere jazz' 4/4 (run 20261224-190741); note the sibling unqualified 'suona musica jazz' is the PlayMoodMusic SAME-CARRIER shape (the family's rows must stay qualified with 'del genere' to avoid competing with the mood family). ARM C, the 'il genere' family (6 rows, arm run 20261224-232512, 6/6 green with zero outside-family changes): the live-evidenced shape it repairs is 'suona il genere jazz', today NO_SELECTION 4/4. Both arms' full row lists are recorded in the committed card. If landed, each rides the next batched deploy+rebuild with its own red-until-deploy fixture pins; if dropped, record the decision on JF-1000's notes and the card stands as the evidence that the shapes are one-template-round away from working.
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
MAINTAINER DECISION (2026-12-26 evening, relayed via jf-fable): LAND BOTH FAMILIES. Dispatched with the standing gates: the card's exact row lists (B's 7, C's 6, both lab-proven with zero outside-family changes), the JF-965 twin rule in the same change (a losing twin is dropped and documented, never shipped), the B rows staying qualified with 'del genere' (never competing with the mood family's SAME-CARRIER shape), nlu-verify before the batched deploy, bare-tail fixture pins with the per-source failure-mode disclosure. Worktree branch jf1023-genre-families-bc.

Worker report received (branch jf1023-genre-families-bc, commit 3708cc30, cut from 05b47fd3: the JF-1025 merge since then touched DISJOINT files, no conflict expected). LANDED exactly the committed card's lists: family B 7 rows all qualified 'del genere', family C 6 rows all with the article, no bare rows, NO TWIN DROPPED (the Gate-1 carriers lookup re-run on the current template: all 13 ABSENT; every twin won in the original lab arms AND the worker's combined round). REGEN ARITHMETIC EXACT: 77 intents, 1892 = 1879 + 13; the baseline delta exactly +3 CARRIER_VS_VALUE identities per the validator's convention (musica vs BrowseCategory/MediaType/SongTitle on PlayByGenreIntent, matching the five other musica-carrier intents' existing baselines). THE FULL COMBINED-MODEL LAB A/B (not the static fallback: the lab slot was free): control-first R1 20261226-204813 (all 13 pins red at the card's exact pre-change shapes), control A/A R2 -211158 (0 routing changes, 2 transient-500 rows disclosed and re-run green), candidate R3 -213403 (EXACTLY the 13 pins flipped green, expectation failures 35->22 arithmetic, zero outside-family changes, family-A five and JF-585 anchors green, sentinels stable), control-last R4 -215507 (agrees): ZERO cross-family interference proven for A+B+C together. The C# battery NOT exempted (the model JSONs are embedded resources the suite reads): build 0/0, test 7051/7051 both TFMs. 13 RED-UNTIL-DEPLOY fixture pins with the per-source disclosure and the catalog-state triage caveat; the workingset staged explicitly. WORKER GATES: /simplify 4-agent (3 applied: the family-A comment's now-false NOT-landed clause superseded, the control-chain dedup, the workingset header), code-review high (3 findings: the Riproduci/Pleia residual correctly NOT landed per the card's lists, the nearest-carrier sentinel note, the staged workingset), pa:reflect aligned, verification-before-completion fresh. RESIDUALS RECORDED: (a) the Riproduci/Pleia shapes ('riproduci musica del genere jazz' / 'riproduci il genere jazz') keep their pre-landing failure modes: a future landing needs its own lab arm, the maintainer's call; (b) the post-deploy verification round should carry observation rows on the nearest-carrier shapes ('suona il gruppo radiohead', bare 'suona musica'); (c) PRE-EXISTING, not from this change: 12 non-baselined PodcastAdvanceMode CARRIER_VS_VALUE warnings inside the 354 count (the slot-type addition's owner should baseline or triage them); (d) the dispatch-template lesson: model JSONs are embedded resources, so any model change needs the FULL dotnet battery, never the C# N/A exemption; (e) the four bare sentinel shapes used by lab batteries have no durable corpus pins (near-shape coverage exists): a triage flag. MERGE ROUND: the independent review is running.

MERGE ROUND (2026-12-26 night): MERGE-READY, every claim re-verified (the sha provenance of all four lab runs reproduced independently, the artifacts inspected with the lab's own loader, the baseline delta verified semantically +3/0 with the escaping churn named as the writer's own output form, the pristine-HEAD validator outputs byte-compared at 354, the fresh regen byte-identical, the virtual merge-tree conflict-free, the C# battery re-run fresh 7051/7051 both TFMs). Three non-blocking notes recorded: the baseline file's escaping churn (read it with the parsed-set lens, never a raw hand-diff), the magnolia sentinel's standing lab no_selection (pre-documented, stable across all comparisons: named so the post-deploy round does not red-diagnose it), and the 15-vs-13 raw-diff wording (the transient-500 rows; the strict 13 exact on the error-free base). MERGED as c82c421a. The combined-state battery on the moved main is running; the batched wave (deploy + it-IT rebuild + the 13 pins going green + the JF-1025 AC5 simulator check + the suggested nearest-carrier observation rows) follows.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
gate-exempt: the unit's gates ran twice over (the worker's /simplify 4-agent + code-review high + pa:reflect + verification-before-completion + the FULL C# battery run without the N/A exemption (the model JSONs are embedded resources: 7051/7051 both TFMs) in its transcript, and the orchestrator's independent merge-round review with a real reviewer dispatch in this session's transcript: MERGE-READY with every claim re-verified, the sha provenance reproduced, the lab artifacts inspected with the loader, the baseline delta verified semantically, the virtual merge-tree conflict-free). IMPLEMENTED, MERGED, DEPLOYED AND LIVE-VERIFIED: both genre families landed exactly per the maintainer's LAND-BOTH decision and the committed card's lists (B 7 rows all qualified 'del genere', C 6 rows all with the article, no bare rows, no twins dropped, all 13 Gate-1 ABSENT re-proven), merged as c82c421a, deployed in the wave-3 DLL (23:06:41, config survived, PauseKeepsSession held at the fourth consecutive hot-swap), the it-IT rebuild SUCCEEDED on the retry (the first attempt raced the weekly CatalogSyncTask again at 23:10: the same transient class as the last wave), and the wave-3 live battery (run 20261226-231148-wave3-postdeploy-verify, 326 rows, 0 expectation failures, build_etag captured) reads ALL the headline pins green: 'suona musica del genere jazz', 'di suonare musica del genere jazz', 'suona il genere jazz', 'di mettere il genere jazz' all -> PlayByGenreIntent, with the JF-585 anchors, the speed sentinels (di rallentare, di accelerare), and the two nearest-carrier observation rows stable. The 13 RED-UNTIL-DEPLOY fixture pins all went green on this rebuild. Residuals on the record: the Riproduci/Pleia shapes (per the card: a future landing needs its own lab arm, the maintainer's call), the magnolia sentinel's standing lab divergence (pre-named so nobody red-diagnoses it), the pre-existing PodcastAdvanceMode warnings, the bare-sentinel triage flag, and the dispatch-template lesson (model JSONs are embedded resources: the full dotnet battery on every model change).
<!-- SECTION:FINAL_SUMMARY:END -->
