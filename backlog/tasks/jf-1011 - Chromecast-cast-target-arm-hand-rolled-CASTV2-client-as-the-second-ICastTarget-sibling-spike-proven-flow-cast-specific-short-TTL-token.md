---
id: JF-1011
title: >-
  Chromecast cast-target arm: hand-rolled CASTV2 client as the second
  ICastTarget sibling (spike-proven flow), cast-specific short-TTL token
status: Done
assignee: []
created_date: '2026-12-08 11:27'
updated_date: '2026-12-08 16:19'
labels:
  - cast
  - feature
dependencies: []
references:
  - claudedocs/spike_chromecast-cast-arm_2026-12-08.md
  - claudedocs/design_cast-tierA_2026-12-05.md
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Promoted from DRAFT-4 (the maintainer's go, 2026-12-08, after reading the spike report claudedocs/spike_chromecast-cast-arm_2026-12-08.md). Scope: the Chromecast arm as the second ICastTarget sibling of SonosCastTarget, hand-rolled RESTRICTED per Fable's verdict (no SharpCaster, no mDNS, no long-lived session, no heartbeat manager beyond answering PING with PONG during the short launch window), default-off, off the main execution path, exactly like tier A.

Live-proven facts the implementation must honor (spike v3 from minix, 2026-12-08):
- The flow: TLS connect :8009, CONNECT receiver-0, LAUNCH CC1AD845, read RECEIVER_STATUS for transportId (0.11s measured), virtual CONNECT to transportId, QUEUE_LOAD with the whole queue (MEDIA_STATUS ack 0.07s measured), await playerState, STOP on demand per-request (new connection: GET_STATUS receiver, GET_STATUS media for mediaSessionId, STOP), CLOSE. Socket close after each launch; the receiver queue survives disconnect.
- The receiver PINGs on the heartbeat namespace after ~5s and closes the connection if no PONG: the client MUST answer PINGs while waiting.
- The CastMessage protobuf is one message, six fields (1 protocol_version varint, 2 source_id string, 3 destination_id string, 4 namespace string, 5 payload_type varint 0, 6 payload_utf8 string), framed by a 4-byte big-endian length; the v3 probe Python (byte-verified live) is the reference for the C# codec and its tests.
- MANDATORY security element (spike fact d): a cast-specific SHORT-TTL token minted for the cast URL, never the user-facing 10h StreamTokenSecret token: MEDIA_STATUS broadcasts media.contentId verbatim to every LAN sender. Check StreamTokenHelper for a TTL-parameterized mint; add one if absent.
- Device host from configuration (like Sonos): no mDNS (multicast does not cross the 20.x to 21.x boundary anyway, and the plugin runs containerized).
- Firewall reality: the household rule is per-receiver narrow (minix to 192.168.21.149 :8009); the config UI should make clear a host that is unreachable fails the launch cleanly (CastOutcome error, not a hang; bound the whole flow by the existing RetryAsync/CTS budget so an unreachable host cannot blow the Alexa window).

Out of scope: stay-connected mirroring of receiver state (Fable would revisit the library question there), multi-device grouping, voice transport words beyond what tier A already does.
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
2026-12-08 /simplify round (4 angles, all applied): the ALTITUDE angle caught TWO real bugs in the first cut, both the copied-Sonos-mechanism class: (1) the tail seeded itself with Tracks.Skip(1), the Sonos premise (Sonos loads only Tracks[0] at launch as a SOAP-budget workaround) which this arm lacks (the launch QUEUE_LOADs the WHOLE batch), so tracks 2..N would have been enqueued TWICE; fixed (tail drains FetchMore pages only) and pinned by TryLaunch_NoFetchMore_NeverSendsAQueueUpdate plus the strengthened overflow test. (2) the tail insert did not hold the host mutex with a generation recheck under it, so a stale page could append into a NEWER cast's media session between the loop-top check and the insert; fixed with InsertOnePageAsync mirroring the Sonos AppendOneAsync shape.

2026-12-08 CROSS-ARM BEHAVIOR CHANGE to name at the next changelog: the CastTokenTtl 2h tightening applies to BOTH cast arms (the Sonos arm's queue replay window drops from the design-section-6 accepted 10h residual to 2h); correct direction (both arms hand token-bearing URLs to queues the sender no longer controls), but it is a Sonos-side change shipped by this task.

2026-12-08 residuals named by the review, deliberately not acted on: (a) PONGs are only answered while a ReadAsync is pending, so a launch that ever sat >5s without reading would still die (bounded today by sub-second measured steps, the 2s budget, per-request connections); (b) the config PATCH validates cast hosts of ALL kinds through SonosCastTarget.IsSchemeBearingHost, an arm-neutral rule living on one arm's class (hoist question deferred to the third arm, same as the per-host mutex/generation hoist per the JF-927 two-arm rule); (c) no dispatcher test drives TWO registered targets with a chromecast binding end-to-end (each arm's Matches is tested directly; the pick is FirstOrDefault over disjoint match sets); (d) the DialTarget IPv6 bracketing mirrors ControlBase but the shared ParseHostPort hoist defers to the third arm.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
DEVICE-PROVEN end-to-end on the maintainer's household, 2026-12-08 17:15 (the real Alexa pipeline, not the simulator, which cannot drive the cast seam by construction): the maintainer's fresh artist play on the bound Flex ('suona la musica di radiohead', offset 0) hit the cast seam and the log reads 'Chromecast cast: playback accepted on 192.168.21.149 in 311 ms, media session 1, 5 track(s) queued' + 'Cast: launched ... the play directive never reached the device'; the Flex stayed silent and spoke the confirmation, the music played on the Kitchen Nest Mini; the background tail inserted 10 more tracks (the progressive queue's continuation pages via FetchMore) before one page's QUEUE_UPDATE was refused with INVALID_REQUEST (see JF-1013). The launch batch, the short-TTL token, the confirmation swap, and the tail's per-request inserts all lived at once. Gates: /simplify 4-angle battery (12 findings applied, 2 of them the altitude round's real bugs: the Sonos-premise double-enqueue and the mutex/generation race, both fixed and test-pinned); code-review high (A1-A9 all applied: bounded writes, header-first length bound, insert ack, app-gone abort, spin guard, unsigned length, direct-span decode, port validation, the TTL pin test); dotnet build -c Release -warnaserror 0/0 both TFMs; dotnet test 6967/6967 both TFMs (28 new tests). Deployed to minix (assembly 1.5.0.0 loaded 17:04:15, config survived). Follow-ups filed: JF-1012 (cast transport commands: the maintainer's pause ARRIVED as PauseIntent on the bound Flex but our handler stops only the Echo's empty AudioPlayer, so the Nest kept playing and could not be stopped by voice; the per-request GET_STATUS+STOP shape is the prescribed fix) and JF-1013 (the tail insert INVALID_REQUEST after 10 successful pages) plus the resume-offset interaction decision (JF-1008's flat album resume always wins over the cast binding on a re-asked album: offset!=0 is a documented cast miss; recorded in JF-1012's notes as the decision item). CastEnabled left OFF in the household config after the test round until JF-1012 lands (a cast that cannot be stopped by voice is not a safe daily default).
<!-- SECTION:FINAL_SUMMARY:END -->
