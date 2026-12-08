# Design: Sonos cast tier A (JF-923.5), the isolation seam

Date: 2026-12-05. Author: jf-orchestrator. Status: APPROVED (peer review round 3, 2026-12-05, session dc62aa2d; round 1 CHANGES_REQUESTED 5 blocking + 8 others, round 2 APPROVED_W_CHANGES 2 should-fix + 2 notes, round 3 APPROVED on this final state; reviewer session id dc62aa2d-5d34-4641-ad21-1c40b4bce87f, resume for any future round).
Task: JF-923.5 (charter v2 punto 4). Dossier: claudedocs/assessment_fork-jf43_2026-12-04.md. Platform research: claudedocs/research_cast-platforms_2026-12-04.md.

## 0. The maintainer's constraints, verbatim intent

"solo se rimane fuori dal main execution path e se riesci a rifattorizzare il codice in modo che non rischi di impattare altri device che non centrano nulla rendano il sw piu' fragile e difficile da mantenere". Every decision below derives from this plus the charter's five hard requirements.

## 1. Shape: one seam, one interface, one implementation

```
AlexaSkillController (post-pipeline, ONE call site)
  -> CastDispatcher.TryCastAsync(requestClass, device, skillResponse, userId, ct)   [the seam]
       preconditions (all cheap reads; any miss = no-op returning the response unchanged):
         - request class is IntentRequest or LaunchRequest ONLY (reuse BaseHandler.IsTapRequest/
           IsEventRequest; tap and event responses never reach the cast path, R2-F3)
         - PluginConfiguration.CastEnabled (read LIVE via Plugin.Instance.Configuration, R2-F11)
         - a CastTargetBinding with TargetKind "sonos" exists for the requesting deviceId (R2-F9)
         - the response carries an AudioPlayer.Play directive with ReplaceAll (round-1 scope)
         - the play directive's offset is 0 (R2-F2: resume/jump/skip produce offset-bearing
           ReplaceAll plays; they mean the Echo path and cast means restarting from the head)
         - the queue source says music (section 4)
       -> ICastTarget.TryLaunchAsync(CastRequest, budgetCts)          [the interface]
            -> SonosCastTarget                                        [only implementation]
```

