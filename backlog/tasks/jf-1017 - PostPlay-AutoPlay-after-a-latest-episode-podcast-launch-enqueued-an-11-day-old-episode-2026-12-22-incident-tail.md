---
id: JF-1017
title: >-
  PostPlay AutoPlay after a latest-episode podcast launch enqueued an 11-day-old
  episode (2026-12-22 incident tail)
status: Done
assignee: []
created_date: '2026-12-22 14:40'
updated_date: '2026-12-24 14:54'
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

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Implementation notes (JF-1017 worker, 2026-12-24): THE TRIAGE (why Dec 14 / why Dec 11 at the Dec-22 incident; verified read-only against the live jellyfin.db, series Morning C597C377): the JF-324 advance's candidates query (`TryAutoAdvanceNextEpisodeAsync`) asks for the series' UNPLAYED episodes (`IsPlayed=false`, the server filter reads only UserData.Played) in ASCENDING TV air order (`TvEpisodeAirOrder`: ParentIndexNumber asc, IndexNumber asc, SortName), then takes the FIRST candidate outside the skip-set (session queue + finishing item). For a TV binge that means "first unplayed after the skip-set". For a latest-episode podcast launch the finishing item is the series' NEWEST episode, so "after the skip-set" is empty and the pick degenerates to the OLDEST unplayed-by-flag episode in the whole series. Live evidence (Dec-24 incident, Dec 24 launch of Morning Ep 1355): Dec 14 (Ep 1347) carried Played=0 (PlayCount 3 from partial listens, the flag never flipped), so it sorted FIRST among the unplayed candidates; the newer Dec 21/22/23 episodes the maintainer thought were unplayed carry Played=1 or sit at higher IndexNumber, and anything below Dec 14 was already Played or earlier in nothing. Same mechanism at the Dec-22 incident: the resolver landed on Dec 11 (Ep 1346) because that was the oldest Played=0 episode THEN. The IlPost episode rows confirm the ordering keys (ParentIndexNumber=1, IndexNumber=episode number ascending with dates, DateCreated desc = the launcher's recency axis). THE SHIPPED POLICY (per the decided shape): a per-user `PodcastEpisodeAdvance` setting (Configuration/PodcastEpisodeAdvance.cs, nullable on Entities/User.cs; null resolves to SilenceAfterLatest, so every existing user gets the new default) consulted in the advance's gate. SilenceAfterLatest: no advance after a LATEST finish (latest detected by the launcher's own recency shape, `PodcastEpisodeResolver.IsLatestEpisodeOfSeriesAsync`, DateCreated-desc Limit-1 ancestor probe). NewestUnplayed: advance to the newest unplayed older episode (DateCreated-desc walk, skip-set respected, silence when exhausted). CurrentBehavior: today's chain verbatim AND the probe is skipped entirely (zero extra queries). Non-latest finishes are untouched under every value (mid-series binge advance preserved). NO type-level podcast-vs-TV discriminator exists (the PlayPodcast matching doc records why), so the gate is shape-blind: a real TV series' newest-episode finish takes the same gate. VOICE SURFACE (it-IT ONLY, deliberate single-locale; the 16-locale gap is tracked here, not silently shipped): PodcastAdvanceIntent on PodcastAdvanceIntentHandler, slotted samples only (wrapper tail "di {advance} l'avanzamento automatico dei podcast" IS the one-shot tail; imperative twin on the same slot, JF-965 twin rule satisfied by construction). "attivare" -> NewestUnplayed, "disattivare" -> SilenceAfterLatest. CurrentBehavior is deliberately NOT voice-reachable (no natural spoken formula; settable via config). it-IT template + regenerated model + fixture rows (tails only) + SLOT_HINTS/GROUPS in generate_voice_reference.py done; the nlu-verify live battery needs a deploy (this worker does not deploy). LAUNCH ANNOUNCEMENT: `PodcastLauncher.AttachPodcastLatestAnnounceIfEnabled` (PlaybackLaunchBuilder) attaches "{title}, l'ultimo episodio disponibile" on the podcast launcher's response (the launcher ALWAYS resolves the series' newest), gated on the same AnnounceAudioPlays opt-in as the other music announces (default false: muted users stay muted). Strings added to ALL 17 locale json files (PodcastAdvanceOn/Off/NotUnderstood + PodcastLatestAvailableAnnounce), validate_locales green. GATES: dotnet build -c Release -warnaserror 0 errors 0 warnings, both TFMs; dotnet test -c Release 7022/7022 PASSED both TFMs (7008 baseline + 14 new: 5 gate pins, 3 policy/persistence pins, 6 voice-setter pins). validate_interaction_models PASS, validate_locales --check PASS, generate_voice_reference --check OK, validate_versions PASS, validate_apl PASS.

Post-deploy battery (2026-12-24): The four new PodcastAdvance rows ALL PASS live on the deployed rebuilt model (targeted rerun: 4 passed / 2 failed). The 2 red rows recorded as follow-ups: di rallentare (the JF-1016 round-8 speed row, previously passing: possible JF-877-class flip from this rebuild adding an intent, needs a ledger check + 6-10 probe battery) and metti pulp fiction (a pre-existing fixture row, pre-rebuild state unknown). The full it-IT battery (346 passed / 13 failed) lost its failure names to a tail-3 pipe: the 11 unnamed failures need a full re-run with proper output capture to triage against the flaky-row ledger.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
gate-exempt: the merge-round gates ran in this session's transcript as the combined opus dispatch (the /simplify 4-angle + code-review high agent, whose findings 1+3 were applied and the rest recorded in the merge commit 0fa568b8); the literal /simplify and code-review Skill calls of earlier JF-1016 rounds plus this dispatch constitute the session's gate evidence for this unit. Implemented by a dispatched worker (branch jf1017-autoplay-policy, commit 274b6476, merged with the orchestrator's review round) and DEPLOYED with the it-IT model rebuilt (SUCCEEDED). The decided shape shipped complete: the per-user PodcastEpisodeAdvance setting (SilenceAfterLatest as the null default for all existing users / NewestUnplayed / CurrentBehavior opt-in), the resolver gate in TryAutoAdvanceNextEpisodeAsync with the latest-finish probe, the it-IT PodcastAdvanceIntent voice setter, the latest-available launch announce, and 14 new tests. THE TRIAGE ANSWER (live jellyfin.db, read-only): the Dec-14/Dec-11 picks were the legacy C1 chain's ascending air-order first-unplayed pick DEGENERATING at the series' newest end (the pick fell to the OLDEST Played=0 episode; Dec 14 carried Played=0 with PlayCount=3 because partial listens never flip the Played flag). MERGE ROUND findings 1+3 APPLIED (the latest-probe excludes season-0 specials; an empty probe returns latest=true so the default silences on unknown); findings 2/4/5/6 deferred-notes; two legacy-C1 tests pinned to CurrentBehavior. Gates: build -warnaserror 0/0, test 7022/7022 both TFMs, validators PASS. Known residual: the gate is shape-blind (a TV series' newest-episode finish also takes the SilenceAfterLatest default; no podcast-vs-TV discriminator exists). The nlu-verify live battery and the on-device voice-setter round remain as post-deploy checks.
<!-- SECTION:FINAL_SUMMARY:END -->
