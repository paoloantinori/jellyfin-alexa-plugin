---
id: TASK-923.1
title: >-
  Second contact to Tergin87: one short non-blocking ask (Era 100 device test) +
  public correction of our false funnel-tests sentence
status: Done
assignee: []
created_date: '2026-12-04 17:16'
updated_date: '2026-12-07 17:46'
labels: []
dependencies: []
references:
  - 'https://github.com/paoloantinori/jellyfin-alexa-plugin/issues/43'
parent_task_id: TASK-923
priority: low
ordinal: 2500
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Parent: JF-923 charter v2 punto 6. DRAFT status: nothing posts without the maintainer's explicit approval of the text, and every outward post passes /pstack:unslop.

Tergin87 has been silent since 2026-11-01 (fork untouched; no reply to the 2026-11-20 co-development offer, comment 7037301576). We proceed on the independent pieces regardless (charter v2 punto 3); his offer to open a PR was never withdrawn, and GPL-3.0 lets us proceed with attribution either way.

The message (short, three parts): (1) we are proceeding with the portable pieces under his name/credit (SpokenNumbers, album resume, device picker, fr wording); (2) a CORRECTION of our own false statement in comment 6578230703 (2026-11-02): we wrote that his fork "drops the funnel tests"; that was our error, his fork predates those tests and never contained them (verified 2026-12-04); also soften the 16-locale mirror ask from the 2026-11-20 comment (his fr rows ride fr-only now); (3) ONE ask: whether he is willing to test a dev build of the cast on his Era 100 (he is the only known Era 100 owner; the cast is the piece we cannot verify ourselves).

If no reply after about two weeks: tier A proceeds behind the default-off flag declared experimental (already the plan), do not send a third message without the maintainer asking for it.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Draft text reviewed by the maintainer and explicitly approved before any post
- [ ] #2 /pstack:unslop run on the final text; posted as one comment on issue #43; comment id recorded in this task and in JF-923 notes
- [ ] #3 No second follow-up sent without maintainer request
<!-- AC:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
2026-12-04 note from the twins round (maintainer decides whether to fold into the message or leave out): SEMANTICS QUESTION for Tergin87: his 'Ajoute {song} à la suite' sits on AddToQueueIntent (append last) but can naturally read as 'add next' (PlayNext semantics); the twins completed his placement faithfully; re-placement is mechanical if he says the intent was wrong.
2026-12-07 note-cleanup: two album-resume bug notes were misfiled here by a backlog id-resolution collision (923.1) and removed; the record lives on JF-923.1 (album task) and JF-1008. This task (Tergin87 contact) is unaffected.

<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
POSTED 2026-12-05 as issuecomment-7435616713 on issue #43, after the maintainer approved everything ("okay a tutto", 2026-12-05). Text per the approved three-part design: portable pieces landing under his name with one disclosed change to his numbers code; the correction of our false November 2 funnel-tests sentence (his fork predates those tests, never contained them) plus the retired 16-locale mirror request; ONE ask, the Era 100 dev-build test, with an explicit no-is-fine. The optional 'à la suite' semantics question was deliberately left OUT to keep the message to one ask (it stays in this task's notes for a future exchange if he replies). /pstack:unslop invoked and the audit declared in the orchestrator transcript before posting (gh-unslop-gate passed). gate-exempt: no code or configuration changed; this task is an outward communication with the maintainer's explicit approval. Standing rule recorded: no second follow-up without the maintainer asking; if no reply in about two weeks the cast tier A proceeds behind the default-off flag declared experimental.
<!-- SECTION:FINAL_SUMMARY:END -->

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
