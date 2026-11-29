---
id: JF-987
title: >-
  Native PlayRadioIntent steals 'suona + title' one-shots and wake-word-prefixed
  commands (it-IT screenless): error sound, zero requests to the skill
status: To Do
assignee: []
created_date: '2026-11-29 10:13'
updated_date: '2026-11-29 11:54'
labels:
  - nlu
  - routing
  - device-round
dependencies: []
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed from the 2026-11-29 device round RVH evidence (Flex screenless, it-IT, RVH rows 08:25 and 10:11): the one-shot 'chiedi a mia collezione di suonare rosanna' and the wake-word-prefixed in-window 'Alexa, suona rosanna' are BOTH claimed by the NATIVE PlayRadioIntent builtin (Echo.SDK, skillName empty, zero requests to our endpoint; the ASR transcription is verbatim-correct both times), and the radio player finding nothing for the title answers with the error sound: the user hears 'broken skill'. Also observed: 'suona rosa' same steal. The wake-word prefix starts a NEW global turn instead of continuing the open session, so the steal applies even mid-window when the user prefixes the wake word. UNKNOWNS to establish: (1) whether this is a RECENT Amazon-side change ('non va piu' per the maintainer: the household convention open-then-command historically worked) or was always the shape for wake-word-prefixed commands (the household's habit may have drifted to prefixing); (2) whether it reproduces on the Echo Show and on en-US; (3) whether anything model-side can claim the phrase back (sample weighting, the JF-965 wrapper family) or it is pure builtin precedence like the default-music-service class (not fixable plugin-side). Verification path: nlu-lab/lab skill probes cannot see builtins (profile-nlu is model-only): this needs RVH-verified device rounds with/without wake word. UX mitigation to document meanwhile: the no-wake-word form inside an open session window routes correctly (proven live 10:15:10), and the si-resume path avoids the steal entirely.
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
2026-11-29 12:53 window (two full rounds, RVH + minix logs cross-checked): the steal ALSO covers BARE in-session music asks. 'suona rosanna' spoken at +5.5s inside an OPEN skill session (the NoIntent response held it open with reprompt, same sessionId, expiry +11s: corr b5dc510e/284d8555) was still claimed by native PlayRadioIntent as turn /0, twice. Today's tally: 7/7 'suona X' phrases stolen (morning one-shots wake-worded, in-window bare, in-window wake-worded), zero requests to the skill; the bare transport word 'ricomincia' at +6s in the pause window DID route to the session as StartOverIntent (corr 5c31392c). Working model: on it-IT screenless devices the native radio builtin claims music-ask phrases regardless of session state; the open-session window's routing value is real for TRANSPORT words and yes/no but not for music asks. The RVH turn counter does NOT attribute session traffic (the /0 'no' demonstrably reached our endpoint session-scoped): plugin logs are ground truth for session attribution, RVH for transcription/claim.
<!-- SECTION:NOTES:END -->
