---
id: JF-986
title: >-
  StartOver after pausing a song restarted a STALE AUDIOBOOK instead of the
  just-paused item (live round 2026-11-29: hasNowPlaying=False + last-played
  read outranked by an old session's item)
status: To Do
assignee: []
created_date: '2026-11-29 09:15'
labels:
  - bug
  - playback
  - device-round
dependencies: []
priority: high
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed live during the 2026-11-29 PauseKeepsSession A/B round (corr f93d365f pause, 5c31392c startover, device AMAVOOVM... the Flex): pausing a song (Not Too Late, 5013be2e) at 10:15:03 (position card written, AudioPlayer.Stop directive), then saying bare 'ricomincia' inside the open session window at ~+6s routed correctly to the skill as AMAZON.StartOverIntent (sessionNew=false, same sessionId: the window's routing value is real), but the handler logged 'StartOver: entered, hasNowPlaying=False' and resolved the last-played item to 'Una guerriera speciale' (9b54448d, an AUDIOBOOK from an earlier session, 23m37s), answering 'Riprendo Una guerriera speciale dall'inizio' with a REPLACE_ALL AudioPlayer.Play of the WRONG item. The just-paused song was the most recent play for this device (played 10:14:45, RecordLastPlayed runs at the play-build chokepoint), so the StartOver fallback read either the wrong ledger key or a stale ordering. INVESTIGATE: (1) why session FullNowPlayingItem was False at StartOver (the pause response carries no session now-playing write: is the session attr expected to survive the pause turn?); (2) which source the 'last-played item' read used and why the audiobook outranked the song played 25 seconds earlier (check the ledger write at 10:14:45's play build actually recorded 5013be2e for this device; check per-device keying and any audiobook-verdict-aware key leaking into the generic read); (3) the correct behavior: StartOver after a pause should restart the paused item (AudioPlayer.Token survived the pause: the Stop directive leaves the token readable). Tests: pause-then-in-window-StartOver through the seam asserting the paused item restarts.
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
