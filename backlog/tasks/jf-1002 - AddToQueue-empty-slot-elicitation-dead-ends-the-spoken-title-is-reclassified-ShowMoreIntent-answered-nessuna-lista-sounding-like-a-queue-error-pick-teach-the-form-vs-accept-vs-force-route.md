---
id: JF-1002
title: >-
  AddToQueue empty-slot elicitation dead-ends: the spoken title is reclassified
  (ShowMoreIntent answered "nessuna lista" sounding like a queue error); pick
  teach-the-form vs accept vs force-route
status: To Do
assignee: []
created_date: '2026-12-02 14:42'
updated_date: '2026-12-02 14:47'
labels:
  - conversation
  - nlu
dependencies: []
references:
  - JF-987
  - JF-1000
  - JF-1001
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed from the JF-1001 device round (2026-12-02, live evidence with the maintainer's voice): the empty-slot elicitation on AddToQueue ("Cosa vorresti aggiungere alla coda?" via Dialog.ElicitSlot) invites a free-text answer, but the answer is a FREE TURN: the maintainer's repeated spoken "foot" was reclassified by the NLU to ShowMoreIntent each time (log: 15:26:33, 15:33:55, session carrying the elicit's __remove_attributes), and ShowMore's no-state reply "Non ho una lista precedente da continuare" (ShowMoreNoSession) SOUNDS queue-related to the user, who reasonably reads it as the add request failing. The queue machinery was never invoked; the elicitation dead-ends and confuses.
ROOT CLASS: the JF-987/JF-1000 free-turn family (a bare in-session answer goes through general NLU classification; only yes/no and transport words route reliably), now with live household evidence on the elicitation shape specifically.
OPTIONS (maintainer decision):
A. Replace the open elicitation with a TERMINAL Tell that teaches the one-shot form: "Per aggiungere un brano, dimmi: aggiungi [titolo] alla coda" (kills the dead-end, costs one extra turn on the retry, no session left open during playback).
B. Keep the elicitation but accept the limit (documented): it works when the answer classifies back into a registered intent (multi-word titles often do; single words often do not).
C. Route any in-session free answer through a FindSong-style session force-route (the one flow that owns a working free turn today); heavier, touches HandlerSelector.
Evidence for sizing: the JF-994 miss log now measures which answers arrive and where they land; check the NotFoundGenre/song miss lines + RVH for how often the elicitation is used at all before choosing. Related: Fable's assessment P1/P3 (offers-instead-of-open-questions) and fragility 3 (PlayBook's same shape).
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
MAINTAINER 2026-12-02: decision POSTPONED (his word: rimandiamo). The three options stay open; before choosing, the JF-994 miss log + RVH can measure how often the empty-slot elicitation is hit at all (if rarely, option A's cheap Tell is a low-regret pick; if often, C's force-route earns its weight). No work on this task until he picks.
<!-- SECTION:NOTES:END -->
