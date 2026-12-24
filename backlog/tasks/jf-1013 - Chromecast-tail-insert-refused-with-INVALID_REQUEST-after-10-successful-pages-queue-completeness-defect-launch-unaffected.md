---
id: JF-1013
title: >-
  Chromecast tail insert refused with INVALID_REQUEST after 10 successful pages
  (queue completeness defect, launch unaffected)
status: Done
assignee: []
created_date: '2026-12-08 16:20'
updated_date: '2026-12-08 19:03'
labels:
  - cast
  - bug
dependencies: []
references:
  - claudedocs/spike_chromecast-cast-arm_2026-12-08.md
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Live defect from the JF-1011 device round (2026-12-08 17:15:55): the Chromecast tail's QUEUE_UPDATE insert worked for 10 consecutive track inserts across multiple per-page connections, then the receiver answered INVALID_REQUEST to the next page and the tail aborted ('queue tail interrupted after 10 inserted track(s)', stack: ReadInsertAckAsync). The launch QUEUE_LOAD (5 items) was unaffected; playback was fine with 15 of 16 known tracks on the receiver.

Triage directions, cheapest first:
1. Reproduce with the spike probe pattern (python, from minix): QUEUE_LOAD 5 items, then repeated per-request QUEUE_UPDATE inserts, count how many succeed before the first INVALID_REQUEST and read the receiver's exact reply (the probe logs full payloads; the C# target logs none by design). If it reproduces at a stable count, suspect a receiver-side queue cap or an id/pacing rule.
2. Compare the insert message shape with pychromecast's queue-insert semantics (queue_update / items append): the CAF queueing docs name QUEUE_UPDATE with items for insertion; check whether an explicit insertBefore/currentItemId or itemId on items is expected on later inserts, and whether the requestId must be unique per session (ours is process-global unique, fine) or the mediaSessionId goes stale (each page re-reads it via GET_STATUS, but verify the session id is STABLE across inserts on a real receiver).
3. Consider a bounded retry-on-refusal (one re-read of the session + one resend) before aborting the tail: if the cause is a stale session id, the retry heals it; if a cap, the retry is cheap and still fails cleanly.
4. Whatever the cause: the abort is the designed safe behavior (one warning, no retry today), so this is about queue completeness, not stability.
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

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
CLOSED with live-proven root cause (worker dispatch, worktree jf1013-wt, merged): the tail append rode QUEUE_UPDATE+items, which is the queueing protocol's UPDATE-existing-items-by-itemId message; the append message is QUEUE_INSERT (Google's QueueInsertRequestData: items carry NO itemId, absent insertBefore = append, absent currentItemId = playing item untouched; pychromecast's enqueue shape). The DMR tolerates the wrong message for a variable number of pages (10 then 20 in production; page 1 then refusal in the probe) before INVALID_REQUEST/INVALID_PARAMS; the SAME refused page was accepted immediately as QUEUE_INSERT on the SAME session (the discriminating probe from minix, /tmp/jf1013_probe.py on both hosts, one ~20s audible session with verified idle state before and after). Second latent defect fixed by the same change: inserted items carried autoplay:false, which stalls the queue at the first tail item (QueueItem.autoplay = play when current). The mediaSessionId is STABLE across per-request connections (probed end to end): the stale-session hypothesis refuted, no retry added, the one-warning abort contract kept and pinned. Review round on the merge: /simplify CLEAN all angles; code-review high applied (N1 gone-session test pin, N4 one-warning Single assert, N5 AckChannel doc, N6 aborted-page-may-have-been-applied warning wording, P1 INVALID_REQUEST joins the failOnEmptyStatus abort class, plus the worker's own observation failOnEmptyStatus on the insert path) and deferred-with-note P2 (requestId ack correlation, a larger reader change). dotnet test 6979/6979 both TFMs. Deployed to minix (assembly loaded 20:03:04, config intact, CastEnabled on). Optional device confirmation pending: one artist play left playing should now hold the whole queue (the probe already validated 20 consecutive QUEUE_INSERT tracks live).
<!-- SECTION:FINAL_SUMMARY:END -->
