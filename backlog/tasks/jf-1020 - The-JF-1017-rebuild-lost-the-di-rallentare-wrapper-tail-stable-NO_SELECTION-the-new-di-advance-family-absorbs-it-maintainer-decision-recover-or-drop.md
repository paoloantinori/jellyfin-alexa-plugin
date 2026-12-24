---
id: JF-1020
title: >-
  The JF-1017 rebuild lost the "di rallentare" wrapper tail (stable
  NO_SELECTION; the new "di {advance}" family absorbs it); maintainer decision:
  recover or drop
status: To Do
assignee: []
created_date: '2026-12-24 16:02'
labels:
  - nlu
  - regression
dependencies: []
priority: high
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Verified regression (2026-12-24 triage, all observed unless labeled). The it-IT NLU row "di rallentare" (the JF-1016 round-8 wrapper-tail row, expected SetPlaybackSpeedIntent) fails stable 6/6 NO_SELECTION across 4 sittings (ledger 13:44 + 14:19, lab runs 20261224-161553 x2, -162945 x2), with an identical considered set [RepeatSingleOnIntent, PlaySongIntent, SetPlaybackSpeedIntent]; the speed slot itself RESOLVES (ER_SUCCESS_MATCH, speed="rallentare"), so the loss is pure selection arbitration, not slot or catalog resolution. Trainer noise refuted (zero mixed outcomes; bare forms stayed green the whole time: "rallenta", "vai più lentamente", "velocità normale"). The H1 discriminator FIRED: "di rallentare l'avanzamento automatico dei podcast" routes PodcastAdvanceIntent with advance="rallentare" in 3/3 observations (runs -161553, -162256, -162945): the new "di {advance}" PodcastAdvance family (added by the JF-1017 rebuild) absorbs the rallentare infinitive composition. CAUSATION LABEL: rebuild-coincident is observed; PodcastAdvance-CAUSED is supported but not proven (the JF-877 es-MX/es-US precedent shows identical-content rebuilds alone can flip composed forms); the un-run discriminator is a lab-skill A/B (pre-JF-1017 it-IT template content vs post, probing "di rallentare" plus sentinels on both arms). Pre-rebuild state: attested by the round-8 commit c70a0fbe (the maintainer ask "'chiedi di rallentare' and variants now work") and the device round that verified it; no recorded profile-nlu ledger row exists for the pre-state. The headed one-shot "chiedi a mia collezione di rallentare" reads AMAZON.FallbackIntent 2/2 (headed outcomes are outside profile-nlu's domain per Gate 3; the confirmation instrument is a maintainer device probe of that exact utterance). DECISION GATE (maintainer, per the JF-965 twin rule): either RECOVER via an explicit "di {speed}" sample row on SetPlaybackSpeedIntent (the JF-877 F1 lesson: the prefixed infinitive row is load-bearing; bare-infinitive twins alone left the wrapper on generalization; the maintainer's round-8 ask is the recorded want this restores), landed with the full twin discipline (nlu-verify battery, twin carriers check, arbitration check, lab A/B first to settle causation), or DROP the row (accept the capability loss). Recommended: recover. The reusable probe battery is scripts/nlu-lab/workingset-jf1017tails.yaml.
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
