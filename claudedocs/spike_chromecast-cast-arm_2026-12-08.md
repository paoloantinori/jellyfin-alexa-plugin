# Spike report: Chromecast cast-target arm (DRAFT-4)

Date: 2026-12-08. Status: COMPLETE (live probe done, survey done). Scope: answers the four open questions of DRAFT-4 and produces go/no-go inputs. Implementation is a separate task, gated on the maintainer reading this. AirPlay is out of scope per the draft (MFi + sender-streams-bytes architecture, L/XL estimate).

## Network topology finding (FIRST-ORDER GO/NO-GO INPUT)

The household's only known Cast receiver is a Google Nest Mini, "Kitchen speaker", mDNS-advertised at 192.168.21.149:8009 (md=Google Nest Mini, id=1e5656cf07a366e5fc186fccba20da83; probed 2026-12-08 ~10:40 via avahi-browse on bird).

Probe matrix (2026-12-08, all Connection REFUSED = TCP RST, not timeout):

| source | TCP 8009 | TLS | CASTV2 |
|---|---|---|---|
| bird (Wi-Fi, 192.168.20.x) | REFUSED | - | - |
| minix 192.168.20.201 (where the plugin runs) | REFUSED | - | - |
| HA host 192.168.20.110 (homeassistant container, host network) | ACCEPTED | 0.06s, ECDHE-RSA-AES256-GCM-SHA384 | CONNECT ok, PING->PONG instant |

The refusal is therefore NOT a blanket cross-VLAN or 20.x block: the HA host rides the SAME 20.x segment and is accepted. The rejection is specific to the bird/minix sources, so it is a firewall rule or a device-side client restriction, and it is RESOLVABLE. The fix is a network decision, NOT a code change: allow minix -> 192.168.21.x :8009 (firewall changes live with the backup_routers lane; the maintainer decides).

Two more facts from the same probe round: (a) HA already has the speaker as media_player.googlehome4316 ("Kitchen speaker Google", area Kitchen) served by its Cast integration (config entry "Google Cast", source zeroconf, loaded): the same physical speaker is the household's announcement target today; (b) the GET_APP_AVAILABILITY query for CC1AD845 stayed SILENT on all valid probe runs (3 valid runs, one probe variant discarded for a framing bug in the peer's variant, disclosed by the peer): the transport is alive, the availability query needs sender-convention work (virtual connection to the app namespace / requestId handling, which pychromecast/SharpCaster implement) or the receiver filters unknown senders. Minor open protocol detail, not a blocker signal by itself.

This mirrors the October 2026 lesson class: playback features die on VLAN/firewall facts first, code second.

## Question 1: .NET client options (survey dated 2026-12-08, all sources opened by a research agent; report inline here)

The only credible .NET Cast sender library today is **SharpCaster 3.0.0**:

- NuGet `SharpCaster` 3.0.0, published 2025-08-29; TFMs net9.0 AND netstandard2.0 (covers our net9.0+net10.0 dual target). MIT license. Repo last commit 2025-09-03, no commits since (336 stars; single maintainer). [api.nuget.org registration for SharpCaster; api.github.com/repos/Tapanila/SharpCaster, seen 2026-12-08]
- Transitive dependencies: Google.Protobuf >= 3.32.0, System.Text.Json 9.0.8, Microsoft.Extensions.DependencyInjection/Logging.Abstractions 9.0.8, Zeroconf 3.7.16, Microsoft.CSharp 4.7.0. NO Grpc. [NuGet nuspec, 2026-12-08]
- README advertises full queue support (QueueLoadAsync/QueueNextAsync/QueuePrevAsync/QueueGetItemIdsAsync) and Native AOT.

The rest of the NuGet landscape is stale: "GoogleCast" 1.7.0 (kakone, NOT vaniaorl) is 2021-04-18 vintage, repo dead since 2023-12, AGPL-3.0/copyleft (a serious license problem for a plugin), depends on protobuf-net. A fork "GoogleCastIP 1.9.0" is tiny. Nothing else maintained. [NuGet + GitHub searches, 2026-12-08]

Hand-rolled zero-dep feasibility (the project norm): the CASTV2 frame is small (4-byte length + protobuf envelope + JSON payload) and a minimal handshake probe was hand-written in ~100 lines of Python for this spike (temp file, protocol-verified shape: fields 1 protocol_version, 2 source_id, 3 destination_id, 4 namespace, 5 payload_type, 6 payload_utf8). The parts that push hand-rolling from M to L: mDNS discovery with TXT parsing (Zeroconf-equivalent), the MEDIA namespace message set including queueLoad/queueUpdate, heartbeat cadence, and TLS session management. The Sonos tier A hand-rolled SOAP precedent shows the project CAN absorb this, but CastV2 is strictly more wire than AVTransport (protobuf + long-lived TLS session + heartbeat vs request/response HTTP).

