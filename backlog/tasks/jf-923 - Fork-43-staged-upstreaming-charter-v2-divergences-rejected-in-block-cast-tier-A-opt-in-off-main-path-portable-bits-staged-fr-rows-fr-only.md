---
id: JF-923
title: >-
  Fork #43 staged upstreaming: charter v2 (divergences rejected in block; cast
  tier A opt-in off main path; portable bits staged; fr rows fr-only)
status: To Do
assignee: []
created_date: '2026-11-02 13:21'
updated_date: '2026-12-05 09:31'
labels: []
dependencies: []
references:
  - 'https://github.com/paoloantinori/jellyfin-alexa-plugin/issues/43'
  - 'https://github.com/Tergin87/jellyfin-alexa-plugin'
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Review charter v2 (2026-12-04), supersedes the 2026-11-02 charter after the fable re-assessment (dossier: claudedocs/assessment_fork-jf43_2026-12-04.md; key claims counter-verified by jf-orchestrator). Maintainer approved the new staging 2026-12-04.

CORRECTION to charter v1: the claim "his fork currently REMOVES CanonicalizeSplitDeviceIdentity and our DeviceAliasFunnelTests" is FALSE. 8940aa62 (JF-918) is not an ancestor of fork tip 5ea6d467 and those symbols never existed at the merge-base or the tip: the fork predates them (verified with merge-base --is-ancestor and git grep, 2026-12-04). In a merge the two mechanisms would coexist (his re-keying runs in the controller before our funnel). The same false sentence is public in issue #43 comment 6578230703 (2026-11-02) and must be corrected when we next post there.

1. WIRE DIVERGENCES: REJECTED in block (all four SplitEndpointCompatibility divergences plus WithoutSessionFlag on every NearlyFinished enqueue). Rationale: they replicate the Python-skill chaining that the author himself refuted on 2026-10-31 18:32Z (comment 6547483785: control test with byte-identical requests no longer chains); in the fork they only act on the fallback path where our standard shape is proven (first track always played). Adopting them would be the risk; no Echo evidence is needed to reject.

2. IDENTITY: the cast needs NO identity layer. With cast active no AudioPlayer.Play is emitted, so no events arrive from the second deviceId; JF-918 stays as-is for the fallback path. PlaybackDeviceAliases, SplitEndpointCompatibility and SplitEndpointDeviceIds are NOT ported (about 730 lines dropped). Inference from code reading, not device-proven; the tier-A device test confirms.

3. STAGING, maintainer-approved 2026-12-04: adopt independently of Tergin87 (GPL-3.0 identical, no CLA, attribution required): SpokenNumbers, AlbumResumeEnabled, RecentAlexaDevices picker, fr-FR natural-wording rows. The v1 "mirror fr rows across all 17 locales" requirement is RETIRED: samples are language-specific; the anti-drift rule covers intents and slots, not per-language wording.

4. CAST TIER A with maintainer constraints (2026-12-04, verbatim intent): stays OUT of the main execution path; refactored so it cannot impact devices that have nothing to do with it and does not make the software more fragile or harder to maintain. Opt-in flag default OFF. Required fixes from the dossier: budget independent of the 6s request token (order of 2s, on timeout return the original AudioPlayer response); respect OffsetInMilliseconds and item types or restrict to music; per-device host map instead of the single global SonosCastHost; credential-free URLs via StreamProxyController (the Sonos queue is readable by any LAN controller); no destructive step (RemoveAllTracksFromQueue) before cast success is known. Tier B (transport + on-demand probe instead of the 12h monitor) only after tier A is device-proven; tier C (monitor) rejected for now. Platform-generalization research in flight 2026-12-04.

5. ATTRIBUTION: cherry-picks preserving git author where near-intact; Co-authored-by or "ported from Tergin87/jellyfin-alexa-plugin@5ea6d467" where rewritten; changelog and README mention. The public commitment from the 2026-11-20 comment stands even without his reply.

6. SECOND CONTACT: one short non-blocking message asking only whether he will test a dev build of the cast on his Era 100, correcting the funnel-tests sentence. Draft pending maintainer approval; nothing posts without it (and /pstack:unslop).

7. Fork facts (verified 2026-12-04): tip 5ea6d467 (2026-11-01), 39 files +4022/-59, 51 test methods (126 cases), zero new NuGet deps, zero deleted files; same plugin GUID with a divergent published 1.1.0.1 (6 downloads). Fork objects are fetchable in the repo .git (FETCH_HEAD from 5ea6d467).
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
2026-12-04: charter v2 written, replacing the 2026-11-02 charter (superseded points: wire-divergence evidence gate -> block rejection; identity-layer requirement for the cast -> dropped; fr 17-locale mirror -> retired, fr-only). The v1 punto 1 sentence about the fork removing CanonicalizeSplitDeviceIdentity/DeviceAliasFunnelTests was FALSE and is corrected in the description; it also sits in public comment 6578230703 and will be corrected at the next post on #43 (see the second-contact subtask). Full dossier: claudedocs/assessment_fork-jf43_2026-12-04.md (untracked).

2026-12-04: MAINTAINER DECISION, invocation name a una parola (dossier chunk 4): NO. Rationale (verbatim intent): "tanto e' gia' customizzabile dagli utenti, ognuno usa quella che vuole". The fork's one-word rule change is not ported; the current two-word-minimum rule stays. This closes the last open decision of the dossier's staging table other than the second-contact text.

2026-12-04: MAINTAINER PLATFORM PREFERENCE for the cast follow-on arms (recorded, verbatim intent): "per il supporto degli altri device, forse mi interessano di piu' chromecast e airplay che altro". This REORDERS the follow-on priorities in the 2026-12-04 research note on JF-923.5: Chromecast becomes the desired second cast target (draft task filed), generic-UPnP same-code platforms (Bose/Onkyo/WiiM) drop to opportunistic, AirPlay carries the architecture caveat (byte streaming + MFi auth: the sender becomes an audio proxy; research rated it L/XL with a single .NET precedent, single-source).

2026-12-04 RECORDED FINDING (live run 20261204-180459, it-IT, production skill): the article-extended artist carrier 'suona la musica di X' is a dead zone on the live model: 'suona la musica di u2' returns NO selection and no slot (static analysis explains it: the form competes with PlaySongIntent's 'Suona {song} di {musician}', and the live trainer resolves the competition into nothing). The bare artist forms route fine ('suona brani di X', 'suona musica di X'). Maintainer decision needed on a separate task: either add explicit article-form artist samples in it-IT (with wrapper twins and the nlu-verify battery) or declare the article form out of scope. Recorded here so it does not get lost; NOT part of any current port.

2026-12-05: maintainer approved everything pending ("okay a tutto"): PUSH executed (c608722f..6f60b455 main -> main, ci.yml run completed SUCCESS, verified via gh run list); SECOND CONTACT POSTED to Tergin87 as issuecomment-7435616713 (unslop-gated; see DRAFT-3's final summary); the no-Sonos-at-home assumption is CONFIRMED by the maintainer. Remaining open under this charter: JF-923.5 (cast tier A, blocked on the peer-review design review), DRAFT-4 (Chromecast spike, after tier A), JF-1005 (consolidation items 1-10), the ER propagation re-probe for 'suona brani di due' (run in flight at the time of this note), and the maintainer decision on the it-IT article-carrier dead zone recorded 2026-12-04.
<!-- SECTION:NOTES:END -->
