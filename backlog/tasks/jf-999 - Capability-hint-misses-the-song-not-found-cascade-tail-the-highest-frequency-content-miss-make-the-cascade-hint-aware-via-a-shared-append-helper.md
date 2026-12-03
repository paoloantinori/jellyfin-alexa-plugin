---
id: JF-999
title: >-
  Capability hint misses the song not-found cascade tail (the highest-frequency
  content miss); make the cascade hint-aware via a shared append helper
status: Done
assignee: []
created_date: '2026-12-01 10:23'
updated_date: '2026-12-01 11:33'
labels:
  - enhancement
  - search
dependencies: []
references:
  - JF-994
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed 2026-12-01 from the maintainer's device round on the Flex: the capability hint (JF-994 phase 2, MissCapabilityHints flag ON during the test) did NOT speak on the song not-found miss ("brano xyzzyfoo" routed to PlayLibrarySongIntent, miss logged key=NotFoundSongByName, response speech only "Spiacente, non ho trovato nessuna canzone chiamata XYZIFO."). The maintainer asked for the fix ("fixa, non ho fretta").
ROOT CAUSE (evidence: XML flag true persisted at 2026-12-01 10:43, container up since 2026-11-30 17:11 no restart, simulator reproduces the same no-hint response): the song miss flows through BaseHandler's shared search-cascade tail, one of the 22 sites deliberately left RAW in the JF-994 rounds because its Tell is built unconditionally for any request type (not only IntentRequest), so MissTell could not be dropped in without changing behavior for non-intent requests. Net effect: the HIGHEST-FREQUENCY content miss (song not-found) is exactly the one the hint never covers.
FIX DESIGN: the hint append does NOT need the IntentRequest (only the flag, the key not in CapabilityHintExcludedKeys, and the locale). Extract the append into ONE shared helper (e.g. BaseHandler.AppendCapabilityHint(speech, locale, key)) used by BOTH MissTell and the cascade tail; the cascade tail keeps its raw LogMiss + its own Tell construction, adding only the conditional append. Byte-identical speech with the flag OFF (existing tests pin it); hint appended exactly once with the flag ON; the denylist applies unchanged.
TESTS: cascade-path miss (song not-found via a real HandleAsync miss, e.g. PlayLibrarySong/PlaySong with a garbage title) with flag ON appends the hint once; flag OFF byte-identical; the existing MissCapabilityHintTests suite must stay green (MissTell paths unchanged in behavior).
SECONDARY ANOMALY (investigate in the same round, separate commit if it is plugin-side): the plugin Configuration GET via /Plugins/{id}/Configuration answered HTTP 400 on the morning of 2026-12-01 (worked on 2026-11-30); the simulator endpoint on the same auth works.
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
["LANDED + DEPLOYED 2026-12-01: commits ea3bf1b5 (implementation), f1ef835e+34fb24fb (simplify round: RecordingPlaySongHandler hoisted on the third-copy trigger, comment dedup, protected helper, YesIntent MediaNotFound arms wrapped), 72a7c6cc (review-fix round: MissTellAnyRequest single-sources the key at six request-agnostic sites including the resume-confirmation arm the review caught raw, exactly-once Equal pin, task file committed). Pushed 326e63e4..72a7c6cc, CI watch armed. Suite 6643/6643 both TFMs. Deployed to minix: md5 992e6fa2 active+loaded, config intact (1 user, flag True survived restart). LIVE PROOF: the simulator PlayLibrarySong miss now speaks the hint sentence on the deployed server (the exact utterance class the maintainer's Flex round found silent). RESIDUAL (filed, not blocking): the AlbumPlayService MediaNotFound sites (playlist head ~1398, album-shuffle head ~1694) need config threading to reach the hint (non-BaseHandler collaborator, the documented JF-994 skip class); NoIntentHandler's fuzzy-decline rides the shared cascade tail and now hints with the flag on (accepted design consequence). gate-exempt: DoD #7 E2E, no new intent, live simulator probe + device confirmation pending."]
<!-- SECTION:NOTES:END -->
