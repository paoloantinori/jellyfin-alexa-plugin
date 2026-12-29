# Handoff state: JF-1027 phase 1 dispatch (2026-12-28)

Write this before the phase-1 dispatch because the session context is at 9%. A cleared session resumes from THIS file plus the backlog.

## Where everything stands

Main is at cb1b9b9a (2026-12-27 night), all pushes green. The full arc 24/12 to 27/12 landed: JF-1018 (the paced MP3 architecture, device-proven on 25/12), JF-1019, JF-1020, JF-1021, JF-1022, JF-1023 (the genre families A+B+C live), JF-1024 (the legacy removal), JF-1025 (the sticky-Played resume fix, live), JF-1026 (the voice-cast selection 'suona X in cucina', live with the named target 'cucina' added), JF-820 (the option-b reversal), JF-287, JF-978, and JF-1028 item 3 (the --filter flake, merged 6ca83fa1: nine test classes gained PluginTestBase, the converse roster fact pins the contract). The wave-4 deploy (27/12) carried it all; PauseKeepsSession has held through FIVE consecutive hot-swaps; the live nginx carries the 300s hardening (the minix ansible repo commit db57280).

## The current directive (the maintainer's 'riprendete', 28/12 morning, via jf-fable)

GO on JF-1027 PHASE 1 ONLY: the foundation. STOP at that phase's merge for the maintainer's review; PostPlay and the later phases plus the deploy need his confirmation. NOT unlocked: JF-1028 items 1-2 (his design calls) and the device probes.

## The phase-1 spec (from JF-1027's task file, Fable's consult verdict)

