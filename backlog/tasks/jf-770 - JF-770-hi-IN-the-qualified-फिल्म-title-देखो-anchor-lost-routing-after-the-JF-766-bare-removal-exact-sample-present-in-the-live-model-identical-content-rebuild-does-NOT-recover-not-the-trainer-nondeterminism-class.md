---
id: JF-770
title: >-
  JF-770 - hi-IN: the qualified फिल्म {title} देखो anchor lost routing after the
  JF-766 bare removal (exact sample present in the live model; identical-content
  rebuild does NOT recover: not the trainer-nondeterminism class)
status: In Progress
assignee: []
created_date: '2026-10-05'
updated_date: '2026-12-24 18:03'
labels:
  - interaction-model
  - nlu
  - hi-IN
  - regression
  - 'gate:trainer-anomaly'
dependencies:
  - JF-766
references:
  - >-
    backlog/tasks/jf-766 -
    hi-IN-PlayVideo-bare-title-देखो-carries-the-same-SearchQuery-absorption-class-as-JF-761-committed-episode-sample-shares-the-tail-verb.md
  - backlog/tasks/jf-459*.md
priority: high
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
## Definition of Done
<!-- SECTION:DESCRIPTION:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
FOLDED FROM RAW TAIL (2026-10-09, the truncation sweep; content verbatim, previously outside the managed sections):

Filed 2026-10-05 by the orchestrator from JF-766's post-deploy probe matrix (its
DoD #3 regression guard FAILURE, the file-not-weaken discipline).

EVIDENCE (all live profile-nlu, hi-IN, 4x repeats per step, selectedIntent-first,
skill discovered fresh):

