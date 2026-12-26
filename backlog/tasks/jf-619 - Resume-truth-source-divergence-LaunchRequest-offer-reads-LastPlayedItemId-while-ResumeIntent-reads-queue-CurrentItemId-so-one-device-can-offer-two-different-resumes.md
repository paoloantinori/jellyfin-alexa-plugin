---
id: JF-619
title: >-
  Resume truth-source divergence: LaunchRequest offer reads LastPlayedItemId
  while ResumeIntent reads queue CurrentItemId, so one device can offer two
  different resumes
status: In Progress
assignee: []
created_date: '2026-09-22 16:21'
updated_date: '2026-12-26 19:45'
labels:
  - 'gate:device-round'
dependencies: []
references:
  - >-
    backlog/tasks/jf-617 -
    Resume-after-stop-DeviceQueue-fallback-unreachable-when-AudioPlayer-token-and-session-item-are-both-null-so-riprendi-one-shot-launches-stale-server-progress-item.md
priority: medium
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
From the JF-617 review round (2026-09-22, finding CONFIRMED): bare AMAZON.ResumeIntent (the hoisted DeviceQueue fallback) now prefers queue.CurrentItemId (written by AudioPlayer stop events), while the LaunchRequest resume offer and its YesIntent confirm seed exclusively from DeviceQueueManager.GetLastPlayedItemId + UserData (written by VideoApp launches via LastPlayedResponseInterceptor). Neither path reads the other's store. Concrete divergence: user stops music X on the Echo (CurrentItemId=X), later watches a VideoApp item M on the same device (LastPlayedItemId=M): opening the skill offers 'resume M' while saying 'riprendi' resumes X. Any freshness/ordering fix must be applied to both chains or they drift further; the fix should introduce one shared resolution helper (device-scoped, freshness-aware) rather than divergent inline reads. Related review context: the queue pointer has no aging/clearing on cross-client completion (only ClearQueue/FollowMe reset it), which is why the JF-617 hardening added the Played-elsewhere gate - the same discipline belongs in whatever shared resolver replaces both reads.

AUDIT UPDATE (2026-10-02): the CODE half is done and deployed (2026-09-22, commit 8bb5e511): the ONE shared resolver DeviceQueueManager.GetDeviceResumePointer (DeviceQueueManager.cs:291) consumed by LaunchRequestHandler (:119/:203) and ResumeIntentHandler (:193); pinned in PauseResumeStateTests and DeviceQueueManagerTests. CLOSE CONDITION: the device round confirms a single device no longer offers two different resumes.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A documented precedence order exists for the resume truth sources (device queue pointer vs LastPlayedItemId vs server progress) and every resume entry point applies the same order
- [ ] #2 The scenario 'AudioPlayer stop writes CurrentItemId=X, later VideoApp play writes LastPlayedItemId=M' yields the SAME resume target from LaunchRequest's offer and from bare AMAZON.ResumeIntent
- [ ] #3 Unit tests pin the cross-entry-point consistency on the above scenario
<!-- AC:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
2026-09-22 23:05: SHIPPED (commit 8bb5e511, deployed to minix net10.0). One resolver, GetDeviceResumePointer: fresher write stamp wins; a 30s delayed-stop grace window tilts same-window ties to the launch-time record (a PlaybackStopped landing just after a newer launch is the pause the voice request caused); null stamps (pre-JF-619 files) keep the queue-pointer tie, with the upgrade-window offer flip documented and self-healing. Writers: DeviceQueue.SetCurrentItemPointer is the one writer for the pointer (stop event, nearly-finished, RecordNowPlaying); RecordLastPlayed refreshes its stamp even on the unchanged-item short-circuit. Consumers: LaunchRequestHandler's two offer sites (stale-token equality now checks BOTH stores: NearlyFinished pre-advances the pointer near a song's end) and ResumeIntentHandler fallback 3 (resolver winner THEN loser, per-source kind gating: Movie/Episode from the launch-time arm go to fallback 4's VideoApp resume; ResolveResumeTicks' plugin-store fallback arm always reachable). Review below-cap residuals recorded: per-user custom invocation name not among trap candidates (RuntimeInvocationNameCandidates doc); unlocked id/stamp writes vs unlocked resolver read (the class's own JF-522 two-thread rationale applies); old-DLL rollback strips the stamp members on re-persist (benign: null stamps keep legacy ties). Gates: simplify (equivalent + literal) + code-review high (10 findings: 9 applied, 1 documented) + tests 4231/4231 x both TFMs. Device verification pending (user).

2026-12-26 SIMULATOR PROBE (fable consult session, on the maintainer's request): PARTIAL, and the simulator turned out to be a weak instrument for this task. What it showed: on one fake device, play A, resume, pause, play B, resume. The handler's log names the candidates of the ONE resolver in winner order: after A both arms (LastPlayed, QueuePointer) hold A (15ef662d); after B both arms hold B (7841fb7c). The two truth sources agree with each other and follow the newest launch, which is the JF-619 invariant on the ResumeIntent side. What it could NOT show: (a) the LaunchRequest offer, because the Simulator endpoint sends intents only and simulate-skill is down for it-IT, so the close condition (launch offer and ResumeIntent name the same item on one device) is still unobserved end to end; (b) a real resumable position, because no audio actually plays, so every pointer has ticks 0; (c) the real token shape: the simulator context carries token "" (empty string, not null), so `CanonicalizeItemId(token) ?? session item` never falls to the session item, a simulator artifact, not device behavior. HYPOTHESIS RAISED, NOT PROVEN (needs a unit pin, not a device): in every probe the device candidates were rejected with reason 'marked played elsewhere' and the resume fell to fallback 4, which launched an unrelated in-progress episode ('Il cappello parlante' at 10m44s). Both songs carry Played=true in Jellyfin user data simply because the user has finished them at some point in the past; for music that flag is sticky and covers most familiar songs. Fallback 3 rejects any Played candidate (ResumeIntentHandler.cs line 281-294) before looking at the queue pointer's own position. If a real one-shot resume arrives in the shape the fallback-3 comment describes (null token and null session item after PlaybackStopped) for a song the user has ever finished, the device pointer would be discarded and the stale-unrelated-episode incident of 2026-09-22 would recur. In my runs the pointer ticks were also 0, so the rejection would have happened anyway and the log reason only reflects the ternary's order; the open question is the Played=true, ticks>0, Audio, QueuePointer case. Suggested check: one unit test with exactly that shape; if it falls to fallback 4, the Played gate should not apply to Audio on the QueuePointer arm.

ORCHESTRATOR QUEUE (2026-12-26, from fable's relay at the maintainer's request): the deciding UNIT TEST dispatched after JF-1023 — the exact shape Audio + QueuePointer + Played=true + ticks>0 against ResumeIntentHandler fallback 3. If the test shows the candidate falling to fallback 4 (the 2026-09-22 incident class recurring), a task is OPENED the same turn with the suggested fix shape (the Played gate must not apply to Audio on the QueuePointer arm); if the pointer survives, the hypothesis is closed with the test as the pin. The simulator is annotated as a weak instrument for this unit (empty token, position 0, intent-only): the unit test is the decisive instrument, as fable's note states.
<!-- SECTION:NOTES:END -->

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
