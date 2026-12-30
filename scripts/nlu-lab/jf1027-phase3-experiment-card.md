# JF-1027 phase-3 experiment card (written before the first lab deploy, Gate 5)

Worker: the JF-1027 phase-3 dispatch (branch jf1027-phase3-announce, worktree
agent-af906c3abfadc391d). Date opened: 2026-12-29 evening. The lab slot was
verified free (pgrep -c -f lab_driver = 0) before this card; no live-skill
deploy happens from this worker (the real skill stays read-only; the wave is
the orchestrator's).

## The change under test

Per locale, phase 3 adds: the AnnounceAudioPlaysIntent sample family (the
music-starts carrier + the decision slot, three rows in the wrapper locales,
two carrier-first rows in ja/hi/ar), the announce decision phrases as
SYNONYMS of the SHARED OnOffMode on/off pair (SYNONYMS ONLY; the phase-2
DuplicateIdWithinSameSlot lesson is baked in from the start this time, no
second value pair was ever attempted), the slot + dialog declarations, and
the per-user write rides VoiceSetterTable's third row (User.AnnounceAudioPlays
ONLY; the global defaults stay untouched, pinned by a unit test). No bare
announce rows anywhere: the Gate-1 lookup (2026-12-29, outputs quoted in the
worker transcript) read ABSENT for every announce-class phrase in all 10
languages (ja covered by the raw template grep, the match tokenizer SKIP
class), so the collision rule rides the carrier only.

## The question, as rival hypotheses

- H1 (inert-addition): the new rows and the extended OnOffMode synonyms are
  arbitration-neutral. Prediction: on every spot locale, the two new pins
  flip red->green on the candidate (they are red-until-deploy by
  construction: the control model carries no AnnounceAudioPlaysIntent), and
  every other row is unchanged vs the control A/A pair.
- H2 (steal): the new carrier or the extended OnOffMode vocabulary steals an
  existing ask. Prediction differs from H1 on the sentinel rows (the sibling
  PostPlay/PodcastAdvance rows, the MediaInfo rows that share the
  announce-adjacent semantics, the radio/song rows that share the
  music-word surface).
- H3 (trainer-pickup failure): the pins stay red on the candidate with the
  intent absent from the considered list (the JF-1020 signature) or stolen
  by a rival family.
- H4 (twin arbitration loss): the WRAPPER-TWIN pin (the Di/to/zu/que/de/para
  row) routes to a rival intent's literal carrier rather than
  AnnounceAudioPlaysIntent (the JF-965 measured class). Per the twin rule the
  twin row is then DROPPED, not forced.

## The arms (per spot locale it-IT, en-US, de-DE, fr-FR)