Cost comparison for the maintainer decision (the zero-new-NuGet norm is theirs to relax):
- SharpCaster path: +1 NuGet (+4 transitive), MIT, recently maintained; CastTarget implementation shrinks to library calls.
- Hand-rolled path: 0 deps, but a protobuf encoder, an mDNS client, and a session manager to own forever; M-L effort vs the Sonos target's L.

## Question 2: receiver-side queue semantics (Google docs opened 2026-12-08)

YES, the Default Media Receiver (CC1AD845) supports real receiver-side audio queues:

- The receiver maintains the queue and auto-advances; a single queueLoad can carry multiple MediaQueueItem with autoplay=true. [developers.google.com/cast/docs/android_sender/queueing, last updated 2026-11-19, opened 2026-12-08]
- NEXT/PREVIOUS are emitted by physical/remote controls or any joined sender; the receiver advances autonomously, no per-track sender choreography. [docs/web_receiver/queueing, opened 2026-12-08]
- The queue survives sender disconnect and keeps playing until the last item finishes ("The receiver maintains a session for queue items until the last item completes playback..."). [android_sender/queueing, opened 2026-12-08]

This is BETTER than the Sonos tier A shape on this axis: Sonos needed the response-derived queue positions and the non-destructive reorder dance; the DMR takes the whole queue at LOAD time and runs it itself.

Caveats stated by Google itself: the DMR is documented as "useful for learning and very limited playback scenarios... not practical for receivers that require custom business logic, credentials, rights management, or analytics". For a personal plugin handing it tokenized HTTPS URLs, that caveat is acceptable, but it should be stated: we are building on the receiver Google calls non-production. HTTP (non-TLS) URL support on the DMR is NOT documented officially (community reports only; NOT_FOUND in the opened docs). Our stream URLs are already HTTPS with signed tokens, so this does not bite us.

## Question 3: voice control shape (analysis + our own platform knowledge)

The realistic combination is: Echo hears the request -> our skill responds -> the DMR on the Cast device plays. What happens AFTER playback starts is constrained by the same platform rules that shaped the Sonos arm and the CLAUDE.md stop-routing reference:

- During AudioPlayer playback the bare "stop/pause" routes to the MOST-RECENTLY-PLAYING skill on the ECHO. If our skill never started AudioPlayer playback on the Echo itself (it handed the stream to the DMR), the Echo has no AudioPlayer context for us, so bare transport words go to whatever the Echo thinks is playing: nothing. The same question the Sonos arm had to answer.
- The Sonos tier A design handles this by having the skill ALSO keep command reach (the cast happens at play time; pause/stop reach the target through our endpoints when the requests DO arrive). On Chromecast the equivalent surface is the MEDIA namespace (pause/seek/queueUpdate from a joined sender) plus the cast device's own remote/app controls.
- Minimum usable set for a first arm (proposal, to confirm with the maintainer): play (request-driven cast works), stop (must work: sender MEDIA STOP on the same session we opened), pause/resume (sender MEDIA PAUSE/PLAY), next/previous (free from the receiver queue). Multi-room/handoff is explicitly out for tier A.
- The Nest Mini doubles as a Google Assistant speaker; its own assistant will fight over transport words locally. Not our problem to solve, but a UX fact to disclose.

## Question 4: latency and error budget

Budget: Alexa's ~8s response window (JF-358/JF-359 class) with our RetryAsync 6s per-call budget and the request-level CTS. The cast path adds: discovery (skip at request time: cache the receiver from config or mDNS at first use), TLS connect to 8009, CONNECT+LOAD round trips.

MEASURED (2026-12-08, HA host -> Kitchen speaker, the one currently-working path): TLS connect 0.06s on two runs; CONNECT + PING->PONG instantaneous. The only unmeasured hop is the LOAD acceptance (the availability query went unanswered, see the topology section). Working estimate labeled as such: LOAD accepted in 1-3s on LAN (pychromecast/HA community experience). Inside budget IF the queue is loaded in ONE call, which the DMR queue shape enables (one queueLoad, no per-track calls). The Sonos arm's per-call HTTP dance is heavier than this.

## Recommendation (go/no-go inputs for the maintainer)

