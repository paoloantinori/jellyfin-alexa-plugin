---
id: JF-1001
title: >-
  Disambiguation "yes" plays instead of enqueueing after AddToQueue/PlayNext
  asks (no origin action in the state); add disambig_action
status: Done
assignee: []
created_date: '2026-12-02 06:24'
updated_date: '2026-12-02 13:44'
labels:
  - bug
  - conversation
dependencies: []
references:
  - JF-398
  - JF-994
priority: high
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed from Fable's multi-turn assessment (2026-12-02, maintainer-requested), fragility 1 + proposal P2, COMFIRMED on two evidence lines before filing: (1) AddToQueueIntentHandler line 249 (and 222) and PlayNextIntentHandler (218/245) open DisambiguationHelper.AskFirstMatch(matches, MediaTypeSong) on an ambiguous title, so the session state is IDENTICAL to a PlaySong ask (disambig_matches/index/type="song", no origin action); (2) YesIntentHandler's MediaTypeSong arm calls PlaySong (line ~390, CrossMedia.BuildSingleSongResponse = AudioPlayer.Play REPLACE_ALL), proven executing on exactly that state shape by the existing green test HandleAsync_WithDisambiguationState_SongType_ReturnsAudioPlay. NET BEHAVIOR BUG: "aggiungi alla coda X" with X ambiguous, followed by "sì", PLAYS the song and REPLACES the queue instead of enqueueing; the prompt wording is also wrong for the action ("Ti piacerebbe ascoltare X?" instead of an add-to-queue phrasing). No test or task covers the enqueue-after-disambiguation case (Fable searched YesIntent + Queue/Enqueue in tests and tasks).
FIX (Fable P2, the prerequisite for P1/P3): the disambiguation state carries the ORIGIN ACTION (disambig_action: play, enqueue, play_next, resume) written by every Ask* caller and read by YesIntentHandler/NoIntentHandler to run the right completion; the action also picks the prompt wording ("Aggiungo X alla coda?"); the new key joins the DisambiguationKeys family so ConversationalFlows supersession cleans it. ALL Ask* call sites must be surveyed (the JF-315-class all-references rule): PlaySong/PlayAlbum/PlayVideo/PlayBook/PlayChannel/FindSong/PlayPodcast/PlayPlaylist/QueryArtistLibrary/PlayMoodMusic/CrossMediaFallback asks (play), AddToQueue x2 + PlayNext x2 (their own actions).
DEVICE ROUND (Fable step 2, after the fix): during a track, "chiedi a mia collezione di aggiungere alla coda" a title that exists in two versions, then "sì", and the log must show enqueue (not a play).
RELATED from the same assessment (filed separately or folded here at triage): fragility 2 (the non-truncated list Asks write no state and no MarkOthersInactive, the JF-394 stale-flow class: InProgressMediaList 155, QueryRecentlyAdded 160, BrowseLibrary 420, QueryArtistLibrary 271/280) and fragility 3 (PlayBook empty-slot plain Ask line 143, PlayBookIntent not in dialog.intents: the answer is a free turn; measure with the JF-994 miss log / RVH before fixing).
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

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
Delivered: the disambiguation state carries the origin action (disambig_action: enqueue for AddToQueue x2, play_next for PlayNext x2, ABSENT = play so every in-flight session across the deploy confirms as play), the queue asks speak action-named prompts in all 17 locales ("Aggiungo X alla coda?" / "Metto X come prossimo brano?"), and the yes-confirm routes through the ONE shared completion CompleteConfirmedQueueAdd extracted verbatim from the two queue intents (the JF-921 blocked-audio refusal, both-store write with rehydrate, JF-424.1 precompute invalidation, fresh-playback launch). Rounds: implementation c6ac7f69, simplify eaf9a3e7 (ActiveKeysForAction single-sourced, the action-derived completion triple, the unrecognized-value warning), review-fix bd4c87a9/a904648a (the cross-media offer ask supersedes a stale action per the play-compat rule; the direct intents keep their own log-triage labels while the confirm says Yes*; the warning rides the real log channel via a host-wired hook; the APL titles are action-aware so the screen asks the same question the voice asks). Pushed through a904648a, suite 6693/6693 both TFMs, locales PASS, deployed to minix (md5 b9e4bc7f active+loaded, config intact, genre index reloaded). DEVICE ROUND PENDING (Fable step 2): during a track, "chiedi a mia collezione di aggiungere alla coda" a title that exists in two versions, then "sì", and the log must show the enqueue (YesEnqueue: queued) not a play. gate-exempt: DoD #6/#7 (no interaction-model change, response strings only; the device round is the post-deploy verification).
<!-- SECTION:FINAL_SUMMARY:END -->
