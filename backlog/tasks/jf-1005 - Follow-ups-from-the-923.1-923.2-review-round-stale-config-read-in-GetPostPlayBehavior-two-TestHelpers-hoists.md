---
id: JF-1005
title: >-
  Follow-ups from the 923.1/923.2 review round: stale-config read in
  GetPostPlayBehavior + two TestHelpers hoists
status: Done
assignee: []
created_date: '2026-12-04 18:46'
updated_date: '2026-12-07 19:03'
labels: []
dependencies: []
priority: low
ordinal: 2600
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Three tracked items from the JF-923.1/JF-923.2 worker round (branch jf-923.1-2-album-resume-recent-devices, 2026-12-04). Not fork work; cleanup class.

1. PRODUCTION (same class as the DefaultAlbumResumeEnabled fix reviewed and landed in 37a0ec12): ProgressReporter.GetPostPlayBehavior reads `_config.DefaultPostPlayBehavior` from a stale-config reference; needs the same one-line live read via Plugin.Instance that the round applied for DefaultAlbumResumeEnabled (per the IsMusicEnabled precedent). Add the same precedence test shape used in AlbumResumeFlagTests.

2. TEST HOIST: AlbumResumeFlagTests byte-duplicates fixture helpers from AlbumDeepResumeTests; hoist both into TestHelpers in one future change (both suites together, or the duplication will just move).

3. TEST HOIST: a fifth inline ConfigurationController construction in tests suggests a TestHelpers.CreateConfigurationController helper; fold the six-plus call sites in the same change.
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
2026-12-04, items added from the orchestrator /simplify battery on the merged 923.1/923.2/923.3 delta (applied in-diff: the dead `before` eviction guard in RecentAlexaDevices.Record and the double config read in GetAlbumResumeEnabled; skipped-in-diff below become items 4-6): (4) CONSOLIDATE the intent-name rule, now in THREE copies with slightly different fallbacks: RequestContext.IntentName (returns 'none' for a null intent name), MetricsResponseInterceptor.GetIntentName (private static), and the inline ternary at AlexaSkillController's RecentAlexaDevices.Record site. Pick ONE canonical shape (registry display wants the request type for null-name, the metrics counter wants its own convention) and route all three sites through it, with a test pinning the null-name edge. Note: the reuse agent's claimed null-LastRequest edge in the controller inline is FALSE (`?? requestType` guards it); the cost is pure duplication. (5) The per-user-nullable-over-global-default resolver shape now has FIVE hand-rolled instances (GetPostPlayBehavior, GetSearchResponseMode, GetAnnounceAudioPlays, ResolveStandingRate, GetAlbumResumeEnabled); a generic ResolvePerUserOverride helper in Alexa/Util would collapse them; drift has already bitten once (the stale DefaultPostPlayBehavior read, item 1 above). (6) config.html: second inline id-truncation idiom (deviceId.slice 0,28 + ellipsis + last 6) beside the diagnostics SkillId.substring one; a tiny truncateId(value, keep) helper serves both. Also from the simplification angle: the GetRecentDevices anonymous projection can be replaced by JsonResult(Snapshot()) IF Jellyfin's MVC JSON options keep camelCase for record positional properties (the existing test asserting d.deviceId is the guard), and the AlbumResumeFlagTests try/finally shell could own a helper; both optional.

2026-12-04, items from the code-review high round on the JF-923.4 delta (all nit severity; three applied via branch jf-923.4c-review-followups, two tracked here): (7) TRACKED: SpokenNumbers MaxWindow=5 cannot match folded French number words of six tokens (fr 291-999 shapes like 'deux cent quatre vingt dix neuf'), producing a harmless junk variant and losing recall on artists named with such numbers; fix = window derived from the longest folded key plus Italian split-hundred forms in BuildReverse. (8) TRACKED optional: ResolveQuery eagerly fold+tokenizes every pool name; after the QueryVariants gating fix the probe only runs on genuine number-word queries, but a lazy per-name tokenization (only when the cheap exact compare fails) would cut the rare-path allocation spike further.

2026-12-04, residuals from the JF-923.3b twins round: (9) five more untwinned same-class fr-FR rows remain by design ('Dis-moi ce qui joue' MediaInfo interrogative + 'mets en lecture aléatoire', 'Dis-moi le/la {media_info_type}', 'Parle-moi de l'artiste', 'Raconte-moi l'artiste'); each needs its own Gate 1 + lab round before authoring a twin (review F2 residual). (10) validate_interaction_models.py's wrapper-twin warning only inspects Play*/Add* intents, so Shuffle*/Loop* twins are enforced only by fixture pins in any locale (pre-existing JF-614 design gap; surfaced by the twins altitude review).

2026-12-05, cast-round skips (from the 4-angle simplify battery and code-review on JF-923.5, deliberately not applied): (11) SonosCastTarget.FormatHms vs AplHelper.FormatTime share H:MM:SS arithmetic with different call shapes (DIDL needs hours always); a shared core is optional. (12) keyed-semaphore ConcurrentDictionary+GetOrAdd is now at N=3 inline copies (VideoAudioController lyrics slots, VideoAudioCache refcounted, SonosCastTarget host locks): extract a KeyedLock helper when a fourth appears. (13) the cast and device-binding PATCH blocks and config-page editors follow the per-collection convention; a generic binding parser/renderer was extracted where the page was concerned (renderBindingTable/fillFirstEmptyBindingRow) and the controller blocks stay per convention.

