---
id: JF-947
title: >-
  Catalog sync rebuilds byte-identical payloads per locale: memoize on payload
  inputs BEFORE the build (JF-946 review F4, ~8 redundant 10k-value
  build+serialize+hash passes per run)
status: Done
assignee: []
created_date: '2026-11-22 20:15'
updated_date: '2026-11-28 14:48'
labels:
  - catalog
  - efficiency
dependencies: []
references:
  - Jellyfin.Plugin.AlexaSkill/Alexa/Catalog/LibrarySyncService.cs
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Efficiency review finding F4 from JF-946 (verified against Jellyfin v10.11.8/v12.4 sources by the reviewer): the catalog sync rebuilds AND re-serializes each type's payload for every synced locale even when the payload is byte-identical across locales, because the JF-717 memoization keys on the hash of the SERIALIZED bytes (computed after the build). With the Song catalog (~10k values, the largest set by far) the 16 locales collapse to 8 distinct payload classes (it, de, es x3, fr x2, pt, ja, nl, empty-generator x6): 8 legs do a full FromItems pass (~30-100ms), a JsonSerializer.Serialize of ~1.5-4MB (~30-120ms), a UTF8 copy, and a SHA256, only to skip the upload. Total waste ~0.5-2s CPU and ~40-80MB transient allocation per weekly run. Fix shape: check the memo BEFORE the build, keyed on the payload INPUTS ({type}:{catalogId}:{LocalePrefix.Of(locale)}:{itemTuplesHash}), with itemTuplesHash computed once per type per run (the items list is the same instance across locale legs per the JF-727 sourcing loop); types whose seed content varies by locale (only Audiobook's per-locale generic word) need that term in the key or keep the byte-hash path. The pattern predates JF-946 for the other five types (smaller sets); the song set made it visible.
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
Worker: general-purpose (opus) in /tmp/wt-jf947, branch jf-947-memo, commit c961dff1. Orchestrator verification: CatalogSyncRunMemo.cs read in full; consult/record discipline read in the LibrarySyncService diff; test assertions skimmed and confirmed discriminating. The worker's deliberate departure from the literal task shape (keeping the byte-keyed layer as decision of record) is CORRECT and independently confirmed: a pure input-keyed memo would re-upload payloads that today skip.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
Landed the JF-947 run-scoped catalog-payload memo as TWO layers with ONE decision owner (CatalogSyncRunMemo): the input-keyed layer ({type}:{catalogId}:{prefix}:{itemTuplesHash} + the audiobook per-locale generic word + the song synonyms toggle) skips the build/serialize/hash on legs whose payload inputs an earlier leg already uploaded, while the byte-keyed JF-717 layer STAYS the upload decision of record (byte-identical payloads span different locale prefixes, the no-generator cluster, which an input key can never see; upload decisions and SMAPI call order byte-identical to before). itemTuplesHash is minted once per type per run inside the JF-727 sourcing loop over the same list instance the legs consume. Design verified sound by the code-review round on all four focus items (build purity over keyed terms, stored-vs-resolved id discipline at three sites, once-per-run invariant, JF-717 log pins substring-safe). Review rounds: /simplify 4-angle (drift-gate comment at the build site, internal seam replacing the reflection pin, comment de-bulk; one reasoned skip on the empty fallback) and /code-review high (5 findings applied, headlined by two new structural pins: the PURITY pin BuildFinalCatalogPayload_IgnoresUnkeyedLocaleAndUserDimensions and the CROSS-CLASS pin making the byte-hit RecordInput site undeletable). Landed as merge + review commit 2380bc81, pushed; 6452/6452 both TFMs (6443 base + 8 new: 4 full-seam/memo pins from the worker + 2 review-round pins + the suite's own accounting).
<!-- SECTION:FINAL_SUMMARY:END -->
