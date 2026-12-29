# JF-1027 phase-2 experiment card (written before the first lab deploy, Gate 5)

Worker: the JF-1027 phase-2 dispatch (branch jf1027-phase2-postplay, worktree
agent-a7fa6143ea49dfdba). Date opened: 2026-12-29. The lab slot is free
(coordinator-verified); no live-skill deploy happens from this worker.

## The question, as rival hypotheses

The phase-2 change adds, per locale: the PostPlayBehaviorIntent sample family
(the end-of-song carrier + the decision slot), TWO new value entries on the
SHARED OnOffMode vocabulary (the continue-with-similar-music family = id "on",
the stop-at-the-end family = id "off"), the slot declaration, and the dialog
entry. The bare similarity phrases of the radio families are deliberately
absent as rows; they ride only behind the carrier (the Gate-1 collision rule).

- H1 (inert-addition hypothesis): the new rows and the extended OnOffMode
  vocabulary are arbitration-neutral. Prediction: on every spot locale, all
  rows that pass on the control still pass on the candidate, the two new pins
  route PostPlayBehaviorIntent with `postplay` filled, and the radio
  sentinels keep their intents.
- H2 (steal hypothesis): a new carrier or the extended OnOffMode vocabulary
  steals an existing ask: the radio rows ("continua con musica simile" class)
  or the resume/continue sentinels flip intent or lose their fill on the
  candidate. Prediction differs from H1 on exactly those rows.
- H3 (trainer-pickup hypothesis): the trainer fails to pick up the new rows:
  the new pins read Fallback/no_selection on the candidate (the JF-1020
  `di rallentare` signature). Prediction differs from H1 on the NEW pins only.

## The arms

Per spot locale (it-IT, en-US, de-DE, fr-FR, es-ES):

- R1 control-first: deploy the HEAD model (the phase-1 landed model JSON
  extracted from git HEAD), run the workingset battery
  (workingset-jf1027p2-<locale>.yaml). Baseline. NOTE (battery deviation from
  phase 1, recorded here on purpose): the battery is the focused workingset
  (9-12 rows: the 2 new pins, the radio/resume/continue sentinels that share
  the change's surface words per Gate 1, the sibling PodcastAdvance rows, and
  the bare similarity radio rows as observation rows), not the full committed
  fixture corpus; the full-corpus choice of phase 1 costs ~15 min/run per
  locale and this phase's cross-locale 17-template surface makes the focused
  sentinel battery the discriminating set with the same A/A discipline. The
  full-corpus live confirmation rides the orchestrator's post-deploy wave.
- R2 control A/A: `--model --skip-deploy` on the same deployed control build.
  Gate-4 noise floor.
- R3 candidate: `--template` (deploys this branch's regenerated model; the
  committed fixtures now carry the new pins, but the battery is the same
  workingset, so the candidate vs R1 comparison is row-identical).
- R4 control-last: redeploy the HEAD model, run the battery again. R4 vs R1
  must be zero-changes outside nothing (the workingset carries no
  red-until-deploy rows for the control): any difference voids R3's verdict.

## The decisions each outcome leads to

