---
id: JF-1015
title: >-
  Per-user default cast target setter surface: user-skills PATCH field + config
  UI dropdown (JF-1014 follow-up)
status: Done
assignee: []
created_date: '2026-12-09 21:17'
updated_date: '2026-12-09 23:14'
labels:
  - cast
  - feature
dependencies: []
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Follow-up flagged by the JF-1014 worker (decision 2, 2026-12-09): the per-user User.DefaultCastTarget override is honored by the resolver and fully tested, but has NO setter surface: neither the user-skills PATCH endpoint (Controller/ConfigurationController.cs, the alexaskill/api/user-skills/{userId} route family) nor a per-user control in config.html exposes it, so today it is settable only by hand-editing the on-disk plugin XML. Complete the feature: a PATCH field on the user-skills route (nullable string, empty clears to the global default, validate the name against CastTargets exactly like the global PATCH block: unknown name rejected with a 400, mirroring how other per-user overrides like VideoAppForAudio flow) and a per-user default-target dropdown in the config UI's user table (options: none + the named targets). Small, self-contained; lands after JF-1014's merge round.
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
Closed by a dispatched worker (commit c76e0301) + the orchestrator's review round. The per-user DefaultCastTarget setter surface: the user-skills PATCH leg (empty/null clears to the global default, unknown name 400s naming the value AND the route, validated against the STORED CastTargets via the one FindCastTargetByName compare), and the per-user dropdown in the config UI's user panel (saved users only per JF-371, one shared options builder with the global selector, the JF-372 undefined-omits-key save shape so a missing control never silently clears). Gates: /simplify 4 angles (reuse+simplification CLEAN with two motivated below-bar skips; the efficiency+altitude angle caught a REAL BUG: the option-less-select restore no-op that made every panel Save wipe the stored override, fixed via the builder's previousOverride parameter) + code-review high (applied: A1 per-user selects seed from COMMITTED names captured at load and re-captured after save, never the dirty table, so a half-typed rename cannot clear valid overrides; A2 the CastTargets stranding guard now covers PER-USER references with a 400 naming the user(s); P3 the leg's validation hoisted above every mutating block). dotnet build -warnaserror 0/0, dotnet test 7001/7001 both TFMs (+5 tests: the worker's 4 + the A2 stranding pin). Deployed to minix (assembly 00:14:11, zero startup errors, the served config page carries the new dropdown, verified). The JF-1014 UI note reverted: the per-user default now has its full surface.
<!-- SECTION:FINAL_SUMMARY:END -->
