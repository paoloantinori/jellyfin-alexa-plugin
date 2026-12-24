---
id: JF-1012
title: >-
  Cast transport commands: voice stop/pause must reach the cast receiver
  (PauseIntent arrives on the bound Echo but stops nothing); includes the
  resume-vs-cast decision
status: Done
assignee: []
created_date: '2026-12-08 16:19'
updated_date: '2026-12-08 17:54'
labels:
  - cast
  - feature
dependencies: []
references:
  - claudedocs/spike_chromecast-cast-arm_2026-12-08.md
  - claudedocs/design_cast-tierA_2026-12-05.md
priority: high
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Live-verified gap, 2026-12-08 17:16 (the JF-1011 device round): with a chromecast-bound Echo, the maintainer's voice stop/pause ARRIVES at the skill (log: 'IntentRequest intent=AMAZON.PauseIntent ... device=<the bound Flex>') but the handlers stop only the Echo's own AudioPlayer, which received no directive (the cast replaced the response), so the receiver keeps playing and the user has no voice way to stop it (the round's words: 'non sono mai riuscito a fermarla quando volevo'). The same shape applies to Sonos-bound devices (tier A shipped launch-only; fable's verdict explicitly deferred stop/pause to 'quando arriveranno': 'Stop e pausa non richiedono una sessione tenuta viva. Si fanno per richiesta: nuova connessione, GET_STATUS sul receiver per il transportId, GET_STATUS sul media per il mediaSessionId, poi STOP o PAUSE').

Fix shape (per the verdict, arm-agnostic seam):
1. A cast command path per target (ICastTarget gains e.g. TryStopAsync/TryPauseAsync or one TryTransportCommandAsync) implementing the per-request shape: connect, GET_STATUS receiver for transportId, virtual CONNECT, GET_STATUS media for mediaSessionId, STOP/PAUSE, close. The Chromecast arm has all the pieces already (InsertQueueItemsAsync is the same skeleton); the Sonos arm stops with its existing AVTransport Play/Stop SOAP calls.
2. Hook where the requests arrive: PauseIntentHandler/StopIntentHandler (and Resume?) check the device's cast binding FIRST (live config read, like the dispatcher); when a binding exists and the command succeeds, answer with the already-localized stop/pause line and DO NOT send AudioPlayerStop to the Echo (it has no queue; today it is a no-op directive). On command failure fall through to today's behavior byte-identically. The JF-868/JF-870 stop-line vocabulary applies (spoken stop confirmation).
3. DECISION ITEM for the maintainer, recorded from the same device round: the resume/cast interaction (JF-1008's flat album resume always wins over the cast binding on a re-asked album because offset!=0 is a documented cast miss; observed live 17:10: the re-ask resumed on the Flex at 232977ms and no cast fired). Options: keep the miss (document it in the cast UI text), or cast-with-resume (the DMR queueLoad has no first-item offset, so this means loading the queue then a SEEK to the stored position: feasible but new wire surface), or clear-the-position-on-cast-binding (data loss). Default recommendation: keep the miss for this task, note it in the config page text, revisit with real usage.
4. The one-shot forms work already by routing ('chiedi a mia collezione ferma' reaches StopIntent): no model change needed for the hook.

Household state note: CastEnabled was left OFF after the JF-1011 round until this lands (a cast that cannot be stopped by voice is not a safe daily default); the bindings (Flex + simulator-device, chromecast kind, Kitchen Nest 192.168.21.149) stay in the config for when this ships.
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
State after the device round: DONE. Live evidence in the transcript and the final summary.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
DEVICE-VERIFIED by the maintainer on the household Flex+Nest, 2026-12-08 18:52 ("1 e 2 hanno funzionato"): fresh artist cast launched (314ms, 5 tracks, tail +20 before the JF-1013-class insert refusal), then the bare voice stop arrived as PauseIntent (Amazon's documented bare-stop routing) and the log reads 'Chromecast cast: PAUSE executed on 192.168.21.149, media session 1' + the dispatcher line: the receiver stopped, the user's original pain ('non sono mai riuscito a fermarla') closed. The earlier 18:47 attempt correctly DECLINED ('the receiver's media app is gone') and fell through: the app-gone fast-fail working live. Pause/resume spoken legs device-untested (the stop rode the silent PauseIntent shape); they share the executed seam and the locale keys are validator-covered. Gates: /simplify 4-angle (JF-983 resume-tap bug caught and fixed by the altitude round, Empty+directive stop shape, fast-fail no-session, 750ms budget, Sonos switch merge, harness sharing; deferred-with-note: ResolveMediaSessionAsync extraction, BaseHandler hook helper, PauseKeepsSession cast leg, write-CTS budget link, Sonos transport tests); code-review high (A1 Echo-owns-playback gate, A2 Sonos GetTransportInfo probe, A3 stop via the ONE builder, dead catches; same defers); dotnet test 6976/6976 both TFMs. CastEnabled left ON at the maintainer's implicit request (the stop now exists; the daily-default objection is resolved by this task).
<!-- SECTION:FINAL_SUMMARY:END -->