1. GATE FIRST, INFRASTRUCTURE, RESOLVABLE: the refusal is source-specific (bird and minix refused; the HA host on the same 20.x segment accepted, TLS 0.06s, CASTV2 alive to PONG). The needed change is a firewall rule minix -> 192.168.21.x :8009 (a backup_routers lane decision for the maintainer), NOT code. Until that rule exists, minix cannot drive the receiver and the arm cannot be tested from the plugin's real position.
2. IF the network gate opens: prefer SharpCaster over hand-rolling (MIT, one dep, queue support ready-made), behind the SAME ICastTarget seam tier A built; the Chromecast target becomes a sibling of SonosCastTarget, still off the main execution path, default-off flag shared with or parallel to CastEnabled.
3. Queue shape: one queueLoad with the full track list; receiver advances itself; sender only handles stop/pause/resume on request. This is architecturally cleaner than the Sonos arm.
4. Skip the custom receiver app entirely (registration cost unverified today, buys nothing for URL playback).
5. Disclose in any future release notes exactly what Google says about the DMR ("very limited playback scenarios", non-production) and the Google-Assistant-on-device overlap.

## Maintainer decision + peer consult verdict (2026-12-08)

Maintainer: (A) the firewall rule is APPROVED ("si può fare"), dispatched to the backup_routers lane; (B) the library choice was referred to the Fable peer ("è più bravo lui a giudicare").

Fable's verdict (delivered 2026-12-08, peer session fable/jellyfin-alexa-plugin; read the spike and the tier A seam before judging): **hand-rolled, RESTRICTED**. No SharpCaster, no mixed path. The reasoning, condensed:

- The real surface is smaller than the spike compared: tier A is launch-only (one TryLaunchAsync), and the DMR queue survives sender disconnect, so the target is open TLS, six messages (CONNECT receiver-0, QUEUE_LOAD, read RECEIVER_STATUS for the transportId, CONNECT to transportId, await MEDIA_STATUS/LOAD_FAILED), close. No mDNS (multicast does not cross 20.x->21.x and the device host is config anyway, exactly like the Sonos arm), no heartbeat, no long-lived session: stop/pause later are per-request (new connection, GET_STATUS chains), the same probe-on-demand shape fable recommended for Sonos. The protobuf is one message with six fields, roughly 60 lines of C#, byte-testable against the working Python probe. Estimate: smaller than SonosCastTarget.
- SharpCaster buys what is not needed (it is a stay-connected client) and costs where the project already paid: five more DLLs in both zips and build.yaml; the Refit/NU1904 precedent is exactly the kind of transitive burden to avoid repeating for six messages. Via C (library for protocol only) is rejected: NuGet does not split, so Protobuf/MEDI/Zeroconf all come along, summing both paths' costs. The MEDI 9.0.8 conflict risk on Jellyfin hosts fable rates LOW but explicitly UNVERIFIED (own memory, not evidence); the load-bearing risk in path A is Google.Protobuf shipping with the plugin. If A were chosen, plugin load on BOTH ABI lines is the mandatory first proof. With B the question disappears.
- Fable changes opinion if the requirement becomes a stay-connected sender (mirroring receiver state into Jellyfin progress, reacting to track-end events): there, a library pays for itself. Not tier A.

Four facts the report lacked, from fable, on which the judgment depends:
- (a) NOTHING has played yet: the LOAD is never measured, the 1-3s is a declared estimate. The riskiest unknown and it precedes the library question. Step 1 = extend the Python probe with a real QUEUE_LOAD of two items from the HA host and measure to MEDIA_STATUS; if it fails or exceeds ~3s, stop there and the library question never arises.
- (b) The GET_APP_AVAILABILITY silence probably has a mundane cause: that query lives on the RECEIVER namespace (urn:x-cast:com.google.cast.receiver) toward receiver-0 with a requestId; our probe sent it on the media namespace, so the silence is likely a probe error, not a sender filter. Unverified: the extended probe confirms it. Not needed for launch either way.
- (c) The REVERSE network direction: the report only treats minix -> 8009, but the Nest Mini is the one that FETCHES the stream: it must reach Jellyfin's URL from its segment and accept the certificate. If the URL is the public one it probably passes, but the extended probe tests it by construction (a playing MEDIA_STATUS proves the fetch worked end-to-end). A second network gate, not covered by the approved firewall rule.
- (d) The stream URL lands in MEDIA_STATUS, readable by any sender on the LAN: if it carries the signed Jellyfin token, the token is exposed to LAN peers. Same class of remark as the Sonos queue's. A design decision to make BEFORE implementation (short-TTL cast-specific token or other shape), not after.

