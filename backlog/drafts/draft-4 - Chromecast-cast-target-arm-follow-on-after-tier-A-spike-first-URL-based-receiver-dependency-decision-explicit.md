---
id: DRAFT-4
title: >-
  Chromecast cast-target arm (follow-on after tier A): spike first, URL-based
  receiver, dependency decision explicit
status: Draft
assignee: []
created_date: '2026-12-04 17:36'
labels: []
dependencies: []
references:
  - claudedocs/research_cast-platforms_2026-12-04.md
  - claudedocs/assessment_fork-jf43_2026-12-04.md
parent_task_id: '923'
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Parent: JF-923 charter v2. DRAFT: this is a follow-on AFTER cast tier A (JF-923.5) ships and is device-proven; nothing here blocks or extends tier A.

Maintainer preference, 2026-12-04 (verbatim intent): "per il supporto degli altri device, forse mi interessano di piu' chromecast e airplay che altro". Research basis (claudedocs/research_cast-platforms_2026-12-04.md): Chromecast = CASTV2 over TLS :8009, protobuf envelope + JSON payload, mDNS discovery; the Default Media Receiver plays plain HTTP URLs (precedents: pychromecast, OwnTone, VLC); receiver-side queues are documented. Architecturally the CLOSEST arm to the Sonos cast: hand the speaker an HTTP stream URL, it plays; no byte streaming by the sender.

Open questions a spike must answer before any commitment:
1. Protocol client options in .NET with a dated source each: hand-rolled CASTV2 protobuf+mDNS (zero-dep feasibility; protobuf wire format by hand), vs an existing library (name, license, maintenance state, transitive deps). The zero-new-NuGet value is a project norm; relaxing it for an isolated module is a MAINTAINER decision to surface with a concrete recommendation, not to assume.
2. Queue semantics on the receiver: can the Default Media Receiver (or a custom receiver app, which needs a Google Cast SDK developer registration, 5 USD one-off per public sources, verify) hold a queue of our stream URLs and give next/previous natively, or does the controller drive transitions (the exact limitation the Sonos queue avoids)?
3. Voice control shape: on a Chromecast-with-Alexa? that combination barely exists; realistically the user casts from an Echo request and transport goes through our skill or the TV remote: define which commands must work before calling it usable.
4. Latency and error budget: mDNS discovery + CONNECT + LOAD versus the Alexa response window.

AIRPLAY is deliberately NOT this task: per the research it is the hardest arm (AirPlay 2 requires MFi authentication and the sender STREAMS AUDIO BYTES, so our plugin would become an audio proxy/transcoder; L/XL estimate; a single .NET precedent, single-source). Reopen only if the maintainer accepts that architecture cost explicitly.

Scope guard: this task produces a SPIKE REPORT first (answers + recommendation + go/no-go inputs); implementation is a separate task gated on the maintainer reading the spike.

2026-12-08 UPDATE (FINAL): the spike is COMPLETE and the live probe PASSED. Report at claudedocs/spike_chromecast-cast-arm_2026-12-08.md; this section supersedes the intermediate note that followed. Headline: the household receiver (Kitchen speaker, Nest Mini, 192.168.21.149:8009) REFUSES TCP from bird and minix but ACCEPTS from the HA host on the same 20.x segment (TLS 0.06s, CASTV2 alive to PONG): the gate is a firewall rule minix -> 21.x :8009 (backup_routers lane, maintainer decision), not code. Library verdict: SharpCaster 3.0.0 (MIT, net9.0+netstandard2.0, deps Google.Protobuf/Zeroconf/MEDI) is the only credible .NET path; every alternative is stale or copyleft. The DMR supports receiver-side queues (one queueLoad, receiver auto-advances, survives sender disconnect, NEXT/PREVIOUS from the remote). Custom receiver app: skip. Probe verdict (from minix, across the approved firewall rule zai-br applied narrow and backup-first): LAUNCH accepted from a non-Google sender, transportId in 0.11s, QUEUE_LOAD -> MEDIA_STATUS 0.07s (fable's ~3s stop condition passed by 40x), the receiver fetched and PLAYED the public signed stream URL (~4.2s to PLAYING), cleanup verified (status=[] after STOP). Library verdict (Fable peer, maintainer-referred): hand-rolled RESTRICTED (no mDNS, no long-lived session; heartbeat PONG and a read-loop that exits on the awaited event are required; CastMessage is one 6-field message, ~60 lines of C# byte-testable against the probe). Two implementation-critical facts the target MUST carry: (1) a cast-specific SHORT-TTL token, never the user-facing 10h token (MEDIA_STATUS exposes media.contentId verbatim to any LAN sender, confirmed live); (2) the firewall rule is per-receiver narrow (minix -> 192.168.21.149 :8009), additional Cast devices need per-device rules in the backup_routers lane. This draft stays Draft: the implementation task is gated on the maintainer reading the spike report.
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