1. PRE-REMOVAL (the JF-766 worker's probe on the old model):
   `फिल्म इंसेप्शन देखो` → PlayVideoIntent, title='इंसेप्शन', 4/4. CLEAN.
2. POST-REMOVAL model 1 (after the JF-766 DLL deploy + hi-IN rebuild):
   `फिल्म इंसेप्शन देखो` → AMAZON.FallbackIntent, 5/5 readings (1 in the matrix
   + 4 in the stability re-probe). REGRESSED.
3. The exact sample `फिल्म {title} देखो` IS in the live model's PlayVideoIntent
   (verified via get-interaction-model after the rebuild; the only देखो sample
   remaining, 11 total samples). The model content is CORRECT.
4. IDENTICAL-CONTENT REBUILD (the nlu_trainer_nondeterminism discrimination
   step): rebuilt hi-IN again, SUCCEEDED; re-probed 4x: Fallback 4/4. The
   classic trainer flip RECOVERS on identical-content rebuild; this does not.

The JF-766 steal fix itself is verified working (the lead/library/sibling probes
all route PlayEpisodeIntent clean), so this is NOT a revert case: it is a RECALL
LOSS on the qualified video-watch form, and per the matrix's own guard language
a new finding to file, not a fixture to weaken. Both video-watch forms are now
unreachable in hi-IN (bare इंसेप्शन देखो reads NO_SELECTION, the qualified form
reads Fallback), a larger JF-459-class recall cost than the filing anticipated.

HYPOTHESIS (for whoever picks it up): removing the bare sample removed the
trainer's only other देखो-tailed PlayVideo example, and the remaining single
qualified sample is not enough signal for the intent to win Fallback
competition. Candidate remediations to weigh: (a) strengthen the qualified
family (add 2-3 more qualified देखो variants: मूवी {title} देखो, फिल्म देखो
{title} word-order twin, a titled literal example), (b) re-add the bare sample
with a NARROWER slot type than SearchQuery if the model layer allows, (c) accept
the recall cost and document the workaround (the शुरू करो sibling still routes
video). Option (a) is the JF-459-discipline shape. Probe-first: verify the
family-strength hypothesis by probing the OTHER qualified PlayVideo forms
(फिल्म {title} चलाओ etc.) before choosing.

VERIFICATION BAR: the chosen shape deploys, the फिल्म anchor routes PlayVideo
4/4, the JF-766 steal fix stays closed (the episode forms keep routing
PlayEpisode), and the bare-movie guard still passes (no PlayEpisode steal).

## Implementation (2026-10-05, worktree agent)

HYPOTHESIS PROBE VERDICT (live profile-nlu 2026-10-05, skill
`amzn1.ask.skill.33dfacd5-3676-4cdc-8b02-81efb227df83` discovered fresh via
list-skills-for-vendor; the live hi-IN model re-fetched and verified
sample-for-sample equal to the committed post-JF-766 model BEFORE probing; 10
hi-IN utterances plus 3 ja cross-locale controls, 4 repeats each,
selectedIntent-first parsing):

The family-strength hypothesis is CONFIRMED IN ITS GENERAL FORM and REFINED:
single-member tails are NOT universally weak and the देखो subfamily is not
uniquely sick. The failure localizes to the फिल्म-carried SHORT form (the one
exception outside that class: the bare `इंसेप्शन देखो` shape itself reads
NO_SELECTION, the JF-766-accepted recall cost recorded in the filing; every
OTHER non-फिल्म short form probed routes clean). Map:

ROUTES PlayVideoIntent clean 4/4 (title='इंसेप्शन'):
- `वीडियो इंसेप्शन चलाओ` and `वीडियो इंसेप्शन शुरू करो` (multi-member tails)
- `वीडियो इंसेप्शन लगाओ` (SINGLE-member लगाओ tail: the strong carrier routes it)
- `चलो इंसेप्शन देखते हैं` and `क्या तुम इंसेप्शन चला सकते हो` (SINGLE-member
  tails: the long preambles route them)
- `इंसेप्शन शुरू करो` (the kept bare शुरू करो sibling)
- `मैं फिल्म इंसेप्शन देखना चाहता हूँ` (the long मैं preamble rescues the फिल्म
  carrier; nuance: it matched the BARE `मैं {title} देखना चाहता हूँ` sample with
  title='फिल्म इंसेप्शन' whole-absorbed, so the intent is right but the slot
  value is suboptimal)

FAILS (all three फिल्म-led short forms, 4/4 each):
- `फिल्म इंसेप्शन देखो` → AMAZON.FallbackIntent (the JF-770 anchor, re-confirmed)
- `फिल्म इंसेप्शन खोजो` → AMAZON.FallbackIntent (the OTHER single-member
  qualified tail; NEW finding, filed JF-771)
- `फिल्म इंसेप्शन चलाओ` → PlaySongIntent steal, song='फिल्म इंसेप्शन' (the bare
  slot-initial `{song} चलाओ` absorbs it; NEW finding, filed JF-771)

ja CROSS-LOCALE CONTROL (the 映画 family, live post-JF-761 model):
`映画インセプションを見たい` (the EXACT structural analog: single qualified member
of the watch-verb tail under the movie-carrier noun) routes PlayVideoIntent
clean 4/4, as do を再生して and を見せて. The failure class is hi-IN-specific,
not an inherent single-sample weakness.

INTERPRETATION: pre-removal, the bare `{title} देखो` carried the [X][देखो]
pattern and routed the फिल्म-carried anchor (the JF-766 worker's 4/4 datum);
its removal left `फिल्म {title} देखो` as the देखो tail's only member, and the
weak loanword carrier फिल्म on a 3-token form cannot win Fallback competition
alone, while वीडियो and the long preambles can even single-member. The खोजो
and चलाओ failures have NO pre-removal datum (JF-766 never probed them), so
the फिल्म-carrier weakness may predate the removal for those tails; only
देखो has the pre-removal routing proof of regression.

CHOSEN SHAPE (the filing's option (a), evidence-refined): three more QUALIFIED
देखो variants added to PlayVideoIntent in templates/hi-IN.yaml (inline JF-770
comment carries the probe map):
- `वीडियो {title} देखो` (the carrier PROVEN to route short forms)
- `मूवी {title} देखो` (the filing's fresh-carrier suggestion)
- `फिल्म देखो {title}` (word-order twin, the filing's suggestion)
never bare (JF-459/JF-766 discipline). SKIPPED from the filing's list: the
"titled literal example" (a literal title inside a slot position is not
expressible in an interaction-model sample, and a slotless static sample on
the slot-REQUIRED PlayVideoIntent is anti-pattern #1; the JF-403
optional-slot boundary does not apply). The देखो family goes 1 → 4 members
(3 tail-final + 1 verb-medial twin).

PREDICTION (falsifiable, checked by the post-deploy matrix): the
[NOUN][X][देखो] pattern weight restored, `फिल्म इंसेप्शन देखो` routes
PlayVideoIntent 4/4.

Changed: templates/hi-IN.yaml (+3 samples + rationale comment),
model_hi-IN.json regenerated (361 → 364 samples, exactly 3 lines),
docs/VOICE_COMMANDS_BY_LOCALE.md via the generator (--check clean; 361 → 364
phrases; VOICE_COMMANDS.md unchanged, its summary covers it-IT/en-US).
docs/playback-lifecycle-hi-IN.md untouched (its two PlayVideo edges are
चलाओ-tailed, no देखो edge exists), parse_mermaid.py re-run as the no-op
check (no graphs.json/docs-site change). tests/integration/fixtures
deliberately NOT touched (a concurrent worker owns that surface; the
post-deploy matrix below replaces the pin for this task).

### LIVE-PROBE INSTRUCTION FOR THE ORCHESTRATOR (after the hi-IN rebuild rides the next wave DLL deploy)

Run each utterance via `ask smapi profile-nlu --locale hi-IN`, skill id
discovered fresh, 4 repeats, selectedIntent-first.

1. `फिल्म इंसेप्शन देखो` → EXPECT PlayVideoIntent, title='इंसेप्शन', 4/4. THE
   task bar (pre-fix: Fallback 4/4).
2. New variants: `वीडियो इंसेप्शन देखो`, `मूवी इंसेप्शन देखो`,
   `फिल्म देखो इंसेप्शन` → EXPECT PlayVideoIntent 4/4 each.
3. JF-766 steal fix must STAY CLOSED: `game of thrones सीज़न 1 एपिसोड 3 देखो`
   and `breaking bad सीज़न 1 एपिसोड 3 देखो` → EXPECT PlayEpisodeIntent 4/4
   each. If PlayVideoIntent absorbs the address again, the strengthened देखो
   family re-opened the steal: FILE it, do not tune blindly.
4. Bare-movie guard (JF-766 matrix leg 4): `इंसेप्शन देखो` → EXPECT
   PlayVideoIntent or NO_SELECTION/Fallback. FORBIDDEN: PlayEpisodeIntent.
5. Sibling stability: `इंसेप्शन शुरू करो`, `वीडियो इंसेप्शन चलाओ` → EXPECT
   PlayVideoIntent 4/4.
6. Escape hatch (nlu_trainer_nondeterminism): if leg 1 still reads Fallback,
   run the 6-10 probe battery and ONE identical-content rebuild before
   declaring failure (the JF-770 filing ruled the flip out for the PRE-fix
   model; a freshly deployed model's first build may still flip once).
7. JF-771 legs, informational for that task: `फिल्म इंसेप्शन खोजो` and
   `फिल्म इंसेप्शन चलाओ`: record what they read post-fix (if the फिल्म-carrier
   competition shifted generally, that is evidence FOR the same
   family-strengthening shape on those tails).
8. DURABLE PIN (close-out, after the fixtures surface is free of the
   concurrent worker): add the NLU pin for `फिल्म इंसेप्शन देखो` to
   tests/integration/fixtures/hi-IN.yaml per the JF-551/JF-761/JF-766
   convention (red until the rebuilt model deploys), pinning the RAW slot
   value ('इंसेप्शन') per the JF-769 raw-vs-canonical lesson. The deferral is
   the dispatch boundary itself (the orchestrator's instruction: a concurrent
   worker owns the fixture files in a SEPARATE worktree, invisible to a
   git-status check of this checkout, which is why the code review could not
   verify it), not a judgment that the pin is optional: the one-time matrix
   above cannot outlive this task, the pin is the durable guard, and DoD #5
   does not close without it.

- [x] #1 Hypothesis probed probe-first: the other qualified PlayVideo forms, the single-member tails, and the ja 映画 control, 4 repeats each (10 hi-IN utterances + 3 ja controls; verdict: the failure is फिल्म-carried-short-form-specific apart from the JF-766-accepted bare-देखो NO_SELECTION cost, not single-tail-generic; the ja analog routes clean)
- [x] #2 Remediation option (a) implemented: 3 QUALIFIED देखो variants, never bare (enumerated in CHOSEN SHAPE above); the "titled literal" skipped with the recorded reason; model regenerated (361 → 364, exactly 3 lines); mirrors regenerated via the generator (--check clean)
- [x] #3 Validators at baseline (validate_interaction_models PASS, 294 warnings = the main baseline, no new warning; validate_locales PASS, no new locale gaps)
- [x] #4 Full suite green once on the final state: 5207/5207 net9.0 AND net10.0, 0 failed (the true current baseline; the "~5205" figure predates JF-763's +2 endpoint pins, which merged 4 minutes before the JF-766 merge)
- [ ] #5 Post-deploy matrix (orchestrator): the 8-leg instruction above; this DoD closes when leg 1 reads PlayVideo 4/4 with the leg 3-5 guards green and the leg 8 pin landed

IMPLEMENTED 2026-10-05 by the worktree agent (template/model/mirrors only: no
.cs, no fixtures, no deploy). Hypothesis verdict and probe map: the
Implementation section above. Chosen shape: option (a), the three qualified
variants in CHOSEN SHAPE. JF-771 filed same-turn for the two adjacent
फिल्म-family failures the probe surfaced (खोजो Fallback, चलाओ PlaySong
steal). CLOSURE IS DEPENDENT on the post-deploy matrix and pin (DoD #5).

ORCHESTRATOR MATRIX RESULT (2026-10-05, post DLL deploy 2fddf2be + hi-IN rebuild, skill fresh): PARTIAL, with the फिल्म anomaly now proven TRAINER-SIDE. L1 FAIL: the anchor 'फिल्म इंसेप्शन देखो' reads Fallback 4/4 AFTER the three new samples deployed; with the exact sample 'फिल्म {title} देखो' AND the word-order twin 'फिल्म देखो {title}' AND four other फिल्म-family samples (चलाओ, खोजो, मैं फिल्म...) present in the live model. L1b PASS: the NEW 'वीडियो इंसेप्शन देखो' routes PlayVideoIntent clean on first reading; the strengthened family DOES route, via the new carriers. L3/L5 PASS (the JF-766 steal fix holds on both episode forms), L4 PASS (the bare-movie guard). ENCODING RULED OUT: the probe's फिल्म codepoints byte-equal the live model's (0x92b 0x93f 0x932 0x94d 0x92e...). The discriminator chain now reads: not encoding, not family strength (वीडियो routes with one sample), not the JF-766 removal (pre-removal the form routed with the same samples minus three), persistent across TWO rebuilds; a trainer-state anomaly specific to the फिल्म token sequence that template changes demonstrably cannot reach (the first remediation attempt failed against it; per the two-failed-fixes rule no second template patch). DISPOSITION: the task stays OPEN (In Progress) pending either a trainer-side recovery (a future rebuild after unrelated content changes may unstick it; re-probe then) or Paolo's device round; the WORKING user-facing carriers are वीडियो/मूवी (live-proven). The durable NLU pin (DoD #5) authors on the वीडियो row + the steal-fix rows (the surface from today's probes per the JF-769 rule), NOT on the फिल्म row while the anomaly stands. JF-771's cross-locale sweep note gains this anomaly as a fourth data point.

THIRD-REBUILD DATA POINT (2026-10-05, orchestrator): rebuild with the post-JF-755/JF-537.1 DLL (6e4fa345) - still Fallback 3/3. The anomaly now persists across THREE rebuilds and TWO DLL generations. Task stays parked on the device round / a future unrelated-content rebuild; the वीडियो/मूवी carriers remain the working path.

FOURTH-REBUILD DATA POINT (2026-10-10 02:05, orchestrator): the night batch deploy (0f0a3c7d build, md5 0e7e91e2) rode a full 17/17 locale model rebuild (all SUCCEEDED); the anchor 'film inceptio dekho' re-probed 4x on the fresh hi-IN model: AMAZON.FallbackIntent 4/4. The anomaly now persists across FOUR rebuilds and THREE DLL generations. Task stays parked exactly per its disposition (trainer-side, template changes cannot reach it; the working user-facing carriers remain video/moovie, live-proven); the remaining paths are Paolo's device round or a trainer-side recovery on some future rebuild.
FIFTH-REBUILD DATA POINT (2026-10-10 13:05, orchestrator): the JF-771 batch deploy rode a hi-IN rebuild (SUCCEEDED) whose model carries SIX MORE PlayVideo samples (the JF-771 family strengthening, real content change); the film anchors re-probed in its matrix: film+khojo Fallback 4/4, film+chalao PlaySong steal 4/4. The anomaly now persists across FIVE rebuilds (one with substantial unrelated PlayVideo content growth), THREE+1 DLL generations. All the NEW video/movie-carried samples route 4/4 on the same trainer - the anomaly is film-token-sequence-specific, reconfirmed.

SIXTH-REBUILD RE-BASELINE + ROUND 2 (2026-10-17, worktree agent, branch
jf770): re-baselined live on the JF-904-rolled model (skill
amzn1.ask.skill.33dfacd5-3676-4cdc-8b02-81efb227df83 discovered fresh,
lastUpdated 2026-10-17T17:13Z): 'फिल्म इंसेप्शन देखो' AMAZON.FallbackIntent
4/4 (SIX rebuilds now, incl. a real-content roll); the nukta utterance
'फ़िल्म इंसेप्शन देखो' (decomposed U+092B U+093C, byte-checked) Fallback
4/4; uninformative on the anomaly itself since NO nukta sample existed in
the model; bare 'इंसेप्शन देखो' NO_SELECTION 2/2 (the JF-766-accepted cost,
unchanged). NOT recovered-on-roll, so the orchestrator's second-attempt
dispatch applied: +4 QUALIFIED PlayVideo rows in templates/hi-IN.yaml, never
bare (JF-459/JF-766 discipline), shapes round 1 never tried: the NUKTA twin
'फ़िल्म {title} देखो' (a DIFFERENT token sequence; the anomaly is proven
film-token-sequence-specific; फ़ written in the file's decomposed
convention, cf. फ़ोटो, zero precomposed U+095E in the file), the POST-
POSITION twin '{title} फिल्म देखो' (फिल्म mid-phrase; every known-failing
shape is फिल्म-initial), and the fresh दिखाओ tail crossed with the weak
फिल्म carrier AND the proven-strong वीडियो carrier (the JF-771 crossing
pattern; diagnostic separation: carrier anomaly vs tail viability). The
dispatch's 'फिल्म {title} चलाओ' example was a DUPLICATE (live since round 1)
and skipped. Steal-safety: every new row requires its literal carrier token
and the JF-766 episode address carries no फिल्म token, so the steal cannot
recur; the shared-tail precedent (खोजो lives in SearchMedia AND PlayVideo
without cross-steal) covers दिखाओ vs the browse family (their rows require
मुझे/नए/के ट्रैक literals). model_hi-IN.json regenerated (384 → 388 samples,
exactly 4 lines); VOICE_COMMANDS_BY_LOCALE.md regenerated (384 → 388
phrases); VOICE_COMMANDS.md unchanged (its quick-ref caps at 6 samples per
intent and the 4 new rows sit beyond the cap; it covers all 17 locales incl.
hi-IN, and --check is exit 0, so the in-sync proof is mechanical); playback-
lifecycle-hi-IN.md untouched (no देखो/दिखाओ edge exists), parse_mermaid no-
op confirmed. Fixtures +5 pins (red until deploy per the JF-766 convention):
the 4 new forms + THE ANCHOR PIN 'फिल्म इंसेप्शन देखो' → PlayVideoIntent
title raw 'इंसेप्शन', which SUPERSEDES the round-1 dfe9b745 stance (unpinned
while the anomaly stands) as the second attempt's acceptance tracker; the
four new-form rows pin slot-present-any-value (whole-absorb tolerance on
shapes no live probe has proven; the anchor alone pins the raw exact value,
the round-1 matrix bar; tighten the loose ones on first green live read).
ACCEPTANCE stays the orchestrator's post-merge 4x probe after the hi-IN
rebuild (round 1's 8-leg matrix + the 5 new utterances); if the anchor still
reads Fallback, the two- failed-fixes bar is MET: no third template patch,
park on the device round, and the close-out decides anchor-pin
keep-as-standing-tracker vs remove (JF-769 ja precedent). NORM RISK for the
close-out's get-interaction-model check: if SMAPI-side Unicode folding ever
strips the nukta, 'फ़िल्म {title} देखो' would deduplicate against 'फिल्म
{title} देखो' and drop at build time; verify the nukta row SURVIVED in the
live model before reading its probe as anomaly evidence, and compare
NFC-normalized: a benign SMAPI composition fold would return फ़िल्म as
precomposed U+095E, byte-mismatching the file's decomposed U+092B U+093C
with no row dropped.

ROUND 2 EXECUTED + ACCEPTED 2026-10-17 ~22:4x: branch jf770 (45002877), merged 56c00771, DLL deployed (md5 1e515b73), hi-IN rebuild SUCCEEDED, acceptance matrix run: anchor/nukta/postpos ALL still Fallback (the film-initial anomaly survives even NEW rows; the worker's predicted split confirmed) BUT 'वीडियो इंसेप्शन दिखाओ' -> PlayVideoIntent title filled = the strong-carrier qualified video-watch form WORKS, hi-IN has a working watch entry again. Nukta row verified SURVIVED in the live model (benign composition fold, precomposed return). TERMINAL CONDITION MET: two failed fixes, no third template patch per the armed rule; the anchor pin stays red as the tracker and the task PARKS on Paolo's device round (verify whether the film-initial Fallback reproduces on a real device or is simulator-trainer-only; JF-769 ja precedent).

SEVENTH-REBUILD DATA POINT (2026-11-09, orchestrator): the JF-926 deploy (b6070c22) rode a full 17/17 model rebuild (all SUCCEEDED) whose hi-IN model carries REAL unrelated content change (ShowLyricsIntent rows + 2 samples). The anchor 'फिल्म इंसेप्शन देखो' re-probed 4x on the fresh model: AMAZON.FallbackIntent 4/4. The anomaly now persists across SEVEN rebuilds, FOUR DLL generations, and one more real-content roll. Guards re-confirmed on the same model: the JF-766 steal guard routes PlayEpisodeIntent (episode_number filled) and the working carrier 'वीडियो इंसेप्शन देखो' routes PlayVideoIntent with title='इंसेप्शन'. Terminal condition unchanged: parked on Paolo's device round (does the film-initial Fallback reproduce on a real device, or is it simulator-trainer-only?).

POST-REBUILD PROBE (2026-11-27, recorded live run 20261127-070921-jf970-postrebuild-probe - run label typo aside, THIS task's evidence; after the 2026-11-27 all-locale rebuild; template HEAD == live model):

The anchor is NO LONGER dead air: 'फिल्म तीन इडियट्स देखो' -> PlayEpisodeIntent with an UNFILLED episode_number slot (misroute, not Fallback); 'फिल्म देखो तीन इडियट्स' -> Fallback; bare 'तीन इडियट्स देखो' -> no_selection.

KEY PATTERN: फिल्म-headed utterances NEVER list PlayVideoIntent in their considered sets ('फिल्म इंसेप्शन देखो' considered [PlaySong, PlayEpisode, PlayArtistSongs]; 'फिल्म चलाओ' considered [PlayByGenre, PlayRadio, PlayArtistSongs, PlayMoodMusic]) while the वीडियो carrier family is FULLY HEALTHY ('वीडियो इंसेप्शन देखो/खोजो/चलाओ/दिखाओ' all -> PlayVideoIntent with title filled). The trainer has buried the फिल्म anchor under the PlayEpisode competition despite the exact sample being in the model (consistent with this task's identical-content-rebuild finding).

NEXT INVESTIGATION MOVE: Gate-5 card with ablation arms on the LAB skill - (a) drop/reword the PlayEpisode samples carrying फिल्म/देखो-family tokens, (b) densify the फिल्म-headed PlayVideo anchor family, (c) both; sentinels = the वीडियो family + PlayEpisode's own healthy rows. A Fable consult on the considered-set burial pattern is indicated (the 2026-11-25 pattern).

MAINTAINER DIRECTION (2026-11-27): the lab ablation arc opens FIRST (next session's first move); the hassio device round stays available as the fallback path, not fired. The ablation runs on the LAB skill per the Gate-5 card outlined above (arms: PlayEpisode-sample drop/reword, film-anchor densification, both; sentinels: the video family + PlayEpisode healthy rows; A/A per Gate 4).

ABLATION CARD v2 (2026-11-27, written BEFORE any lab run; supersedes the outlined card after the Gate-1 inventory):

GATE-1 FACTS: PlayEpisodeIntent hi-IN carries ZERO film-token samples; its dekho-tailed rows are the JF-766 steal-fix ADDRESS forms ('{series} sezon N episod M dekho', '{series} ka episod M dekho') which must survive every arm. PlayVideoIntent carries 7 film-headed samples (chalao/dekho/dekho-wordorder/main.../khojo/dikhaao/postpos) + the nukta twin. The planned 'drop PlayEpisode film/dekho samples' arm is DEAD (nothing to drop without regressing the steal fix).

REVISED DISCRIMINATING SEQUENCE (cheapest first): STEP 1 - LAB CONTROL with identical content (never run: rounds 1-2 were live-only): if the anchor ROUTES on the lab skill with the same samples, the anomaly is LIVE-skill-trainer-specific (content-unreachable in the strongest sense) and template ablations are moot (the remediation space becomes skill-recreation or wait). If it FAILS identically on the lab, the burial is content-reproducible and arms matter. STEP 2 (only if content-reproducible): ARM B densification (+4 film-headed PlayVideo rows with varied tails/preambles). STEP 3: combined variants per findings.

BATTERY (same for every arm): the anchor 'film teen idiyots dekho' + 'film inception dekho' + word-order 'film dekho teen idiyots'; sentinels: the video family ('video inception dekho/chalao/dikhaao'), the PlayEpisode address rows ('game of thrones sezon 1 episod 3 dekho', 'breaking bad ka episod 5 dekho'), the bare guard ('inception dekho'), PlaySong control ('video chalao').

DECISION MAP: lab-control PASS -> the anomaly is live-trainer-state; no template arm; document and park on skill-recreation-vs-wait with the maintainer (recreation has the JF-965-era catalog-orphaning cost). lab-control FAIL -> proceed to Arm B; if Arm B also fails, the two-failed-fixes bar extends to the lab too and the task parks on the device round with the new evidence.

GATE-4 A/A: control run twice (deploy once, --skip-deploy second) before reading any arm.

ABLATION ARC EXECUTED (2026-11-27 20:25-20:40, per the card v2; runs on the LAB skill, battery identical across arms, A/A clean):

STEP 1 LAB CONTROL (run 20261127-202250, template content == live): THE ANOMALY IS CONTENT-REPRODUCIBLE. The lab skill, freshly deployed with the identical model, fails the same way: 'film teen idiyots dekho' -> PlayEpisodeIntent with UNFILLED episode_number (the EXACT misroute shape of yesterday's live probe); 'film inception dekho' x3 + nukta + dikhaao + postpos all no_selection; word-order 'film dekho teen idiyots' -> Fallback; bare -> no_selection (accepted cost). Sentinels ALL GREEN (video family -> PlayVideo title filled; both steal-fix address rows -> PlayEpisode with all slots filled). The original 'live-skill trainer anomaly' framing is REFUTED: two independent trainer instances (live + lab) produce the same routing from the same content. This is a systematic NLU behavior of the sample mix, not trainer state.

GATE-4 A/A (run 20261127-202728, --skip-deploy): 0 changed of 43 rows; zero noise floor; sha/etag equal to control.

ARM B DENSIFICATION (run 20261127-203011, +4 film-headed PlayVideo rows: lagaao, shuru karo, chalo...dekhte hain, kya tum...dikha sakte ho; 22 -> 26 samples; sha b11741497590 DIFFERENT from control 3922e8860505, eTag different - the variant provably deployed): ZERO CHANGE. Every anchor reading identical to control; every sentinel identical. Family weight does not lift the film-initial shape.

VERDICT per the card's decision map: the two-failed-fixes bar now extends to the LAB (live rounds 1-2 + lab Arm B all fail against identical symptom). No further template arm. The task PARKS on the device round (the un-fired fallback: does the film-initial failure reproduce with real ASR on the Echo?) with materially sharpened evidence: the burial is a DETERMINISTIC, content-level property (the [film][X][dekho] shape loses to the PlayEpisode address competition regardless of PlayVideo family density, on every trainer instance tested). The working carriers (video/movie, live+lab proven) remain the user-facing path; the anchor pin stays red as the tracker.

ARTIFACTS: /tmp/jf770_armB_model.json (the variant, experimental only - the template was NEVER touched); run files 20261127-2022*/2027*/2030*; battery workingset /tmp/jf770_lab_battery_hi-IN.yaml.

SIMULATE RUNG ATTEMPTED (2026-11-27 21:00-22:00): simulate-skill on the live skill 33dfacd5 returned 409 for hi-IN while the it-IT evergreen control recovered and answered normally on the same window (recovery watcher: it-IT green at attempt 1, hi-IN anchor AND control both 409) - the exact per-locale outage signature (the known recurring non-it/en simulate outage class, memory simulate_outage_per_locale). The full-pipeline rung for hi-IN is therefore UNAVAILABLE today; retry opportunistically when a future window opens (a natural opening check for any session touching hi-IN).

ARC CLOSED with the disposition standing: deterministic, content-level loss of the film-initial video-watch shape (content-reproducible on two independent trainer instances; family densification provably ineffective); workaround video/movie (live+lab proven); the anchor pin stays red as the standing tracker; the only untried discriminators are a hi-IN-locale physical device (marketplace-constrained: the household Echos are it/en; an it-IT device speaking Hindi would make ASR the confound, defeating the test's purpose) and a future simulate-service window for hi-IN.

2026-12-24 opportunistically probed the hi-IN simulate window per the arc's standing note: the acceptance no longer 409s (the simulation creates, status IN_PROGRESS), but the execution FAILED server-side with "An unexpected error occurred" on the first rung attempt (simulation cd885bf3-7b2b-45d5-ab69-b7147290ee7c, the film-initial anchor utterance). The outage signature has CHANGED SHAPE, not resolved: acceptance works, execution dies. The full-pipeline rung remains unavailable; the parked disposition stands unchanged (workaround video/movie live+lab proven; the anchor pin stays red as the tracker; the physical-device discriminator remains marketplace-constrained).
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
FOLDED FROM RAW TAIL (2026-10-09, the truncation sweep; content verbatim, previously outside the managed sections):

Filed 2026-10-05 by the orchestrator from JF-766's post-deploy probe matrix (its
DoD #3 regression guard FAILURE, the file-not-weaken discipline).

EVIDENCE (all live profile-nlu, hi-IN, 4x repeats per step, selectedIntent-first,
skill discovered fresh):

1. PRE-REMOVAL (the JF-766 worker's probe on the old model):
   `फिल्म इंसेप्शन देखो` → PlayVideoIntent, title='इंसेप्शन', 4/4. CLEAN.
2. POST-REMOVAL model 1 (after the JF-766 DLL deploy + hi-IN rebuild):
   `फिल्म इंसेप्शन देखो` → AMAZON.FallbackIntent, 5/5 readings (1 in the matrix
   + 4 in the stability re-probe). REGRESSED.
3. The exact sample `फिल्म {title} देखो` IS in the live model's PlayVideoIntent
   (verified via get-interaction-model after the rebuild; the only देखो sample
   remaining, 11 total samples). The model content is CORRECT.
4. IDENTICAL-CONTENT REBUILD (the nlu_trainer_nondeterminism discrimination
   step): rebuilt hi-IN again, SUCCEEDED; re-probed 4x: Fallback 4/4. The
   classic trainer flip RECOVERS on identical-content rebuild; this does not.

The JF-766 steal fix itself is verified working (the lead/library/sibling probes
all route PlayEpisodeIntent clean), so this is NOT a revert case: it is a RECALL
LOSS on the qualified video-watch form, and per the matrix's own guard language
a new finding to file, not a fixture to weaken. Both video-watch forms are now
unreachable in hi-IN (bare इंसेप्शन देखो reads NO_SELECTION, the qualified form
reads Fallback), a larger JF-459-class recall cost than the filing anticipated.

HYPOTHESIS (for whoever picks it up): removing the bare sample removed the
trainer's only other देखो-tailed PlayVideo example, and the remaining single
qualified sample is not enough signal for the intent to win Fallback
competition. Candidate remediations to weigh: (a) strengthen the qualified
family (add 2-3 more qualified देखो variants: मूवी {title} देखो, फिल्म देखो
{title} word-order twin, a titled literal example), (b) re-add the bare sample
with a NARROWER slot type than SearchQuery if the model layer allows, (c) accept
the recall cost and document the workaround (the शुरू करो sibling still routes
video). Option (a) is the JF-459-discipline shape. Probe-first: verify the
family-strength hypothesis by probing the OTHER qualified PlayVideo forms
(फिल्म {title} चलाओ etc.) before choosing.

VERIFICATION BAR: the chosen shape deploys, the फिल्म anchor routes PlayVideo
4/4, the JF-766 steal fix stays closed (the episode forms keep routing
PlayEpisode), and the bare-movie guard still passes (no PlayEpisode steal).

## Implementation (2026-10-05, worktree agent)

HYPOTHESIS PROBE VERDICT (live profile-nlu 2026-10-05, skill
`amzn1.ask.skill.33dfacd5-3676-4cdc-8b02-81efb227df83` discovered fresh via
list-skills-for-vendor; the live hi-IN model re-fetched and verified
sample-for-sample equal to the committed post-JF-766 model BEFORE probing; 10
hi-IN utterances plus 3 ja cross-locale controls, 4 repeats each,
selectedIntent-first parsing):

The family-strength hypothesis is CONFIRMED IN ITS GENERAL FORM and REFINED:
single-member tails are NOT universally weak and the देखो subfamily is not
uniquely sick. The failure localizes to the फिल्म-carried SHORT form (the one
exception outside that class: the bare `इंसेप्शन देखो` shape itself reads
NO_SELECTION, the JF-766-accepted recall cost recorded in the filing; every
OTHER non-फिल्म short form probed routes clean). Map:

ROUTES PlayVideoIntent clean 4/4 (title='इंसेप्शन'):
- `वीडियो इंसेप्शन चलाओ` and `वीडियो इंसेप्शन शुरू करो` (multi-member tails)
- `वीडियो इंसेप्शन लगाओ` (SINGLE-member लगाओ tail: the strong carrier routes it)
- `चलो इंसेप्शन देखते हैं` and `क्या तुम इंसेप्शन चला सकते हो` (SINGLE-member
  tails: the long preambles route them)
- `इंसेप्शन शुरू करो` (the kept bare शुरू करो sibling)
- `मैं फिल्म इंसेप्शन देखना चाहता हूँ` (the long मैं preamble rescues the फिल्म
  carrier; nuance: it matched the BARE `मैं {title} देखना चाहता हूँ` sample with
  title='फिल्म इंसेप्शन' whole-absorbed, so the intent is right but the slot
  value is suboptimal)

FAILS (all three फिल्म-led short forms, 4/4 each):
- `फिल्म इंसेप्शन देखो` → AMAZON.FallbackIntent (the JF-770 anchor, re-confirmed)
- `फिल्म इंसेप्शन खोजो` → AMAZON.FallbackIntent (the OTHER single-member
  qualified tail; NEW finding, filed JF-771)
- `फिल्म इंसेप्शन चलाओ` → PlaySongIntent steal, song='फिल्म इंसेप्शन' (the bare
  slot-initial `{song} चलाओ` absorbs it; NEW finding, filed JF-771)

ja CROSS-LOCALE CONTROL (the 映画 family, live post-JF-761 model):
`映画インセプションを見たい` (the EXACT structural analog: single qualified member
of the watch-verb tail under the movie-carrier noun) routes PlayVideoIntent
clean 4/4, as do を再生して and を見せて. The failure class is hi-IN-specific,
not an inherent single-sample weakness.

INTERPRETATION: pre-removal, the bare `{title} देखो` carried the [X][देखो]
pattern and routed the फिल्म-carried anchor (the JF-766 worker's 4/4 datum);
its removal left `फिल्म {title} देखो` as the देखो tail's only member, and the
weak loanword carrier फिल्म on a 3-token form cannot win Fallback competition
alone, while वीडियो and the long preambles can even single-member. The खोजो
and चलाओ failures have NO pre-removal datum (JF-766 never probed them), so
the फिल्म-carrier weakness may predate the removal for those tails; only
देखो has the pre-removal routing proof of regression.

CHOSEN SHAPE (the filing's option (a), evidence-refined): three more QUALIFIED
देखो variants added to PlayVideoIntent in templates/hi-IN.yaml (inline JF-770
comment carries the probe map):
- `वीडियो {title} देखो` (the carrier PROVEN to route short forms)
- `मूवी {title} देखो` (the filing's fresh-carrier suggestion)
- `फिल्म देखो {title}` (word-order twin, the filing's suggestion)
never bare (JF-459/JF-766 discipline). SKIPPED from the filing's list: the
"titled literal example" (a literal title inside a slot position is not
expressible in an interaction-model sample, and a slotless static sample on
the slot-REQUIRED PlayVideoIntent is anti-pattern #1; the JF-403
optional-slot boundary does not apply). The देखो family goes 1 → 4 members
(3 tail-final + 1 verb-medial twin).

PREDICTION (falsifiable, checked by the post-deploy matrix): the
[NOUN][X][देखो] pattern weight restored, `फिल्म इंसेप्शन देखो` routes
PlayVideoIntent 4/4.

Changed: templates/hi-IN.yaml (+3 samples + rationale comment),
model_hi-IN.json regenerated (361 → 364 samples, exactly 3 lines),
docs/VOICE_COMMANDS_BY_LOCALE.md via the generator (--check clean; 361 → 364
phrases; VOICE_COMMANDS.md unchanged, its summary covers it-IT/en-US).
docs/playback-lifecycle-hi-IN.md untouched (its two PlayVideo edges are
चलाओ-tailed, no देखो edge exists), parse_mermaid.py re-run as the no-op
check (no graphs.json/docs-site change). tests/integration/fixtures
deliberately NOT touched (a concurrent worker owns that surface; the
post-deploy matrix below replaces the pin for this task).

### LIVE-PROBE INSTRUCTION FOR THE ORCHESTRATOR (after the hi-IN rebuild rides the next wave DLL deploy)

Run each utterance via `ask smapi profile-nlu --locale hi-IN`, skill id
discovered fresh, 4 repeats, selectedIntent-first.

1. `फिल्म इंसेप्शन देखो` → EXPECT PlayVideoIntent, title='इंसेप्शन', 4/4. THE
   task bar (pre-fix: Fallback 4/4).
2. New variants: `वीडियो इंसेप्शन देखो`, `मूवी इंसेप्शन देखो`,
   `फिल्म देखो इंसेप्शन` → EXPECT PlayVideoIntent 4/4 each.
3. JF-766 steal fix must STAY CLOSED: `game of thrones सीज़न 1 एपिसोड 3 देखो`
   and `breaking bad सीज़न 1 एपिसोड 3 देखो` → EXPECT PlayEpisodeIntent 4/4
   each. If PlayVideoIntent absorbs the address again, the strengthened देखो
   family re-opened the steal: FILE it, do not tune blindly.
4. Bare-movie guard (JF-766 matrix leg 4): `इंसेप्शन देखो` → EXPECT
   PlayVideoIntent or NO_SELECTION/Fallback. FORBIDDEN: PlayEpisodeIntent.
5. Sibling stability: `इंसेप्शन शुरू करो`, `वीडियो इंसेप्शन चलाओ` → EXPECT
   PlayVideoIntent 4/4.
6. Escape hatch (nlu_trainer_nondeterminism): if leg 1 still reads Fallback,
   run the 6-10 probe battery and ONE identical-content rebuild before
   declaring failure (the JF-770 filing ruled the flip out for the PRE-fix
   model; a freshly deployed model's first build may still flip once).
7. JF-771 legs, informational for that task: `फिल्म इंसेप्शन खोजो` and
   `फिल्म इंसेप्शन चलाओ`: record what they read post-fix (if the फिल्म-carrier
   competition shifted generally, that is evidence FOR the same
   family-strengthening shape on those tails).
8. DURABLE PIN (close-out, after the fixtures surface is free of the
   concurrent worker): add the NLU pin for `फिल्म इंसेप्शन देखो` to
   tests/integration/fixtures/hi-IN.yaml per the JF-551/JF-761/JF-766
   convention (red until the rebuilt model deploys), pinning the RAW slot
   value ('इंसेप्शन') per the JF-769 raw-vs-canonical lesson. The deferral is
   the dispatch boundary itself (the orchestrator's instruction: a concurrent
   worker owns the fixture files in a SEPARATE worktree, invisible to a
   git-status check of this checkout, which is why the code review could not
   verify it), not a judgment that the pin is optional: the one-time matrix
   above cannot outlive this task, the pin is the durable guard, and DoD #5
   does not close without it.

- [x] #1 Hypothesis probed probe-first: the other qualified PlayVideo forms, the single-member tails, and the ja 映画 control, 4 repeats each (10 hi-IN utterances + 3 ja controls; verdict: the failure is फिल्म-carried-short-form-specific apart from the JF-766-accepted bare-देखो NO_SELECTION cost, not single-tail-generic; the ja analog routes clean)
- [x] #2 Remediation option (a) implemented: 3 QUALIFIED देखो variants, never bare (enumerated in CHOSEN SHAPE above); the "titled literal" skipped with the recorded reason; model regenerated (361 → 364, exactly 3 lines); mirrors regenerated via the generator (--check clean)
- [x] #3 Validators at baseline (validate_interaction_models PASS, 294 warnings = the main baseline, no new warning; validate_locales PASS, no new locale gaps)
- [x] #4 Full suite green once on the final state: 5207/5207 net9.0 AND net10.0, 0 failed (the true current baseline; the "~5205" figure predates JF-763's +2 endpoint pins, which merged 4 minutes before the JF-766 merge)
- [ ] #5 Post-deploy matrix (orchestrator): the 8-leg instruction above; this DoD closes when leg 1 reads PlayVideo 4/4 with the leg 3-5 guards green and the leg 8 pin landed

IMPLEMENTED 2026-10-05 by the worktree agent (template/model/mirrors only: no
.cs, no fixtures, no deploy). Hypothesis verdict and probe map: the
Implementation section above. Chosen shape: option (a), the three qualified
variants in CHOSEN SHAPE. JF-771 filed same-turn for the two adjacent
फिल्म-family failures the probe surfaced (खोजो Fallback, चलाओ PlaySong
steal). CLOSURE IS DEPENDENT on the post-deploy matrix and pin (DoD #5).

ORCHESTRATOR MATRIX RESULT (2026-10-05, post DLL deploy 2fddf2be + hi-IN rebuild, skill fresh): PARTIAL, with the फिल्म anomaly now proven TRAINER-SIDE. L1 FAIL: the anchor 'फिल्म इंसेप्शन देखो' reads Fallback 4/4 AFTER the three new samples deployed; with the exact sample 'फिल्म {title} देखो' AND the word-order twin 'फिल्म देखो {title}' AND four other फिल्म-family samples (चलाओ, खोजो, मैं फिल्म...) present in the live model. L1b PASS: the NEW 'वीडियो इंसेप्शन देखो' routes PlayVideoIntent clean on first reading; the strengthened family DOES route, via the new carriers. L3/L5 PASS (the JF-766 steal fix holds on both episode forms), L4 PASS (the bare-movie guard). ENCODING RULED OUT: the probe's फिल्म codepoints byte-equal the live model's (0x92b 0x93f 0x932 0x94d 0x92e...). The discriminator chain now reads: not encoding, not family strength (वीडियो routes with one sample), not the JF-766 removal (pre-removal the form routed with the same samples minus three), persistent across TWO rebuilds; a trainer-state anomaly specific to the फिल्म token sequence that template changes demonstrably cannot reach (the first remediation attempt failed against it; per the two-failed-fixes rule no second template patch). DISPOSITION: the task stays OPEN (In Progress) pending either a trainer-side recovery (a future rebuild after unrelated content changes may unstick it; re-probe then) or Paolo's device round; the WORKING user-facing carriers are वीडियो/मूवी (live-proven). The durable NLU pin (DoD #5) authors on the वीडियो row + the steal-fix rows (the surface from today's probes per the JF-769 rule), NOT on the फिल्म row while the anomaly stands. JF-771's cross-locale sweep note gains this anomaly as a fourth data point.

THIRD-REBUILD DATA POINT (2026-10-05, orchestrator): rebuild with the post-JF-755/JF-537.1 DLL (6e4fa345) - still Fallback 3/3. The anomaly now persists across THREE rebuilds and TWO DLL generations. Task stays parked on the device round / a future unrelated-content rebuild; the वीडियो/मूवी carriers remain the working path.
<!-- SECTION:NOTES:END -->
<!-- SECTION:FINAL_SUMMARY:END -->
