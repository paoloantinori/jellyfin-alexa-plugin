---
id: JF-989
title: >-
  Flip the PauseKeepsSession default to false (the JF-870 reopen, decided by the
  2026-11-29 A/B device round)
status: Done
assignee: []
created_date: '2026-11-29 13:18'
updated_date: '2026-11-29 13:49'
labels:
  - playback
  - config
  - decision
dependencies: []
references:
  - JF-870
  - JF-872
  - JF-482
  - '49'
priority: high
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The maintainer approved the default flip on 2026-11-29 after the full A/B device round (phase A: spoken pause + the ~5-8s window whose value is REAL but limited to bare transport commands, proven by the in-session 'ricomincia' routing; phase B: silent pause + immediate ring-off + identical resume beyond the window; the deciding inputs: the #49 reporter's privacy framing, the window's marginal value since bare music asks are stolen by the native radio player anyway (JF-987: 8/8 today), and the reporter confusion cost). THE CHANGE: PauseKeepsSession default true -> false in PluginConfiguration.cs (the JF-482 experiment's outcome, closing the JF-870 reopen). Touches: (1) the default + its doc comment (the JF-872 rationale stays, now governing the opt-IN); (2) BaseHandler.BuildPauseResponse's doc where it cites the default; (3) config.html: the setting's label/description ('experimental' wording review, the default-state text) with the embedded-resource rebuild discipline (delete the output DLL before building; verify the served page); (4) CLAUDE.md's pause-line reference (the JF-482/JF-872 sentence: the default is now false); (5) tests: the config-default pin and any PauseKeepsSession=true-dependent fixture defaults (grep: fixtures that relied on the default being true now need the explicit true). NO locale strings, NO model changes. The upgrade note for existing users: the on-disk XML carries their stored value; users who never touched it get the new default false on the next config load ONLY if their stored XML has no explicit value for the field (verify how XmlSerializer handles never-set bools: absent element = default false after the flip: state the migration shape in the report).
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
Worker: general-purpose (sonnet), commit 2b46b7c3 on jf-989-flip (worktree /tmp/wt-jf989 pending removal). Post-deploy e2e note from the worker: any server running the NEW default (no stored flag) answers a silent pause; the it-IT e2e 'pausa' row pins the opt-in shape and stays green on the maintainer's stored-true... stored-FALSE (phase B) box: re-check the row's expectations against a default-config server before the next e2e run.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
Flipped the PauseKeepsSession default from true to false (the JF-870 reopen, closed by the maintainer's decision after the 2026-11-29 full A/B device round: phase A spoke the pause and held the ~8s window whose value is real but limited to bare transport commands; phase B answered silently with immediate ring-off and identical millisecond-precise resume; the deciding inputs: the #49 privacy framing, JF-987's 8/8 music-ask steal making the window's music value nil). The JF-482/JF-488/JF-872 evidence stays in the docs, now framing the verified OPT-IN. Migration shape proven by three tests: every config saved since 2026-09-05 carries the explicit element (stored values survive, including deliberate opt-ins and the maintainer's own box); only element-less pre-flag XMLs land on the new default. The deliberately-NOT-JF-534 discriminator documented at the migration block (a live preference axis is not a broken value: migrating stored trues would clobber choices; the next default flip picks its precedent by that test). The pre-existing stale config.html 'Off by default' text is now truthful (re-embedded with the four-DLL delete discipline, strings-verified). The BaseHandler 'must confirm' line closed by the phase-A confirmation. 6549/6549 both TFMs (baseline 6546 + 3 migration tests). Gates: worker round + the orchestrator's in-transcript 4-angle simplify (5 applied, 2 reasoned skips). Landed as merge + simplify commit through e51f7577, pushed. Deployment note: the minix box already runs flag-off (phase B) and its stored XML carries the explicit value; a release ships the new default to fresh installs and pre-flag configs.
<!-- SECTION:FINAL_SUMMARY:END -->
