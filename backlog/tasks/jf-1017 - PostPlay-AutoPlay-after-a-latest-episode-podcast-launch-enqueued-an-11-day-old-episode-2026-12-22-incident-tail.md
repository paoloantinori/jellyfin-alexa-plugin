---
id: JF-1017
title: >-
  PostPlay AutoPlay after a latest-episode podcast launch enqueued an 11-day-old
  episode (2026-12-22 incident tail)
status: To Do
assignee: []
created_date: '2026-12-22 14:40'
labels:
  - bug
dependencies: []
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Tail of the 2026-12-22 14:37 incident (JF-1016 has the full chronology): when the bogus early PlaybackNearlyFinished for the LATEST Morning episode (8a803f74, Dec 22) arrived, the continuation path logged "ContinuationFetch: skip, no continuation stored", "resolved next item=null", PostPlayBehavior mode=AutoPlay (PerUser), seed gate "not an Audio item, nothing to seed from", and then full resolution ENQUEUEd 2cc1fa58 = Ven 11 dic (Dec 11, Ep 1346), an episode 11 days older than the one just played. The user, who had asked for the latest episode, heard an old episode start and stopped it after 11.7s.

DECIDED SHAPE (maintainer, 2026-12-22 sera, after the platform assessment: an interactive ask AT the autoplay moment is forbidden, JF-299's event contract makes responses directive-only; the reachable interactive moment is the USER stating the preference by voice): (1) a per-user SETTING "Avanzamento podcast" (working name PodcastEpisodeAdvance) with three values: Silence-after-latest (the DEFAULT for existing users; the incident is the argument), NewestUnplayed (walk backwards in the series over unplayed episodes, stop when they end), and CurrentBehavior (the resolver's pick, today's shape preserved as opt-in); (2) a VOICE intent so the USER sets their own preference without touching the config ("chiedi a mia collezione di attivare/disattivare l'avanzamento automatico dei podcast"), which writes the same per-user value; (3) at launch of the dated series' LATEST episode the announcement states it ("episodio del 22 dicembre, l'ultimo disponibile"), nearly free. Still the orchestrator's triage job: WHY the resolver landed on Dec 11 (the user had unplayed episodes Dec 12/19/21; NextUp returns Nov 21), which fixes point (2) of the original questions below.

Original triage questions: (1) after a launch whose queue is the single LATEST episode of a dated podcast, is autoplaying a much-older episode ever the wanted behavior (vs nothing, or the newest UNPLAYED older episode)? (2) whatever the intended policy is, why did the resolver land on Dec 11 specifically? This fired only because JF-1016 ended the stream early, but the policy question stands on its own once JF-1016 is fixed: a genuine finish of the latest episode will still autoplay this old pick.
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
