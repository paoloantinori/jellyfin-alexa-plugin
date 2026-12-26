---
id: JF-820
title: >-
  JF-820 - the audiobook concurrent-encode guard resolves its prewrite by bare
  request ticks: a foreign generation's stale playlist-full can serve under a
  live encode
status: Done
assignee: []
created_date: '2026-10-08'
updated_date: '2026-12-26 23:48'
labels:
  - bug
  - hls
  - edge-case
dependencies:
  - JF-778
references:
  - Jellyfin.Plugin.AlexaSkill/Controller/VideoAudioController.cs
priority: low
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Filed from the JF-817 /code-review high gate (finding 5). PRE-EXISTING row
(the JF-817 windowing neither introduced nor worsened it; it only shrinks
what the row serves), filed because the review surfaced it against JF-817's
new during-encode serve invariant.

The audiobook concurrent-encode guard row gates on BARE registry presence
(`_activeAudiobookEncodes.TryGetValue(parentId, out _)`, any ticks) and then
resolves the prewrite as `GetHlsDirectoryPath(parentId, REQUEST art ticks) +
File.Exists`. When the request's art ticks differ from the live encode's
generation (the art-revert shape: cover refreshed A -> B mid-encode, then the
art read returns A again for a later request; or a library read returning
stale image metadata), the row can find and serve a FOREIGN generation's
leftover `playlist-full.m3u8` (the documented undeletable debris class: the
per-file debris backstop removes stream.m3u8 and segments but not
playlist-full.m3u8). A fully-encoded stale dir defeats the window cap
(head + 1 >= total, windowed = false) and serves the FULL stale listing
whose embedded JF-309 token is expired: every segment fetch it names 401s
for the rest of the encode window.

WHY THE EPISODE FIX DOES NOT TRANSPLANT: the episode prewrite probe's
liveness-aware resolver (JF-775, `ResolveHlsGenerationDirPaths(...,
ownGenerationLiveOrRegistering: true)`) protects the SAME-ticks two-root
shadow (the transient-vs-cache-root stale copy while the caller's own
generation IS live). It does NOT redirect a caller whose own ticks are dead:
the audiobook cross-ticks shape falls to the static root order either way, so
copying the episode probe changes nothing for this defect.

CANDIDATE FIXES (pick deliberately, this is a design decision): (a) resolve
the prewrite through the LIVE REGISTRATION's directory when any generation of
the key runs (serve the running encode's listing regardless of the caller's
art ticks; art only affects the cover/black-frame video track, so the concat
audio timeline is the same); or (b) gate the row on own-ticks liveness and
let a foreign-ticks caller take the lock/503 path instead of serving a
listing whose timeline it cannot verify. Either way, add the missing pin: a
foreign-ticks stale prewrite under a live encode must not serve.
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
MAINTAINER DECISION (2026-12-26, relayed via jf-fable): option (b). The caller whose artwork ticks differ from the live generation does NOT get the prewrite: it takes the lock/503 path until the in-progress encode finishes. Fable recommended (a) and the maintainer chose (b) explicitly after the plain-words explanation: NOT re-litigated. DISPATCH QUEUE: LOW priority, AFTER JF-1023 completes. The dispatch carries TWO gates: (1) implement the missing pin the task asks for (a stale prewrite at foreign ticks under a live encode must not serve); (2) the CONDITIONAL STOP: the worker must first verify FROM THE CODE that the 503 on that path is the form the CLIENT already retries, not an audible user-facing failure; if the code shows the 503 reaching the Echo as a spoken failure, the worker STOPS and reports before implementing.

Dispatched 2026-12-26 night (from the queue, after JF-1023 and JF-1025 both landed and wave-3 verified) to a fix worker (worktree, branch jf820-foreign-ticks-503) with the two gates: the CONDITIONAL STOP first (verify from the code which 503 shape the lock path answers to the Echo: retryable fetch or spoken failure; if spoken, the worker stops and reports the trace with no implementation), then the missing pin (a foreign-ticks stale prewrite under a live encode must not serve) and the minimal own-ticks gating inside the audiobook guard row (the episode prewrite probe untouched: a different seam).

