---
id: JF-1005
title: >-
  Follow-ups from the 923.1/923.2 review round: stale-config read in
  GetPostPlayBehavior + two TestHelpers hoists
status: To Do
assignee: []
created_date: '2026-12-04 18:46'
labels: []
dependencies: []
priority: low
ordinal: 2600
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Three tracked items from the JF-923.1/JF-923.2 worker round (branch jf-923.1-2-album-resume-recent-devices, 2026-12-04). Not fork work; cleanup class.

1. PRODUCTION (same class as the DefaultAlbumResumeEnabled fix reviewed and landed in 37a0ec12): ProgressReporter.GetPostPlayBehavior reads `_config.DefaultPostPlayBehavior` from a stale-config reference; needs the same one-line live read via Plugin.Instance that the round applied for DefaultAlbumResumeEnabled (per the IsMusicEnabled precedent). Add the same precedence test shape used in AlbumResumeFlagTests.

2. TEST HOIST: AlbumResumeFlagTests byte-duplicates fixture helpers from AlbumDeepResumeTests; hoist both into TestHelpers in one future change (both suites together, or the duplication will just move).

3. TEST HOIST: a fifth inline ConfigurationController construction in tests suggests a TestHelpers.CreateConfigurationController helper; fold the six-plus call sites in the same change.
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
