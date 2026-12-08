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

## Probe appendix

- HA-host probe (executed by the hassio peer session from the homeassistant container, host network, source 192.168.20.110; the peer read the probe script before running it, the script launches no media): TCP 8009 ACCEPTED; TLS connect 0.06s on both runs, cipher ECDHE-RSA-AES256-GCM-SHA384; CONNECT ok, PING->PONG instant on the heartbeat namespace. GET_APP_AVAILABILITY (CC1AD845, media namespace): silent on 3 valid runs across two script variants (the peer's first variant had a protobuf framing bug, length mismatch, receiver closed at 0.0s; that run was discarded and disclosed; the two runs of our script plus the corrected variant are the valid evidence).
- HA entity: media_player.googlehome4316, "Kitchen speaker Google", area Kitchen, served by the Cast integration (config entry "Google Cast", source zeroconf, loaded); the same speaker is the household's voice-announcement TTS target today.
- Hand-rolled probe script: /tmp/spike_castv2_probe.py (session temp; the CastMessage field shape it encodes, fields 1/2/3/4/5/6, is the verified reference for any future hand-rolled arm).
- Probe matrix raw data: see the topology section table.