Read the JF-1027 task file first (backlog/tasks/ | grep jf-1027): it carries the full plan. Phase 1 has three pieces:
1. THE SHARED SLOT TYPE: the on/off slot type generalized from PodcastAdvanceMode (the infinitive-value trick that satisfies the JF-965 twin rule by construction works for all setters; JF-1017's PodcastAdvanceIntentHandler.cs is the reference implementation).
2. THE HANDLER TABLE: one table (key, per-user setter, confirmation strings) so the third setter costs one row, not a class. HARD RULE: per-user fields ONLY, never the global. Responses are session-closing Tells.
3. THE PODCASTADVANCE 16-LOCALE GAP CLOSURE: PodcastAdvanceIntent's voice setter landed it-IT-only on 2026-12-24 (JF-1017); the family goes cross-locale in ONE batch (all 17 locales: templates + regen + locale strings + fixtures + the FULL dotnet battery, NUGET_PACKAGES=/tmp/nuget-pkgs; the model JSONs are embedded resources: never a C# N/A exemption). The 16 new locales' sample rows follow the it-IT shapes; the wrappers per locale need the JF-965 twin discipline checked per locale.

## Standing process rules for this repo (the short list)

- Every worker gets its own git worktree (isolation: worktree on the Agent call); no backlog MCP writes from workers; no live deploys from workers; the orchestrator merges after an independent review.
- Gates: worker /simplify + code-review high in ITS transcript, build -warnaserror 0/0 both TFMs, dotnet test both TFMs fresh; validators (models/locales/voice-reference/versions).
- The deploy-gate push hook: the retry must be the BYTE-IDENTICAL command string (the memory deploy_gate_retry_needs_identical_command).
- The dod-completion-gate Done transition needs the literal 'gate-exempt:' marker in a STRING field of the task_edit call.
- The simulate-skill outage class (JF-919): the it-IT window was DOWN on 27/12 (two probes). The owed verifications (the full it-IT e2e battery, the two headed probes 'chiedi a mia collezione di suonare musica dei pink floyd' / 'di rallentare' in e2e_it-IT.yaml, the de-DE 'musik' rerun) wait for the window; probe with the bare control 'metti genere jazz' first.
- The zombie subagent from Thursday (the JF-1020 worker, 'waiting on 1 shell'): close it with TaskStop before dispatching anything new.
- After a model change: rebuild the DLL before the custom-model rebuild endpoint can push the new content (the memory model-jsons-are-embedded-resources).

## The voice guide shipped to the maintainer (already live)

'riproduci la musica di X in cucina' casts to the kitchen Nest; the plain ask stays local; an unknown room degrades to local (the seed words are the voice-addressable set; 'cucina' is one). The maintainer's config state: bindings cleared (local default), the named target 'cucina' added, no default tier.


## Update 2026-12-29 (phase 2 dispatched and reviewed)

Phase 1 deployed and spot-verified (the '*' rebuild: 17 locales zero failures; en 10 + de 2 + fr 14 spot filters green). Phase 2 (the PostPlay voice setter, branch jf1027-phase2-postplay, commits 78c4321d + 35b82de6) complete with worker gates green (7081/7081 both TFMs); LOAD-BEARING: SMAPI rejects a second value pair on the shared OnOffMode block (DuplicateIdWithinSameSlot): future setters = SYNONYMS of the existing on/off pair only; also the protocol hazard (a failed lab build's eTag is the PUT's etag and profile-nlu silently serves the PREVIOUS model: a failed build can masquerade as a candidate). The worker left a 5-row fragile-basin residual to the merge review (the murderbot pair, imagine, sugar free jazz, nora jones: intent-level regressions stable across readings and the trim arm). The merge-round review is IN FLIGHT (dispatched with the residual adjudication as the explicit question: ship-with-residual vs merge-blocked, decided against the phase-1-era baselines in the run files). At its verdict: merge (if ready) with the standard pattern, the wave (DLL rebuild + '*' rebuild) after, then phases 3-5 await the maintainer's go. The state files: this file + the JF-1027 task notes carry everything.


## Update 2026-12-29 evening: phase 2 MERGE-BLOCKED, the maintainer's decision pending

The phase-2 merge review (with the residual adjudication pre-committed) returned MERGE-BLOCKED on per-row evidence: imagine + the murderbot pair were GREEN on the phase-1 candidate (run 20261228-115349) and RED only on the phase-2 candidate (135741/142356/151640, stable across three readings and the trim arm). The other 2 residual rows (sugar free jazz, nora jones) were standing reds with a shape change only. MITIGATING, verified by the reviewer: the same three rows are documented fragile-basin oscillators (RED with the exact same shapes on the JF-1026 control 20261227-072821, then GREEN on the JF-1026 candidate, an unrelated content change; JF-869 nondeterminism class); the phase-2 diff is purely additive and touches no PlaySong/PlayEpisode row; the control-last same-content rebuild flipped nothing. ALSO BLOCKING-ADJACENT (F2): the de-DE wrapper twin is MISSING (the zu-form row + its on-synonym never landed; the de one-shot is dead on arrival as landed; the workingset jf1027p2-de-de.yaml pin proves the shape was planned). THE MAINTAINER'S OPTIONS (the review's own framing): (a) sign off the residual with the oscillator history on the table and merge phase 2 (F2's de twin fix lands in the same sitting); or (b) drop the it-IT family per the JF-965 dead-air fallback (the pins prove dead air beats wrong play); a third rephrase is RULED OUT by the two-failed-fixes rule. F3 doc nits ride the same change. Everything else in phase 2 passed (the second row, the shared-block constraint mechanically excluded, the samples Gate-1 clean in all 17, the gates spot-run: build 0/0, 331 warnings, the new handler tests 12/12). The state: the branch jf1027-phase2-postplay (78c4321d + 35b82de6) stays UNMERGED until the maintainer decides.


## Update 2026-12-29 night: fable's re-check of the phase-2 verdict (three facts for the record; the decision remains the maintainer's)

1. CONFIRMED with a precision: imagine + the murderbot pair are green on every phase-1-content build (sha 11195f52: six readings, two eTags) and red on the phase-2 candidate (e425f3c5) and the trim build (a3d24140); but runs 135741 and 142356 read the SAME build, so the independent red builds are TWO, not three.
2. CORRECTION to the mitigation (this changes the option-(a) framing): the three rows do NOT oscillate on their own. They are CONTENT-DETERMINED: red 3/3 on the JF-1026 control content (072821/075909/084151), green 6/6 on the phase-1 content, and NO same-content rebuild ever moved them. Merging phase 2 as-is makes them STABLY RED in it-IT until another content change flips them. The option-(a) phrase 'they move on every build' must read 'they move on every CONTENT CHANGE'.
3. COVERAGE HOLE: no valid candidate reading exists for en-US and de-DE (runs 131951/135651 status failed: build timeout; their control-lasts failed too). Valid candidate readings: it-IT and fr-FR only (fr CLEAN: two R->G, zero G->R). The worker's orphaned lab_driver2.sh (PID 677602, launched 11:52, building the es-ES candidate from the INVALIDATED pre-rework driver) was killed by the orchestrator (its output would have been misleading and it held the lab slot). Option (b)'s 'the other 16 locales stay' therefore requires, beyond the de-DE twin: redone en-US and de-DE candidate readings on the FINAL tree, once the lab slot is free.


## Update 2026-12-29 late: the live measurement of the three phase-2 basin rows (fable's deduction CONFIRMED and exceeded)

Recorded run 20261229-160139 (lab harness --live, it-IT, real skill, deployed phase-1 + JF-1026 content, build etag KsJL353u4EznLKwhBFy72A==). The run passed the full it-IT fixture battery plus the four workingset rows (workingset-jf1027p2-livecheck.yaml). Gate-2 state: canary green (the pink floyd rows return the ER canonical 'P!nk floyd', so the JellyfinArtist catalog is alive and propagated for those values).

THE THREE ROWS, ALL GREEN ON THE LIVE DEPLOYED MODEL:
- 'mettere la stagione 1 episodio 3 di murderbot' -> PlayEpisodeIntent, season_number=1, episode_number=3, series_name ER-filled 'murderbot' (in-vocabulary live, exactly as fable deduced from the library check).
- 'mettere la stagione uno episodio tre di murderbot' -> same shape, all slots filled.
- 'Suona imagine di john lennon' -> PlaySongIntent, song='imagine', musician='john lennon' (both RAW fills, no ER canonical: the trainer generalized the out-of-vocabulary value; fable expected this row precarious, today it routes).

So the lab red did NOT transfer to the live state on deployed content. The battery totals on the deployed model: 334 rows, 318 direct matches plus 13 rows whose 'expected' is the pipe-joined set 'LoopSongOnIntent|AMAZON.LoopOnIntent' with LoopSongOnIntent selected (acceptable: effectively 331/334 green). The three exceptions: 'metti pulp fiction' no_selection (the documented skip), 'pleia matrix' no_selection (the documented JF-844-family no-winner), 'suonare la musica di ligabue' a SMAPI transient error (instrument, not model).

WHAT THIS MEANS FOR THE PHASE-2 DECISION: the probable cost of option (a) is now MEASURED as zero on today's deployed content, not estimated at one row. Still unmeasured: whether the three rows stay green on PHASE-2 content live (the lab, which lacks the catalog, says red there). If the maintainer chooses (a): merge with the F2 de-DE twin fix, run the wave, then immediately re-read these three rows with a --live run (the 20261229-160139 run is the pre-wave control). Worst case, some rows go red live until the next content change; the cheap exit is reverting the it-IT PostPlay rows, which is itself just another content change.


## Update 2026-12-29 night: THE MAINTAINER'S DECISION on phase 2 (relayed by fable-jf; the maintainer answered 'ok' to 'proceed with the merge under these conditions')

Option (a): merge phase 2 COMPLETE, Italian included, signing off the three-row residual (measured green live in run 20261229-160139, which remains the pre-wave control). FOUR CONDITIONS, in order:

1. The merge itself (as above).
2. In the SAME sitting, BEFORE the merge: the missing de-DE wrapper twin (the zu form and its synonym), and the it-IT PostPlayOn string fix: it says 'continuerai con musica simile' and must say 'continuero'' (Alexa speaks in FIRST PERSON); check the same verbal person in the other locales.
3. BEFORE the wave: VALID candidate readings for en-US and de-DE on the FINAL tree (none exist today; runs 131951 and 135651 failed on build timeout). Check the worker's lab_driver2.sh (PID 677602) is not running before launching anything on the lab skill. If en-US or de-DE show a G->R flip on a row whose static class is NOT NO_SAMPLE_MATCH (a row with a literal model row covering it): STOP and report to the maintainer instead of running the wave.
4. Immediately AFTER the wave: --live re-read of the three it-IT rows against today's control. If any is red: report to the maintainer immediately with the outcome; do NOT attempt a third content tweak on my own initiative.

Phases 3 through 5 stay put until the maintainer's word. Execution order: this record first (context is scarce), then the branch fixes, regen + validators + full battery, the two lab candidate readings, the merge, the wave, the live re-read.


### Execution checkpoint (condition 2 done, conditions 3-4 in flight)
Condition 2 LANDED on the branch: commit 7c811437 (the de-DE zu twin row 'wenn das Lied endet zu {postplay}' + the zu-form on-synonyms 'aehnliche Musik zu spielen' / 'mit aehnlicher Musik weiterzumachen'; PostPlayOn person fixed in 13 locales, it continuerò / en I'll / es seguiré / fr j'enchaînerai / pt continuarei / nl speel ik ... af, with ar/de/hi/ja already impersonal; F3 nits: IntentNames synonyms-not-values comment, VoiceSetterTable belt doc accurate). Validators green (models 330 warnings, voice reference regenerated). IN FLIGHT: the full dotnet battery (build -warnaserror both TFMs + fresh test both TFMs) and the en-US lab candidate reading on the final tree (run label jf1027-p2-final-candidate-en-US). NEXT: the de-DE lab candidate reading (sequential, SMAPI pressure), then the G->R adjudication via classify-fixtures (STOP rule: any G->R whose static class is NOT NO_SAMPLE_MATCH halts before the wave and reports), then merge to main, the wave (deploy checklist + '*' rebuild), then condition 4: the --live re-read of the three it-IT rows against run 20261229-160139, report-only on red.


### Condition-3 adjudication: en-US CLEAN, de-DE in flight
The dotnet battery on the final tree: build -warnaserror 0/0 both TFMs, tests 7081/7081 both TFMs. The en-US lab candidate (run 20261229-164415, template sha 90fbd139, build completed, the previously-failing run class): 196 rows, ONE expectation diff plus one skip. The diff adjudication: 'loop this song' is the pipe-artifact acceptable class (LoopSongOnIntent selected, expected the pipe set). The real diff 'What am I watching' (expected InProgressMediaListIntent, selected MediaInfoIntent) is a STANDING pin/model contradiction, NOT a phase-2 G->R: the phrase is a LITERAL sample on MediaInfoIntent in the committed model (template line 553) on BOTH the phase-1 content (main) and the candidate, and the 2026-12-29 A/A run 20261229-130802 on the phase-1-era content already read MediaInfoIntent. The STOP rule does not fire for en-US. The contradiction is filed as JF-1031 (which side is right is a decision; the literal MediaInfo row looks semantically correct). The one skip: 'What am I watching' had skip status ok (not material). de-DE lab candidate launched (run label jf1027-p2-final-candidate-de-DE); the same adjudication follows. Separately, the JF-1029 measurement worker returned complete (branch jf1029-genre-measurement, commit e1dc2b86, gates green): arms 38 exact / 31 naive-fuzzy (BELOW today, the containment early-exit steal) / 52 rank-mode / 55 ceiling; verdict fires the model-spike-considered branch with the plain normalization fix justified regardless (must not use the early-exit entry); its merge review waits behind the phase-2 wave.
