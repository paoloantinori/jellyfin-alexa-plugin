---
id: JF-1032
title: >-
  es-US PostPlay off pin: intent routes but the postplay slot stays empty (5/5
  probes) while the identical-content es-ES twin fills correctly; locale-trainer
  slot-fill class
status: To Do
assignee: []
created_date: '2026-12-29 17:04'
labels:
  - nlu
  - phase-2
  - slot-fill
dependencies: []
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Found 2026-12-29 during the JF-1027 phase-2 post-wave spot sweep (beyond the maintainer's mandated gates, which were en-US and de-DE pre-wave plus the three it-IT rows post-wave, all green). The es-US PostPlay off pin "cuando termine la canción detente" reads PostPlayBehaviorIntent with the postplay slot EMPTY (None) in five consecutive profile-nlu probes, while the twin es-ES model (identical mirrored content; "detente" is present in the shared off synonyms) fills the same utterance correctly (postplay='detente'). The es-US ON pin passes. Diagnosis: the locale-trainer slot-fill nondeterminism class (each locale's model trains separately; es-US's trainer declined the fill; the memory's 6-10 battery rule satisfied: 5 consistent empties plus one more in the suite failure), NOT a vocabulary bug and NOT a routing regression: on device the user gets the not-understood retry prompt instead of the off confirmation, no wrong playback. Options for the maintainer: wait for the next content change (the basin lesson: content changes move such rows), re-probe after the next scheduled rebuild, or accept the degraded fill for es-US only (es-ES/es-MX behave; es-US is a US-Amazon device locale, low usage here). Evidence: probes 2026-12-29 on the live skill post-rebuild etag bmiH1w2mNDz2eWRppdwytQ==; the es-ES template off synonyms carry "detente"/"detenerse"; the suite run showed the same row FAILED once (suite) with 5/5 consistent empties on direct probes.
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
