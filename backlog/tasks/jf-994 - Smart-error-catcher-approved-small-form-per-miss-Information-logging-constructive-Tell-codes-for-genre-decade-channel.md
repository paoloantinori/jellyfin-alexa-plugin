---
id: JF-994
title: >-
  Smart error catcher, approved small form: per-miss Information logging +
  constructive Tell codes for genre/decade/channel
status: Done
assignee: []
created_date: '2026-11-30 05:46'
updated_date: '2026-11-30 12:22'
labels:
  - enhancement
  - search
  - observability
dependencies: []
references:
  - JF-987
  - JF-398
  - JF-387
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed 2026-11-30 from the maintainer's smart-error-catcher question + Fable's consult, which REFUTED the original router+registry design with code evidence: the pipeline has no miss error-path (SkillRefusalException covers only refusals; ~60 not-found keys arrive as ordinary Tells, indistinguishable from success); a registry would duplicate the in-handler cascades and their gates (ConversationalFlows is already the flow registry); the free-form follow-up turn is unreachable ('no, il brano' matches no sample, and JF-987 measured naked music asks stolen 7/7); the 6s budget is per-RetryAsync-call with no request clock. THE APPROVED ALTERNATIVE (Fable's six points):
1. MEASURE FIRST: one Information log line per miss (the ResponseStrings key, the intent, the filled slots) via ONE shared helper called from the handlers' miss tails. Today nobody knows which misses actually happen; which paths deserve more must be data-driven. Cover at least the top-frequency keys (NoMediaPlaying ~24 sites, NotFoundGenre, NotFoundDecade, NotFoundChannel, NotFoundSongByName, NotFoundAlbumByName, NotFoundSongByArtist) with a grep-driven sweep of the rest as mechanical follow-on.
2. CONSTRUCTIVE TELL CODES per domain, data already in hand, ZERO new queries: NotFoundGenre and NotFoundDecade name 2-3 genres/decades that EXIST (reuse whatever vocabulary/index is already loaded on that path; if nothing is in hand, keep the plain Tell - constraint 5 wins); NotFoundChannel names 2-3 channels when the channel list is already loaded. These stay TELL (session-ending): no open session, no menu, no new flow family. Locale-aware phrasing via the existing {0}-format-arg pattern; a genuinely new key lands in ALL 17 locales.
3. Where a QUESTION is warranted later, reuse the existing disambiguation flow (DisambiguationHelper yes/no, disambig_* keys): yes/no ONLY, never free-form.
4. HARD BANS: never an Ask from an intent arriving during playback (GoToChapter, the NoMediaPlaying family: the open session holds the stream paused); never on refusals (warming/unplayable stay Tell with no library work per SkipColdLibraryWork); never on taps; never on Stop/Cancel/Pause.
5. No new queries after a miss (no shared request clock exists).
6. The discoverability motivation is NOT solved by error recovery; a one-line hint in the miss Tell or contextual help is the cheaper candidate - MAINTAINER DECISION, do not build without his call.
OUT OF SCOPE (refuted design, recorded): the RequestPipeline router, the candidate-generators registry, failed-request session attributes, the cycling menu on cold paths.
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
MAINTAINER DECISIONS 2026-11-30 (after Fable point 6 was surfaced): (1) The contextual hint ('puoi anche chiedermi...') is APPROVED but ONLY behind a feature flag, DEFAULT OFF, because it is useful yet annoying. V1 shape: the hint rides the miss Tells that have no concrete suggestions (the genre/decade/channel constructive Tells already carry real names; a generic one-line hint covers the other miss families), PluginConfiguration flag following the PauseKeepsSession opt-in pattern. Success paths stay silent. Phase 2 of this task, after the phase-1 worker round merges. (2) The free-text emulation request STANDS as a separate program: see JF-995.

PHASE 1 LANDED 2026-11-30: three rounds (implementation 041a11f8, simplify 8844092d, review-fixes 327e6865), each merged --no-ff into main and pushed as 43a3f80a with CI watch armed. Gate evidence in the orchestrator transcript: /simplify 4-reviewer round with 6 fixes applied (MissTell single-sources the key at 44 sites; GenreVocabulary.SuggestNames moved to the cache layer; shared CreateSlotsIntent overload; test hygiene) and deliberate skips recorded; /code-review high 5 findings resolved (APL-tap InvalidCastException fixed with 2 tap regression tests; DecadeSuggestions rewritten from exact template vocabularies in de/hi/nl/pt with the other 13 verified verbatim; SuggestNames dedup enforced; F5 skip documented; F3 filed as JF-997); build 0/0; suite 6613/6613 both TFMs on the final merged state. DoD #7 (E2E) gate-exempt: no new intent, behavior covered by real HandleAsync unit tests, live E2E belongs to the deploy flow. Known limitation recorded: the genre suggestion arm is dead for non-kana households (JF-997, maintainer decision pending, recommendation C: third background-warmed index). Phase 2 (the feature-flagged hint, default OFF) dispatched on branch jf-994-phase2-hint.

PHASE 2 LANDED 2026-11-30: the feature-flagged capability hint (MissCapabilityHints, DEFAULT OFF, global-only V1) appended by BaseHandler.MissTell on content-miss keys with the CapabilityHintExcludedKeys denylist (NoMediaPlaying/NoMediaToRestart/LyricsNoSynced, every member pinned by a test), 17 locale sentences, config.html checkbox mirroring the PauseKeepsSession pattern, live toggle without redeploy (the PATCH endpoint mutates the config instance in place). Rounds: implementation ceaf332b, simplify 13f43d6a (4-reviewer round: single-allocation concat, SetupEmptyLibrary hoisted to HandlerTestFixture on the third-copy trigger, flag pairs collapsed to theories, derivable asserts dropped, doc reword), review-fix 396607e8 (code-review high: config.html description made honest about playback misses, MediaNotFound documented as a deliberate denylist exclusion with the deleted-item rationale, user-stub side effect documented, MissLoggingTests repointed, capture machinery dropped). Pushed 43a3f80a..396607e8, CI watch armed. Suite 6640/6640 both TFMs. DoD #7 E2E gate-exempt (no new intent; deploy-flow items: served-page curl check of the embedded config.html, device audit of the hint's annoyance level). PHASE 2 CLOSES THE TASK: both maintainer decisions implemented (constructive Tells + flagged hint); remaining OPEN pointers: JF-997 (genre-arm reachability, maintainer decision), JF-996 (validator drift guard), JF-995 (free-text program).
<!-- SECTION:NOTES:END -->
