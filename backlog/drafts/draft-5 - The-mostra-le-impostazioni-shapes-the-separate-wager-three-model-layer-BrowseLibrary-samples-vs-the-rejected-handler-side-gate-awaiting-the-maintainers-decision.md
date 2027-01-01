---
id: DRAFT-5
title: >-
  The 'mostra le impostazioni' shapes: the separate wager (three model-layer
  BrowseLibrary samples vs the rejected handler-side gate), awaiting the
  maintainer's decision
status: Draft
assignee: []
created_date: '2027-01-01 13:47'
labels:
  - nlu
  - decision
  - browselibrary-entry
dependencies: []
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The separate wager left open by the gradino-zero merge (2027-01-01): the three 'mostra ...' shapes ('mostra le impostazioni' -> PlayVideoIntent title='le impostazioni', 'mostra le mie impostazioni', 'mostra le stanze') are NOT served by the BrowseLibrary entry (they route to PlayVideoIntent on the live model, step-A run 20270101-101542). TWO candidate paths were evaluated during the gradino-zero round: (A) the MODEL-LAYER path, recommended by the worker and the reviewer: three literal BrowseLibraryIntent samples added to the it-IT template ('mostra le impostazioni', 'mostra le mie impostazioni', 'mostra le stanze'). CAUTION (fable's ruling): this is NOT gradino zero: it is real words added to an existing intent, THE SAME CLASS as the twin arm (run 140236) that killed the 'pesci' row as collateral. It must be measured as its own experiment: the full battery with before/after controls on the live skill, sentinels including pesci/continua/the step-A green phrases. (B) the handler-side PlayVideoIntentHandler gate (exact normalized-title match on impostazioni/stanze after the cancel hatch, raw-title arm only): evaluated AGAINST by both the worker and the reviewer (the JF-509 swallow class on a playback intent, silent, no recovery; the raw-first discipline; the elicit regime; the dual-handler asymmetry). STATUS: AWAITING THE MAINTAINER'S DECISION on whether to try (A) at all. Do not build or probe either path without that decision.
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