Rules baked into the shape: RequestPipeline, BaseHandler, and every intent handler stay untouched; the controller makes exactly one call after `_pipeline` returns and before serialization. The entire dispatcher body is wrapped so ANY exception (budget, target failure, or a dispatcher bug) returns the ORIGINAL response unchanged (R2-F11; the fork's defect class closed at the source). Logging: the cast path logs host and itemId only, never URLs and never SOAP bodies (they carry the stream token, R2-F12).

The interface speaks URLs and queue entries, never Alexa.NET types and never Sonos types (R2-F8: per-track URLs live on the tracks; the dispatcher mints them, it already holds config access):

```csharp
public interface ICastTarget
{
    bool Matches(CastTargetBinding binding);   // reads TargetKind (R2-F9)
    Task<CastOutcome> TryLaunchAsync(CastRequest request, CancellationToken budget);
}

public sealed record CastTrack(Guid ItemId, string Title, string? Artist, string? Album,
    string? Container, TimeSpan? Duration, string Url);   // Url = credential-of-query-free proxy URL

public sealed record CastRequest(
    IReadOnlyList<CastTrack> Tracks,
    Func<CancellationToken, Task<IReadOnlyList<CastTrack>>>? FetchMore,
    string Locale);

public enum CastOutcome { Launched, NotApplicable, Failed }
```

The shape is implementable unchanged by a URL-based Chromecast receiver arm (DRAFT-4): per-track URLs are exactly what a receiver-side queue consumes. Queue mechanics stay implementation-private (the research showed queues are the Sonos-proprietary part). Tier B is deliberately NOT anticipated in the interface (R2, open question 1): it intercepts before the handler, a different seam by nature; anticipating it would violate the isolation constraint.

## 2. Byte-identity when disabled (the core constraint, test-proven)

With any precondition unmet, `TryCastAsync` returns without touching the response. The gate test runs the FULL production pipeline (real controller path, real handlers, mocked Jellyfin) and asserts byte-identical serialized responses for: an intent play from a bound device with the flag off, an unbound device, an offset-bearing play (resume/jump/skip: R2-F2), a PlaybackController tap (R2-F3: the hook must be a no-op there, the tap contract bans outputSpeech per JF-983), a LaunchRequest, an event request, and a non-music play. Byte-identity is the acceptance bar for "fuori dal main execution path". Explicitly: the plugin Simulator deliberately does NOT cast (R2-F14); config-page testing never fires SOAP at a real speaker.

## 3. The budget (hard requirement 1, R2-F10)

The cast is skipped when the pipeline already consumed 5s or more of the request wall clock (the controller knows the elapsed time; Alexa's window is ~8s and serialization needs room); otherwise the dispatcher arms its OWN `CancellationTokenSource` with `CastBudgetMs = 2000`, linked to nothing (the request-level cancel never shortens the cast, and the cast never eats request budget). Worst case is therefore roughly 5 + 2 seconds plus serialization. On budget expiry, target `Failed`, or any dispatcher exception, the ORIGINAL AudioPlayer response goes to Alexa unchanged. The spoken answer replaces the directives only after `Launched`, and only on IntentRequest/LaunchRequest responses (taps are gated out in section 1; the tap contract forbids outputSpeech and JF-983's live evidence is why).

## 4. The music gate (hard requirement 2, R2-F2/F6/F7)

Tier A casts only music queues, decided by a NEW predicate `IsCastableMusic` (the JF-625 decision in `AlbumPlayService` is a seek-mode playback-shape decision, not a classification, and is NOT reused): every track is an `Audio` item, none resolves through the verdict-aware book walk (`AudiobookItems.TryResolveVerifiedParentFolder`/`ResolveTrackedBookKey`, the same walk that keys the tracker, so the cast gate and tracker keys cannot diverge), and none is a video or an `AudioBook` leaf. The predicate is new code, not a reuse.

Known residual (R2-F7, documented): Jellyfin has no podcast type (JF-373/JF-599); the MusicAlbum-of-Audio shape used by community podcast plugins is indistinguishable from music by the predicate above, so MusicAlbum-shaped podcasts CAST and play from the Sonos queue. The Series/Episode shape does not reach the music queue and is unaffected. Accepted for an opt-in experimental tier; revisited if a tester reports it.

The offset precondition in section 1 is the second half of hard requirement 2: an offset-bearing music play means the Echo path already carries a position and cast would restart from the head, so it is `NotApplicable`. Battery rows added: resume, jump-to-position, skip forward/back (all offset-bearing ReplaceAll music plays).

## 5. Per-device host map (hard requirement 3, R2-F9)

`PluginConfiguration.CastTargetBindings : Collection<CastTargetBinding>` following the `DeviceLibraryBinding` pattern exactly: `DeviceId`, `Host`, optional `Label`, plus `TargetKind` (nullable string, null and "sonos" mean Sonos; read by `Matches`; old XML deserializes unchanged, R2-F9). Config UI: a Cast section beside Device Library Bindings, fed by the RecentAlexaDevices picker; admin picks the deviceId, types the host, picks the kind when a second arm exists. Multiple Sonos supported. No global host anywhere.

## 6. Stream URLs (hard requirement 4, REWRITTEN R2-F1)

The round-1 claim was wrong: `StreamProxyController` is token-gated. The real, correct shape: cast URLs are minted exactly like `PlaybackLaunchBuilder` mints the Echo URLs, `alexaskill/api/stream/{kind}/{itemId}?token=<HMAC>&u=<userId>`, base `config.ServerAddress` (public), the HMAC is the existing item-scoped 10h `StreamTokenHelper` token, `u=` selects the fetch user. Security claim, restated honestly: NO long-lived Jellyfin credential is exposed; the Sonos queue carries the same short-TTL item-scoped token class the Echo path already exposes on the wire. The query never contains `api_key`, `ApiKey`, or a `JellyfinToken`.

Two consequences, documented: (a) the Sonos must reach `ServerAddress` through the reverse proxy, and the failure mode is the worst diagnostic class in the feature: the renderer fetches media only when `Play` starts, which is AFTER `Launched` and after the response has left the skill, so an unreachable URL produces a spoken confirmation of success with a silent speaker and NO error visible to the skill. The Era 100 device test is the only verification that the queued URL is fetchable; the deploy runbook adds a cheap pre-flight: mint one proxy URL and curl it from the speaker's LAN segment before declaring the deployment ready (section 12). (b) The 10h token TTL bounds the queue's replay life: URLs queued at cast time are fresh for ~10h; a user replaying the SAME Sonos queue the next day gets 401s and silence on those tracks. Accepted residual for tier A (the Echo path has the same property); a re-queue on demand is future work.

## 7. Queue construction, non-destructive by construction (hard requirement 5, REWRITTEN R2-F4)

Round 1's clear-then-rebuild ordering was rejected by review as a reinterpretation of the charter. The revised ordering appends to the EXISTING queue and defers ALL destruction until after playback succeeds, so every failure before `Play` loses nothing audible:

1. Fetch `device_description.xml` (reachability probe + UDN, cached per host, ~200ms of the budget). Failure: `Failed`, nothing touched.
2. `AddURIToQueue` appends at the END of the existing queue, with EVERYTHING derived from the append response, never from a queue-length pre-read: Sonos fills the response with `FirstTrackNumberEnqueued` and `NewUpdateID`, and the research confirmed the insertion position must be explicit in non-shuffle mode. AMENDED AT IMPLEMENTATION (JF-923.5 code-review F2, committed 2026-12-05): the pre-Play append carries the FIRST TRACK ONLY (the fork's proven shape); a full first batch pre-Play was found to routinely blow the 2000ms budget at 50 sequential SOAP appends and pollute the queue on mid-batch expiry. The rest of the first batch and the continuation pages ride the 30s background tail of section 8. Non-destructive ordering is unchanged: a failure before Play still leaves the speaker's existing queue and playback intact with at most one unacknowledged row. Failure: `Failed`, the existing queue is intact (see cleanup below).
3. `SetAVTransportURI` to `x-rincon-queue:{UDN}#0` and `Seek TRACK_NR {FirstTrackNumberEnqueued from the response}` and `Play`. Up to here, the speaker's existing playback/queue is untouched in content. Failure: `Failed`, the old queue remains and, if it was playing, keeps playing (the `SetAVTransportURI` is the first content-affecting step; its failure leaves the speaker on its current source in the worst case).
4. After `Play` succeeds, remove the OLD prefix rows with `RemoveTrackRangeFromQueue` (`StartingIndex 1`, `NumberOfTracks FirstTrackNumberEnqueued - 1`, `UpdateID NewUpdateID` from the append response), leaving the cast queue as rows 1..N. Failure here is cosmetic (stale rows sit ahead of the cast queue until the next cast cleans them); the audio is correct.

Wire-surface note: steps 2-4 use two actions the fork's engine never used (the response-derived position plumbing and `RemoveTrackRangeFromQueue`, which needs `InstanceID`, `UpdateID`, `StartingIndex`, `NumberOfTracks` with the `UpdateID` from the preceding mutation). These are NEW, device-untested wire surface: the port is the fork's engine PLUS this surface, and section 12's fake-AVTransport listener must exercise the append-response parsing and the range removal explicitly (the fork's own test suite does not cover them).
5. Background continuation appends the remaining pages (section 8), stamped with the host's generation token, holding the per-host mutex per append.

Failure cleanup: a failed append in step 2 gets one best-effort `RemoveTrack` for the stray row, no retry, then a LogWarning (R2, open question 3). The residual the round-1 design accepted (queue wiped, nothing playing) no longer exists in any failure window.

## 8. Concurrency (R2-F5)

Two hazards, both closed in the target: (a) per-host serialization via a `SemaphoreSlim` per host in a `ConcurrentDictionary`, held by the WHOLE launch sequence and by every background tail append (the tail takes the mutex per append: with response-derived positions it is the cleaner choice, and it keeps B's batch positions valid against A's trailing writes); (b) a per-host generation token (`Interlocked` counter): the dispatcher bumps the generation under the mutex, and the tail checks the generation before EVERY append, aborting when a newer cast took the host (one device re-asking seconds later kills the stale tail cleanly). The concurrent test in section 12 asserts: B's seek target is always B's first appended row; A's tail leaves at most one trailing stale row, cleaned on the next cast.

## 9. Background continuation

After `Launched`, remaining pages append via `FetchMore` on a bounded background task (30s own timeout, no retry loop, one LogWarning on failure) under the generation check of section 8. `FetchMore` resolves from `QueueContinuationStore.Get` + `QueueContinuationFetcher.FetchNextBatch`; the JF-927 shuffle arm leaves no store entry, so `FetchMore` is null there and the queue is complete by construction (R2-F12). No monitor, no polling, no session tracking: tier C stays out.

## 10. Lifecycle, DI, and the cast-state ledger limitation

`SonosCastTarget` is a singleton `ICastTarget` with a typed `HttpClient` (no BaseAddress mutation); registered in the plugin DI beside the stateless dispatcher; no hosted service in tier A; UDN cache per host with a 1h TTL. Config is read via `Plugin.Instance.Configuration` per call (the `Registrator` convention; an injected snapshot goes stale after a config replace, the known JF-1005 stale-read class, R2-F11). Declared limitation carried from the dossier (its cast defect 8): after a cast no AudioPlayer events ever arrive, so the plugin ledger and `DeviceQueueManager` say "playing" while the Sonos is the real player; the flat-transport gates keep their JF-923-charter-punto-6 discriminator plan for tier B, and tier A accepts the stale ledger as the documented cost.

## 11. Explicitly not ported, and DIDL

Not ported: `PlaybackDeviceAliases`, `SplitEndpointCompatibility`, `SplitEndpointDeviceIds` (charter v2 punto 2), `SonosPlaybackMonitor` (tier C), `SonosTransportControl` (tier B), all wire divergences. Zero new NuGet packages; the hand-rolled SOAP engine ports as-is EXCEPT the new wire surface of section 7 (response-derived position plumbing and `RemoveTrackRangeFromQueue`), which is new code covered by the fake-AVTransport listener and dedicated unit tests, not by the fork's test suite; the ported parts keep the fork's escaping, parsing, and tests, with the logging rule of section 1 (never URLs or SOAP bodies). DIDL metadata (R2-F13): title, artist, album, duration (duration ADDED, the fork omitted it), no art (the fork emitted `upnp:albumArtURI`; if art is ever added it must ride the token-gated image proxy route, never a raw URL).

## 12. Test plan

Unit: dispatcher matrix (flag off, unbound device, no play directive, tap request, LaunchRequest, offset-bearing play, non-music queue, budget expiry, target failure, dispatcher fault injection, elapsed-over-5s skip) each asserting the ORIGINAL response byte-identical; ordering (fake target records the SOAP sequence: old-row removal never before a successful Play; positions derived from the append response, never a queue-length read; stray-row cleanup exactly once); concurrency (cast A mid-tail + cast B launch on the same host: B's seek target is B's first appended row, A's tail leaves at most one trailing stale row); budget independence (request token cancelled at 500ms does not cancel the cast; a 2.5s cast returns the original); URL shape (queued URLs contain `token=` and `u=`, never `api_key`/`ApiKey`/`JellyfinToken`); host map (two devices, two hosts, no global); NEW wire surface (append-response parsing into FirstTrackNumberEnqueued/NewUpdateID, and `RemoveTrackRangeFromQueue` carrying that UpdateID). Integration: a local fake AVTransport HTTP listener exercises the full chain INCLUDING the new actions on the dev box without a Sonos; the Simulator never casts. Deploy runbook: pre-flight mint one proxy URL and curl it from the speaker's LAN segment (section 6a). Device: declared EXPERIMENTAL until a recorded Era 100 test (asked to Tergin87, 2026-12-05).

## 13. Spoken answer (R2, open question 4)

A new locale string, all 17 locales (one string is within tier A's budget): the confirmation names the speaker and the content, e.g. it-IT "Riproduzione su {speaker}" following the flow's existing content announcement. Reusing an existing confirmation was rejected: it would hide the cast state from the user and from triage.

## 14. Open items resolved by round 1 (recorded)

Open question 1: the single call site is the only tier-A seam; tier B is a pre-handler seam by nature and must NOT be anticipated in `ICastTarget`. Open question 2: `NotApplicable` on an unbound device logs at Debug (the permanent steady state of every other Echo in a cast household); `Failed` logs at Information minimum (triage gold). Open question 3: one best-effort stray-row cleanup, no retry. Open question 4: new string, 17 locales, content announcement kept.
