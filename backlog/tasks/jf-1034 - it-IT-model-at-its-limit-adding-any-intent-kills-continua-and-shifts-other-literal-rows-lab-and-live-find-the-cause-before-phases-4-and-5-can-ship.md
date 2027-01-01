---
id: JF-1034
title: >-
  it-IT model at its limit: adding any intent kills 'continua' and shifts other
  literal rows (lab and live); find the cause before phases 4 and 5 can ship
status: To Do
assignee: []
created_date: '2026-12-30 15:26'
updated_date: '2027-01-01 13:47'
labels:
  - nlu
  - it-IT
  - investigation
dependencies: []
priority: high
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Maintainer decision 2026-12-30 (via fable-jf): open an investigation into WHY the it-IT model is at the limit, with JF-1027 phases 4 and 5 held unmerged meanwhile. Investigation only: no merge, no fix shipped from this task without a new maintainer decision.

OBSERVED (run files in scripts/nlu-lab/runs, read by fable-jf):
- Lab, current main content (sha 71103ba8): 'continua' -> ShowMoreIntent in every control (105034, 115929).
- Lab, main + ONE dummy slotless intent with two nonsense samples (N1, 111552): 'continua' -> no selection. Main + one extra literal row on an existing intent (N2, 113749): 'continua' stays green.
- Lab, phase-4 candidate (042744, 052616, 054926) and phase-5 candidate (084941, 102507): 'continua' -> no selection on every shape.
- Lab rescue on the N1 base: neighbour rows on ShowMoreIntent (130154) and same-stem variants (132320) both leave 'continua' dead. The orchestrator also reports 'Continua a guardare' red on the N1 base.
- LIVE, phase-4 branch deployed on minix without merge (141629): 'continua' -> no selection; 'di mettere la canzone rapsodia' -> no selection; 'Suona l'album dark side of the moon' -> PlayNextEpisodeIntent; 'c'e un film che si chiama matrix' -> AMAZON.FallbackIntent. After restoring main (144853, same build etag as 015155) all four are back.
- Phases 1 to 3 each ADDED an intent (PodcastAdvance, PostPlayBehavior, AnnounceAudioPlays) and 'continua' stayed green live after each; in phase 3 the full sample shape killed it in the lab and the trimmed pair did not. So the limit was reached recently.

MODEL FACTS (tool output 2026-12-30 on committed model_it-IT.json):
- it-IT: 79 intents, 1928 samples. en-US 74/789, de-DE 78/512, fr-FR 77/589. it-IT carries two to four times the samples of the other spot locales (Cartesian vocabulary template).
- The bare word 'continua' is BOTH the literal ShowMoreIntent sample AND a synonym of the 'attivare' value in OnOffMode and in PodcastAdvanceMode (with 'continuare', 'continua con musica simile', 'continuare con musica simile'). 'continua con musica simile' is also a literal PlayRadioIntent sample. Other continua-headed literals: ContinueWatchingIntent, FollowMeIntent, PlayNextEpisodeIntent.

HYPOTHESES (unproven, to be discriminated; each predicts a different outcome):
- H-A, slot-synonym collision: the bare 'continua' synonym in OnOffMode/PodcastAdvanceMode competes with the ShowMore literal, and each added intent tips the balance. Predicts: N1 base minus the bare 'continua'/'continuare' synonyms keeps 'continua' green.
- H-B, model size: it-IT sits at a sample or intent count where the trainer degrades single-word literals. Predicts: N1 base with a block of redundant Cartesian samples removed (no synonym change) keeps 'continua' green, and the kill tracks counts, not the synonyms.
- H-C, neither: both arms leave it dead; the kill is something else and the ledger of what is ruled out grows.
The live shifts on rows with no 'continua' token (rapsodia, dark side, matrix) are evidence that H-A alone may not explain everything; record them as sentinels in every arm.

Related: JF-1027 (the voice-setter family, phases 4 and 5 held), JF-1030 (bet-row classification), the nlu-audit vocabulary-collision baseline regenerated in 5fb25590 (it listed 'continua' among the OnOffMode collisions).
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 An experiment card (nlu-debug-protocol Gate 5) is written before the first deploy, with H-A, H-B and H-C, one variable per arm, predicted outcomes per hypothesis, control first and last, ONE lab chain at a time
- [ ] #2 Arm for H-A run on the N1 base: bare 'continua'/'continuare' removed from the OnOffMode and PodcastAdvanceMode synonyms, verdict row 'continua' plus the PostPlay and PodcastAdvance pins as sentinels
- [ ] #3 Arm for H-B run on the N1 base: a documented block of redundant it-IT samples removed with no synonym change
- [ ] #4 Every arm reports the verdict row and the sentinel set (continua family, 'di mettere la canzone rapsodia', 'Suona l'album dark side of the moon', 'c'e un film che si chiama matrix', loop/shuffle/radio, catalog canary) with run ids
- [ ] #5 The surviving hypothesis, or 'none survives' with what is ruled out, is written in the task; any candidate remedy is re-tested on the real phase-4 and phase-5 candidates in the lab and then by a recorded --live transfer test on minix with restore
- [ ] #6 No merge of phases 4 or 5 and no model change on main from this task without a maintainer decision
<!-- AC:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
2027-01-01 (orchestrator): CLOSED IN PRACTICE. The root cause fully characterized (two-factor: the bare synonyms AND model scale; any real-word intent shifts catalog-slot rows live, lab-invisible); the remedy and the R-C anchor live-verified; and the maintainer REJECTED the measured degradations ('Non trovo accettabile i degradi'), choosing the ARENA synthesis instead: the two functions (settings read, rooms picker) now serve it-IT through BrowseLibraryIntent's browse_category with NO new intent (gradino zero, merged to main as fbf7c3d2 after the live voice test passed). The old phase-4/5 branches stay UNMERGED. Residual: the 'mostra le impostazioni' shapes stay uncovered (the separate wager task). JF-1035 filed from the dry-run Simulator leak.
<!-- SECTION:NOTES:END -->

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