- R1 control-first: deploy the HEAD model JSON (extracted from git HEAD of
  this worktree's start commit afcc4f7d) with --model, run the battery
  (workingset-jf1027p3-<locale>.yaml; the harness merges the committed
  fixture corpus, which now carries the new pins, so the pins are expected
  RED on the control).
- R2 control A/A: --skip-deploy probe of the same deployed control build.
  compare R1 R2 --expect-zero-changes (Gate 4 noise floor).
- R3 candidate: --template (this branch's regenerated model). compare R3 vs
  R1: the ONLY expected changes are the two new pins red->green (and A/A
  unstable rows are excluded per Gate 4).
- R4 control-last: redeploy the HEAD model, battery again. compare R4 vs R1
  must be zero changes on non-pin rows; any difference voids the R3 verdict.

## The decisions each outcome leads to

- H1 observed: ship the batch; the pins land RED-UNTIL-DEPLOY on the live
  skill (green only after the orchestrator's wave), same as phase 2.
- H2 observed on locale L row R: the offending synonym or row is REPHRASED
  or DROPPED on L, the arm re-runs, the residual documented here.
- H3 observed on locale L: one rework shape per the JF-1020 recovery record;
  a second failed shape STOPS the iteration (the manual's two-failed-fixes
  rule), the locale's family is documented as residual for the orchestrator.
- H4 observed on locale L: the twin ROW is dropped from that locale's
  template, the battery re-runs, the drop documented (a misrouting one-shot
  is worse than dead air).
- Bet rows (JF-1030 Gate 1b): the pins themselves are NEW rows with literal
  samples on the candidate (UNCONTESTED class against the candidate model),
  so their verdict is literal-match evidence; any OTHER flipped row is read
  through the compare's bet annotation before it counts for or against.

## The coordinator addendum (folded in before the first lab round)

The shared OnOffMode block already carries a measured collision load (the
phase-2 PostPlay synonyms made it-IT 'attiva'/'disattiva'/'attivare'/
'disattivare'/'continua' both type vocabulary AND literal carriers on the
loop/shuffle/radio intents; the lab already showed the class biting once:
'attiva il loop' went LoopSongOn -> no-selection on the phase-2 candidate,
runs 135741 vs 122446). Additions applied:

1. The loop/shuffle/radio rows are SENTINELS in every spot-locale workingset
   (it-IT: Attiva loop, Disattiva ripetizione, Attiva/Disattiva il casuale,
   attiva/disattiva la radio; en-US: the Turn on/off + Enable/Disable radio
   rows and loop this song; de-DE: zufallswiedergabe aktivieren,
   Wiederholung an/aus; fr-FR: Active/Désactive la boucle, active la lecture
   aléatoire), with literal template rows verified per expectation and their
   green/red reported by arm in the Results section.
2. The vocabulary-collision audit (scripts/nlu-audit/run_audit.py) was run
   BEFORE (afcc4f7d, via a temp worktree) and AFTER (this tree), full sets
   imported from the module (the printed output caps at 10 rows):
   BEFORE 7980 findings / 64 slot-type errors; AFTER 8077 / 64 (slot errors
   unchanged: the pre-existing JF-1026 castTarget class). NEW identities: 97,
   ALL carried by AnnounceAudioPlaysIntent itself (the music-starts
   carriers' words vs MediaType 43 / BrowseCategory 24 / LibraryQueryType 22
   / SongTitle 6 / PodcastAdvanceMode 2 values); REMOVED: 0. A further 298
   pre-existing rows' type_consumers lists gained AnnounceAudioPlaysIntent
   (OnOffMode's third consumer; the it-IT attiva-class load named above is
   in this set: 10+12+8+10+12 samples). These are list-growth changes on
   pre-existing collision identities, not new collisions. The audit's own
   baseline was NOT written (per the addendum: it changes only at the
   orchestrator's merge review). The nlu_static token_collision_baseline
   WAS extended per the phase-2 precedent: +35 entries, 0 removed, all the
   accepted CARRIER_VS_VALUE class (listed in the worker report).
3. No announce synonym minted a new collision on any OTHER intent's carrier
   (verified mechanically: of the 97 new identities, 0 have a carrier_intent
   other than AnnounceAudioPlaysIntent), so no synonym rewording was needed.

## Results (filled per arm as the runs land)

### R1 it-IT deploy incident (recorded before the probing arms)

The first R1 attempt (20261229-203531) was killed during validation while the
workingset was being extended with the coordinator-addendum sentinels; it left
an orphaned status=running run file with zero rows and no deploy (harmless,
noted here). The second attempt (20261229-204008) deployed the HEAD it-IT
control model and TIMED OUT at the 600s build wait (run status failed,
"model build for it-IT did not succeed before the timeout"). Root cause
(identified, not guessed): the JF-1030 worker's last lab run
(20261229-195650-jf1030-restore-stock-template, in the JF-1030 worktree's
runs dir) already deployed EXACTLY this content (model_sha256 a3d241406657,
build eTag PMM4o4oevRqck7/HR6u60A==, status ok), so my redeploy minted no
new eTag and the stale-eTag guard correctly waited to the deadline (the
documented identical-redeploy class, JF-942's hint text). Resolution: R1
runs as --skip-deploy against that verified build; the identity witness is
the JF-1030 OK run tying this eTag to this exact sha (Gate 2: a SUCCEEDED
build alone proves nothing; a recorded probe of the same sha does). The
en-US/de-DE/fr-FR control deploys mint new eTags (their last lab deploys are
the 2026-12-28 phase-1 shas) and run the normal deploy path.

### Arm table (run ids)

- it-IT R1 control: 20261229-205405-p3-r1-ctrl-it-skipdeploy (skip-deploy
  against the JF-1030-witnessed build, eTag PMM4o4oevRqck7/HR6u60A==, sha
  a3d241406657). READINGS: 354 rows, 342 ok, 12 no_selection (ALL twelve are
  the documented standing fragile-basin rows: sugar free jazz, pleia matrix,
  adolescence, murderbot, imagine, pesci di latta, nora jones, the u2 family
  x3, soul coughing, sailor moon). The two announce pins read
  AMAZON.FallbackIntent (the red-until-deploy class, expected on the
  control). ALL sentinels green with their literal intents: PostPlay x2
  (postplay filled: 'continuare con musica simile', 'ferma ti alla fine'),
  PodcastAdvance x2 (advance filled), MediaInfo, PlayRadio, and the
  coordinator-addendum loop/shuffle/radio family: Attiva loop ->
  LoopSongOnIntent, Disattiva ripetizione -> LoopAllOffIntent, Attiva/Disattiva
  il casuale -> ShuffleAllOn/OffIntent, attiva/disattiva la radio ->
  TurnRadioOn/OffIntent. The baseline table is the known-good landscape.
- it-IT R2 A/A: 20261229-212311-p3-r2-aa-it (skip-deploy, same build, same
  eTag). VERDICT: CLEAN, `compare --expect-zero-changes` exit 0, "0 changed
  of 354 rows" (the Gate-4 noise floor is clean; every R1 row is
  comparison-stable).
- it-IT R3 candidate (full 3+2 synonym shape, sha 57bdc84b4071, build eTag
  hwk1etnu5MMoKgVYZVNQ6A==): run 20261229-215213-p3-r3-cand-it. VERDICT:
  ALL FOUR announce pin rows GREEN (the Di-wrapper twin and the off carrier,
  fixture + workingset copies). But 18 rows changed vs R1: 11 of them BET
  rows (the JF-1030 class; neither block nor authorize), 1 error (the crea
  playlist SMAPI transient class), 1 amber observation row (metti pulp
  fiction, a documented basin oscillator), and ONE UNCONTESTED regression:
  "continua" (the bare ShowMoreIntent literal row) went ok -> no_selection.

### The "continua" regression: discrimination and the trim decision

  - Re-probe on the same candidate build (run 20261229-221855): still
    no_selection (not a one-off).
  - Content discrimination: flip the lab to the control (run
    20261229-221948, eTag PMM4...): "continua" GREEN again (ShowMoreIntent);
    fresh independent rebuild of the same candidate content (run
    20261229-222117, SUCCEEDED build after the control flip): "continua"
    no_selection AGAIN. Content-determined, exactly the phase-2 basin
    signature (stable across same-content rebuilds, green on control).
  - Mechanism reading: type-density crowding. "continua" is itself an
    OnOffMode on-synonym (since phase 2); my 3+2 phrase additions to the
    same type pushed the trainer's binding of the bare single word off its
    literal ShowMoreIntent row. No row of mine matches "continua" directly
    (no steal; the considered list held only ShowMoreIntent; a dead-air
    no_selection).
  - TRIM ARM per the H2 rule (run 20261229-222328, minimal synonym pair
    "annunciare il brano" / "non annunciare il brano" only, new build eTag
    uJvCxMV8...): "continua" GREEN again, and the sibling PostPlay pin
    green. Pin re-probe on the same trim build (run 20261229-222541): BOTH
    announce pins route AnnounceAudioPlaysIntent with the announce slot
    FILLED ("annunciare il brano" / "non annunciare il brano").
  - DECISION: the it-IT shipping shape is the minimal pair; the imperative
    and the titolo variants are DROPPED (the JF-965 drop rule: a synonym
    that costs an existing row is dropped, not forced; recorded in the
    template's TRIM DECISION comment). The VoiceSetterTable it-IT belt and
    the handler test theory are trimmed to match. The en/de/fr shapes ride
    their own candidate arms; the same kill class is what their
    coordinator-addendum sentinels watch for.
- it-IT R3g: full-corpus battery on the trimmed candidate (skip-deploy
  against the trim build, run 20261229-222629-p3-r3g-trim-full, sha
  71103ba86cab, eTag uJvCxMV8...). VERDICT: 15 changed of 354 vs R1. The 4
  UNCONTESTED flips are EXACTLY the announce pins, all green (the Di twin
  and the off carrier, fixture + workingset, intent + filled slot). The 10
  NO_SAMPLE_MATCH flips are the standing fragile basin (sugar free jazz,
  murderbot x2 one-way each, pink floyd album, bohemian rhapsody x2, imagine
  green, nora jones, soul coughing, surfer rosa, sailor moon green): the
  JF-1030 class, neither block nor authorize, the same set the phase-2
  candidate flipped under the maintainer's sign-off. 1 amber (metti pulp
  fiction, the documented basin oscillator). "continua" is NOT in the
  changed list (green, preserved).
- it-IT R4 control-last: 20261229-225059-p3-r4-ctrl-last-it (control
  redeployed, eTag PMM4...). R4-vs-R1: 2 changed rows, BOTH status=error
  (SmapiError "Call to service failed", the SMAPI transient class, zero
  routing flips). Both re-probed GREEN on the same deployed build (runs
  p3-r4b-reprobe-transients and p3-r4c-reprobe-unmark): maneskin ->
  PlayArtistSongsIntent, Rimuovi dai preferiti -> UnmarkFavoriteIntent. The
  bracket closes SOUND: the control is stable at the routing level; the two
  diffs are transients, not drift.

### it-IT FINAL VERDICT: H1 with the trimmed shape (two bet rows DECLARED per Gate 1b)

The it-IT shipping shape is the MINIMAL announce synonym pair
("annunciare il brano" / "non annunciare il brano"); the imperative and
titolo variants were dropped by the trim arm. The wrapper twin and the off
carrier route AnnounceAudioPlaysIntent with the announce slot filled, stable
across the full-corpus battery; every other flip is bet-class or transient;
the bare "continua" row is preserved (the full shape stably killed it, the
content-determination is proven by two independent builds plus the control
flip).

DECLARED BET ROWS (fable's second addendum; run 20261229-222629 vs the
212311 A/A baseline, green on control -> red on candidate, NO literal
sample match for their expected intents per the compare's own annotation;
per Gate 1b they neither block nor authorize, and they JOIN THE
ORCHESTRATOR'S POST-WAVE --live RE-READ LIST):
- "Quali album abbiamo dei pink floyd": expected QueryArtistLibraryIntent,
  candidate selects PlayAlbumIntent; the compare's bet reason: JellyfinArtist
  committed value 'Pink Floyd' occurs in the utterance but no literal sample
  of QueryArtistLibraryIntent matches (NO_SAMPLE_MATCH class).
- "cerca un album chiamato surfer rosa": expected PlayAlbumIntent,
  candidate selects AMAZON.FallbackIntent; bet reason: AlbumName has NO
  committed value in the utterance (out-of-vocabulary, NO_SAMPLE_MATCH).
Both are catalog-vocabulary rows whose class is the standing JF-1030
fragile-basin population, not new-model evidence.

## Spot-locale brackets (en-US, de-DE, fr-FR)

Launched after the it-IT verdict; same R1/R2/R3/R4 discipline. The
coordinator-addendum sentinels (enable/disable/turn-off radio rows, the
Wiederholung rows, the Active la boucle family) watch the same kill class
the it-IT trim arm found.

### en-US bracket (2026-12-29/30)

- R1 control deploy attempt 20261229-231407 FAILED at the 600s build wait
  (the build completed AFTER the wait timed out; the subsequent skip-deploy
  probe 20261229-232416 carries sha 90fbd139a5e8 == the extracted HEAD
  en-US model and eTag Z0ZtFcMbSKYZEV25Dv2h7A==, so R1 is that verified
  probe; the failed first attempt is the recorded orphan).
- R2 A/A 20261229-233654-p3-r2b-aa-en: CLEAN, 0 changed of 199 rows
  (Gate 4 noise floor clean; R1's rows are comparison-stable).
- R3 candidate 20261229-234825-p3-r3-cand-en: 7 changed of 199 vs R1. The 4
  UNCONTESTED flips are EXACTLY the announce pins, ALL GREEN (the to-form
  twin "to announce the song when music starts" and the off carrier "when
  music starts don't announce the song", fixture + workingset copies). The
  3 other changed rows are status=error (SMAPI transient class: stranger
  things, to-continue-with-similar-music, what's playing right now), zero
  routing flips.
- R4 control-last 20261230-000212-p3-r4-ctrl-last-en: R4-vs-R1 CLEAN, "0
  changed of 199 rows" (expect-zero-changes exit 0).
- DECISION: the en-US shape ships as-is (3 synonyms per family; the
  it-IT kill class did NOT reproduce on en; the sentinels Enable/Disable
  radio, Turn on/off radio mode, loop this song stayed green on every arm).

### en-US FINAL VERDICT: H1, no residual

The wrapper twin and the off carrier route AnnounceAudioPlaysIntent with
the announce slot filled, stable across the full battery; the control is
zero-change at the routing level across all four arms; no trim needed.

FABLE'S SECOND ADDENDUM, ITEM 1 (satisfied): the three status=error rows
of R3 were UNREAD, not green. Re-read run 20261230-003458-p3-r3r-en-cand-
reread redeployed the candidate from the branch template (sha afd78aee398f
== the R3 candidate sha; fresh build eTag Yx7S1XoewgyGdk8FDBLkFw==) and
ran the full battery: ALL THREE READ GREEN with the same selections as the
control baseline ("play the latest episode of stranger things" ->
PlayNextEpisodeIntent; "to continue with similar music when the song ends"
-> PostPlayBehaviorIntent; "what's playing right now" -> MediaInfoIntent),
and the whole 189-row corpus is ok on this second full-candidate reading,
both announce pins included. The en-US verdict stands CLEAN with every row
now read.

### de-DE bracket: completed with the corrected baseline (2026-12-30 00:33-00:46)

R1 control deploy 20261230-001537 hit the 600s build-wait timeout (the
build landed after the deadline, same class as the en-US/it-IT first
attempts). The VERIFIED CONTROL BASELINE is the skip-deploy probe
20261230-002556-p3-r2-aa-de (ok, 115 rows, sha 5199bc7c114e == the
extracted HEAD de-DE model; R1's timed-out deploy is what put that content
on the lab). The chain then ran to completion despite the failed R1:

- R3 candidate 20261230-003230-p3-r3-cand-de (sha 2017b9f5a676, eTag
  kG/KjLiYqZ4QPtg0R/mhYg==): R2-vs-R3 compare = "4 changed of 115 rows",
  and the 4 UNCONTESTED flips are EXACTLY the announce pins, ALL GREEN
  (both fixture and workingset copies of "den Song ankündigen wenn Musik
  läuft" and "wenn Musik läuft den Song nicht ankündigen"). ZERO
  collateral changes of any kind. The cleanest locale of the three.
- R4 control-last 20261230-004023-p3-r4-ctrl-last-de (sha 5199bc7c114e ==
  baseline, fresh eTag): R2-vs-R4 compare CLEAN, "0 changed of 115 rows"
  (expect-zero-changes exit 0).

DE-DE FINAL VERDICT: H1, no residual, no trim (3 synonyms per family,
including the zu-form synonyms; the coordinator-addendum sentinels
Wiederholung an/aus and zufallswiedergabe aktivieren stayed green on every
arm).

### fr-FR bracket: COMPLETED (2026-12-30 00:50-01:35), H1 clean

R1 20261230-005009 hit the same 600s build-wait timeout (the recurring
tonight class); the VERIFIED CONTROL BASELINE is the R2 skip-deploy probe
20261230-010226-p3-r2-aa-fr (ok, 162 rows, sha c9688077dd63 == the
extracted HEAD fr-FR model). R3 candidate 20261230-011152-p3-r3-cand-fr
(sha 2e2353496b70, eTag SdE9LTkFqFk+ChBFsz+w8A==): R2-vs-R3 = "5 changed
of 162 rows"; the 4 UNCONTESTED flips are EXACTLY the announce pins, ALL
GREEN (both fixture and workingset copies of the elided de-wrapper tail
"d'annoncer le titre quand la musique démarre" and the off carrier
"quand la musique démarre ne pas annoncer le titre"); the 5th changed row
is AMBER (joue une musique similaire, a no-expectation observation row).
R4 control-last 20261230-012257-p3-r4-ctrl-last-fr (sha c9688077dd63,
fresh eTag UtyjPWytX85KGSvtBK8Uaw==): R2-vs-R4 CLEAN, "0 changed of 162
rows" (expect-zero-changes exit 0). The Active/Désactive la boucle and
lecture aléatoire sentinels stayed green on every arm.

FR-FR FINAL VERDICT: H1, no residual, no trim. ALL FOUR spot-locale
brackets are now complete: it-IT (H1 with the minimal-pair trim), en-US
(H1 clean plus the second-addendum re-read), de-DE (H1 cleanest), fr-FR
(H1 clean). The pins are red-until-deploy on the live skill by design;
the 13 non-spot locales' live arbitration rides the orchestrator's
post-deploy wave per the family precedent.


## Code-review high findings (the fork's report, dispositions)

- IMPORTANT (APPLIED): the it-IT and nl-NL NotUnderstood prompts taught
  imperative forms the vocabulary cannot resolve (it "annuncia il brano",
  dropped by the trim; nl "kondig het nummer aan", never listed). Both
  strings reworded to the resolvable forms (it "di annunciare il brano
  quando parte la musica"; nl "het nummer aankondigen als muziek speelt").
  Locale JSON only, no model change; validators re-run PASS.
- PRE_EXISTING (TRACKED): the VoiceSetterTable OnOffWords dictionary is
  StringComparer.Ordinal (all three rows share it; a capitalized raw fill
  misses the belt). Predates this change; a comparer switch alters the
  pinned sibling behavior and belongs to the shared-vocabulary decision,
  not this row.
- NIT (ACCEPTED + RECORDED): de/nl/hi/ja carry short generic off-family
  synonyms on the SHARED OnOffMode block, so a don't-announce phrase
  spoken behind a post-play carrier flips PostPlayBehavior instead. This
  cross-setter capture is ACCEPTED: the confirmation string names the flag
  that changed in every locale, which is the family's containment, and the
  it-IT trim evidence shows widening vocabulary has its own cost.
- NIT (APPLIED): "same shared shared OnOffMode block" doubled word in the
  four en mirror templates fixed; comment-only, models regenerated
  byte-identical.