Worker report received (branch jf820-foreign-ticks-503, commit 529ee7b4; worker gates in its transcript). GATE 1 VERDICT: PASS, no stop, with the full trace: the lock/503 answers the DEVICE's media fetch (the playlist URL minted in the launch response; the skill's HTTP cycle already complete), so the spoken-failure class (JF-299's INVALID_RESPONSE family) is structurally unreachable; worst case the device retries exhaust and the player goes the JF-778 silent-dead mode; the retry evidence cited (the designed-transient account in VideoAudioController.cs:4459, the JF-676 record, the JF-1016 ~10s re-fetch loop); the independent code-review fork re-verified the trace and confirmed the stop trigger not met. IMPORTANT DISCOVERY: the task card described the PRE-(a) code, but the merged tree already carried the October option (a) resolution (merge df8448de): the maintainer's (b) decision therefore REVERSES live merged behavior, and the worker correctly reconciled the card against the tree first, flipping the guard from the (a) serve to the (b) refusal. THE IMPLEMENTATION: the row still enters on bare registry presence (the JF-669 second-encode bound) and now ALWAYS answers while an entry exists; the resolver became TryResolveOwnLiveEncodeHlsDirectory (own-ticks only, the registered-dir read with the JF-782 F6 warning); PickLiveGenerationTicks deleted; the same-ticks serve arms byte-identical; every other shape (foreign generation live, the registering window, the own-generation exit race) answers the refusal 503 with the lock path CLOSED (also closing an (a)-era hole: the registering-window second-encode fall-through). PINS: the task's missing pin landed (the foreign-ticks stale prewrite under a live encode serves NO listing) plus four more, all REBASED from the (a) pins with red proofs on the (a) tree (five failures with exactly the ContentResult-instead-of-503 shapes), the JF-676 undercount pin re-rebased back to its original 503 expectation, and the code-review's new registered-leg pin. Gates: /simplify 4-agent, code-review high (4 applied, 1 documented as pre-existing), build 0/0, test 7057/7057 both TFMs. BEHAVIOR CONSEQUENCES (surfaced for the review): the exit-race caller now gets a 503+retry instead of the (a) decline's immediate completed-cache serve (documented on the resolver; worst case it waits out a concurrently-live foreign generation), and a foreign-ticks ALBUM caller now also takes the 503 (the (a)-era foreign live-listing serve; the rare art-flip-mid-album-encode shape). TRACKER RECONCILED: the stale October Done duplicate annotated with the supersession note (its (a) record preserved as history). DISPATCH LESSON recorded: any worker dispatched on an old card must reconcile the card against the merged tree first; here that check flipped the job from add-a-gate to reverse-a-merged-design. ALTITUDE FOLLOW-UP: the guard's dir resolution could delegate to the cache's ResolveHlsGenerationDirPaths behind the controller-side liveness gate (deferred, outside the minimal scope). MERGE ROUND: the independent review is next.
<!-- SECTION:NOTES:END -->

## Final Summary

<!-- SECTION:FINAL_SUMMARY:BEGIN -->
gate-exempt: the unit's gates ran twice over (the worker's /simplify 4-agent + code-review high with 4 applied + 1 documented pre-existing + the FULL battery 7057/7057 both TFMs in its transcript, and the orchestrator's independent merge-round review with a real reviewer dispatch in this session's transcript: MERGE-READY with the Gate-1 conditional-stop trace verified end to end independently, the reversal fidelity verified, the pins' rebase fidelity proven by scratch-revert on the (a) tree, the JF-676 pin byte-checked back to its original, and the full battery re-run fresh). IMPLEMENTED and MERGED (branch jf820-foreign-ticks-503 commit 529ee7b4, merged as 3ed40451): the maintainer's option (b) reversal of the October option (a) design. The worker's DISCOVERY is on the record: the task card described the pre-(a) code while the merged tree carried the (a) resolution (df8448de), so this was a design reversal, not an add-a-gate; the discovery flipped the job correctly and the dispatch lesson is recorded (any worker on an old card reconciles the card against the merged tree first). THE GATE-1 ANSWER (the conditional stop's pass, triple-verified: the worker, the worker's code-review fork, and the merge-round reviewer): the lock/503 answers the DEVICE's media fetch (the playlist URL minted in the launch response; the skill's HTTP cycle already complete), so the spoken-failure class is structurally unreachable; the retry evidence is the designed-transient account, the JF-676 record, and the JF-1016 ~10s re-fetch loop; the exhausted-retry mode is the JF-778 silent player. THE LANDED SHAPE: the guard enters on bare registry presence (the JF-669 second-encode bound) and ALWAYS answers while an entry exists (closing (a)'s registering-window fall-through as a strict improvement); the resolver is TryResolveOwnLiveEncodeHlsDirectory (own-ticks only); the same-ticks serve arms byte-identical to (a)'s own arm; every foreign shape answers the refusal 503 with the lock path closed. The task's missing pin landed (the foreign-ticks stale prewrite under a live encode serves NO listing) plus four more, all rebased from the (a) pins with red proofs on the (a) tree, the JF-676 pin back to its original expectation. THE TRACKER RECONCILED: the stale October Done duplicate annotated with the supersession note (its (a) record preserved as history). DEPLOY NOTE: the reversal rides the next convenient DLL wave (nothing live depends on it: the affected shapes are the art-flip edge cases). The behavior consequences (the exit-race 503+retry, the album art-flip 503) are documented on the resolver; the altitude follow-up (delegating the guard's dir resolution to the cache's resolver) is recorded for a future touch.
<!-- SECTION:FINAL_SUMMARY:END -->
