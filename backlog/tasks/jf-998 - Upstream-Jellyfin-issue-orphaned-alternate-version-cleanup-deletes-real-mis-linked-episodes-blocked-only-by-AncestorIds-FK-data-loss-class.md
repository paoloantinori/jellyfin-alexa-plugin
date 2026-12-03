---
id: JF-998
title: >-
  Upstream Jellyfin issue: orphaned alternate-version cleanup deletes real
  mis-linked episodes, blocked only by AncestorIds FK (data-loss class)
status: Done
assignee: []
created_date: '2026-11-30 19:24'
updated_date: '2026-12-01 23:45'
labels:
  - upstream
  - bug
  - research
dependencies: []
references:
  - 'https://github.com/jellyfin/jellyfin/issues/18524'
  - 'https://github.com/jellyfin/jellyfin/issues/18740'
  - 'https://github.com/jellyfin/jellyfin/pull/18091'
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed 2026-11-30 from the maintainer's question on the 20:16:39 Jellyfin-core error cluster observed on the production 12.4.0 box (ERR EntityFrameworkCore/ProviderManager during a Season 2026 podcast-folder refresh). Investigation completed the same turn; the contribution decision is the maintainer's (outward action), the evidence is ready.
CAUSAL CHAIN (all links evidenced from the live DB at /config/data/data/jellyfin.db + master source):
1. NINE unrelated podcast episode rows (Il Golfo Persico, Ulf Kristersson, Sarkozy, ...) carry OwnerId=EB8B3D31 (the Pedro Sanchez episode) in BaseItems, i.e. a mis-resolution wrote alternate-version links between ordinary sibling .strm episodes in the same folder (the closed #18374 grouping-bug class; its cleanup left poisoned links behind).
2. The refresh of the parent video computed 1 orphaned LocalAlternateVersion (ItemPersistenceService, the log line "Deleting 1 orphaned LocalAlternateVersion items for video...").
3. The cleanup RemoveRange + SaveChanges issues DELETE FROM BaseItems WHERE Id=<child> WITHOUT clearing dependents; the child carries 5 AncestorIds rows (checked: UserData/Chapters/TrickplayInfos/MediaSegments all 0 for the child; AncestorIds=5) and the AncestorIds FK rejects the delete (SQLite Error 19).
4. The whole SaveChanges aborts, the item refresh fails. The failure will recur every time the links change while the poisoned rows exist.
CRITICAL FRAMING for the report: the FK failure is accidentally PROTECTING real episodes from deletion. The cleanup treats wrongly-linked real items as deletable orphans; without FK enforcement (e.g. the #18091 PR makes enforcement consistent across installs) the same flow would DELETE 9 real episodes. That data-loss class is the headline, the FK error is the symptom.
UPSTREAM STATE (checked 2026-11-30): master HEAD @ ItemPersistenceService carries the same cleanup code unchanged (no FK handling); the FK family is open and active (#18787 INSERT shape, #18524 DeleteItem shape, #18740/#18741 trailer INSERT shape+fix PR, #18091 Enforce database integrity: declares TrickplayInfos/MediaSegments CASCADE + PRAGMA foreign_keys=ON). OUR SHAPE IS DISTINCT from all of them (cleanup DELETE blocked by the child's own AncestorIds rows) but belongs to the family; the new issue must cross-reference #18374 and the family.
PLAN: (1) maintainer go; (2) file the issue on jellyfin/jellyfin with the causal chain, the exact stack, the DB evidence, the data-loss framing, cross-refs (gh-duplicate-gate re-verified at filing time, unslop gate on the text, first-person); (3) optional follow-up: check whether a poisoned-rows scrub query belongs in #18091's migration; (4) PR only if maintainers ask (core build env is heavier).
LOCAL NOTE: the 9 poisoned rows can be scrubbed locally after the upstream issue is filed (or before, by hand via sqlite on a backup copy), to un-poison the podcast season refresh; the maintainer decides (data-file surgery on the live library DB).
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
["PUBLISHED 2026-11-30: the update comment on jellyfin/jellyfin#17988 (https://github.com/jellyfin/jellyfin/issues/17988#issuecomment-7291655781) plus a follow-up addendum cross-referencing #18706 and #18081 (https://github.com/jellyfin/jellyfin/issues/17988#issuecomment-7291688301), and the issue title edited to \"Same-date episodes in one folder are grouped as alternate versions of one episode, and the orphaned-LocalAlternateVersion cleanup then deletes real items\". The writer mechanism was pinned EMPIRICALLY before posting (the maintainer refused the unverified hypothesis): clean official 12.4.0 container, tvshows library, Series/Season 2026 with three same-date .strm files -> B and C became alternate versions of A (OwnerId + PrimaryVersionId + LinkedChildren written); a fourth same-date file grouped on rescan; the same files in a no-collection-type library did NOT group. Code anchor: MovieResolver.ResolveMultipleInternal, the tvshows branch calls ResolveVideos<Episode>(..., supportMultiEditions: true, ...) with NO Series guard (the guard exists only in the null branch). GATES passed: gh-duplicate-gate (fresh research rounds before each post), gh-unslop-gate (audits declared in-transcript). REMAINING: (1) the maintainer's reply on the thread (the guard question: cleanup-side vs #18295); (2) LOCAL scrub decision for the 9 poisoned rows on the production DB (data-file surgery on a backup copy; still pending); (3) repro artifacts: container jf-repro on port 18096 still up, teardown pending maintainer confirmation."]

LOCAL SCRUB EXECUTED 2026-12-01 21:18 (maintainer's explicit go): backup first (/home/pantinor/jellyfin.db.pre-scrub-20261201.bak, 192MB, WAL-safe .backup), Jellyfin stopped, surgery in a transaction with foreign_keys=ON: 118 episode LocalAlternateVersion links deleted (UPPER(ChildId) join, case-normalized) and 120 episode rows' OwnerId+PrimaryVersionId cleared; the 51 remaining version links all point at Audio items (legit song versions, preserved) and the Trailer extras ownership untouched. Integrity check ok. Post-restart: config intact, plugin + genre index reloaded, ZERO FK/orphaned/Error-refreshing events since 21:19 (the day's earlier 49 were all pre-scrub). CAVEAT: the WRITER bug is still live upstream (same-date grouping on the tvshows path): tomorrow's same-date podcast sync can regenerate links, so the scrub may need repeating until #17988 is fixed upstream; the backup remains for rollback.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
Delivered in full: the upstream thread on jellyfin/jellyfin#17988 (title edited + two comments: the full mechanism comment https://github.com/jellyfin/jellyfin/issues/17988#issuecomment-7291655781 and the #18706/#18081 cross-ref addendum ...830 1), with the writer pinned EMPIRICALLY (clean-container repro: tvshows + same-date .strm siblings group as versions; MovieResolver tvshows branch has no Series guard), the delete-side data loss proven for the 3 no-second-parent rows, and the LOCAL SCRUB executed on production (2026-12-01 21:18, backup kept, zero post-scrub FK events). Passive from here: volunteer replies on the thread; any follow-up becomes a new task when someone answers. gate-exempt: no repo code or configuration changed by this task (upstream GitHub thread + production DB surgery + investigation only; the GitHub posts passed the repo's gh gates in-transcript).
<!-- SECTION:FINAL_SUMMARY:END -->
