---
id: JF-1027
title: >-
  The voice-setter family plan (Fable's consult): foundation first, then
  PostPlay and AnnounceAudioPlays, the read-settings APL intent, the cast picker
status: In Progress
assignee: []
created_date: '2026-12-27 06:03'
updated_date: '2026-12-29 09:42'
labels:
  - nlu
  - feature
  - decision
dependencies: []
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The Fable consult's verdict (2026-12-27, verified against main: PluginConfiguration.cs, Entities/User.cs, PodcastAdvanceIntentHandler.cs, templates/it-IT.yaml; the usage frequencies are Fable's estimate, no utilization data exists), filed as the phased plan for the voice-setter family at the maintainer's discretion. CRITERIA (in weight order): (a) the flip's radius: only PER-USER fields are candidates (a voice setter writing GLOBAL config lets anyone at any Echo change behavior for everyone, invisibly); (b) the desire is born at the Echo in the moment, or once at the UI; (c) a wrong flip is heard immediately and undone with the inverse phrase; (d) a natural phrase exists that does not collide with existing intents. PROMOTED: (1) PostPlayBehavior (Stop/AutoPlay: the best; per-user exists as User.PostPlayBehavior, moment-desire 'quando finisce continua con musica simile' / 'fermati alla fine', error heard and invertible; MANDATORY carriers check before writing rows: the radio-phrase collision risk); (2) AnnounceAudioPlays (second; per-user exists, the annoyance is felt at the Echo, harmless error; the voice covers the AUDIO flag ONLY: DefaultAnnounceNowPlaying stays UI because two flags with opposite defaults behind one 'annunci' phrase is a trap). REJECTED with reasons: SearchResponseMode (no user mental model of Fast/Thorough), PauseKeepsSession (global-only, an experiment flag touching the stop-routing REFERENCE: an accidental invisible flip reopens a device-bug class; the live true is the config value, the code default is false per JF-989), PauseAnnouncePosition (global-only, low frequency), ALL the *Enabled capability gates (admin gates, global; plus 'disattiva il timer' already means canceling the running timer: a real semantic collision), the per-genre defaults (a set-once map: UI; the per-listen voice form is already covered by JF-1023's landing). Cast-at-request (JF-1026, in flight): blessed as the most natural moment-choice. THE FORM (the design mandate for every setter): a DEDICATED intent per setting with the setting's name LITERAL in the carrier (NOT the unified two-slot 'impostazioni' intent: all-slot rows are anti-pattern 3's arbitration losers, and PostPlay is not linguistically an on/off), sharing TWO pieces: (1) the on/off slot type generalized from PodcastAdvanceMode (the infinitive-value trick satisfying the JF-965 twin rule by construction), and (2) a handler-side TABLE (key, per-user setter, confirmation strings) so the third setter costs one row, not a class. HARD RULE in the table: per-user fields ONLY, never the global. Responses are session-closing Tells. CONSOLIDATION THRESHOLD: if the voice setters exceed four, the consolidation gets re-discussed. VISUAL SUPPORT: flip confirmations NO (they fire while music plays, exactly when the native player covers our APL; the spoken phrase already carries the information; a touchable toggle opens a UserEvent path untested for something changed twice a year). YES at two non-playback points: (a) a READ-ONLY intent 'quali sono le mie impostazioni' with an APL status list plus the phrase to change each item (solves the setters' discoverability; four items read aloud are heavy, on screen they are not); (b) the cast target PICKER (a real N-room choice deserving the touchable list) AFTER JF-1026 lands. UNVERIFIED device probe recorded: whether at playback PAUSED the native surface still covers our APL (probe on device before counting on any paused-state visual). PRIORITY ORDER (Fable's): (1) FOUNDATION: the shared slot type + the handler table + closing PodcastAdvance's 16-locale gap (every new it-IT-only setter widens the drift debt: the family goes cross-locale in ONE batch); (2) PostPlay voice; (3) AnnounceAudioPlays voice; (4) the read intent + the APL list; (5) the cast picker APL after JF-1026. UI-ONLY (recorded, no voice): everything rejected above, plus AlbumResume, CrossMediaArtistSuggestion, the fuzzy thresholds and the numeric limits.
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
PHASE 1 DISPATCHED (2026-12-28, the maintainer's 'riprendete' via jf-fable: the go is for THIS phase only, stopping at its merge for the maintainer's review before PostPlay): the foundation worker (worktree, branch jf1027-phase1-foundation) carries the three pieces (the shared on/off slot type generalized from PodcastAdvanceMode without breaking the live surface, the handler table with the per-user-only hard rule and the PodcastAdvance refactor onto it pinned by its unchanged tests, and the 16-locale gap closure with per-locale natural phrasings + the five-gate arbitration + the FULL dotnet battery). The state file claudedocs/handoff_2026-12-28_phase1.md written before the dispatch (the 9% context guard).

PHASE 1 WORKER REPORT (branch jf1027-phase1-foundation, commit 568591ca; worker gates in its transcript): Piece 1 the shared OnOffMode type in ALL 17 templates with PodcastAdvanceMode delegating via YAML anchors (no within-locale drift possible; the it-IT model diff is the 29-line type block only, pure addition). Piece 2 the VoiceSetterTable (the registry + ONE Execute flow, the per-user-ONLY hard rule in the class doc, session-closing Tells) with PodcastAdvance refactored onto it and its 5 tests passing byte-identical (the zero-behavior pin; +5 new table facts; the suite 7069->7074 both TFMs, three fresh runs). Piece 3 the 16-locale closure: 33 new sample rows, each locale in its own natural phrasing (the per-locale table in the worker's report; the es subjunctive VALUE shape, the ja/hi/ar bare one-shot tails), the LOAD-BEARING fr finding (SMAPI rejects an apostrophe attached to a slot placeholder: the elision rides the slot fill as synonyms, recorded in the fr templates + the card for every future wrapper family), the Gate-1 lookup clean in all 16, and the lab A/B with an HONEST TIMELINE NOTE (the early controls were candidate A/As because the template edits landed first: the protocol was restored with old-model A/A pairs + a discriminating old-content rebuild; H1 confirmed on it/en/de/fr/es; the run ids in the card). The baseline +128 accepted-design entries and the VALUE_IN_TWO_TYPES delegation exemption landed in the lint. TWO TRACKED RESIDUALS: the VoiceSetterTable raw belt covers it-IT words only (a future per-locale belt belongs to the shared vocabulary decision) and OnOffMode rides trained-but-unused in 16 locales until the first future setter consumes it. The merge-round review is running; the phase boundary holds: merge then STOP for the maintainer's review (no deploy, no phase 2).

PHASE 1 DEPLOYED AND SPOT-VERIFIED (2026-12-29, the maintainer's 'Vai'): the wave deployed the DLL with the phase-1 models (config survived, PauseKeepsSession held), the '*' rebuild rebuilt 17 locales with ZERO failures (the first attempt's NEVER_BUILT risk raced nothing this time), and the spot verification is GREEN: the en filter 10 passed, the de-DE Weiterschalten filter 2 passed, the fr-FR avance filter 14 passed (the phase-1 pins live). PHASE 2 DISPATCHED: the PostPlay voice setter (worktree, branch jf1027-phase2-postplay) as the VoiceSetterTable's second row, cross-locale (the family mandate), with the carriers mandate (the radio-phrase collision checked per locale BEFORE the rows land) and the five-gate arbitration. The later phases (the read intent, the picker) and the next wave await the maintainer's go.
<!-- SECTION:NOTES:END -->