Execution order (fable's, adopted): (1) extended probe with a real QUEUE_LOAD from the HA host, closing a, b, c together; (2) firewall rule minix (dispatched, in the backup_routers lane); (3) the C# hand-rolled target, device host from configuration, short session. If step 1 fails or exceeds ~3s, stop and the library question is moot.

## Step 1 result (2026-12-08, final): PASSED, the four facts are answered

The extended probe (v3, run from MINIX across the new firewall rule, the plugin's real network position) completed fable's full sequence: CONNECT receiver-0, LAUNCH CC1AD845, transportId from RECEIVER_STATUS, virtual CONNECT to the transportId, QUEUE_LOAD of two items, MEDIA_STATUS, STOP, CLOSE. Measured:

- TLS connect 0.03s; LAUNCH accepted (LAUNCH_STATUS USER_ALLOWED) and transportId delivered in 0.11s from a NON-Google sender.
- QUEUE_LOAD -> MEDIA_STATUS with mediaSessionId: **0.07s** (fable's stop condition was ~3s). playerState IDLE/buffering at acceptance, **PLAYING at ~4.2s** from TLS: the receiver FETCHED the public signed stream URL across the network and played it. Total flow to audio ~4.2s, nearly all receiver-side fetch/buffering; the Alexa response only needs LOAD acceptance, which is sub-second.
- Gate (c) passed by construction: the reverse network direction works (the Nest fetched jellyfin.casanande.mywire.org over HTTPS and played it).
- Cleanup verified: after STOP, a fresh GET_STATUS returns MEDIA_STATUS status=[] (no residual session, no residual audio; the DMR app stays running idle, which is the receiver's own lifecycle).
- Gate (b) resolved as fable predicted: on the receiver namespace the receiver ANSWERS (it returned INVALID_PARAMS to our simplified query from the HA-host probe; the exact query conventions are implementation detail, not a sender filter). On the media namespace it stays silent. The launch flow does not need availability.
- Gate (a) answered: the launch path works and is FAST. The library question stands, and per fable's verdict the answer is hand-rolled restricted.
- Gate (d) CONFIRMED live: MEDIA_STATUS carries media.contentId verbatim, including the signed token, readable by any LAN sender. The token used in the probe was the item-scoped 10h token from the morning device test (expired naturally ~19:36). The C# target MUST NOT reuse the user-facing 10h token for cast: a cast-specific short-TTL token (or tokenless query-auth shape) is a mandatory design element for the implementation task.
- Heartbeat is REQUIRED even for launch-only: the receiver sends PING on the heartbeat namespace after ~5s and closes the socket if the sender does not answer PONG. Two probe instruments failed exactly on this and on a read-loop that kept reading past the transportId before the corrected v3 succeeded (each failure had a distinct identified cause; the corrected run succeeded first try). The C# target needs: one PONG responder and a read loop that exits on the event it waits for.

Residual open items for the implementation task, none blocking: the LAUNCH leaves the DMR app running idle (normal receiver lifecycle, times out by itself); GET_APP_AVAILABILITY conventions (INVALID_PARAMS on receiver-ns) are cosmetic; the firewall rule is minix-scoped to this one receiver, so additional Cast devices in the household need the rule extended (the backup_routers lane does it per device with evidence).

## Probe appendix

- HA-host probe (executed by the hassio peer session from the homeassistant container, host network, source 192.168.20.110; the peer read the probe script before running it, the script launches no media): TCP 8009 ACCEPTED; TLS connect 0.06s on both runs, cipher ECDHE-RSA-AES256-GCM-SHA384; CONNECT ok, PING->PONG instant on the heartbeat namespace. GET_APP_AVAILABILITY (CC1AD845, media namespace): silent on 3 valid runs across two script variants (the peer's first variant had a protobuf framing bug, length mismatch, receiver closed at 0.0s; that run was discarded and disclosed; the two runs of our script plus the corrected variant are the valid evidence).
- HA entity: media_player.googlehome4316, "Kitchen speaker Google", area Kitchen, served by the Cast integration (config entry "Google Cast", source zeroconf, loaded); the same speaker is the household's voice-announcement TTS target today.
- Hand-rolled probe scripts: /tmp/spike_castv2_probe.py (handshake) and /tmp/spike_castv2_probe2.py (extended: receiver-namespace availability, real QUEUE_LOAD, MEDIA_STATUS timing, immediate STOP; session temp, both carry the verified CastMessage field shape, fields 1/2/3/4/5/6).
- Probe matrix raw data: see the topology section table.