2026-12-06: items 1-8, 10-validator-half and 11 LANDED (branch jf-1005-cleanups, 4 commits, merged 0beac50e; suite 6895/6895 both TFMs, validator PASS). Bonus consolidations beyond the listed items: a FOURTH intent-name same-convention copy (the controller's JF-393 diag line) folded into the new core; THREE more same-shape per-user resolvers (GetAnnounceNowPlaying, GetVideoAppForAudio, GetCrossMediaArtistSuggestion) folded into PerUserOverride.Resolve (eight total); a pre-existing test-order dependency in RecentAlexaDevicesTests fixed (EnsurePluginInstance). ITEM 10's CENSUS (the report-don't-fix outcome, 13 genuine gaps the extended validator surfaced, all hand-verified against committed models): fr-CA x5 (ALL five family intents imperative-only; fr-CA never received the JF-923.3b twins), fr-FR RepeatSingleOn, de-DE LoopAllOff + LoopSongOn, en-AU/en-CA/en-GB/en-IN/en-US LoopSongOn (no 'to ...' twin). FOLLOW-UP CANDIDATES for the maintainer's queue: (a) a wrapper-twin round for fr-CA/fr-FR/de-DE/en family intents (needs Gate 1 + lab rounds per JF-965, natural sibling of item 9's five fr-FR rows; batch them together when SMAPI throttling cools); (b) Arabic loop-family marker grounding for the validator (currently skipped rather than guessed). REMAINING in this task: item 9 (five fr-FR interrogative/parle-moi rows, deferred to the lab window with the 2026-12-07 09:17 probe) and parked items 12/13.

2026-12-06 GATES COMPLETE for the landed portion: /simplify 4-angle battery (commits da68a2ba: sixth construction folded, generic delegation, seam drop, SwapPluginConfiguration hoist, exact-first ordering, h==1 guard, validator hoist; PLUS the honestly-reverted uniform live-read finding: applied, broke 9 AlbumAnnounceVehicleTests via the ctor-injection contract, one fixture-sync fix left 8 red and order-dependent on the static shared instance, REVERTED with the split documented as deliberate in PerUserOverride's doc) and code-review high (4 nits all applied: captured-instance restore, hour-boundary rounding symmetry, doc numbers corrected, prose hyphens reworded). Suite 6895/6895 both TFMs at every step; build -warnaserror clean. Item 10's Arabic marker grounding added to the follow-up candidates. REMAINING: item 9 (five fr-FR rows, deferred to the 2026-12-07 lab window with the 09:17 probe) and parked items 12/13.

2026-12-07 ITEM 9 LANDED and DEPLOYED: branch jf-1005i9-fr-twins (37212892), merged, DLL deployed, production fr-FR model rebuilt SUCCEEDED. Six twin rows shipped, zero drops; two are live FIXES of pre-existing misroutes the lab round caught ('de me dire le titre' was generalizing to LoopSongOn, 'de me dire la durée' read Fallback; both now route MediaInfoIntent). A/A zero-change on both states; all sentinels stable; validator at the 326 baseline with no new warnings; suite 6895/6895 both TFMs; worker gates (/simplify 4-angle + code-review high, 2 nits applied). FOLLOW-UP CANDIDATE (a) EXTENDED per the altitude finding: the cross-locale MediaInfo INTERROGATIVE twin class (MediaInfoIntent now has twins in exactly ONE locale, fr-FR; the other 16 are untwinned and the validator's family check cannot see them: the JF-614 design gap generalizes beyond Shuffle/Loop). WITH ITEM 9 CLOSED, the remaining items are 12/13 (parked by design: keyed-semaphore at N=3, PATCH-block convention).
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
COMPLETE 2026-12-07. All actionable items landed across three waves: (1) jf-1005-cleanups (items 1-8, 10-validator-half, 11, merged 0beac50e): the live config read, PerUserOverride.Resolve collapsing EIGHT same-shape resolvers, the intent-name rule folded to ONE core with two documented conventions, the TestHelpers hoists (SetupDeepResumeAlbum family, CreateConfigurationController with the sixth site added on the simplify round, SwapPluginConfiguration), truncateId, MaxWindow derived from the longest folded key plus Italian split-hundreds, lazy per-name tokenization, DurationText.Hms shared core, the validator's wrapper-twin warning extended to the Shuffle/Loop/RepeatSingle families (13 genuine pre-existing gaps censused, not fixed); (2) the simplify/review wrap-ups (da68a2ba + 882b617b) including the honestly-reverted uniform live-read finding with the split documented as deliberate in PerUserOverride's doc; (3) item 9 (37212892, deployed, production fr-FR rebuilt): the five residual fr-FR interrogative/parle-moi twins, six rows, zero drops, two live FIXES of pre-existing misroutes. Gates: worker /simplify+code-review rounds per wave PLUS the orchestrator-transcript batteries (4-angle simplify x2, code-review high x2, all findings applied or tracked); suites green at every step (final 6895/6895 both TFMs); validator at the 326 baseline. PARKED by design: items 12 (KeyedLock at N=3, extract at the fourth) and 13 (PATCH-block convention). FOLLOW-UP CANDIDATES recorded: the cross-locale wrapper-twin round for fr-CA x5 / fr-FR RepeatSingleOn / de-DE Loop pair / en-family LoopSongOn, now EXTENDED with the cross-locale MediaInfo interrogative twin class (twinned in exactly one locale today), and the Arabic loop-family marker grounding. gate-exempt: none (full gates ran on every landed wave).
<!-- SECTION:FINAL_SUMMARY:END -->
