---
id: JF-1008
title: >-
  Album resume inert on the real flat AudioPlayer path (device-found): no
  position source feeds the three resume gates; restart-from-zero on album
  re-ask
status: To Do
assignee: []
created_date: '2026-12-07 17:43'
updated_date: '2026-12-07 20:43'
labels: []
dependencies: []
references:
  - backlog/tasks/jf-923.1 - Port-AlbumResumeEnabled-*.md
priority: high
ordinal: 2900
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
DEVICE-FOUND BUG (2026-12-07 18:41, the maintainer's album-resume device test, corr 2cec4a50): JF-923.1's AlbumResumeEnabled did NOT resume on the real device. The album re-ask ('suona l'album the best and the B sides') after ~45s of playback + stop returned offsetInMilliseconds:0, progressValue:0, fresh |launch:4: restart from zero. The ResumeIntent path DID resume (44.5s, device-reported AudioPlayer context offset: a different mechanism, working).

ROOT CAUSE (hypothesis, code-grounded, verify first): the feature's three resume gates read positions that never exist on the flat AudioPlayer album path: (1) FindResumeTrackIndex scans Jellyfin per-track UserData, but nothing writes UserData for these plays: Jellyfin cannot know the position of a static stream fetch (only the Echo knows, reporting offsets to US in AudioPlayer events), and the plugin does not forward those offsets to Jellyfin as PlaybackProgress; (2) the JF-625 tracker arm applies only in seek mode (VideoApp/NativeControlsForAudio), not the flat path this test used; (3) the JF-694 write gate deliberately never records plain songs/album tracks (they would poison live reads: CLAUDE.md). Net: the unit tests passed with MOCKED UserData, but on the common real path there is NO position source, so the feature is inert.

FIX DIRECTIONS to evaluate (pick per the missed-one rule, with the JF-694 poisoning constraint front and center): (a) feed the AudioPlayer event offsets (PlaybackStarted/NearlyFinished/Stopped carry offsetInMilliseconds) into the album-resume source for the PLAYING device (the same device-derived offset the ResumeIntent already uses successfully), scoped so it cannot poison the JF-694 gates (a separate album-resume key, or reuse the JF-625 tracker under the album key which the write gate already owns for seek mode: the JF-694 gate records a Folder under its own id for multi-chapter concat AND the JF-625 album concat: check whether extending the SAME keyed record to flat album plays violates the 'plain songs never recorded' rule: albums already record in seek mode via the same key); (b) forward progress to Jellyfin UserData for album plays (heavier, touches the poisoning constraint). (a) is the likely right depth: the position source exists (device events), it is just not connected to the album path's read.

VERIFY FIRST: reproduce the device sequence in a test with the REAL production path (no mocked UserData): play album, simulate the AudioPlayer event stream with offsets, re-ask, assert the resume. The current suite cannot catch this class (it mocks the very data source that is missing in production).

Also record: the resume UX gap is partially covered by 'riprendi' (ResumeIntent, device offset), but only while the AudioPlayer context retains the item; a fresh session ('suona l'album X' the next day) restarts from zero today.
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
2026-12-07 21:41 LANDED and DEPLOYED: branch jf-1008-album-resume-source (52d7964f), merged, DLL deployed (assembly loaded 21:41:33, config survived). REPRO EVIDENCE: AlbumResumeFlatPathTests drives the REAL handler/event/re-ask path with device-reported offsets and NO fabricated UserData: 3 red before (Expected 45000 / Actual 0: exactly the device observation), 8/8 green after. KEY-SCOPE DECISION: the tracker-key extension was REJECTED with evidence (the JF-860 identity-less poison vector; RecordPositionProgress's own doc bans non-fetch album-key writes) and the fix wires the READER to the existing event-fed durable per-device ItemPositions store (stored tier first, UserData fallback: the audiobook head's JF-791 shape). Review-round additions: the PlaybackFinished resurrection guard (DeviceQueueManager.ClearStoredPosition), the HasAnyStoredPosition album valve, the JF-565 clamp. Suite 6903/6903 both TFMs; poisoning invariant pinned (zero tracker marks from the flat path). ONE pre-existing pin updated (the JF-805 deep-progress confirm now asserts offset 60000: JF-1008 supersedes the queue-starting offset-0 contract on the flat route). DEVICE VERIFICATION PENDING (the maintainer's re-ask round on the Flex); recorded follow-ups in the commit message: the seek route's cold-tracker in-track offset, and the cross-device re-ask relying on the UserData fallback.
<!-- SECTION:NOTES:END -->
