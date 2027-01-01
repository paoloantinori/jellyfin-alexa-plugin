---
id: JF-1035
title: >-
  run_nlu_tests.sh --dry-run must deselect the TestSmokeAfterDeploy simulator
  class (an inherited JELLYFIN env fires the live Simulator from a dry-run)
status: To Do
assignee: []
created_date: '2027-01-01 11:12'
labels:
  - tooling
  - tests
  - simulator-leak
dependencies: []
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed by the orchestrator from the gradino-zero worker's incident disclosure (2027-01-01): scripts/run_nlu_tests.sh --dry-run does NOT deselect the TestSmokeAfterDeploy class in tests/integration/test_simulator.py, so an inherited JELLYFIN_URL/JELLYFIN_API_KEY environment (present in dispatch shells for e2e work) makes a --dry-run fire the Simulator endpoint on the live minix server. Measured incident: 8 'Simulator executing intent' lines on minix at 11:32 (PlayArtistSongsIntent x4, PlaySongIntent x2, PlayFavoritesIntent, SearchMediaIntent, it-IT) from the gradino-zero worker's first dry-run; no cast launch, no device audio (zero CastDispatcher lines), but the night rules ban the Simulator and the leak was silent. THE FIX: in run_nlu_tests.sh --dry-run mode (or the pytest collection), deselect the TestSmokeAfterDeploy class by default (e.g. -k 'not TestSmokeAfterDeploy' or a pytest marker skip) UNLESS a new explicit flag (--with-smoke) is passed, so a dry-run can never reach the live Simulator even with the env inherited. THE TEST: a script-level test asserting the dry-run pytest args exclude the class. Rules context: the Simulator is banned by the night rules and by the one-live-read discipline; the dry-run's contract is 'no SMAPI calls, no network'. gate-exempt: tooling fix, the script itself is the proof.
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
