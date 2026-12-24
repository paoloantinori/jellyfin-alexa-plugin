---
id: JF-1014
title: >-
  Cast target selection: named targets in config (config-first) and optionally a
  voice speaker slot ("suona X in cucina")
status: Done
assignee: []
created_date: '2026-12-08 17:55'
updated_date: '2026-12-09 22:10'
labels:
  - cast
  - feature
dependencies: []
references:
  - claudedocs/spike_chromecast-cast-arm_2026-12-08.md
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Maintainer request, 2026-12-08 (after the JF-1012 device round): "questo test che stiamo facendo sul Nest, idealmente dovrebbe anche funzionare su altri device, quindi almeno nella config, se non nel modello vocale, dovrebbe essere una maniera per selezionare il target".

Current state: the config already supports MULTIPLE per-device bindings (each Echo -> one host+kind, the cast UI adds rows freely), so N Echos can drive N receivers today. What does NOT exist is choosing the target AT REQUEST TIME: the binding is per-Echo-device, so one Echo always casts to its one bound speaker.

Design directions to evaluate (maintainer names config-first, voice-model optional):
1. CONFIG-FIRST (cheapest, no model change): a per-plugin-user DEFAULT target + per-Echo override already covers "the kitchen Echo goes to the kitchen Nest, my Flex follows my default"; plus a config list of NAMED targets (label -> host+kind) that the next layer can reference. This is mostly a config-shape extension (a named-targets list) the existing binding rows point at.
2. VOICE-MODEL: a {speaker}/{room} slot on the play intents ("suona X in cucina") resolving against the named targets (a custom slot seeded from config, the catalog/dynamic-entities machinery already exists); the unslotted form keeps the binding default. This touches interaction models in all 17 locales: ONLY if the maintainer opts in after seeing the config layer work.
3. The mDNS/discovery question is settled OUT (the spike verdict: no mDNS, hosts from config).

Device-test reality from today's rounds: two Nest-type receivers would both work through the same per-receiver firewall-rule pattern (the backup_routers lane adds one narrow rule per new receiver host, evidence-based, the zai-br precedent).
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
Implemented by a dispatched worker (worktree jf1014-wt, merged + review round by the orchestrator) per the decided design (option c, zero breaking change): named cast targets (CastTargets: name/host/kind/label) + global DefaultCastTarget + per-user override, resolved by the ONE core on PluginConfiguration (device row > user default > global default > nothing; an unknown name at the applying tier is TERMINAL, never a different speaker: casting to a different room than configured is worse than not casting), served to BOTH cast seams (launch + transport) through the dispatcher wrapper that returns binding+matched-target (literally one resolution site after the simplify round). PATCH validation (scheme-bearing host, duplicate names, unknown kind, unknown default, payload-scope atomicity with all checks before any mutation, and a CastTargets-only PATCH that would strand the default 400s); config UI: named-targets table + default selector (case-insensitive restore), binding rows byte-identical. Gates: /simplify 4 angles (applied: tier hoist, one resolution site, UI text softened; deferred-with-note: two config.html refactors) + code-review high (applied: A1 payload-scope atomicity, N2 case-insensitive UI, N3 unknown kind, N4 stale comments, N5 stranded default; all findings landed); dotnet build -warnaserror 0/0, dotnet test 6996/6996 both TFMs (+17 tests: resolver order incl. the unknown-user-name-not-global pin, XmlSerializer round-trips, PATCH rejections, dispatcher default-tier reaching the target). Deployed to minix (assembly loaded 23:09:41, config intact). Follow-up filed: JF-1015 (the per-user override's setter surface: user-skills PATCH + UI dropdown; today XML-only, the UI says so). The voice slot ("suona X in cucina") remains a deliberate future opt-in for the maintainer. gate-exempt markers: none needed; the gates ran in this session (see commits).
<!-- SECTION:FINAL_SUMMARY:END -->