- H1 observed: ship the batch; the pins land RED-UNTIL-DEPLOY on the live
  skill (green only after the orchestrator's deploy wave).
- H2 observed on locale L row R: the offending row or synonym is REPHRASED or
  DROPPED on L (the JF-965 twin-drop rule), the arm re-runs, the residual
  documented in the report.
- H3 observed on locale L: the row family is reworked per the JF-1020
  recovery record; if it still reads Fallback, the locale's family is dropped
  to it-IT-only and the residual filed.
- Any verdict on a row the A/A pair showed unstable is not evidence; re-run
  the single row once before attributing.

## Results (filled per arm as the runs land)

TBD

### Results so far (recorded 2026-12-29)

Arms actually run (run ids in scripts/nlu-lab/runs/): it-IT R1 control 20261229-112005
(347 rows, 22 standing expectation failures, 4 skipped), R2 control A/A 20261229-115204
(compare vs R1: 0 changed of 347 - the Gate-4 noise floor is CLEAN), R3 candidate
20261229-123234 (build wait timed out at 600s on the first attempt and was recovered
with a manual long-wait deploy + skip-deploy probe, run r3b-cand-it 20261229-123234).
The en-US/de-DE/fr-FR/es-ES arms of the original driver were overtaken by the it-IT
H3 verdict below; they were killed before their deploys.

### H3 CONFIRMED on it-IT (the reference locale): the long-value family is NOT picked up

Cross comparison r3b-cand-it vs the control A/A: exactly 1 changed row of 338
("Suona i queen", ctrl ok -> cand error, the transient SMAPI error class) - so the
rest of the model is arbitration-neutral (H1 on everything else). BUT the two new
pins are RED on the candidate, with the intent ABSENT from the considered list:

- "di continuare con musica simile quando la musica finisce" -> PlayRadioIntent
  (station empty; considered: [PlayRadioIntent]) - the radio family steals it.
- "quando finisce fermati alla fine" -> PlaySongIntent (song = the whole utterance;
  considered: [AddToQueueIntent, PlaySongIntent]) - the song-search family steals it.

Both pins read PlayRadio/PlaySong on the fixture AND the workingset copies, so this
is stable, not trainer noise. The model was verified deployed (the run records the
candidate sha 780f13283f5b and a new SUCCEEDED build eTag before probing), so this is
a genuine trainer-pickup failure (the JF-1020 signature, mixed with the H2 steal:
the family is not even considered, and its phrase space is eaten by radio/song).

### The rework arm (H4, written before it runs)

H4 (short-value hypothesis): the PostPlay OnOffMode additions as LONG multi-word
values ("continuare con musica simile", "fermarsi alla fine") are too weak for the
trainer to bind the slot; the JF-1020/JF-1022 lesson is SHORT values with the intent
phrases as synonyms. Prediction under H4: with values reduced to the single decision
verbs ("continuare"/"fermarsi", the phrases riding as synonyms), the pins route
PostPlayBehaviorIntent with postplay filled and the radio/song sentinels keep their
intents. Prediction under H3-unchanged: the pins still steal to radio/song.

Rework applied to it-IT (value continuare/fermarsi, phrases as synonyms; the REWORK
NOTE comment records the H3 evidence in the template). This card and the it-IT
rework probe are recorded BEFORE the rework candidate deploy. If H4 confirms on
it-IT, the same short-value shape goes to the other 16 locales and the full gates
re-run; if H4 fails, the phase-2 family is DROPPED to it-IT-only per the JF-965
dead-air rule and the residual filed for the maintainer's decision.

### CORRECTION (recorded after the H3 section above, before the rework probe): H3 is VOID

The reworked candidate deploy FAILED at SMAPI with `DuplicateIdWithinSameSlot`
(Slot value ID "on" in slot type "OnOffMode" must be unique within a slot type),
and re-checking the FIRST phase-2 candidate shows the same failure: the phase-2
template added a SECOND on/off value pair to the shared block, which SMAPI
rejects. The first candidate's eTag in the run file is the PUT response's etag,
not a successful build - the r3b "candidate" probes ran against the
still-deployed phase-1 CONTROL, which is why the pins were red on BOTH sides of
the comparison and why my H3 reading above is wrong. The verdict stands void;
the load-bearing lesson is mechanical and permanent:

A slot type's value ids must be unique, so the shared OnOffMode block can NOT
gain a second setter's decision values. Every future setter's phrases ride as
SYNONYMS of the existing on/off pair (the ids stay the shared key space; the
handler flow is unchanged). This replaces the phase-1 card's "adding a setter's
words means extending THIS block" reading: extending means SYNONYMS, never new
values.

The synonyms-only rework (phrases as synonyms of attivare/disattivare, zero new
values) deployed with BUILD_OK on 2026-12-29 and the it-IT candidate battery
(r3c-cand2-it) is running against it. Its verdict replaces the void H3 section.

### Final it-IT verdict (H1-with-residual; recorded after the trim arm)

Run ids: control R1 20261229-112005, control A/A R2 20261229-115204 (0 changed of
347), synonyms-only candidate R3c 20261229-135741 (sha e425f3c5c606, BUILD_OK),
full-corpus re-read on the same build 20261229-142356 (the flip-check; the
harness always merges the fixture corpus), trimmed-candidate -k probes
20261229-1516*.

VERDICT: H1 for the family itself - both pins route PostPlayBehaviorIntent with
postplay filled, green and stable across the candidate, the full-corpus re-read,
and the trimmed build; every other intent/slot row that moved is within known
fragile basins EXCEPT five rows that flipped green->red at INTENT level and
stayed red across two readings on the same build AND across the trim arm
(the "suonare"-token hypothesis is REFUTED: dropping "continua a suonare musica
simile" changed nothing):

- Suona imagine di john lennon (PlaySong -> no_selection)
- suona la canzone sugar free jazz (PlaySong -> no_selection)
- mettere la stagione 1 episodio 3 di murderbot (PlayEpisode -> Fallback)
- mettere la stagione uno episodio tre di murderbot (PlayEpisode -> no_selection)
- mettere musica di nora jones (PlayMoodMusic -> no_selection)

(metti la serie sailor moon also moved Fallback -> no_selection, both dead-air
basins, non-expectation-bearing.) Net expectation failures went 22 (control) ->
21 (candidate): two pins green, one row recovered (metti pulp fiction
no_selection -> PlaySong), five rows lost. Per the manual's two-failed-fixes
rule the rephrase iteration STOPS here: the residual is not token-attributable
after two shapes, it is trainer-rebuild collateral concentrated on fragile
song/episode-search rows (the control itself already had adjacent rows red:
adolescence, pesci di latta, pleia matrix, the u2 family). The residual verdict
goes to the orchestrator's merge review with the pins-green evidence; the
trimmed (minimal-synonym) shape is what ships, as strictly the smallest
vocabulary that carries the feature.

NOT RUN (handed to the orchestrator): the en-US/de-DE/fr-FR/es-ES candidate
rounds (killed when the it-IT duplicate-id discovery invalidated the first
driver), the four locales' R1-R4 brackets, and the 11 non-spot locales - their
Gate-1 static lookup is clean and their fixture pins are red-until-deploy, but
their live arbitration rides the orchestrator's post-deploy wave exactly as in
phase 1.
