# Experiment card: P4c, the intent POSITION variable on the live skill (2026-12-30 night; the night constraint in force)
## Question (fable's discrimination)
Between main and the phase-4 branch the it-IT model differs by ONE thing: QuerySettingsIntent (2 samples) inserted at POSITION 21 of 80; the harmless dummy (live run 212945, nothing shifted) sat at POSITION 79. Two differences remain between harmless and harmful: the LIST POSITION and the LEXICON (real vs invented words). P4b excluded the head shape. H-POS: the position causes the three-row shift; P4c (the same P4a content with QuerySettingsIntent moved to the TAIL) unshifts rapsodia and dark side (and matrix). H-LEX: the lexicon causes it; P4c changes nothing. Mirror arm if needed: the dummy at position 21 on main.
## Arm (one variable vs P4a: the intent's position in the list)
P4c = the phase-4 worktree with the QuerySettings samples BACK to the P4a pair (the committed floor: 'Quali sono le mie impostazioni' + 'dirmi le mie impostazioni'), the remedy still applied, and the GENERATED model JSON reordered so QuerySettingsIntent sits at the tail of the intents list (a test-only reorder of the generated file; the template-expression question is a follow-up if it holds). Controls: P4a = run 203430 (same content at position 21); main = 215636.
## Battery
The remedy-livetest workingset. Read --live, recorded.
## Decision table
- The three rows unshift (rapsodia/dark side green; matrix is any-intent live so it may stay Fallback) AND continua + pins green: H-POS stands; the position becomes the phase-4/5 lever (template order question follows; still NO merge without the maintainer).
- The rows stay shifted: H-LEX; the phase-4 cost is lexical and stands as measured.
## Results
(filled after)

## RESULTS (2026-12-30 night, run 20261230-232358, etag 2+pZWu7zeajb+ndqghm0wQ==, QuerySettingsIntent at position 80 of 80)
- 'continua' -> ShowMoreIntent (green; the remedy holds at the tail position).
- rapsodia -> no_selection, dark side -> PlayNextEpisodeIntent, matrix -> AMAZON.FallbackIntent: ALL THREE STILL SHIFTED, identical to P4a (position 21) and P4b.
- pesci green, the pin green. Battery 342/350 (the standing non-passes).

## VERDICT: H-LEX. The three-row shift is LEXICAL and invariant.
Position is excluded (the tail behaves exactly like position 21); with P4b's head-shape exclusion, the only remaining difference from the harmless dummy is the real-word lexicon itself, which cannot change without changing what the intent is. THE PHASE-4 PUBLISHING COST IS ESTABLISHED AS LEXICAL AND INVARIANT: the three measured live shifts stand with any shape of QuerySettingsIntent. The mirror arm (the dummy at position 21 on main) remains available for confirmation but P4a/P4b/P4c's three-way consistency makes it optional. THE PHASE-4 CHOICE IS NOW CLEANLY BINARY for the maintainer: publish with the remedy accepting the three measured shifts (plus matrix's any-intent class), or hold. The same measurement is owed for phase 5 before its decision.

## P4d and P4e (2026-12-31 night, fable's refinements)
P4d (run 20261231-001636, the fully DISJOINT impostazioni-free vocabulary 'leggi la configurazione' family): the three rows STILL SHIFTED; the old-head utterances scattered to unrelated intents (QueryRecentlyAdded, ShowPhotoAlbum): the lexicon of the samples is NOT the variable either, and the intent's real-word coverage is fragile under rewording.
P4e VOID NOTE: the first P4e attempt (deployed ~00:43) was VOID: the build ran from the session cwd left in the phase-4 WORKTREE, so the DLL was the worktree's (md5 403ee02b, 4001280 bytes; fable's catch). The in-flight read was killed and the worktree restored to 6bbd498e clean.
P4e v2 (run 20261231-011535, the MAIN checkout DLL 3967488-byte class, md5 f215cc95, verified against the main build class BEFORE the wave; ONLY the model insertion of QuerySettingsIntent): THE FULL SHIFT SET REPRODUCES: rapsodia no_selection, dark side PlayNextEpisode, matrix Fallback, and 'continua' no_selection (this build carries the bare synonyms, no remedy: consistent). THE BRANCH-CODE CONFOUNDER IS ELIMINATED: the model insertion alone, on main's code, causes everything.

## THE COMPLETE MECHANISM (P4a/P4b/P4c/P4d/P4e, five arms, all recorded)
The three-row live shift is caused by THE MODEL INSERTION of a real-word intent, nothing else: not the position (P4c), not the head shape (P4b), not the specific lexicon (P4d), not the branch code (P4e). Nonsense-word intents do not trigger it (the dummy, 212945); real words do, whatever they are. 'continua' additionally needs the bare synonyms present (the JF-1034 two-factor rule) and the remedy removes that factor. THE PHASE-4 DECISION IS FULLY CHARACTERIZED: publish = phase-4 + remedy, with the measured permanent cost of the three shifted rows (matrix being any-intent live regardless); hold = no cost, no feature.
