using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Alexa.NET.Response.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Util;

/// <summary>
/// The JF-315 playback-launch collaborator (extracted from BaseHandler; batch 4
/// 2026-09-15, VideoApp launch family batch 5 same day, video-launch announce
/// speech batch 9): everything that builds a
/// launch response for an item - the stream/image URL vocabulary derived from plugin
/// config, the <see cref="AudioLaunchSource"/> resolution family (static-vs-transcode
/// routing, resume rebasing, the launch-scope reads), the AudioPlayer.Play response
/// chokepoint (with its device last-played ledger and launch-scope records,
/// metadata, seek card, and the gated music announce), the VideoApp-for-audio
/// response (native controls) including its screenless degradation back to
/// AudioPlayer, the VideoApp LAUNCH family (the codec-routed movie/episode URL with
/// the JF-565 episode resume slice it can mint, the
/// launch response chokepoints with their capability gates, the live-TV channel
/// launch, the audiobook resume, the JF-501 progressive announce, and the
/// resume-aware announce speech pair that feeds it), the
/// JF-564 medium classification the transport intents answer from, the JF-626
/// current-item resolver the item-needing intents (Repeat, RateItem, the
/// playlist-edit family) resolve through, and the APL
/// now-playing attacher that rides play responses.
/// STATELESS by construction (readonly config + logger + the composition-time
/// progressive-send delegate), so the singleton-handlers constraint BaseHandler
/// documents is preserved.
/// COMPOSITION DECISION (the census's ctor-injected design, adapted so the 61
/// handlers keep compiling without ctor churn): BaseHandler constructs one
/// instance per handler in its own ctor and exposes it as the protected-internal
/// readonly <c>Launch</c> property; handlers consume it through that inherited
/// get-only property. The per-call <c>queueManager ?? Plugin.Instance?.DeviceQueueManager</c>
/// idiom is kept verbatim (the queue manager is deliberately parameterized per
/// call so unit tests stay off the shared plugin instance, JF-522).
/// THE PROGRESSIVE SEAM: the JF-501 progressive announce send stays VIRTUAL on
/// BaseHandler (SendProgressiveResponse, the test seam ~15 harnesses override to
/// capture speech); this builder receives the handler's own method as a delegate
/// at composition time, so every override keeps capturing (see the constructor
/// for the mechanism). The JF-564 medium classification is transport-answer
/// policy rather than launch building; it lives here with the launch family it
/// shares state reads with and may earn its own collaborator in a later batch.
/// </summary>
public sealed class PlaybackLaunchBuilder
{
    private readonly PluginConfiguration _config;
    private readonly ILogger _logger;
    private readonly Func<Context, Request, string, Task<bool>> _sendProgressiveResponse;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackLaunchBuilder"/> class.
    /// </summary>
    /// <param name="config">The plugin configuration (server address, token secret, feature toggles).</param>
    /// <param name="logger">The logger (BaseHandler passes its own instance so moved log statements keep their pre-extraction category).</param>
    /// <param name="sendProgressiveResponse">The handler's own <c>SendProgressiveResponse</c> method, wired as a DELEGATE at composition time (JF-315 batch 5). The method stays virtual on BaseHandler because ~15 test harnesses override it to capture progressive speech; passing the method group (rather than re-implementing the send here) keeps every override in the chain: a delegate created from a virtual method dispatches virtually to the most-derived override at invocation time (probe-verified 2026-09-15: a delegate created inside the base constructor still reaches the derived override). The delegate's target is the handler instance itself, so it captures nothing request-scoped; handlers are singleton-lifetime, so the capture pins nothing the handler does not already own.</param>
    public PlaybackLaunchBuilder(PluginConfiguration config, ILogger logger, Func<Context, Request, string, Task<bool>> sendProgressiveResponse)
    {
        _config = config;
        _logger = logger;
        _sendProgressiveResponse = sendProgressiveResponse;
    }

    /// <summary>
    /// The path prefix every JF-309 token-gated stream URL carries: the five token-mint
    /// sites (the audiobook resume/concat URL, the episode remux URL, the audio-speed
    /// URL, the single-item video-audio URL, the episode audio-transcode URL) all target
    /// the plugin's own endpoints under <c>/alexaskill/api/</c>. Derived from the route
    /// map's one constant (<see cref="Controller.AlexaSkillController.ApiBaseUri"/>), so a
    /// route-base rename cannot silently desync the guard. Jellyfin's native static
    /// stream URLs (/Audio/, /Videos/, api_key) and the live-TV resolver URLs carry no
    /// plugin token, so they never match.
    /// </summary>
    private const string TokenGatedUrlMarker = "/" + Controller.AlexaSkillController.ApiBaseUri;

    /// <summary>
    /// Whether the response carries a launch directive (AudioPlayer.Play or
    /// VideoApp.Launch): the only shape an announce may ride (JF-501). The JF-687
    /// empty-secret refusal now THROWS (JF-699 item 1), so for the builder families
    /// handlers consume this predicate is BELT, not load-bearing refusal protection;
    /// it stays the shared verdict for a response that is not a launch (the
    /// VideoRequiresScreen capability Tell on the VideoApp launch family, and any
    /// future non-launch builder return). Internal since JF-693: handler-side
    /// callers gate their announce overwrites and state writes on this verdict, and
    /// the JF-699 output-speech roster scan requires every post-builder speech
    /// write to route through it or one of its siblings.
    /// </summary>
    internal static bool HasLaunchDirective(SkillResponse response)
        => response.Response.Directives?.Any(d
            => d is AudioPlayerPlayDirective or Directive.VideoAppLaunchDirective) == true;

    /// <summary>
    /// Whether the response carries a VIDEOAPP launch directive specifically (JF-699
    /// item 4, the fold of the two hand-rolled <c>d is VideoAppLaunchDirective</c>
    /// sniffs at AlbumPlayService's album vehicle swap and PlaySong's
    /// SwapOntoAnnounceVehicleAsync). Deliberately its OWN name beside
    /// <see cref="HasLaunchDirective"/>: those consumers need the ROUTE the launch
    /// took (the JF-625 progressive vehicle swap applies to the VideoApp route only,
    /// where the fast-start player steals the audio channel), not the generic
    /// delivered-launch verdict, so the scoping stays explicit at every call site.
    /// </summary>
    /// <param name="response">The response to inspect.</param>
    /// <returns>True when a VideoApp.Launch directive is present.</returns>
    internal static bool HasVideoAppLaunchDirective(SkillResponse response)
        => response.Response.Directives?.Any(d => d is Directive.VideoAppLaunchDirective) == true;

    /// <summary>
    /// JF-732: the AudioPlayer family's throw-or-launch contract, PINNED AT THE
    /// SOURCE. Every family member verifies its OWN CURRENT terminal returns
    /// through this guard (the <c>BuildAudioPlayerResponse</c> chokepoint,
    /// <see cref="BuildVideoAppAudioResponse(string, BaseItem, Entities.User, string?, Context?, Guid?, long, ILibraryManager?, bool)"/>,
    /// <see cref="BuildAudiobookResumeResponse(BaseItem, long, Entities.User, Context?, ILibraryManager?)"/>,
    /// <see cref="BuildAudiobookVideoAppLaunchResponseAsync(string, BaseItem, IOutputSpeech, Entities.User, Context?, Request, ILibraryManager?)"/>;
    /// a delegation edge carries no second verdict because the callee's own return
    /// is already guarded): a refusal throws
    /// <see cref="Exceptions.StreamTokenNotConfiguredException"/>, every other
    /// pinned return carries exactly one launch directive. That contract is
    /// LOAD-BEARING for the roughly thirty handler-side post-build now-playing
    /// writes the JF-714/JF-718 state gate never swept (the state belt is
    /// deliberately thinner than the speech belt: those writes are ungated
    /// because the builder cannot hand them a non-launch response, and this pin
    /// is what makes that "cannot" an enforced fact instead of a documented
    /// assumption). COVERAGE LIMIT (honest, gate-marker round): the wraps guard
    /// the terminal returns that exist today; a directive-less return grown at a
    /// NEW MID-BODY site would bypass its member's terminal wrap and ship
    /// silently, and only the per-site gate sweep (the roster-extension arm this
    /// decision rejected) covers that class structurally. A new launch-building
    /// member is covered structurally (PlaybackLaunchBuilderThrowOrLaunchPinTests
    /// requires every SkillResponse-constructing builder method to call this
    /// pin). If this guard ever fires, a builder grew a directive-less return and
    /// every one of those sites just became a phantom-now-playing writer; if such
    /// a return is the DELIBERATE new design, removing this pin requires
    /// extending DeliveredLaunchStateWriteRosterTests to this builder family and
    /// gating every flagged site through <c>AttachNowPlayingIfLaunched</c> in the
    /// same change. Belt only: no code path can reach the throw today (every
    /// terminal construction above sets a one-directive list), so firing it is a
    /// contract break, not a runtime condition to handle.
    /// </summary>
    /// <param name="response">The response a throw-or-launch builder is about to return.</param>
    /// <returns>The same response, verified to carry a launch directive.</returns>
    internal static SkillResponse EnsureLaunchResponse(SkillResponse response)
    {
        // Null-total (code-review round: HasLaunchDirective dereferences the body;
        // gate-marker round: so does a null RESPONSE itself): a contract-breaking
        // null response or a response with NO ResponseBody must surface as this
        // guard's actionable contract throw, not a NullReferenceException.
        if (response is null || response.Response is null || !HasLaunchDirective(response))
        {
            throw new InvalidOperationException(
                "A throw-or-launch PlaybackLaunchBuilder member returned a response with no launch directive (the JF-699 item 1 / JF-732 contract). "
                + "Every handler-side post-build now-playing write would be phantom state; restore the contract or extend DeliveredLaunchStateWriteRosterTests to this family and gate the write sites.");
        }

        return response;
    }

    /// <summary>
    /// JF-758: the launch-pairing belt, called at the entry of the two builder
    /// members that accept an INDEPENDENT (itemId, item) pair (the
    /// <c>BuildAudioPlayerResponse</c> chokepoint every AudioPlayer.Play funnels
    /// through, and <see cref="BuildVideoAppAudioResponse(string, BaseItem, Entities.User, string?, Context?, Guid?, long, ILibraryManager?, bool)"/>,
    /// reached directly by callers that never pass the chokepoint); it is the
    /// argument-side sibling of <see cref="EnsureLaunchResponse"/>
    /// (the same "cannot happen" contract style: firing it is a contract break, not
    /// a runtime condition to handle). Every production caller passes the stream
    /// <c>itemId</c> and the metadata <c>item</c> as INDEPENDENT arguments the
    /// chokepoint cannot reconcile itself (it holds no ILibraryManager, a library
    /// fetch on the PlaybackNearlyFinished pre-fetch hot path would cost
    /// Alexa-budget latency for zero information, and the null-item shape is a
    /// deliberate contract), so the pairing stays the callers' invariant, kept true
    /// by construction at every site via one of three idioms (derive
    /// <c>itemId = item.Id.ToString()</c>; fetch <c>item = GetItemById(itemId)</c>;
    /// indexed, both args reading the same <c>[startIndex]</c>). JF-750 was the one
    /// historical drift (indexed id, first-element item: the metadata named track 1
    /// while track N's stream played), and this belt makes the NEXT drift of that
    /// class fail at first fire HERE, where every metadata consumer of the item
    /// argument (AudioItem metadata, the seek card, the announce, the NowPlaying
    /// APL) originates, instead of as wrong-metadata on a device. BELT ONLY: dead
    /// code on every call site today (the JF-750 family audit), pinned in
    /// PlaybackLaunchBuilderLaunchPairingPinTests.
    /// DESIGN CONSTRAINTS (why the compare is Guid-based and why it skips):
    /// the compare parses the id instead of comparing strings because the APL
    /// carousel tap path (AplUserEventHandler) hands the dashless
    /// <c>item.Id.ToString("N")</c> form up from the APL event argument while most
    /// sites pass the dashed form, and a string compare would false-fire on every
    /// tap; the id resolves through <see cref="StreamTokenCodec.TryGetItemId"/> (the
    /// ONE stream-token parser, the same resolution the Resume tail's displaced-token
    /// fix follows), so a COMPOSITE stream token (<c>{guid}|launch:n</c>,
    /// <c>{guid}|sleep:ticks</c>) is judged by the item it names rather than waved
    /// through, and only a genuinely UNPARSEABLE id (an unknown-suffix token, any
    /// future non-GUID token id) skips, because there is no item id to compare;
    /// <c>item == null</c> skips because the null shape is deliberate
    /// (PlayIntentHandler enqueues with only the queue id surviving).
    /// </summary>
    /// <param name="itemId">The item ID used as the stream token (dashed or dashless Guid form, or a composite stream token the codec can resolve).</param>
    /// <param name="item">The metadata item the launch response names, or null.</param>
    internal static void EnsureItemPairsWithLaunchId(string itemId, MediaBrowser.Controller.Entities.BaseItem? item)
    {
        if (item == null || !StreamTokenCodec.TryGetItemId(itemId, out Guid launchedId) || launchedId == item.Id)
        {
            return;
        }

        throw new InvalidOperationException(
            $"PlaybackLaunchBuilder launch contract break (JF-758): the launched itemId {itemId} does not pair with the metadata item {item.Id} ('{item.Name}'). "
            + "Every surface the item argument feeds (AudioItem metadata, seek card, now-playing announce, NowPlaying APL) would name an item other than the one that plays; "
            + "fix the call site to derive both arguments from the same item (the JF-750 class).");
    }

    /// <summary>
    /// JF-693: attaches a handler-side announce onto a launch response ONLY when the
    /// response actually carries a launch directive. The JF-687 empty-secret refusal
    /// Tell carries none, so it survives instead of being replaced by a now-playing
    /// announce for a launch that will not happen (the handler-side twin of the
    /// builder-internal gates <see cref="BuildEpisodeAudioLaunch"/> and
    /// <see cref="BuildAudiobookVideoAppLaunchResponseAsync"/> already apply).
    /// JF-699 item 1 note: post-pipeline-translation the builder families handlers
    /// consume throw-or-launch, so the check is belt, not load-bearing refusal
    /// protection; it is kept as the free structural guard against a FUTURE builder
    /// return that is not a launch (e.g. a capability Tell added inside the
    /// AudioPlayer chokepoint), and the JF-699 output-speech roster
    /// scan requires every post-builder speech write to route through a gate of this
    /// family.
    /// </summary>
    /// <param name="response">The builder response the announce would ride.</param>
    /// <param name="announce">The announce speech, or null to keep the response's speech.</param>
    internal static void AttachAnnounceIfLaunched(SkillResponse response, IOutputSpeech? announce)
    {
        if (announce != null && HasLaunchDirective(response))
        {
            response.Response.OutputSpeech = announce;
        }
    }

    /// <summary>
    /// JF-718 (the JF-714 gate extraction, 10 handler-side call sites plus the
    /// builder-internal channel launch, which keeps the raw
    /// <see cref="HasLaunchDirective"/> block below; JF-732 added the PlayRadio
    /// radio-mode start and the podcast resolver tail, 12 handler-side sites
    /// total): stamps the now-playing session state (the queue + the full item)
    /// only when
    /// <paramref name="response"/> actually carries a launch directive. The one
    /// home of the NOT-tautological rationale this gate exists for: the VideoApp
    /// launch family answers the <c>VideoRequiresScreen</c> capability Tell on a
    /// screenless device and the channel builder a resolver-null Tell, both with
    /// NO directive, and now-playing state written for that Tell is phantom state
    /// (a later "what's playing"/next/previous answers an item that never
    /// launched; the JF-714 live class). The JF-687 empty-secret refusal THROWS
    /// before any post-build write, so the gate is belt there; it guards every
    /// future builder return that is not a launch. The queue enumerates ONLY
    /// inside the gate, so a lazy <c>Select</c> for a large queue is never
    /// materialized on a refused/Tell path (the JF-714 PlayRandom efficiency
    /// finding, preserved by construction). The builder-internal channel site
    /// keeps the raw <see cref="HasLaunchDirective"/> block instead: it co-gates
    /// the device last-played record under the same verdict.
    /// </summary>
    /// <param name="response">The builder response the now-playing state would ride.</param>
    /// <param name="session">The Jellyfin session (queue + now-playing pointer).</param>
    /// <param name="queue">The queue to install; a concrete <see cref="List{T}"/> of queue items is installed BY REFERENCE (the caller hands over ownership: the session's now-playing state aliases that list, so the caller must not mutate it afterwards), a lazy enumerable materialized only on a delivered launch.</param>
    /// <param name="item">The item now playing at the queue head.</param>
    /// <returns>True when the response carried a launch directive and the state was written; false on a non-launch response, so a caller with co-effects beside the writes (PlayRadio's RadioModeState arm) skips them with the state.</returns>
    internal static bool AttachNowPlayingIfLaunched(SkillResponse response, SessionInfo session, IEnumerable<QueueItem> queue, BaseItem item)
    {
        if (HasLaunchDirective(response))
        {
            session.NowPlayingQueue = queue as List<QueueItem> ?? queue.ToList();
            session.FullNowPlayingItem = item;
            return true;
        }

        return false;
    }

    /// <summary>
    /// The single-item form: the one-element queue (<c>Id = <paramref name="item"/>.Id</c>)
    /// is built INSIDE the gate, so the Tell path allocates nothing and no call
    /// site hand-constructs a one-element list only to have it re-copied.
    /// </summary>
    /// <param name="response">The builder response the now-playing state would ride.</param>
    /// <param name="session">The Jellyfin session (queue + now-playing pointer).</param>
    /// <param name="item">The item now playing (and the queue's single entry).</param>
    /// <returns>True when the response carried a launch directive and the state was written; false on a non-launch response.</returns>
    internal static bool AttachNowPlayingIfLaunched(SkillResponse response, SessionInfo session, BaseItem item)
    {
        if (HasLaunchDirective(response))
        {
            session.NowPlayingQueue = new List<QueueItem> { new() { Id = item.Id } };
            session.FullNowPlayingItem = item;
            return true;
        }

        return false;
    }

    /// <summary>
    /// JF-699 item 4, the string form of <see cref="AttachAnnounceIfLaunched(SkillResponse, IOutputSpeech)"/>:
    /// absorbs the adapter role CrossMediaFallback.ApplyAnnouncement played since JF-693
    /// (the JF-345 ONE override site), so string-announce callers reach the gated attach
    /// directly instead of hand-rolling the <c>PlainTextOutputSpeech</c> construction.
    /// Null/whitespace keeps the response's speech (the JF-345 no-op contract).
    /// </summary>
    /// <param name="response">The builder response the announce would ride.</param>
    /// <param name="announce">The announce text, or null/whitespace to keep the response's speech.</param>
    internal static void AttachAnnounceIfLaunched(SkillResponse response, string? announce)
        => AttachAnnounceIfLaunched(
            response,
            string.IsNullOrWhiteSpace(announce) ? null : new PlainTextOutputSpeech { Text = announce });

    /// <summary>
    /// The JF-687 launch-side answer to an empty <see cref="PluginConfiguration.StreamTokenSecret"/>:
    /// a URL to a token-gated plugin endpoint is then dead at birth (the route gate 503s
    /// every request before reading any token), so a launch about to DELIVER one throws
    /// <see cref="Exceptions.StreamTokenNotConfiguredException"/> instead of handing the
    /// Echo a URL it fails on opaquely. RequestPipeline translates the exception ONCE
    /// into the localized configuration Tell (JF-699 item 1; the SkillWarmingUpException
    /// precedent) and owns the refusal logging, so no handler tail runs on a refusal and
    /// the Tell's locale comes from the request itself rather than per-call-site
    /// threading. ORDERING POLICY (JF-699 item 5, the one home): the refusal fires at
    /// the builder's delivery decision, so every CALL SITE must build the launch BEFORE
    /// any queue/session/continuation state write: a write that precedes the call
    /// survives the refusal as phantom state (post-builder SetQueue is safe because
    /// DeviceQueueManager.CopySurvivingStores carries the last-played record the builder
    /// writes during its call). The check runs at the delivery decision of each launch
    /// builder: one secret read in the same method tail that assembles the response,
    /// with no mint between the read and the throw, so no entry-gate snapshot can
    /// disagree with a later mint the way the JF-682 mid-request re-read did. URLs
    /// without the plugin marker (static streams, live TV) still play with an empty
    /// secret and are never refused.
    /// </summary>
    /// <param name="sourceUrl">The stream URL the response would deliver.</param>
    /// <remarks>Internal since JF-693: the sleep-timer re-issue (the ONE AudioPlayer.Play
    /// minted outside this builder, per the JF-564 docs) routes its replay URL through
    /// this same gate so no second marker/guard implementation can drift from it.</remarks>
    internal void EnsureStreamTokenDeliverable(string sourceUrl)
    {
        if (!string.IsNullOrEmpty(_config.StreamTokenSecret)
            || !sourceUrl.Contains(TokenGatedUrlMarker, StringComparison.Ordinal))
        {
            return;
        }

        throw new Exceptions.StreamTokenNotConfiguredException();
    }

    /// <summary>
    /// Get a stream url for the given item: the signed-token proxy URL by default, the
    /// legacy api_key static URL when <see cref="PluginConfiguration.StreamProxyEnabled"/> is
    /// off (JF-950 item 2; see <see cref="BuildStreamUrl"/>).
    /// </summary>
    /// <param name="itemId">Id of the item to stream.</param>
    /// <param name="user">The user for which the item should be played.</param>
    /// <returns>Streamable url of the requested item.</returns>
    public string GetStreamUrl(string itemId, Entities.User user)
        => BuildStreamUrl("Audio/", itemId, user);

    /// <summary>
    /// Get a video stream URL for the given item: the signed-token proxy URL by default
    /// (the endpoint derives Audio-vs-Video from the item, so this and
    /// <see cref="GetStreamUrl"/> share one builder), the legacy api_key static URL when
    /// <see cref="PluginConfiguration.StreamProxyEnabled"/> is off (JF-950 item 2; see
    /// <see cref="BuildStreamUrl"/>).
    /// </summary>
    /// <param name="itemId">Id of the item to stream.</param>
    /// <param name="user">The user for which the item should be played.</param>
    /// <returns>Streamable url of the requested item.</returns>
    public string GetVideoStreamUrl(string itemId, Entities.User user)
        => BuildStreamUrl("Videos/", itemId, user);

    /// <summary>
    /// Get a resume-aware audiobook HLS URL with a start-position hint. The endpoint reads
    /// <c>?start=&lt;ticks&gt;</c> and slices the playlist at position (<c>?start=</c>, the active mechanism; ExoPlayer ignores <c>#EXT-X-START</c>, hardware-verified) so VideoApp
    /// can resume (VideoApp.Launch has no offset parameter of its own).
    /// Moved here from BaseHandler (JF-315 batch 5) next to the audiobook concat URL it
    /// siblings (<see cref="GetAudiobookVideoAudioUrl"/>): both read the same
    /// config-derived server address and token secret.
    /// JF-767 Finding B: the minted token carries the launching user's library scope
    /// (the raw <c>AllowedLibraryIds</c> config ids; the endpoint resolves them to
    /// TopParentIds with the same resolver the paged path uses, one cache), so the concat
    /// endpoint enumerates under the SAME scope the paged head summed the seek-mode resume
    /// offset over. Unrestricted users mint the legacy two-field token byte-identically.
    /// The mint is deliberately raw ids with serve-time resolution (not resolved-at-mint):
    /// a library remap mid-token-life would otherwise pin a stale resolution into the
    /// token for its whole 10h TTL while every fresh query resolves anew; the cost is the
    /// seconds-wide launch-to-fetch window the PAGED path already shares (the head
    /// resolves at ask, the tail at each continuation batch).
    /// </summary>
    /// <param name="parentId">Id of the audiobook parent folder.</param>
    /// <param name="startTicks">Resume position in .NET ticks.</param>
    /// <param name="user">The launching plugin user (whose library scope the token carries).</param>
    /// <returns>URL to the resume-aware audiobook HLS endpoint.</returns>
    internal string GetAudiobookResumeUrl(string parentId, long startTicks, Entities.User? user)
    {
        // JF-584: the ONE audiobook concat URL builder (the fresh-launch sibling
        // delegates here with startTicks 0); a route/token-shape change lands once.
        string token = StreamTokenHelper.MintScoped(
            parentId, _config.StreamTokenSecret, Util.LibraryFilter.GetAllowedLibraryIds(user));
        string query = startTicks > 0 ? $"?start={startTicks}&token={token}" : $"?token={token}";
        return new Uri(new Uri(_config.ServerAddress), $"alexaskill/api/video-audio/audiobook/{parentId}/stream.m3u8{query}").ToString();
    }

    /// <summary>
    /// Get the video-audio URL for the EPISODE HLS REMUX (JF-498): video stream copy +
    /// audio AAC transcode into MPEG-TS segments, for video items whose audio codec has
    /// no decoder on the Echo Show (eac3/ac3/truehd/dts) so the static stream never
    /// starts. Serves movies too: it is the one remux endpoint for every Movie/Episode
    /// launch that <see cref="GetVideoAppLaunchUrl(BaseItem, Entities.User, long)"/> routes here. Segments are served
    /// by the existing segment endpoint, keyed by the item GUID; the token is the same
    /// item-scoped HMAC as the other video-audio endpoints (JF-309).
    /// Optional <paramref name="startTicks"/> mints the JF-499 resume slice
    /// (<c>?start=</c>): the endpoint serves an EXTINF-accurate sliced playlist, which
    /// is the ONLY resume mechanism a VideoApp launch has (VideoApp.Launch has no
    /// offset parameter).
    /// Moved here from BaseHandler (JF-315 batch 5) beside the audio-only episode URL:
    /// the VideoApp remux and the AudioPlayer transcode are the two codec-routed
    /// escape hatches from the static stream.
    /// </summary>
    /// <param name="itemId">Id of the video item.</param>
    /// <param name="startTicks">Resume position in .NET ticks (0 plays from the start).</param>
    /// <returns>URL to the episode remux HLS endpoint.</returns>
    internal string GetEpisodeVideoAudioUrl(string itemId, long startTicks = 0)
    {
        string token = StreamTokenHelper.Mint(itemId, _config.StreamTokenSecret);
        string query = startTicks > 0 ? $"?start={startTicks}&token={token}" : $"?token={token}";
        return new Uri(new Uri(_config.ServerAddress), $"alexaskill/api/video-audio/episode/{itemId}/stream.m3u8{query}").ToString();
    }

    /// <summary>
    /// JF-926: the ONE burned-in lyrics HLS URL builder (the route/token-shape
    /// convention: every plugin endpoint URL builder lives here, a route or token
    /// change lands once). The signed token follows the family contract; the
    /// endpoint itself re-validates item-scoped.
    /// </summary>
    /// <param name="itemId">Id of the song whose lyrics view is launched.</param>
    /// <param name="user">The launching plugin user (whose library scope the token carries).</param>
    /// <returns>URL to the lyrics HLS endpoint.</returns>
    internal string GetLyricsStreamUrl(string itemId, Entities.User? user)
    {
        string token = StreamTokenHelper.MintScoped(itemId, _config.StreamTokenSecret, Util.LibraryFilter.GetAllowedLibraryIds(user));
        return new Uri(new Uri(_config.ServerAddress), $"alexaskill/api/video-audio/lyrics/{itemId}/stream.m3u8?token={token}").ToString();
    }

    /// <summary>
    /// Get the PLAYBACK-SPEED atempo URL (JF-636; JF-1018 Architecture B):
    /// the item's audio time-stretched server-side (<c>ffmpeg -af atempo</c>,
    /// pitch-preserving) for the AudioPlayer path, which has no native rate
    /// control (the same MSAPI-only platform limit as the scrubber). Since
    /// JF-1018 the URL names the PACED PROGRESSIVE MP3 endpoint: the Echo
    /// AudioPlayer's HLS/MPEG-TS stack terminates speed streams at 4-5
    /// segments on every listing shape (8 device rounds, JF-1016), while
    /// Amazon's own SSML reference says the pre-fetching player gains
    /// nothing over a served MP3; the growing encode is served paced at
    /// ~1x output bitrate with a burst head-start, and a completed
    /// (item, rate, start) encode is a plain static MP3 on every later
    /// play. The <c>?start=</c> ticks are CONTENT-relative: the endpoint
    /// input-seeks the source there (<c>-ss</c>) and atempo runs over the
    /// remainder, so the served output timeline starts at position 0 (=
    /// content position <paramref name="startTicks"/>) and the directive
    /// offset is always 0 for it; the content position rides out as the
    /// launch base instead, and the JF-636 stream-vs-content arithmetic is
    /// unchanged. The token is the same item-scoped JF-309 HMAC as every
    /// other alexaskill stream endpoint. The legacy
    /// <c>stream.m3u8</c> route this URL shape replaced was removed by
    /// JF-1024 after the device round proved the paced serve: a pre-JF-1018
    /// m3u8 URL now 404s at the routing layer, which is why the removal
    /// waited for the deploy's in-flight playbacks to age out.
    /// </summary>
    /// <param name="itemId">Id of the item to stream.</param>
    /// <param name="ratePerMille">Playback rate in per-mille form (750..2000; the endpoint validates against the same table).</param>
    /// <param name="startTicks">CONTENT resume position in .NET ticks (0 plays from the start).</param>
    /// <returns>URL to the audio-speed progressive MP3 endpoint.</returns>
    internal string GetAudioSpeedUrl(string itemId, int ratePerMille, long startTicks = 0)
    {
        string token = StreamTokenHelper.Mint(itemId, _config.StreamTokenSecret);
        string query = startTicks > 0 ? $"?start={startTicks}&token={token}" : $"?token={token}";
        return new Uri(new Uri(_config.ServerAddress), $"alexaskill/api/audio-speed/{itemId}/{ratePerMille}/audio.mp3{query}").ToString();
    }

    /// <summary>
    /// The JF-565 fail-closed resume clamp, defined ONCE: a position at or beyond
    /// the runtime cannot be a legitimate mid-item resume (only stale state
    /// reaches it), and an UNKNOWN runtime cannot prove the position is within
    /// the content (the zero-runtime .strm shape), so both fail closed to a
    /// fresh start. Both launch routes (the VideoApp slice and the screenless
    /// audio degrade) clamp through this so the spoken claim and the delivered
    /// offset cannot diverge (the JF-586 /simplify R1 finding).
    /// </summary>
    internal long ClampResumeTicksToRuntime(BaseItem item, long resumeTicks, string logLabel)
    {
        long? runtimeTicks = item.RunTimeTicks;
        if (resumeTicks > 0 && (runtimeTicks is not > 0 || resumeTicks >= runtimeTicks.Value))
        {
            _logger.LogInformation(
                "{Label} of '{ItemName}' ({ItemId}): resume position {ResumeTicks} ticks cannot be proven within the item runtime ({RuntimeTicks} ticks); starting from the beginning",
                logLabel, item.Name, item.Id, resumeTicks, runtimeTicks);
            return 0;
        }

        return resumeTicks;
    }

    /// <summary>
    /// Resolve the static-vs-HLS-remux decision for a VideoApp launch by probing the
    /// item's media streams (JF-498). Extracted as its own step so the policy itself
    /// (<see cref="VideoAppStreamPolicy.Decide"/>) stays a pure function.
    /// Moved here from BaseHandler (JF-315 batch 5), beside <see cref="TryResolveAudioCodec"/>
    /// (its AudioPlayer-side mirror, the same fail-open media-streams probe).
    /// </summary>
    /// <param name="item">The Movie/Episode item about to be launched.</param>
    /// <returns>The launch decision with a log-ready reason.</returns>
    private VideoAppStreamDecision ResolveVideoAppStreamDecision(BaseItem item)
    {
        try
        {
            (string? videoCodec, string? audioCodec) = VideoAppStreamPolicy.ExtractCodecs(item.GetMediaStreams());
            return VideoAppStreamPolicy.Decide(videoCodec, audioCodec, item.Container);
        }
        catch (Exception ex)
        {
            // GetMediaStreams() goes through BaseItem's statically injected
            // MediaSourceManager (null under unit tests) and a database read. Any
            // failure keeps the static stream: the probe may only ADD the remux
            // route, never break the launch path.
            _logger.LogDebug(ex, "VideoApp stream decision: could not read media streams for item {ItemId}; keeping the static stream", item.Id);
            return VideoAppStreamPolicy.Decide(videoCodec: null, audioCodec: null);
        }
    }

    /// <summary>
    /// Get the VideoApp.Launch source URL for a MOVIE or EPISODE item, routed by codec
    /// compatibility (JF-498): Echo-decodable sources (h264 video + aac/mp3/... audio)
    /// keep the static <c>/Videos/{id}/stream?static=true</c> URL; sources whose audio
    /// has no Echo decoder (eac3/ac3/truehd/dts) get the HLS remux URL instead; sources
    /// whose VIDEO codec the Echo cannot decode (hevc/av1, JF-500) get the same HLS
    /// endpoint URL (the endpoint re-probes and re-encodes the video). Every VideoApp
    /// launch site that launches a Movie or Episode item must go through this helper
    /// so the routing cannot drift between handlers (live incident 2026-09-05
    /// corr=d9f848a7: the whole PlayNextEpisode chain was correct and the video never
    /// started because the static URL served raw EAC3 bytes). JF-586/JF-587: an EPISODE
    /// launch site must call BuildEpisodeLaunchResponseAsync instead, which routes
    /// through this helper on capable devices and degrades to the audio-only
    /// AudioPlayer route on a screenless one; every Movie/Episode launch site now
    /// does (the remaining direct callers are Movie-only or LiveTvChannel).
    /// JF-565: an EPISODE launch may pass <paramref name="startTicks"/> to mint the
    /// resume slice (<c>?start=</c>) on the remux URL - VideoApp.Launch has no offset
    /// parameter, so the slice IS the episode resume mechanism. The position applies
    /// EPISODE-only by task scope: a Movie launch ignores it (movie resume keeps the
    /// announced-position-only shape), and the Static route ignores it too (the static
    /// stream has no seek mechanism at all; that platform limit is why the slice
    /// exists).
    /// Moved here from BaseHandler (JF-315 batch 5).
    /// </summary>
    /// <param name="item">The Movie/Episode item to launch.</param>
    /// <param name="user">The user for the static stream URL (api_key).</param>
    /// <param name="startTicks">Resume position in .NET ticks for an EPISODE launch (0/fresh sites pass nothing).</param>
    /// <returns>The VideoApp source URL (static or an episode HLS tier).</returns>
    public string GetVideoAppLaunchUrl(BaseItem item, Entities.User user, long startTicks = 0)
        => GetVideoAppLaunchUrl(item, user, startTicks, out _);

    /// <summary>
    /// The delivery-aware form (JF-565 review finding): <paramref name="resumeDelivered"/>
    /// tells the caller whether the position actually reached the launch URL, so the
    /// spoken announce cannot claim a resume the device will not deliver. False when
    /// the route is Static (no seek mechanism), when the item is not an Episode
    /// (task scope), or when the clamp degraded the slice to a fresh start.
    /// </summary>
    public string GetVideoAppLaunchUrl(BaseItem item, Entities.User user, long startTicks, out bool resumeDelivered)
    {
        VideoAppStreamDecision decision = ResolveVideoAppStreamDecision(item);
        _logger.LogDebug("VideoApp launch routing for '{ItemName}' ({ItemId}): {Reason}", item.Name, item.Id, decision.Reason);

        if (decision.Route == VideoAppStreamRoute.Static)
        {
            resumeDelivered = false;
            return GetVideoStreamUrl(item.Id.ToString(), user);
        }

        // JF-521 clamp, the episode-slice mirror: a stored position at or beyond the
        // runtime cannot be a legitimate mid-episode resume (only stale state reaches
        // it), and the slice would serve a zero-length playlist, so the fresh start
        // is the conservative truth. An UNKNOWN runtime cannot prove the position is
        // within the content (the zero-runtime .strm shape), so it fails closed to a
        // fresh start too (review finding: the fail-open form could mint an
        // unclamped slice that serves an empty playlist).
        long sliceTicks = item is MediaBrowser.Controller.Entities.TV.Episode
            ? ClampResumeTicksToRuntime(item, startTicks, "VideoApp launch")
            : 0;

        resumeDelivered = sliceTicks > 0;
        return GetEpisodeVideoAudioUrl(item.Id.ToString(), sliceTicks);
    }

    /// <summary>
    /// The ONE classification of "item kinds that ride the VideoApp launch path"
    /// (JF-505 simplify: the predicate had drifted between the resume-offer gate,
    /// which included LiveTvChannel, and the ResumeIntent router, which did not).
    /// Every site deciding whether an item is launched/gated/offered as VIDEO
    /// consumes this predicate; do not hand-write the type list again.
    /// Moved here from BaseHandler (JF-315 batch 5).
    /// </summary>
    /// <param name="item">The item to classify.</param>
    /// <returns>True when the item launches via VideoApp on a capable device.</returns>
    public static bool IsVideoAppLaunchItem(BaseItem? item)
        => item is MediaBrowser.Controller.Entities.Movies.Movie
            or MediaBrowser.Controller.Entities.TV.Episode
            or MediaBrowser.Controller.LiveTv.LiveTvChannel;

    /// <summary>
    /// The ONE classification of "an item the AUDIO launch path can never play" (JF-921
    /// hardening): the live-TV kinds (their static <c>/Audio/{id}/stream?static=true</c>
    /// URL serves an HLS manifest AudioPlayer cannot play) and any item whose runtime
    /// is EXPLICITLY zero or negative ticks (the live-content signature: a live source
    /// has no duration, and the 2026-10-31 incident item was recorded as zero duration).
    /// A NULL runtime is deliberately NOT a signal: an unprobed or .strm item keeps a
    /// null runtime yet plays through the static audio URL (the .strm shapes this repo
    /// live-verified, mirrored by the test suite's bare-Audio fixture convention), so
    /// only a recorded zero-or-negative duration rejects an item. Deliberately NOT
    /// "any video kind" and NOT a MediaType=Video exclusion (the JF-950 lesson):
    /// podcast Episodes are MediaType=Video yet live-verified playable through /Audio,
    /// so exactly these two named signals reject an item. A null item is not unplayable
    /// here either: null items are a routine launch shape (the raw static URL contract
    /// on <see cref="ResolveAudioLaunchSource"/>) and keep today's behavior. The
    /// Movie/Episode exemption from this verdict is applied at the CONSUMPTION sites
    /// (the PlayRandom pick site, the JF-979/JF-980 list-head skip sites, and the
    /// BuildAudioPlayerResponse chokepoint), never by widening this predicate: their
    /// audio launches are the live-verified JF-507 audio-only transcode and JF-587
    /// screenless degrade routes, which the zero-runtime .strm podcast shape rides
    /// (the same JF-950 constraint). The JF-921 review residual (the list-head
    /// handlers drawing their single items[0] candidate through the gated chokepoint
    /// with no skip-to-next-playable) is closed for the five handlers it named
    /// since JF-979, for the same-shape sites the JF-980 follow-up sweep
    /// covered, and for the coupled seams and registry residuals the
    /// JF-981/JF-985 rounds designed treatments for (the ONE enumerated site
    /// registry lives on the <see cref="IsBlockedAudioLaunch"/> consumer list
    /// below).
    /// </summary>
    /// <param name="item">The item to classify.</param>
    /// <returns>True when the item can never play through the audio launch path.</returns>
    public static bool IsUnplayableByAudioLaunch(BaseItem? item)
        => item != null
            && (item is MediaBrowser.Controller.LiveTv.LiveTvChannel
                or MediaBrowser.Controller.LiveTv.LiveTvProgram
                || item.RunTimeTicks is <= 0);

    /// <summary>
    /// The CONSUMPTION form of <see cref="IsUnplayableByAudioLaunch"/>: the verdict
    /// plus the Movie/Episode exemption, in ONE place so every guard site consumes
    /// the identical composite instead of hand-writing the type list beside the
    /// predicate (the IsVideoAppLaunchItem "do not hand-write the type list again"
    /// doctrine). The exemption exists because Movie/Episode audio launches are the
    /// live-verified JF-507 audio-only transcode and JF-587 screenless degrade
    /// routes, which the zero-runtime .strm podcast shape rides (the JF-950
    /// constraint: podcast Episodes are MediaType=Video yet playable through /Audio).
    /// Consumed at the BuildAudioPlayerResponse chokepoint, the PlayRandom pick
    /// site, the pre-commit guards on the queue-writing and re-issue paths
    /// (AddToQueue, PlayNext, the PlayIntent queue-head arm, the sleep-timer
    /// re-issue) so a blocked item is refused BEFORE any queue, now-playing or
    /// ledger state is written, and at the JF-979/JF-980 list-head skip sites,
    /// via <see cref="CopyPlayableAudioLaunchItems"/>, where a blocked candidate
    /// is skipped in favor of the next playable one instead of refusing the ask.
    /// THE ONE site registry (the canonical list; the doc comments on
    /// <see cref="IsUnplayableByAudioLaunch"/> and
    /// <see cref="CopyPlayableAudioLaunchItems"/> back-reference it): JF-979
    /// covered PlayFavorites, PlayLastAdded, Recommend, PlayByGenre and
    /// PlayByDecade; JF-980 covered PlayMoodMusic's mood-genre pick (both draw
    /// arms), the YesIntent confirmed album, artist and playlist arms, PlaySong's
    /// songs head, and SearchMedia's deduplicated result list; JF-981 closed the
    /// two coupled seams with DESIGNED treatments (not drop-in filters, their
    /// index contracts documented at each site): the album play composition
    /// (AlbumPlayService.BuildAlbumPlayResponseAsync, serving the direct PlayAlbum
    /// ask, the live MusicAlbum confirm, and the JF-345 cascade; the head filters
    /// every page/re-page window while the continuation triple stays in raw
    /// database space, the deep-resume rescan translates its filtered answer back
    /// to a raw index) and the shared artist-songs launch
    /// (CrossMediaFallback.BuildArtistSongsResponseAsync; the playable copy feeds
    /// the sort/resume/shuffle/queue while the seed keeps the raw page offset),
    /// plus their continuation tails (QueueContinuationFetcher.FetchAlbumTracks
    /// and FetchArtistSongs: raw-count advance, playable batch, and a loop past
    /// an all-blocked batch so a blocked row can never resurface through a later
    /// continuation page). JF-985 closed the three residuals the JF-981
    /// consumer walk filed, each with the same index discipline as the seams it
    /// extends: PlayArtistSongsIntentHandler's inline head (the verbatim twin
    /// treatment of the CrossMediaFallback head: playable copy into the
    /// sort/resume/shuffle/queue/launch, RAW page count as the seed offset, and
    /// the advance past an all-blocked first page; its tail was already covered
    /// by the shared FetchArtistSongs fix); the direct playlist flow
    /// (AlbumPlayService.BuildPlaylistPlayResponseAsync AND
    /// BuildAlbumShufflePlayResponseAsync: the playable copy feeds the ordered
    /// window, both shuffle derives (filter BEFORE the derive, so the committed
    /// shuffled queue and its FirstItemId can never hold a blocked id; removing
    /// never-playable rows is not a window, the JF-927 never-window rule targets
    /// Take(window) truncation), the session mirrors, and the CachedTracks seed,
    /// so the cached continuation's slot space is the FILTERED list by
    /// construction: the cache is a private in-memory list with no external
    /// database offset to stay aligned with, which is why this flow filters at
    /// the SEED where the DB arms keep raw slots); and the playlist fetch arm
    /// (QueueContinuationFetcher.FetchPlaylistItems: the cached leg serves the
    /// pre-filtered cache by the mint contract above, while the no-cache
    /// fallback leg applies the FetchAlbumTracks slice discipline: raw advance,
    /// playable batch, loop past an all-blocked slice). The
    /// AUDIOBOOK fetch arm (QueueContinuationFetcher.FetchAudiobookChapters) is
    /// deliberately NEVER a filter candidate of this family: its queue rows must
    /// mirror the concat endpoint's unpaged chapter enumeration and the
    /// segment-derived AudiobookPositionTracker timeline (the
    /// AudiobookPositionTracker.RecordScaledSegment coupling), so removing a
    /// chapter from the queue
    /// without the same removal from the concat would corrupt book resume.
    /// </summary>
    /// <param name="item">The item to classify (null keeps today's behavior).</param>
    /// <returns>True when the item must be refused an audio launch.</returns>
    public static bool IsBlockedAudioLaunch(BaseItem? item)
        => item is not (MediaBrowser.Controller.Entities.Movies.Movie or MediaBrowser.Controller.Entities.TV.Episode)
            && IsUnplayableByAudioLaunch(item);

    /// <summary>
    /// The shared skip-to-next-playable filter for the list-head handlers (JF-979;
    /// extended by the JF-980 same-class sweep: the covered sites are enumerated
    /// on the <see cref="IsBlockedAudioLaunch"/> consumer registry): a COPY of the
    /// candidate list with every <see cref="IsBlockedAudioLaunch"/>
    /// item removed, plus the guarded skip debug line (the treatment the JF-921
    /// PlayRandom pick site received). Those handlers launch their head through
    /// the JF-921-gated BuildAudioPlayerResponse chokepoint, so one blocked head
    /// would otherwise turn the whole ask into the MediaTypeNotAvailable refusal,
    /// and skipping only the head would leave the poison at track 2 to surface at
    /// the queue advance. Callers feed the returned list to BOTH the queue build
    /// and the head launch, before any now-playing write (JF-699
    /// derive-then-commit), and treat an empty result exactly like their
    /// zero-results branch. The copy never mutates the source list (the favorites
    /// cache or library manager may own it).
    /// </summary>
    /// <param name="candidates">The drawn candidate list.</param>
    /// <param name="logger">The calling handler's logger.</param>
    /// <param name="logLabel">The handler label for the debug line (e.g. "PlayFavorites").</param>
    /// <returns>A new list holding only candidates the audio launch can play.</returns>
    internal static List<BaseItem> CopyPlayableAudioLaunchItems(
        IReadOnlyList<BaseItem> candidates,
        ILogger logger,
        string logLabel)
    {
        List<BaseItem> playableItems = candidates.ToList();
        int skippedUnplayable = playableItems.RemoveAll(IsBlockedAudioLaunch);
        if (skippedUnplayable > 0)
        {
            logger.LogDebug(
                "{Label}: skipped {Count} live-TV or zero-duration item(s) unplayable through the audio launch (JF-979)",
                logLabel,
                skippedUnplayable);
        }

        return playableItems;
    }

    /// <summary>
    /// The medium a device is most recently known to be playing (JF-564). The transport
    /// intents that Alexa routes to the skill without the invocation name (pause, stop,
    /// next, previous) must answer differently per medium: only <see cref="PlayingMedium.Audio"/>
    /// can honestly be controlled via AudioPlayer directives; the VideoApp family cannot
    /// (no VideoApp.Stop exists and AudioPlayer.Play mid-video is a misdirect).
    /// Moved here from BaseHandler (JF-315 batch 5) with the resolver and the refusal.
    /// </summary>
    internal enum PlayingMedium
    {
        /// <summary>Nothing recorded (cold device, deleted item, or no manager wired):
        /// callers keep their pre-JF-564 behavior, so a cold handler never changes its
        /// music semantics.</summary>
        Unknown,

        /// <summary>The AudioPlayer pipeline owns the item (music, an audio-transcode
        /// launch of a movie/episode, or a book on the flat audio path): transport
        /// directives genuinely work.</summary>
        Audio,

        /// <summary>A Movie/Episode launched via VideoApp.</summary>
        Video,

        /// <summary>A live TV channel launched via VideoApp.</summary>
        LiveTv,

        /// <summary>An audiobook riding the VideoApp HLS path (NativeControlsForBooks).</summary>
        VideoAppAudiobook,

        /// <summary>Music riding the VideoApp HLS path (the JF-625 seek mode: a song
        /// or a whole-album concat). AudioPlayer directives cannot touch the stream and
        /// track navigation is seek-only, so the transport intents answer the honest
        /// refusal instead of emitting a parallel AudioPlayer.Play over it.</summary>
        VideoAppAudio,
    }

    /// <summary>
    /// Whether the medium is one the skill launched via VideoApp.Launch (and therefore
    /// one it cannot control with AudioPlayer directives).
    /// </summary>
    /// <param name="medium">The classified medium.</param>
    /// <returns>True for Video, LiveTv, VideoAppAudiobook and VideoAppAudio.</returns>
    internal static bool IsVideoAppMedium(PlayingMedium medium)
        => medium is PlayingMedium.Video or PlayingMedium.LiveTv or PlayingMedium.VideoAppAudiobook or PlayingMedium.VideoAppAudio;

    /// <summary>
    /// Whether the request context reports the stream as actively playing: the
    /// device's last-reported <c>playerActivity</c> (<c>context.AudioPlayer</c>) is
    /// PLAYING or BUFFER_UNDERRUN. BUFFER_UNDERRUN counts as playing because it is
    /// transient mid-playback rebuffering of the still-current stream, not a stopped
    /// one. Null-tolerant: a context carrying no AudioPlayer object at all reports
    /// false. Shared by PlayRadio's seed decision (JF-480) and
    /// PlaybackFinishedEventHandler's hasQueuedNext; ResumeIntentHandler deliberately
    /// keeps its own narrower PLAYING-only check and must NOT reuse this helper:
    /// resume should still act on an underrun-stalled stream (restart it), not treat
    /// it as "already playing, nothing to do".
    /// Moved here from BaseHandler (JF-315 batch 5) with the medium family it feeds.
    /// </summary>
    /// <param name="context">The Alexa request context (may carry no AudioPlayer object).</param>
    /// <returns>True when the device last reported active playback.</returns>
    internal static bool IsActivelyPlaying(Context? context)
    {
        string? activity = context?.AudioPlayer?.PlayerActivity;
        return string.Equals(activity, "PLAYING", StringComparison.Ordinal)
            || string.Equals(activity, "BUFFER_UNDERRUN", StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether the device's own AudioPlayer report says playback has HALTED (JF-890):
    /// an explicit <c>STOPPED</c>, <c>FINISHED</c> or <c>IDLE</c> playerActivity. A
    /// missing AudioPlayer object, a null activity, <c>PLAYING</c>,
    /// <c>BUFFER_UNDERRUN</c> and <c>PAUSED</c> all answer false: null or absent is
    /// NO report at all (the live JF-632 one-shot over seek-mode playback carried no
    /// AudioPlayer token, so absence cannot be read as stopped), and PAUSED names a
    /// loaded, resumable stream rather than a halted one. CAUTION (JF-868, the
    /// stop-routing reference): during ACTIVE VideoApp playback the device also
    /// reports a bare STOPPED, so a halt report alone never proves nothing is
    /// playing; it only withdraws the frozen token and ledger residue as proof that
    /// something IS playing (the device keeps the last played item in
    /// context.AudioPlayer across sessions, live corr 847bcda6).
    /// </summary>
    /// <param name="context">The Alexa request context (may carry no AudioPlayer object).</param>
    /// <returns>True when the device explicitly reported playback halted.</returns>
    internal static bool ReportsPlaybackHalted(Context? context)
    {
        string? activity = context?.AudioPlayer?.PlayerActivity;
        return string.Equals(activity, "STOPPED", StringComparison.Ordinal)
            || string.Equals(activity, "FINISHED", StringComparison.Ordinal)
            || string.Equals(activity, "IDLE", StringComparison.Ordinal);
    }

    /// <summary>
    /// JF-890: whether a VideoApp-family medium verdict from the belt
    /// (<see cref="ResolveScreenOwningMedium"/>) is corroborated as CURRENT by this
    /// request, for the loop/shuffle write gates. The live bug (corr 847bcda6): a
    /// fresh one-shot "attiva loop" with NOTHING playing, the context reporting
    /// playerActivity=STOPPED over the video token frozen at the last stop, got the
    /// video-medium refusal because the belt classified the medium from token and
    /// ledger alone regardless of activity. Corroborating legs, either suffices:
    /// the activity is not an explicit halt (<see cref="ReportsPlaybackHalted"/>
    /// false: PLAYING, BUFFER_UNDERRUN, PAUSED, or no report at all, which keeps the
    /// JF-632 one-shot over live seek-mode playback refusing), or the session still
    /// holds a now-playing item (<see cref="HasCurrentPlaybackEvidence"/>'s session
    /// legs; the JF-785 Leg B parity: during a movie the held item is the VideoApp
    /// evidence leg, and per JF-868 the common active VideoApp shape reports
    /// STOPPED, so the held item must keep the refusal standing). The TOKEN leg is
    /// deliberately NOT corroborating here: the frozen stale token is exactly the
    /// residue this predicate exists to discount. Scope: the loop/shuffle write
    /// gates plus the SetPlaybackSpeed belt read (JF-891, consumer-local; its
    /// bounded arm answers the plain no-media Tell where the old refusal carried
    /// AudioPlayer.Stop, and never launches) consult this; the JF-858 flat
    /// transport gates keep their own
    /// corroboration (there a stale token still corroborates, because their
    /// refusals guard stream-launching actions where refusing on a possibly-live
    /// VideoApp stream is the safe direction; the loop/shuffle writes launch
    /// nothing, so for them the honest idle answer is the safer trade).
    /// </summary>
    /// <param name="context">The Alexa request context (the playerActivity report).</param>
    /// <param name="session">The Jellyfin session (the held-item legs; may be null).</param>
    /// <returns>True when the VideoApp verdict may honestly ground a refusal.</returns>
    internal static bool IsVideoAppMediumCorroborated(Context? context, SessionInfo? session)
        => !ReportsPlaybackHalted(context)
            || SessionHoldsNowPlayingItem(session);

    /// <summary>
    /// The JF-655 active-audio signal: whether CURRENT evidence says the device is
    /// playing AudioPlayer audio. Two arms, either suffices: (a) the per-request
    /// platform report (<see cref="IsActivelyPlaying"/>, the context's own
    /// playerActivity), and (b) the event-owned flag on the device queue manager
    /// (set by <c>PlaybackStarted</c>, cleared by Stopped/Finished/Failed, in-memory
    /// so a fresh boot reads clear). This is the corroboration the re-launch gates
    /// demand because the medium classifier's Audio verdict comes from the
    /// PERSISTENT last-played ledger, which reads Audio long after playback stops
    /// (the live e2e finding: a speed ask on an idle device re-launched the stale
    /// track at the new rate). VideoApp mediums never consult this helper: those
    /// launches emit no events at all (the documented platform limit), so no flag
    /// can exist for them; their gates keep the honest VideoApp refusals.
    /// </summary>
    /// <param name="context">The Alexa context (device id for the flag read, playerActivity for the platform report).</param>
    /// <param name="queueManager">The caller's device queue manager (the flag store); null falls back to <c>Plugin.Instance</c>'s (the classifier-half idiom), and a null there simply leaves the platform-report arm.</param>
    /// <returns>True when the device is actively playing audio per its events or this request's player report.</returns>
    internal static bool IsAudioPlaybackActive(Context? context, DeviceQueueManager? queueManager)
    {
        if (IsActivelyPlaying(context))
        {
            return true;
        }

        // The ONE device-key extraction (the event writers' idiom), so the reader
        // and the writers can never drift onto different keys; the empty-string
        // fallback for an unattributed request lands on the shared slot the
        // manager's own guard rejects.
        string deviceId = context?.GetDeviceId() ?? string.Empty;
        return (queueManager ?? Plugin.Instance?.DeviceQueueManager)?.IsAudioPlaybackActive(deviceId) == true;
    }

    /// <summary>
    /// JF-892: whether the request's evidence is stale residue for a
    /// non-VideoApp medium verdict (Audio, or Unknown), the Audio mirror of the
    /// JF-890 video stale-residue bound (the write-family gate consults both).
    /// Unknown is covered because a live skill playback always has a written
    /// ledger entry, so Unknown plus a halt report and no live evidence is
    /// never a playing device (the wiped-ledger idle shape a frozen token would
    /// otherwise still drive writes through). An idle device keeps the song
    /// token frozen in <c>context.AudioPlayer</c> across sessions (the audio
    /// twin of the live corr 847bcda6 video shape), so the classifier's Audio
    /// verdict alone says nothing about liveness. Three legs, ALL required: the
    /// device reports an explicit
    /// halt (<see cref="ReportsPlaybackHalted"/>: STOPPED, FINISHED or IDLE; a
    /// null activity is NO report and never residue, which keeps every
    /// no-report request shape on the ordinary body), no session-held item
    /// corroborates (<see cref="SessionHoldsNowPlayingItem"/>, the JF-868 mirror:
    /// a bare STOPPED can name a live stream, so the halt report alone never
    /// proves idleness), and the JF-655 active-audio signal is off
    /// (<see cref="IsAudioPlaybackActive"/>; under a halt report only the
    /// event-owned flag arm can still fire, and reading it through the ONE signal
    /// keeps the re-launch gates and this predicate on one definition). PAUSED
    /// music always passes: it is not a halt report and the flag survives a
    /// pause. The frozen TOKEN is deliberately not evidence here, the same rule
    /// <see cref="IsVideoAppMediumCorroborated"/> applies to the video token.
    /// Scope: only the loop/shuffle write-family gate consults this.
    /// </summary>
    /// <param name="context">The Alexa request context (the halt report, the device id for the flag read).</param>
    /// <param name="session">The Jellyfin session (the held-item corroboration leg; may be null).</param>
    /// <param name="queueManager">The caller's device queue manager (the flag store); null falls back to <c>Plugin.Instance</c>'s (the classifier-half idiom).</param>
    /// <returns>True when the non-VideoApp verdict is residue of a halted playback with no live evidence.</returns>
    internal static bool IsStaleAudioPlaybackResidue(Context? context, SessionInfo? session, DeviceQueueManager? queueManager)
        => ReportsPlaybackHalted(context)
            && !SessionHoldsNowPlayingItem(session)
            && !IsAudioPlaybackActive(context, queueManager);

    /// <summary>
    /// The JF-655 review launch-token mint: the AudioPlayer.Play stream token an
    /// AudioPlayer.Play directive carries. CONDITIONAL by construction: a launch on a
    /// device with NO active same-item playback keeps the bare item id every earlier
    /// directive carried (dozens of pinned suites assert that exact shape), and only a
    /// launch REPLACING the actively-playing stream of the SAME item (the speed
    /// re-launch, the sleep re-issue, repeat-one) mints a launch-generation suffix
    /// (see <see cref="StreamTokenCodec.WithLaunchGeneration"/>) so the displacement
    /// classifier can tell the two same-item stream generations apart when Amazon
    /// delivers Started(new) before the displaced old stream's terminal event. A
    /// different item needs no generation (item identity already classifies its
    /// displacement); an absent or unattributed current token mints conservatively.
    /// Round-3 review finding: the gate is <see cref="IsAudioPlaybackActive"/> itself
    /// (flag OR context player report), the SAME evidence the re-launch gates accept,
    /// so a re-launch admitted via the context arm alone (the plugin-restart shape:
    /// the in-memory flag boots clear while the Echo still plays) still mints; the
    /// shared call also owns the manager+device-key resolution once.
    /// </summary>
    /// <param name="context">The Alexa context (device id for the flag read, current token for the same-item check).</param>
    /// <param name="itemId">The bare item GUID being launched.</param>
    /// <param name="queueManager">The caller's device queue manager (the flag store); null falls back to <c>Plugin.Instance</c>'s.</param>
    /// <returns>The stream token: the bare item id, or the generation-carrying composite.</returns>
    internal static string MintStreamToken(Context? context, string itemId, DeviceQueueManager? queueManager)
    {
        if (!IsAudioPlaybackActive(context, queueManager))
        {
            return itemId;
        }

        if (StreamTokenCodec.TryGetItemId(context?.AudioPlayer?.Token, out Guid playingItemId)
            && Guid.TryParse(itemId, out Guid launchingItemId)
            && launchingItemId != playingItemId)
        {
            return itemId;
        }

        return StreamTokenCodec.WithLaunchGeneration(itemId);
    }

    /// <summary>
    /// Classify what a device is playing from the JF-563 device last-played ledger plus
    /// the AudioPlayer token (JF-564) and the JF-568 recorded launch route. The ledger
    /// is the only record a VideoApp launch leaves (those launches never touch
    /// <c>context.AudioPlayer.Token</c>), and it is written by every launch site: the
    /// BuildAudioPlayerResponse chokepoint, the LastPlayedResponseInterceptor
    /// (movie/episode directives), the VideoApp builders (channel, video-audio,
    /// audiobook) and the sleep-timer re-issue (JF-628, the one AudioPlayer.Play
    /// minted outside the chokepoint), each recording its route beside the item.
    /// Classification rules,
    /// in order: an EMPTY ledger (or an unresolvable item) yields
    /// <see cref="PlayingMedium.Unknown"/> so a cold handler keeps its existing
    /// behavior; a token naming the ledger item yields <see cref="PlayingMedium.Audio"/>
    /// whatever the item kind (the audio pipeline owns it: a Movie can ride the
    /// audio-only transcode and a book the flat audio path, and on both the transport
    /// directives work) and skips the item resolve entirely; a ledger entry recorded
    /// on the AUDIO route yields <see cref="PlayingMedium.Audio"/> whatever the kind
    /// for the same reason and also skips the resolve (JF-568: a video-KIND item the
    /// skill launched through AudioPlayer, whose token a radio enqueue then moved
    /// without recording, is the ordinary queue-advance shape, not VideoApp
    /// displacement; classification is route-driven for recorded launches);
    /// otherwise the ledger item's kind decides via <see cref="IsVideoAppLaunchItem"/>
    /// (channel vs other video) and the AudioBook test, and any remaining item kind
    /// (music) is audio whose token merely moved with the queue advance. A NULL route
    /// (a queue persisted before JF-568) falls through to the kind rules exactly as
    /// before, so legacy files keep the pre-JF-568 classification. Handlers that need
    /// the resolved ITEM back (not just the medium) call
    /// <see cref="ResolveCurrentPlayingItem"/>, the item-returning sibling of this
    /// classification.
    /// Moved here from BaseHandler (JF-315 batch 5).
    /// </summary>
    /// <param name="context">The Alexa context (device id for the ledger read, AudioPlayer token).</param>
    /// <param name="libraryManager">The library manager, to resolve the ledger item id. Null yields Unknown.</param>
    /// <param name="queueManager">The caller's device queue manager (tests pass theirs); null falls back to <c>Plugin.Instance</c>'s.</param>
    /// <returns>The classified medium; Unknown when nothing is recorded.</returns>
    internal PlayingMedium ResolvePlayingMedium(Context? context, ILibraryManager? libraryManager, DeviceQueueManager? queueManager = null)
    {
        if (libraryManager == null)
        {
            return PlayingMedium.Unknown;
        }

        (string? lastPlayedId, DeviceQueueManager.LaunchRoute? recordedRoute, _) =
            ReadLastPlayedSnapshot(context, queueManager);
        if (!Guid.TryParse(lastPlayedId, out Guid lastPlayedItemId))
        {
            return PlayingMedium.Unknown;
        }

        // Sleep-suffixed tokens still carry the item id (StreamTokenCodec), so the
        // ownership check survives the composite form. It runs BEFORE the item
        // resolve: when the audio pipeline owns the ledger item (the modal music
        // shape), the answer is Audio whatever the kind and the DB read is skipped.
        if (StreamTokenCodec.TryGetItemId(context?.AudioPlayer?.Token, out Guid tokenItemId)
            && tokenItemId == lastPlayedItemId)
        {
            return PlayingMedium.Audio;
        }

        // JF-568: the recorded route owns the classification for recorded launches.
        // Route Audio means the AUDIO pipeline launched the ledger item (a Movie or
        // Episode on the JF-507 audio-only transcode, an audio-route episode since
        // JF-589, a flat-audio book), so a token that moved on is the ordinary
        // queue-advance/radio-enqueue shape, not VideoApp displacement; the answer
        // is Audio whatever the item kind and the resolve is skipped, mirroring the
        // token-ownership arm above. Only a VideoApp-routed (or legacy null-routed)
        // entry falls through to the kind-based rules below.
        if (recordedRoute == DeviceQueueManager.LaunchRoute.Audio)
        {
            return PlayingMedium.Audio;
        }

        BaseItem? item = libraryManager.GetItemById(lastPlayedItemId);
        if (item == null)
        {
            return PlayingMedium.Unknown;
        }

        return ClassifyLedgerItemKind(item, recordedRoute);
    }

    /// <summary>
    /// The ONE device-ledger read (JF-627): resolves the effective manager with the
        /// (SCOPE NOTE, the JF-627 gate-marker's F4: the two GetLastPlayedItemId
        /// announce readers in BaseHandler (~:403, ~:730) are deliberately OUTSIDE this
        /// helper - they hold no queueManager to unify; a future edit keyed on 'the ONE
        /// read' must not miss them.)
    /// classifier-half null contract (null falls back to <c>Plugin.Instance</c>'s)
    /// and returns the device's last-played snapshot, or <c>(null, null, null)</c> when
    /// no device id or no manager resolves. Every GetLastPlayedSnapshot reader
    /// (the medium classifier, the current-item resolver, the screen-owner belt,
    /// and RateItem's keep-alive check) goes through here so the null contract is
    /// defined once. JF-789 threads the freshness stamp as the third value (the
    /// ledger's recency bounds read it; the pair's JF-626 honest-bounds note
    /// extends to it unchanged).
    /// </summary>
    /// <param name="context">The Alexa context (the device id keys the ledger).</param>
    /// <param name="queueManager">The caller's device queue manager; null falls back to <c>Plugin.Instance</c>'s.</param>
    /// <returns>The (item id, recorded route, freshness stamp) snapshot, or nulls when nothing is readable.</returns>
    internal (string? ItemId, DeviceQueueManager.LaunchRoute? Route, DateTime? WrittenAt) ReadLastPlayedSnapshot(
        Context? context,
        DeviceQueueManager? queueManager)
    {
        // NOTE (JF-627 gate-marker F3): the shared AlexaContextExtensions.GetDeviceId()
        // returns empty-string-for-missing while this inline chain passes a present-but-empty
        // DeviceID through as a literal ledger key; the difference is theoretical today
        // (Alexa populates DeviceID whenever Device is present) but a device-key semantics
        // change must touch both (the JF-447 drift class).
        string? deviceId = context?.System?.Device?.DeviceID;
        DeviceQueueManager? ledgerManager = deviceId != null
            ? queueManager ?? Plugin.Instance?.DeviceQueueManager
            : null;
        return ledgerManager?.GetLastPlayedSnapshot(deviceId!)
            ?? (null, null, null);
    }

    /// <summary>
    /// JF-858: the ONE corroborated classifier answer for the flat transport gates
    /// (Pause/Stop/Cancel in PauseIntentHandler, Next/Previous and the APL taps
    /// through ProgressReporter.ServeAdjacentQueueItem, and Repeat in
    /// RepeatIntentHandler): <see cref="ResolvePlayingMedium"/> first, then a
    /// corroboration bound on the VideoApp-family answers. An entry classified as a
    /// VideoApp medium SURVIVES only when corroborated by live evidence
    /// (<see cref="HasCurrentPlaybackEvidence"/>, the ONE predicate) OR a
    /// within-window stamp
    /// (<see cref="DeviceQueueManager.IsWithinLastPlayedRecencyWindow"/>); an AGED
    /// stamp with NO live evidence degrades the answer to
    /// <see cref="PlayingMedium.Unknown"/>, so each family falls to its ordinary
    /// no-ledger path (Pause the JF-482 pause shape, Next/Previous the queue
    /// logic's silent Empty, Repeat the resolver's no-media tell whose tail is
    /// itself window-bounded since JF-789). The one quadrant this opens is the
    /// idle-device shape JF-789's window doc named as the flat gates' leftover.
    /// THE DISCRIMINATOR, decided per gate (both single forms were evaluated):
    /// the COMPOSITE, because each single form fails a different family on a
    /// LIVE-playback shape. The EVIDENCE arm is what keeps the long-session
    /// shapes refusing: a VideoApp stream on the NATIVE <c>/Videos</c> URL
    /// (codec-compatible movies/episodes, live TV) has NO server-side
    /// stamp-refresh mechanism (VideoApp playback fires no AudioPlayer events, so
    /// the JF-655 flag never sets, and Jellyfin's own endpoint is not observable
    /// plugin-side), so at minute 61 of such a movie the stamp is aged and only
    /// the session-held item or a stale token corroborates; the codec-routed
    /// remux movie/episode IS a plugin stream whose segments keep the stamp fresh
    /// (JF-858's interceptor link), but the evidence arm must still carry the
    /// native arm and the restart-straddle - a window-only bound would let
    /// Next/Repeat emit a parallel AudioPlayer.Play mid-video (the JF-564
    /// double-audio class). The
    /// WINDOW arm is what keeps the near-launch sessionless shapes refusing, and
    /// for Repeat it is LOAD-BEARING: the fall-through rides
    /// <see cref="ResolveCurrentPlayingItem"/>, whose within-window tail would
    /// return a fresh VideoApp-routed plain-Audio item into Repeat's restart
    /// branch (a parallel-audio hazard on a possibly-live stream whose session was
    /// dropped), so Repeat cannot take the evidence-only form. Pause and
    /// Next/Previous land on the same composite for the mirror reasons (Pause's
    /// branch never emits AudioPlayer.Play, so its risk is only the spoken line,
    /// but the evidence arm is what keeps the honest line for the held-session
    /// long movie; Next/Previous's queue logic structurally answers Empty without
    /// evidence, its current-item resolution reading exactly the predicate's
    /// legs). The belt (<see cref="ResolveScreenOwningMedium"/>) keeps its own
    /// JF-789 bound on the two hole arms and its unbounded classifier-first arm;
    /// this helper does not change it, and the classifier itself stays unbounded
    /// (the loop suite's days-old-resolvable pin still holds).
    /// COST (inherited shape, the belt's same note): the classifier resolves and
    /// reads the snapshot internally without exposing them, so the corroborated
    /// path reads the snapshot once more beside it (in-memory dictionary reads).
    /// </summary>
    /// <param name="context">The Alexa context (device id for the ledger read, AudioPlayer token for both the classifier and the evidence leg).</param>
    /// <param name="session">The Jellyfin session (the held-item and DTO evidence legs; may be null - a null session carries no evidence).</param>
    /// <param name="libraryManager">The library manager, to resolve the ledger item id. Null yields Unknown.</param>
    /// <param name="queueManager">The caller's device queue manager; null falls back to <c>Plugin.Instance</c>'s.</param>
    /// <returns>The classified medium, except a VideoApp-family medium with an AGED stamp and no live evidence degrades to Unknown.</returns>
    internal PlayingMedium ResolvePlayingMediumForFlatTransportGate(
        Context? context,
        SessionInfo? session,
        ILibraryManager? libraryManager,
        DeviceQueueManager? queueManager = null)
    {
        PlayingMedium medium = ResolvePlayingMedium(context, libraryManager, queueManager);
        if (!IsVideoAppMedium(medium))
        {
            return medium;
        }

        (_, _, DateTime? writtenAt) = ReadLastPlayedSnapshot(context, queueManager);
        return PlaybackLaunchBuilder.HasCurrentPlaybackEvidence(context, session)
            || DeviceQueueManager.IsWithinLastPlayedRecencyWindow(writtenAt)
            ? medium
            : PlayingMedium.Unknown;
    }

    /// <summary>
    /// The ONE belt-inclusive "does a VideoApp stream own the screen" answer
    /// (JF-632/JF-635): <see cref="ResolvePlayingMedium"/> first, then the raw
    /// ledger-route belt. The belt closes the classifier's two proven holes
    /// (the SleepTimer JF-632 evidence): (a) the SAME-ITEM seek-mode shape, where
    /// the native-controls delegation re-records the same track on the VideoApp
    /// route while the AudioPlayer token keeps naming it, so the classifier's
    /// token-ownership arm answers Audio; (b) the unresolvable ledger item
    /// (deleted movie/book), which answers Unknown. For both, a VideoApp-routed
    /// ledger entry WITHIN the recency window
    /// (<see cref="DeviceQueueManager.LastPlayedRecencyWindow"/>, JF-789) means a
    /// VideoApp stream owns the screen: the ledger item is
    /// re-resolved THROUGH the ONE kind kernel (<see cref="ClassifyLedgerItemKind"/>,
    /// which also owns the audiobook-before-Audio precedence), and an item that no
    /// longer resolves defaults to the video family (<see cref="PlayingMedium.Video"/>).
    /// Consumers that only need "video owns the screen, and is the payload music"
    /// reduce to <see cref="IsVideoAppMedium"/> plus a
    /// <c>medium == PlayingMedium.VideoAppAudio</c> check; the refusal STRINGS stay
    /// per action family (the BuildVideoAppTransportRefusal pattern: one shared
    /// shape answer, per-family wording). Current consumers: the loop/shuffle
    /// write-family gate (ProgressReporter.TryAnswerModeWriteMediumGate, feeding
    /// ApplyRepeatModeAsync and both shuffle handlers, itself bounded since JF-890
    /// by <see cref="IsVideoAppMediumCorroborated"/>), the sleep-timer re-issue
    /// gate (SleepTimerIntentHandler), and the playback-speed re-launch gate
    /// (SetPlaybackSpeedIntentHandler, migrated JF-637, its refusal arm bounded
    /// since JF-891 by the same corroboration predicate); Pause/Repeat/
    /// next-previous moved OFF this belt question in JF-858 onto the corroborated
    /// flat-gate classifier (<see cref="ResolvePlayingMediumForFlatTransportGate"/>).
    /// Cost note (inherited, not by construction): the classifier resolves the
    /// ledger item internally without exposing the outcome, so on the
    /// deleted-item path the belt re-resolves the same known-absent GUID once
    /// (the class <see cref="ResolveCurrentPlayingItem"/>'s tail guards against),
    /// and the snapshot is read twice (in-memory dictionary reads). The deeper
    /// fix, a classifier variant returning medium + snapshot + resolve outcome,
    /// is a family-wide refactor deliberately not taken here.
    /// </summary>
    /// <param name="context">The Alexa context (device id for the ledger read, AudioPlayer token).</param>
    /// <param name="libraryManager">The library manager, to resolve the ledger item id. Null keeps the classifier's answer (the belt cannot resolve).</param>
    /// <param name="queueManager">The caller's device queue manager (the last-played ledger); null falls back to <c>Plugin.Instance</c>'s (the ONE ledger-read contract, JF-627; formerly null disabled the belt alone, an artifact with no consumer since every production caller passes their DI manager).</param>
    /// <returns>The belt-corrected playing medium; the same values <see cref="ResolvePlayingMedium"/> yields, except the two belt holes resolve to their VideoApp-family mediums.</returns>
    internal PlayingMedium ResolveScreenOwningMedium(
        Context? context,
        ILibraryManager? libraryManager,
        DeviceQueueManager? queueManager)
    {
        PlayingMedium medium = ResolvePlayingMedium(context, libraryManager, queueManager);
        if (IsVideoAppMedium(medium))
        {
            return medium;
        }

        // The belt: a VideoApp-RECORDED route wins even when the classifier just
        // answered Audio (the same-item shape) or Unknown (nothing resolvable) -
        // but only within the ledger recency window (JF-789 step 4; null stamps
        // are the legacy tie and keep the belt answering, the window doc's
        // policy). A stamped entry outside the window lets the classifier's own
        // answer stand, so the
        // belt-consuming gates (loop, sleep, speed) see the aged entry like any
        // other aged non-VideoApp entry. This fork is the KNOWN TRADEOFF the
        // loop gate's shipped comment warned about, taken deliberately, with its
        // exact flip matrix: an EMPTY session (the realistic idle shape) falls
        // to each family's no-media path, and a session that still HOLDS the
        // played item flows through the family's ordinary held-item handling
        // (the loop mode write, the sleep re-issue, the speed re-launch), the
        // same handling an aged AUDIO-routed held item has always had; the
        // refusal STRINGS do not die (every fresh belt shape still refuses, and
        // the resolvable video-kind ladder below still refuses at any age).
        // ACCEPTED RESIDUAL: a belt-only
        // session (an unresolvable ledger item, or the same-item seek-mode shape)
        // running LONGER than the window loses the belt's protection mid-playback
        // (the concrete shape: NativeControlsForAudio seek mode, an album concat
        // past its first hour, the AudioPlayer token still naming the ledger
        // item, then a sleep/loop ask: the classifier answers Audio and the
        // handler may ship the parallel audio the belt exists to prevent). The
        // window's 60 minutes covers every ordinary session shape; the residual
        // requires the opt-in seek-mode flag plus an hour of continuous playback
        // plus the frozen-token shape, and no request-carried signal separates
        // "minute 61 of that session" from "idle days later" (JF-847: the frozen
        // token reads STOPPED either way). THE FOLLOW-UP SHIPPED (JF-858, the
        // video-audio segment tracker arm): the segment-observed stamp refresh
        // (DeviceQueueManager.RefreshLastPlayedStampForStream, fed by the
        // launch-time stream links) keeps a genuinely live video-audio stream's
        // stamp within the window at any session length, so this residual now
        // bites only the RESTART-STRADDLE shape - a plugin restart mid-playback
        // orphans the live stream (the links are in-memory by design) until the
        // next launch re-arms one. The JF-655 PlaybackStarted-flag arm was
        // evaluated and rejected: VideoApp streams fire no AudioPlayer events, so
        // the flag never sets for exactly these residual shapes.
        (string? lastPlayedId, DeviceQueueManager.LaunchRoute? recordedRoute, DateTime? writtenAt) =
            ReadLastPlayedSnapshot(context, queueManager);
        // JF-894: the belt question is "was this recorded by a VideoApp launch", and
        // the JF-894 audiobook route IS one, so both VideoApp routes arm the belt
        // (a same-item book shape with the token still naming the chapter must
        // belt-correct to VideoAppAudiobook exactly as the music shape does).
        if (!DeviceQueueManager.IsVideoAppRoute(recordedRoute)
            || !DeviceQueueManager.IsWithinLastPlayedRecencyWindow(writtenAt))
        {
            return medium;
        }

        BaseItem? ledgerItem = libraryManager != null && Guid.TryParse(lastPlayedId, out Guid ledgerGuid)
            ? libraryManager.GetItemById(ledgerGuid)
            : null;
        return ledgerItem != null
            ? ClassifyLedgerItemKind(ledgerItem, recordedRoute)
            // JF-894 code-review: an unresolvable item on the audiobook route keeps
            // the route's own verdict (a deleted book chapter mid-play is still a
            // book, and Video would flip the belt-consumer family); the bare
            // VideoApp route keeps the historical Video default (the JF-632 hole-b
            // closure, whose kind the route alone does not name).
            : recordedRoute == DeviceQueueManager.LaunchRoute.VideoAppAudiobook
                ? PlayingMedium.VideoAppAudiobook
                : PlayingMedium.Video;
    }

    /// <summary>
    /// The ONE ledger-item kind ladder (JF-626), the shared kernel of
    /// <see cref="ResolvePlayingMedium"/> and the displacement predicate in
    /// <see cref="ResolveCurrentPlayingItem"/>: given a resolved ledger item and
    /// its recorded launch route, which VideoApp-family medium is it? The JF-625
    /// lesson lives here: the VideoAppAudio arm was added to the classifier and to
    /// one of the (then three) hand-rolled item resolvers but missed the second,
    /// proving cross-reference comments do not keep parallel ladders in sync; a
    /// future launch kind lands here once and both readers follow.
    /// </summary>
    /// <param name="item">The resolved ledger item.</param>
    /// <param name="recordedRoute">The route recorded beside it (null = pre-JF-568 legacy).</param>
    /// <returns>The medium the item's kind and route classify as.</returns>
    private static PlayingMedium ClassifyLedgerItemKind(BaseItem item, DeviceQueueManager.LaunchRoute? recordedRoute)
    {
        // The ONE VideoApp kind predicate (JF-505: "do not hand-write the type list
        // again"), so a future launch kind added there classifies correctly here
        // instead of silently falling through to Audio; LiveTvChannel needs its own
        // medium arm first.
        if (IsVideoAppLaunchItem(item))
        {
            return item is MediaBrowser.Controller.LiveTv.LiveTvChannel
                ? PlayingMedium.LiveTv
                : PlayingMedium.Video;
        }

        if (AudiobookItems.IsAudioBook(item))
        {
            return PlayingMedium.VideoAppAudiobook;
        }

        // JF-894: the launch-time medium verdict (the route's full story lives on the
        // LaunchRoute.VideoAppAudiobook enum doc). The arm sits AFTER the two kind
        // arms (which already classify those shapes correctly) and BEFORE the music
        // arm, so the verdict settles ONLY the Audio-vs-book ambiguity the kind
        // ladder cannot; deliberately not first, so a mis-minted video-kind entry
        // keeps the kind answer. The classifier never re-derives book-ness by
        // climbing (a parentage probe is not music-safe: a plain song sits directly
        // inside its MusicAlbum, the same shape the verified climb accepts; the
        // JF-799 caller-intent doctrine). Pre-JF-894 ledger entries (route string
        // "VideoApp") keep the classification below; accepted residual, no migration.
        if (recordedRoute == DeviceQueueManager.LaunchRoute.VideoAppAudiobook)
        {
            return PlayingMedium.VideoAppAudiobook;
        }

        // JF-625 seek mode: an EXPLICITLY VideoApp-routed ledger entry that resolves to
        // a plain Audio track is the video-audio launch (a song or the album concat);
        // it must NOT fall through to Audio, whose queue-advance emits an
        // AudioPlayer.Play the platform cannot stop (double audio; no VideoApp.Stop
        // exists). A NULL route is the pre-JF-568 legacy shape, when music only ever
        // played on AudioPlayer: those keep Audio.
        if (recordedRoute == DeviceQueueManager.LaunchRoute.VideoApp
            && item is MediaBrowser.Controller.Entities.Audio.Audio)
        {
            return PlayingMedium.VideoAppAudio;
        }

        // Music (and any non-VideoApp-kind item): RecordLastPlayed pins the
        // user-initiated play while Enqueue-advanced queues move only the token, so
        // a token mismatch here is the ordinary queue-advance shape, not
        // displacement (the RepeatIntentHandler precedent).
        return PlayingMedium.Audio;
    }

    /// <summary>
    /// The ONE "resolve the currently playing item" resolver (JF-626), the
    /// item-returning sibling of <see cref="ResolvePlayingMedium"/>: it answers
    /// WHICH library item is current, not which medium, and every intent handler
    /// that needs the item (Repeat, RateItem, the playlist-edit family) consumes
    /// this instead of hand-rolling the arbitration (three drifted copies preceded
    /// it). Resolution order, mirroring the classifier's policy: the device
    /// last-played ledger DISPLACEMENT arm first (see below), then the AudioPlayer
    /// token via <see cref="StreamTokenCodec"/>, then the session's
    /// <c>FullNowPlayingItem</c> (a full <see cref="BaseItem"/> the session already
    /// holds: free, never re-resolved by id, JF-626), then the session's
    /// now-playing DTO (re-resolved by id: the server can report the DTO without
    /// the full item), then the ledger's last-played item as the final fallback.
    /// THE DISPLACEMENT ARM (one predicate, one home): the ledger is the only
    /// record a VideoApp launch leaves (those launches never touch
    /// <c>context.AudioPlayer.Token</c>), so when a NON-empty token DIFFERS from
    /// the ledger id and the recorded route is not Audio, the ledger item decides
    /// through the ONE kind kernel (<see cref="ClassifyLedgerItemKind"/>, shared
    /// with <see cref="ResolvePlayingMedium"/>): any VideoApp-family medium means
    /// the launch displaced the audio and IS what is playing (video-kind items and
    /// audiobooks, including the legacy null-route shape, plus the VideoApp-routed
    /// plain Audio track: the JF-625 seek-mode launch whose stale token names the
    /// pre-launch track), so the stale token must lose. Any other mismatch is the
    /// ordinary queue-advance shape (RecordLastPlayed pins the user-initiated play;
    /// the Enqueue directives that advance the queue never record), where the
    /// fresher token wins. The cheap displacement guards (token present, mismatched,
    /// route not Audio) run BEFORE the ledger item resolve (the
    /// ResolvePlayingMedium doctrine), so the modal music path pays one item
    /// resolve, not two.
    /// The ledger arm reads the caller's <paramref name="queueManager"/> with the
    /// SAME null contract as <see cref="ResolvePlayingMedium"/> (JF-627, closing
    /// the accidental divergence): null falls back to <c>Plugin.Instance</c>'s
    /// manager, so every caller rides the displacement arbitration. The
    /// playlist-edit family, whose pre-JF-627 shape was token+session-only by
    /// omission (it never took a queue manager), now resolves the displaced
    /// VideoApp item exactly as Repeat and RateItem do, and guards its stateful
    /// write with the JF-629 idle guard at its call site.
    /// The ledger tail is bounded by the ledger recency window
    /// (<see cref="DeviceQueueManager.LastPlayedRecencyWindow"/>, JF-789): on a
    /// device whose last playback was days ago it answers nothing, so the
    /// tail-riding families (RateItem, whose JF-626 stance deliberately rated
    /// the days-old item, plus Repeat and SetPlaybackSpeed, its unguarded
    /// riders) answer their no-item/no-media tells instead; WITHIN the window
    /// the tail still answers (the stance survives for the playback session it
    /// was recorded for). Null stamps (pre-JF-619 files) keep the tail
    /// answering (the legacy tie, the window doc's policy). A caller whose
    /// WRITE is stateful on "this is playing now" (the guarded families:
    /// favorite, media info, the loop toggle, playlist-edit) must STILL guard
    /// current evidence first (<see cref="HasCurrentPlaybackEvidence"/>, the
    /// JF-629 idle guard; all four families were migrated onto the ONE
    /// predicate in JF-785) AND pass <paramref name="allowLedgerTailAnswers"/>
    /// false, so an UNRESOLVABLE evidence shape (a now-playing DTO whose item
    /// was deleted mid-play or whose id is empty) falls to the family's
    /// no-media tell instead of the tail substituting an unrelated item (the
    /// JF-785 Leg A door; JF-789 step 5 evaluated folding the guard and the
    /// flag into this recency check and REJECTED the fold; see
    /// <see cref="HasCurrentPlaybackEvidence"/>'s doc for the recorded
    /// evidence).
    /// </summary>
    /// <param name="context">The Alexa context (device id for the ledger read, AudioPlayer token).</param>
    /// <param name="session">The Jellyfin session (full now-playing item first, DTO second).</param>
    /// <param name="libraryManager">The library manager, to resolve item ids.</param>
    /// <param name="queueManager">The caller's device queue manager (Repeat, RateItem pass theirs); the parameter has NO default so every caller states its choice: null falls back to <c>Plugin.Instance</c>'s (the classifier-half idiom, JF-627); tests pass theirs to stay hermetic.</param>
    /// <param name="logLabel">Caller identity for the displacement log line.</param>
    /// <param name="allowLedgerTailAnswers">Whether the non-displacement tail may answer (in addition to the recency window); false for the guarded families (JF-785 Leg A), true (default) for RateItem's JF-626 stance plus Repeat and SetPlaybackSpeed.</param>
    /// <returns>The currently playing item, or null when nothing is resolvable.</returns>
    internal BaseItem? ResolveCurrentPlayingItem(
        Context? context,
        SessionInfo? session,
        ILibraryManager libraryManager,
        DeviceQueueManager? queueManager,
        string logLabel = "CurrentItem",
        bool allowLedgerTailAnswers = true)
    {
        // The ONE ledger read (its helper owns the unified null contract; the
        // former "null disables the ledger arms" divergence was the playlist-edit
        // family's omission, not a policy; see the contract story in the doc above).
        // JF-789 threads the freshness stamp: the final tail answers only within
        // the ledger recency window (the bound's rationale lives on the window
        // constant).
        (string? lastPlayedId, DeviceQueueManager.LaunchRoute? recordedRoute, DateTime? writtenAt) =
            ReadLastPlayedSnapshot(context, queueManager);
        string? token = context?.AudioPlayer?.Token;

        BaseItem? ResolveId(string? id) =>
            !string.IsNullOrEmpty(id) && Guid.TryParse(id, out Guid guid)
                ? libraryManager.GetItemById(guid)
                : null;

        // The three data-in-hand guards before the ledger item's kind can matter:
        // when any fails (the modal music shape: audio-routed ledger, resolvable
        // token) the resolve is skipped, mirroring ResolvePlayingMedium. The
        // ownership compare is CODEC-safe (the same shape ResolvePlayingMedium's
        // ownership arm uses, review finding on the first JF-626 cut): a composite
        // sleep token naming the ledger item reads as OWNED, not as a mismatch, so
        // a re-armed token cannot manufacture a displacement verdict (and its
        // wasted ledger resolve plus misleading displacement log line).
        bool tokenNamesLedgerItem =
            StreamTokenCodec.TryGetItemId(token, out Guid tokenItemId)
            && Guid.TryParse(lastPlayedId, out Guid ledgerGuid)
            && tokenItemId == ledgerGuid;

        bool displacementPossible =
            lastPlayedId != null
            && !string.IsNullOrEmpty(token)
            && !tokenNamesLedgerItem
            && recordedRoute != DeviceQueueManager.LaunchRoute.Audio;

        BaseItem? ledgerItem = displacementPossible ? ResolveId(lastPlayedId) : null;
        // The classifier's kind kernel decides (JF-626: the one ladder, shared with
        // ResolvePlayingMedium): anything the ledger classifies as a VideoApp-family
        // medium displaced the stale audio token; Audio (the queue-advance shape)
        // did not.
        bool videoDisplacedAudio =
            ledgerItem != null
            && ClassifyLedgerItemKind(ledgerItem, recordedRoute) != PlayingMedium.Audio;

        if (videoDisplacedAudio)
        {
            _logger.LogInformation(
                "{Label}: AudioPlayer token {Token} was displaced by the {Route} launch of '{ItemName}' ({ItemId}); the ledger item is current",
                logLabel, token, recordedRoute, ledgerItem!.Name, lastPlayedId);
            return ledgerItem;
        }

        // The shared codec, not raw Guid.TryParse: tokens can be composite
        // ("{guid}|sleep:{ticks}", JF-447), and a raw parse would silently
        // decline to the session fallback while a sleep timer is armed.
        if (StreamTokenCodec.TryGetItemId(token, out Guid tokenId))
        {
            BaseItem? tokenItem = libraryManager.GetItemById(tokenId);
            if (tokenItem != null)
            {
                return tokenItem;
            }
        }

        // A full BaseItem the session already holds; no re-resolve by id (JF-626:
        // the playlist-edit family used to re-resolve this same item by id).
        if (session?.FullNowPlayingItem is { } sessionItem)
        {
            return sessionItem;
        }

        // The DTO tail: the server can report a now-playing DTO without the full
        // item (the shape the playlist-edit family has always covered); the id is
        // the only handle, so this leg re-resolves through the library.
        if (session?.NowPlayingItem is { } nowPlayingDto && nowPlayingDto.Id != Guid.Empty)
        {
            BaseItem? dtoItem = libraryManager.GetItemById(nowPlayingDto.Id);
            if (dtoItem != null)
            {
                return dtoItem;
            }
        }

        // The non-displacement tail: the ledger answers only when the caller
        // allows it (JF-785 Leg A: this flag gates every non-displacement ledger
        // answer; the live-evidence arms above are unaffected) AND the entry is
        // within the recency window (JF-789 step 3: the tail was deliberately
        // unbounded from JF-626 until this bound; RateItem's "rate the days-old
        // item" stance, with Repeat and SetPlaybackSpeed riding it, is bounded
        // now, and each family's red proof lives in its own suite). Null stamps
        // are the legacy tie and keep the tail answering (the window doc owns
        // the policy). The displacement resolve's cached item rides the SAME two
        // gates (code-review finding on the first JF-789 cut: with the resolve
        // run but the kind verdict Audio, the old `ledgerItem ??` prefix
        // returned the item regardless of either gate, so a guarded caller could
        // still receive it; that cached leg is reachable only through the legacy
        // null-route shape, whose stamps are also null, so the window's legacy
        // tie keeps those files answering and the FLAG leak is what this closes).
        // Reusing the cache when the tail may answer avoids a second resolve of
        // the same id.
        bool withinWindow = DeviceQueueManager.IsWithinLastPlayedRecencyWindow(writtenAt);
        // The tail's entire permission in ONE conjunction: the flag (the caller's
        // live-evidence gate) AND the window (the ledger's recency bound).
        bool tailMayAnswer = allowLedgerTailAnswers && withinWindow;
        if (allowLedgerTailAnswers && !tailMayAnswer)
        {
            // Null stamps resolve as within-window, so a refusal here always has a
            // stamp to name (the window doc owns the null policy).
            _logger.LogDebug(
                "{Label}: ledger tail refused (entry stamp {WrittenAt} outside the {Window}-minute recency window)",
                logLabel, writtenAt, DeviceQueueManager.LastPlayedRecencyWindow.TotalMinutes);
        }

        BaseItem? resolved = tailMayAnswer
            ? ledgerItem ?? ResolveId(lastPlayedId)
            : null;
        if (resolved is null)
        {
            _logger.LogDebug(
                "{Label}: no resolvable current item (token={Token}, lastPlayed={LastPlayed}, sessionItem={SessionItem})",
                logLabel, token, lastPlayedId, session?.FullNowPlayingItem?.Id);
        }

        return resolved;
    }

    /// <summary>
    /// The ONE current-evidence predicate for the JF-629 idle guard (JF-627 gave
    /// it a shared home beside the resolver whose contract names it): does ANY
    /// live evidence source exist, namely an AudioPlayer token or a session
    /// now-playing item in either shape (the held full item, which the resolver
    /// resolves first, or the DTO)? A stateful-write caller that skips its guard
    /// with nothing live would be answered by the resolver's recency-BOUNDED
    /// ledger tail (JF-789) whenever the last launch is within the window, so
    /// those callers refuse first and keep their own idle REACTION strings. The
    /// three pre-JF-627 inline guards (FavoriteToggle, MediaInfo,
    /// ProgressReporter.ApplyRepeatModeAsync) migrated onto this predicate in
    /// JF-785, each with its own red proof on the full-item-without-DTO shape.
    /// JF-858 added a second consumer class: the LIVE-EVIDENCE arm of the flat
    /// transport gates' corroboration bound
    /// (<see cref="ResolvePlayingMediumForFlatTransportGate"/>) reads this same
    /// predicate, so the gates' refusal and the guarded families' guard key on
    /// ONE definition of "evidence exists now".
    /// All four guarded families additionally pass
    /// <c>allowLedgerTailAnswers: false</c> at their resolver call (the JF-785
    /// Leg A door; the resolver's doc owns that contract), which makes this
    /// guard BELT over the flag: with the tail refused, the resolver's remaining
    /// answering arms are exactly this predicate's legs, so the two mechanisms
    /// encode one policy.
    /// THE FOLD WAS EVALUATED AND REJECTED (JF-789 step 5, the recorded
    /// evidence): the plan expected the recency bound to make this guard layer
    /// and the Leg A flag redundant, but a launch-recency STAMP cannot encode
    /// "evidence exists NOW": nothing clears the stamp when playback ends, so a
    /// FRESH-but-idle device (the song ended ten minutes ago) still passes any
    /// stamp-based check while this predicate correctly refuses -
    /// dissolving the guard would flip all four families' idle refusals into
    /// acting on the within-window item (MediaInfo would report a stopped track
    /// as "now playing", the exact JF-629 incident class; the discriminator is
    /// pinned by <c>CurrentItem_GuardedCaller_TailRefused_DefaultKeepsTail_JF785</c>,
    /// whose fresh no-token/no-session entry the default resolver still answers).
    /// The Leg A flag is likewise NOT redundant: it refuses tail substitution
    /// under UNRESOLVABLE live evidence even within the window (the
    /// queue-advance shape, where the ledger item is NOT what the DTO names),
    /// which the bound alone would let through.
    /// VIDEOAPP PARITY (JF-785 Leg B, deliberate boundary, pinned, no new
    /// leg): every FRESH VideoApp launch writes the launched item into the
    /// session's FullNowPlayingItem (AttachNowPlayingIfLaunched at the launch
    /// builders; the directive gate admits the VideoApp directive), and the
    /// next request from the same device resolves the SAME session, so during
    /// a movie the held-item leg IS the VideoApp evidence leg and the guarded
    /// families act on the movie exactly as RateItem does. Gate-marker
    /// correction (the first cut overclaimed "every delivered launch"): the
    /// RELAUNCH paths (ResumeIntentHandler's movie/episode/audiobook resumes,
    /// StartOverIntentHandler's restarts) deliver VideoApp launches with NO
    /// session write of their own; they rely on the ORIGINAL launch's write
    /// still being held, and a session that lost it answers per boundary (b)
    /// below. Two boundary facts, both deliberate:
    /// (a) an ENDED movie is indistinguishable from a playing one: the plugin
    /// never clears FullNowPlayingItem and a VideoApp launch reports nothing to
    /// the server, so the held item stays evidence until the session object is
    /// dropped or a later playback report replaces it, and the guarded families
    /// keep acting on it exactly as unguarded RateItem does on its (now
    /// window-bounded) tail; (b) the device ledger is deliberately NOT an
    /// evidence source even after JF-789's recency bound: a launch-recency
    /// stamp still cannot say the playback is LIVE, because nothing clears it
    /// when playback ends and a fresh-but-idle entry would answer as evidence
    /// (the same conflation that rejected the guard fold above), so a
    /// video-first device whose session has LOST the held item (a server restart, the
    /// session dropped for inactivity, a session-lookup miss) keeps the
    /// no-media answer; the boundary pins live in
    /// PlaylistEditIntentHandlerTests (revisited unchanged by JF-789 step 5).
    /// JF-893 BOUNDARY FACT (the halt-report question, decided per family):
    /// this predicate's TOKEN leg deliberately still passes on stale audio
    /// residue (an explicit halt report over the frozen token with no held
    /// item and the JF-655 flag off; <see cref="IsStaleAudioPlaybackResidue"/>'s
    /// doc owns the legs): evidence-of-existence here is deliberately weaker
    /// than proof-of-liveness, because the three item-scoped families behind
    /// this guard (FavoriteToggle, MediaInfo, PlaylistEdit) resolve "this"
    /// from the frozen token right after playback halts, which is their
    /// canonical just-stopped interaction. The loop/shuffle write family
    /// instead treats the same shape as residue (JF-892, its own gate). The
    /// per-family accept decisions and rationales live at the three guard
    /// sites (JF-893); a fourth guarded family must decide, not inherit.
    /// </summary>
    /// <param name="context">The Alexa context (the AudioPlayer token leg).</param>
    /// <param name="session">The Jellyfin session (the held-item and DTO legs).</param>
    /// <returns>True when at least one live evidence source exists.</returns>
    internal static bool HasCurrentPlaybackEvidence(Context? context, SessionInfo? session)
        => !string.IsNullOrEmpty(context?.AudioPlayer?.Token)
            || SessionHoldsNowPlayingItem(session);

    /// <summary>
    /// Whether the Jellyfin session still holds a now-playing item (the full
    /// entity or its DTO): the ONE held-item definition (JF-890 extraction),
    /// shared by <see cref="HasCurrentPlaybackEvidence"/> and
    /// <see cref="IsVideoAppMediumCorroborated"/> so the two evidence predicates
    /// cannot drift onto different legs (the JF-625 parallel-ladders lesson).
    /// </summary>
    /// <param name="session">The session to inspect; null holds nothing.</param>
    /// <returns>True when either now-playing slot is populated.</returns>
    private static bool SessionHoldsNowPlayingItem(SessionInfo? session)
        => session?.FullNowPlayingItem != null || session?.NowPlayingItem != null;

    /// <summary>
    /// The ONE per-medium answer for the queue-navigation transport intents during a
    /// VideoApp-family medium (JF-564), shared by the Next and Previous entries so the
    /// policy cannot drift between the twins. A VideoApp launch (movie/episode/live
    /// TV/book) does not replace the session's music queue, so the queue-advance logic
    /// would either return a silent Empty (the video item is not in the queue) or, with
    /// a stale music queue still pinned to the pre-video track, emit a misdirected
    /// AudioPlayer.Play mid-video. Video and live TV answer the honest navigate line;
    /// a VideoApp book keeps the silent Empty (chapter navigation is its own feature).
    /// Pause is NOT a caller (its response keeps the AudioPlayer.Stop directive and a
    /// different line); Audio and Unknown return null so the caller keeps its existing
    /// behavior.
    /// Moved here from BaseHandler (JF-315 batch 5). The two Tells stay hand-written
    /// (plain <c>ResponseStrings.Get</c> + <c>ResponseBuilder.Tell</c>): both keys are
    /// plain-text-only in every locale (no SSml twin), so the SpeechBuilder.TellLocalized
    /// SSML/plain ternary does not fit and reintroducing a zero-caller helper is banned.
    /// </summary>
    /// <param name="medium">The classified playing medium.</param>
    /// <param name="locale">The request locale, for the honest strings.</param>
    /// <returns>The transport refusal response, or null when the medium is controllable.</returns>
    internal static SkillResponse? BuildVideoAppTransportRefusal(PlayingMedium medium, string locale)
        => medium switch
        {
            PlayingMedium.Video => ResponseBuilder.Tell(ResponseStrings.Get("CannotNavigateVideoByVoice", locale)),
            PlayingMedium.LiveTv => ResponseBuilder.Tell(ResponseStrings.Get("CannotNavigateLiveTvByVoice", locale)),
            PlayingMedium.VideoAppAudiobook => ResponseBuilder.Empty(),
            PlayingMedium.VideoAppAudio => ResponseBuilder.Tell(ResponseStrings.Get("CannotNavigateMusicByVoice", locale)),
            _ => null,
        };

    /// <summary>
    /// Build the canonical VideoApp.Launch response (JF-505 shared launch chokepoint).
    /// Every Movie/Episode/live-TV launch site must build its response through this
    /// helper so the screenless-device capability gate cannot drift between handlers:
    /// a VideoApp.Launch sent to a device whose SupportedInterfaces lacks VideoApp (an
    /// Echo Dot) is rejected by the platform with an audible directive error (device
    /// evidence 2026-09-06), so without the interface NO directive is emitted and the
    /// localized <c>VideoRequiresScreen</c> Tell answers instead.
    /// JF-501: intent-driven launch sites must prefer the progressive-announce variant
    /// <see cref="BuildVideoAppLaunchResponseAsync"/>; this sync builder is the shape
    /// for non-intent requests (APL carousel taps), where the announce keeps riding the
    /// final response. The HandleFuzzyMiss auto-play delegate went async in JF-538, so
    /// it is no longer bound to this sync shape.
    /// Moved here from BaseHandler (JF-315 batch 5) beside
    /// <see cref="BuildVideoAppAudioResponse"/> (its audio-content mirror).
    /// </summary>
    /// <param name="context">The Alexa context, for device capability detection.</param>
    /// <param name="locale">The request locale, for the capability Tell string.</param>
    /// <param name="sourceUrl">The VideoApp source URL (from <see cref="GetVideoAppLaunchUrl(BaseItem, Entities.User, long)"/> or the live-TV resolver).</param>
    /// <param name="title">The video item metadata title.</param>
    /// <param name="outputSpeech">Optional now-playing announce.</param>
    /// <returns>The VideoApp.Launch response, or the VideoRequiresScreen Tell on a device without the VideoApp interface.</returns>
    internal SkillResponse BuildVideoAppLaunchResponse(
        Context? context,
        string locale,
        string sourceUrl,
        string title,
        IOutputSpeech? outputSpeech = null)
    {
        // JF-687: a token-gated source URL (the episode/movie remux mint) with an empty
        // secret is dead at the route gate; refuse by throwing instead of emitting the
        // directive (JF-699 item 1: RequestPipeline translates the exception into the
        // configuration Tell). The live-TV resolver URLs carry no plugin token and pass
        // through unchanged.
        EnsureStreamTokenDeliverable(sourceUrl);

        if (!Interface.VideoAppCapabilities.DeviceSupportsVideoApp(context))
        {
            _logger.LogDebug(
                "VideoApp launch of '{Title}' skipped: device {DeviceId} does not support the VideoApp interface",
                title,
                context?.System?.Device?.DeviceID ?? "unknown");
            return ResponseBuilder.Tell(ResponseStrings.Get("VideoRequiresScreen", locale));
        }

        return new SkillResponse
        {
            Version = "1.0",
            Response = new ResponseBody
            {
                // VideoApp.Launch must NOT include shouldEndSession; Alexa rejects it.
                ShouldEndSession = null,
                OutputSpeech = outputSpeech,
                Directives = new List<IDirective>
                {
                    new Directive.VideoAppLaunchDirective
                    {
                        VideoItem = new Directive.VideoItem
                        {
                            Source = sourceUrl,
                            Metadata = new Directive.VideoItemMetadata
                            {
                                Title = title
                            }
                        }
                    }
                }
            }
        };
    }

    /// <summary>
    /// JF-501 progressive-announce variant of <see cref="BuildVideoAppLaunchResponse"/>:
    /// the announce, when the request can carry one, is spoken as an awaited
    /// progressive response via <see cref="SpeakVideoLaunchAnnounceAsync"/> and the
    /// returned launch response carries the VideoApp.Launch directive only (no
    /// OutputSpeech), so the Echo Show player cannot cut the announcement
    /// mid-sentence when it opens. Every capability and gate of the sync builder is
    /// preserved: the announce decision runs BEFORE the launch build, so a
    /// screenless device never hears a progressive announce followed by the
    /// capability Tell, and a null announce (toggle off) keeps today's silent shape.
    /// Moved here from BaseHandler (JF-315 batch 5); the progressive send still
    /// reaches the handler's virtual SendProgressiveResponse through the
    /// composition-time delegate.
    /// </summary>
    /// <param name="context">The Alexa context, for device capability detection.</param>
    /// <param name="request">The skill request, for the progressive-response vehicle.</param>
    /// <param name="locale">The request locale, for the capability Tell string.</param>
    /// <param name="sourceUrl">The VideoApp source URL (from <see cref="GetVideoAppLaunchUrl(BaseItem, Entities.User, long)"/> or the live-TV resolver).</param>
    /// <param name="title">The video item metadata title.</param>
    /// <param name="outputSpeech">Optional now-playing announce; spoken progressively when the request type allows, else attached to the final response.</param>
    /// <returns>The VideoApp.Launch response, or the VideoRequiresScreen Tell on a device without the VideoApp interface.</returns>
    internal async Task<SkillResponse> BuildVideoAppLaunchResponseAsync(
        Context? context,
        Request? request,
        string locale,
        string sourceUrl,
        string title,
        IOutputSpeech? outputSpeech = null)
    {
        // JF-687: the config refusal precedes the progressive announce, so a broken
        // configuration never speaks a now-playing it then refuses to deliver (the sync
        // builder re-checks at its own delivery decision; JF-699 item 1: the refusal is
        // the throwing guard, translated once by RequestPipeline).
        EnsureStreamTokenDeliverable(sourceUrl);

        outputSpeech = await SpeakVideoLaunchAnnounceAsync(context, request, outputSpeech).ConfigureAwait(false);
        return BuildVideoAppLaunchResponse(context, locale, sourceUrl, title, outputSpeech);
    }

    /// <summary>
    /// The JF-586 EPISODE launch chokepoint: a Movie/Episode launch through the shared
    /// VideoApp family that lands on a SCREENLESS device (an Echo Dot, the Alexa web
    /// simulator) degrades to the AudioPlayer audio-only launch instead of the
    /// <c>VideoRequiresScreen</c> refusal, because an episode is AUDIO content a
    /// speaker can still play (the <see cref="BuildVideoAppAudioResponse"/> degrade
    /// precedent, the JF-505 family). The degrade rides
    /// <see cref="ResolveAudioLaunchSource"/>
    /// (JF-507): an episode whose audio codec has no Echo decoder (eac3/ac3/truehd/
    /// dts) routes to the audio-only episode HLS transcode with the resume position
    /// minted as <c>?start=</c> (directive offset 0); a decodable episode keeps the
    /// static <c>/Audio/{id}/stream</c> URL with the resume offset on the DIRECTIVE
    /// (AudioPlayer can seek a static stream; the VideoApp Static route cannot, which
    /// is why the same episode refuses-to-resume there). The stored position is
    /// clamped by the same JF-565 rule the VideoApp slice applies: a position at or
    /// beyond the runtime (or an UNKNOWN runtime, the zero-tick .strm shape) fails
    /// closed to a fresh start, so the degrade never mints an offset the stream
    /// cannot serve. The caller-chosen announce rides the FINAL response on the
    /// degrade (AudioPlayer playback does not steal the audio channel the way a
    /// fast-start VideoApp player does, the JF-501 observation; on that route the
    /// announce stays progressive inside <see cref="BuildVideoAppLaunchResponseAsync"/>
    /// exactly as today). On a VideoApp-capable device the builder passes through
    /// to that method for every episode EXCEPT a podcast listen (the JF-639 arm
    /// in the remarks below), so the capable TV path (codec-routed URL,
    /// progressive announce, shouldEndSession omitted) is byte-identical.
    /// SCOPE (JF-586): only an EPISODE degrades; a Movie (or any other item routed
    /// here by <see cref="IsVideoAppLaunchItem"/>) keeps the capability refusal on a
    /// screenless device, the pre-existing behavior. The caller's
    /// <paramref name="sourceUrl"/> stays what
    /// <see cref="GetVideoAppLaunchUrl(BaseItem, Entities.User, long)"/> resolved:
    /// the URL-first announce gate (JF-565) runs at the caller before this call, and
    /// the URL itself is consumed on the capable route only.
    /// </summary>
    /// <param name="context">The Alexa context, for the JF-505 screenless-device check.</param>
    /// <param name="request">The skill request (JF-501 progressive announce vehicle on the capable route).</param>
    /// <param name="locale">The request locale, for the capability Tell string a non-Episode keeps.</param>
    /// <param name="item">The Movie/Episode item being launched; only an Episode leaves the VideoApp route.</param>
    /// <param name="user">The plugin user (static stream URL on the degrade; standing podcast rate on the JF-639 arm).</param>
    /// <param name="sourceUrl">The VideoApp source URL the caller already resolved (capable route only).</param>
    /// <param name="resumeTicks">The resume position the caller resolved (the JF-565 slice input; feeds the degrade's offset).</param>
    /// <remarks>
    /// JF-589 AUDIO-SHAPE ROUTE: an EPISODE whose media streams positively prove
    /// AUDIO-ONLY content (at least one audio stream and NO video stream, the
    /// .strm podcast shape of the 2026-09-18 incident) routes to the AudioPlayer
    /// degrade EVEN on a VideoApp-capable device. VideoApp playback is
    /// POSITION-BLIND (no AudioPlayer context updates, no events on stop), so a
    /// VideoApp listen of a podcast loses its position entirely and the next
    /// resume lands BEHIND where the user actually listened (device-captured
    /// 2026-09-18: 81 seconds of listening, the stop's context still reported the
    /// pre-launch offset). AudioPlayer tracks the position correctly, so position
    /// tracking wins over the seek bar for audio content: the trade-off is that
    /// these items lose the VideoApp scrubber they technically could have had.
    /// JF-639 PODCAST LISTEN (2026-09-26): the streams probe above only fires on
    /// PROBED items; an unprobed .strm podcast episode persists ZERO media
    /// streams, so the next-episode continuation of a listened podcast still
    /// launched VideoApp and silently switched the listening surface (speed,
    /// transport and sleep timer all stop working over VideoApp). The
    /// podcast-listen discriminator widens the audio-only evidence with the
    /// AUDIO-SOURCE shape (see <see cref="IsPodcastListenEpisode"/>), and the
    /// launch it mints honors the user's standing podcast rate
    /// (JF-636), matching the PlayPodcast launch of the same item.
    /// A REAL TV episode (a video stream present, a video-file or video-URL
    /// source) keeps the VideoApp path unchanged, and every probe FAILS OPEN: a
    /// thrown probe or a shape that proves nothing (no streams, no audio stream,
    /// a non-audio source) keeps today's VideoApp behavior on capable devices -
    /// the audio-route only fires on positive audio-content evidence. Probe
    /// cost: one <c>GetMediaStreams</c> read on every episode launch the
    /// audio-source arm does not short-circuit (JF-639 widened the probe past
    /// the capable-only gate), a
    /// second in-memory read of the streams the caller's codec routing already
    /// fetched once for the VideoApp URL, plus string reads of item properties
    /// the DB already holds; no new network I/O.
    /// </remarks>
    /// <param name="outputSpeech">The caller-chosen announce (fresh play keeps the now-playing/next/latest wording; the caller's resumeDelivered gate already picked the position-bearing form where the caller runs one (the arms that pass ungated ticks, e.g. PlayVideo, keep the informational-position-only semantics their capable route has always had) where the VideoApp route delivers it).</param>
    /// <returns>The VideoApp.Launch response on a capable device; the AudioPlayer.Play launch for a podcast-listen Episode on every device and for any Episode on a screenless one; the VideoRequiresScreen Tell for every other item on a screenless one.</returns>
    internal async Task<SkillResponse> BuildEpisodeLaunchResponseAsync(
        Context? context,
        Request? request,
        string locale,
        BaseItem item,
        Entities.User user,
        string sourceUrl,
        long resumeTicks,
        IOutputSpeech? outputSpeech = null)
    {
        bool capable = Interface.VideoAppCapabilities.DeviceSupportsVideoApp(context);
        bool isEpisode = item is MediaBrowser.Controller.Entities.TV.Episode;

        // JF-639 PODCAST LISTEN (supersedes the JF-589 capable-device arm, whose
        // audio-only streams shape is one of this discriminator's two evidence
        // arms): an episode whose content is an AUDIO listen rides the AudioPlayer
        // route on EVERY device, with the user's standing podcast rate honored
        // exactly like the PlayPodcast launch of the same item. The user's podcast
        // continuation must not switch surface: over VideoApp there is no speed
        // re-launch, no transport control, no sleep timer, and no position
        // tracking (JF-589's position-blindness, the same reason this arm fires on
        // capable devices too).
        if (isEpisode && IsPodcastListenEpisode(item))
        {
            int standingRate = Util.PlaybackSpeed.ResolveStandingRate(user);
            _logger.LogInformation(
                "Episode launch of '{Title}' ({ItemId}) on device {DeviceId} is a podcast listen (audio content): continuing on the AudioPlayer route with the standing rate {RatePerMille}/1000 (JF-639)",
                item.Name,
                item.Id,
                context?.System?.Device?.DeviceID ?? "unknown",
                standingRate);
            return BuildEpisodeAudioLaunch(item, user, context, resumeTicks, outputSpeech, standingRate);
        }

        if (isEpisode && !capable)
        {
            _logger.LogDebug(
                "Episode launch of '{Title}' on device {DeviceId} without the VideoApp interface: degrading to the AudioPlayer audio-only route (JF-586)",
                item.Name,
                context?.System?.Device?.DeviceID ?? "unknown");
            return BuildEpisodeAudioLaunch(item, user, context, resumeTicks, outputSpeech);
        }

        return await BuildVideoAppLaunchResponseAsync(context, request, locale, sourceUrl, item.Name, outputSpeech).ConfigureAwait(false);
    }

    /// <summary>
    /// The JF-639 podcast-listen discriminator: POSITIVE evidence that an Episode's
    /// content is an AUDIO listen, so its launch belongs on the AudioPlayer route
    /// whatever the device (see the remarks on
    /// <see cref="BuildEpisodeLaunchResponseAsync"/>). Jellyfin has NO podcast
    /// item type and NO podcasts library CollectionType (verified against the
    /// 10.11.8 and 12.0.0 SDK enums and the live 12.1 server), and the production
    /// podcast library is CollectionType=tvshows exactly like a real TV library,
    /// so the discriminator reads the episode's own CONTENT truth instead. Two
    /// evidence arms, both fail-open (anything ambiguous keeps the VideoApp
    /// route; the audio route only fires on positive audio-content evidence, so
    /// TV can never be misrouted by a guess):
    /// <list type="number">
    /// <item>The JF-589 audio-only media-streams shape: readable streams with at
    /// least one audio stream and NO video stream (a probed .strm podcast, a
    /// radio-drama rip).</item>
    /// <item>The JF-639 audio-source shape: the item's SOURCE is audio - a
    /// shortcut (.strm) whose target is an http(s) URL with an audio file
    /// extension (the unprobed IlPost podcast shape: MP3 inside a video-typed
    /// Episode with ZERO persisted media streams, live-verified 2026-09-26), or a
    /// non-shortcut item whose own path carries an audio file extension (a
    /// podcast library of local MP3s). A REAL TV episode (an .mkv/.mp4 local
    /// file, an HLS .m3u8 URL) proves nothing here and keeps the VideoApp
    /// route.</item>
    /// </list>
    /// Probe cost: one media-streams DB read plus string reads of DB-held item
    /// properties; no file I/O, no network.
    /// </summary>
    /// <param name="item">The Episode being launched.</param>
    /// <returns>True when the episode's content is positively audio.</returns>
    private bool IsPodcastListenEpisode(BaseItem item)
        // String-source arm FIRST: the .strm podcast shape resolves without the
        // media-streams DB read, so the podcast path pays strings only.
        => IsAudioSourceEpisode(item) || IsAudioOnlyEpisode(item);

    /// <summary>
    /// The JF-639 audio-source arm of <see cref="IsPodcastListenEpisode"/>: see
    /// that method's doc for the evidence contract and the fail-open direction.
    /// </summary>
    private static bool IsAudioSourceEpisode(BaseItem item)
    {
        if (item.IsShortcut)
        {
            // A .strm whose payload URL is http(s) audio (the IlPost shape). A
            // shortcut to anything else (a local path, an HLS playlist, an
            // extensionless URL) proves nothing: fail open to the VideoApp route.
            return IsHttpAudioUrl(item.ShortcutPath);
        }

        // A local audio file inside a video-typed library (a podcast library of
        // downloaded MP3s). A video extension (.mkv/.mp4/...) proves nothing.
        return !string.IsNullOrWhiteSpace(item.Path)
            && AudioFileExtensions.Contains(System.IO.Path.GetExtension(item.Path));
    }

    /// <summary>
    /// Whether the given string is an absolute http(s) URL whose path carries an
    /// audio file extension (<see cref="AudioFileExtensions"/>). Query strings and
    /// fragments are ignored (the extension is read off the URL path); a null,
    /// non-URL, non-http(s) or extensionless value proves nothing.
    /// </summary>
    private static bool IsHttpAudioUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        return (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && AudioFileExtensions.Contains(System.IO.Path.GetExtension(uri.AbsolutePath));
    }

    /// <summary>
    /// The audio file extensions that positively identify AUDIO content for the
    /// JF-639 podcast-listen discriminator (source URLs and local paths). Video
    /// containers (.mp4/.mkv/.avi/.webm/...) and playlist forms (.m3u8/.m3u) are
    /// deliberately absent: those do not prove an audio listen.
    /// </summary>
    private static readonly FrozenSet<string> AudioFileExtensions = new[]
    {
        ".mp3", ".m4a", ".m4b", ".aac", ".ogg", ".oga", ".opus", ".flac", ".wav", ".wma"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The JF-586/JF-589/JF-639 episode AudioPlayer launch body, shared by the two
    /// entry conditions (screenless device, podcast-listen content on any device)
    /// so the clamp, the audio-source resolution and the announce ride cannot
    /// drift. JF-636: the podcast-listen entry threads the user's standing rate
    /// (the PlayPodcast launch shape); the screenless degrade of VIDEO content
    /// keeps the identity rate, today's behavior.
    /// </summary>
    private SkillResponse BuildEpisodeAudioLaunch(
        BaseItem item,
        Entities.User user,
        Context? context,
        long resumeTicks,
        IOutputSpeech? outputSpeech,
        int ratePerMille = Util.PlaybackSpeed.NormalPerMille)
    {
        // The JF-565 clamp, audio-route mirror: a stored position at or beyond
        // the runtime cannot be a legitimate mid-episode resume (only stale
        // state reaches it), and an UNKNOWN runtime cannot prove the position
        // is within the content (the zero-runtime .strm shape), so both fail
        // closed to a fresh start rather than minting an offset the stream
        // cannot serve.
        long safeTicks = ClampResumeTicksToRuntime(item, resumeTicks, "Episode audio route");
        int offsetMs = (int)Math.Min(TimeSpan.FromTicks(safeTicks).TotalMilliseconds, int.MaxValue);
        string itemId = item.Id.ToString();
        AudioLaunchSource source = ResolveAudioLaunchSource(item, itemId, user, offsetMs, ratePerMille: ratePerMille);
        SkillResponse response = BuildAudioPlayerResponse(
            PlayBehavior.ReplaceAll,
            source,
            itemId,
            item,
            user,
            context);

        // The caller-chosen announce rides the final response: the wording gate
        // already ran at the caller against the VideoApp delivery verdict, and
        // on this route the transcode ?start= delivers exactly what a
        // position-bearing announce claims while the static directive offset can
        // only resume further than a fresh-play wording admits, never less.
        // JF-687: not onto the empty-secret refusal Tell, which already carries the
        // configuration message (and no directive to deliver the announce with).
        if (HasLaunchDirective(response))
        {
            response.Response.OutputSpeech = outputSpeech;
        }

        return response;
    }

    /// <summary>
    /// The JF-589 audio-shape probe: positive evidence that an Episode's content is
    /// AUDIO-ONLY, namely the media streams are readable and carry at least one
    /// audio stream and NO video stream (the .strm podcast shape). Any other shape
    /// (a video stream present = a real TV episode, zero streams = unknown, no
    /// audio stream = unknown) and any probe failure are NOT audio-only: the caller
    /// keeps today's VideoApp behavior, because the route may only change on
    /// positive content-truth evidence, never on a guess (fail-open contract).
    /// </summary>
    private bool IsAudioOnlyEpisode(BaseItem item)
    {
        try
        {
            IReadOnlyList<MediaBrowser.Model.Entities.MediaStream> streams = item.GetMediaStreams();
            if (streams.Count == 0)
            {
                return false;
            }

            return !streams.Any(s => s.Type == MediaBrowser.Model.Entities.MediaStreamType.Video)
                && streams.Any(s => s.Type == MediaBrowser.Model.Entities.MediaStreamType.Audio);
        }
        catch (Exception ex)
        {
            // Same fail-open direction as ResolveVideoAppStreamDecision: the probe
            // may only MOVE the audio route, never break the launch path.
            _logger.LogDebug(
                ex,
                "JF-589 audio-shape probe could not read media streams for item {ItemId}; keeping the VideoApp route",
                item.Id);
            return false;
        }
    }

    /// <summary>
    /// Launch a live-TV channel (the shared launch block of PlayChannelIntentHandler
    /// and PlayRadioIntentHandler's channel tier, extracted by JF-483 so the two paths
    /// cannot drift: a resolver change or launch-directive fix lands once). Live TV
    /// must launch via VideoApp.Launch (like movies/episodes) so it plays on Echo Show:
    /// the AudioPlayer static stream URL used by music playback 500s for a live source.
    /// The resolver picks the correct URL via Jellyfin's PlaybackInfo (direct-remote HLS
    /// or the transcode fallback); an unresolvable stream yields the not-available Tell.
    /// Moved here from BaseHandler (JF-315 batch 5) with the rest of the VideoApp
    /// launch family.
    /// </summary>
    /// <param name="streamResolver">The live-TV stream resolver (PlaybackInfo URL).</param>
    /// <param name="channel">The LiveTvChannel item to launch.</param>
    /// <param name="context">The Alexa context (device id for the queue record).</param>
    /// <param name="request">The skill request (JF-501 progressive announce vehicle).</param>
    /// <param name="user">The plugin user (stream resolution + announce toggles).</param>
    /// <param name="session">The Jellyfin session (queue + now-playing).</param>
    /// <param name="locale">The request locale, for response strings.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The VideoApp.Launch response, or the not-available Tell when the stream cannot be resolved.</returns>
    internal async Task<SkillResponse> BuildChannelLaunchResponseAsync(
        ILiveTvStreamResolver streamResolver,
        BaseItem channel,
        Context context,
        Request request,
        Entities.User user,
        SessionInfo session,
        string locale,
        CancellationToken cancellationToken)
    {
        // JF-505 simplify: the capability gate runs FIRST, before the stream resolver's
        // bounded-5s PlaybackInfo round-trip: on a screenless device the whole resolution
        // would be spent on a launch the shared builder then refuses. Refusing early also
        // keeps the writes below reachable only for capable devices (a refused channel
        // can no longer be recorded and later offered as an unplayable resume).
        if (!Interface.VideoAppCapabilities.DeviceSupportsVideoApp(context))
        {
            return ResponseBuilder.Tell(ResponseStrings.Get("VideoRequiresScreen", locale));
        }

        LiveTvStream? stream = await streamResolver.ResolveAsync(channel, user, cancellationToken).ConfigureAwait(false);
        if (stream is null)
        {
            return ResponseBuilder.Tell(ResponseStrings.Get("MediaTypeNotAvailable", locale));
        }

        SkillResponse response = await BuildVideoAppLaunchResponseAsync(
            context,
            request,
            locale,
            stream.Url,
            channel.Name,
            SpeechBuilder.BuildNowPlayingSpeech(channel.Name, locale, GetAnnounceNowPlaying(user))).ConfigureAwait(false);

        // JF-718: EVERY launch-state write rides the DELIVERED launch (the JF-699
        // item-5 ordering policy + the JF-714 delivered-launch gate). The builder has
        // TWO directive-less returns above (the capability Tell and the resolver-null
        // Tell) and the VideoApp builder can learn more (JF-699 item 1: throw-or-
        // launch covers the token refusal), so a gate-free write here recorded a
        // phantom channel: a screenless Dot's "play channel CNN" left now-playing
        // state and an unplayable last-played resume candidate behind. The raw gate
        // block (not the AttachNowPlayingIfLaunched helper) because the last-played
        // record co-gates under the same verdict; the helper's doc carries the full
        // rationale.
        if (HasLaunchDirective(response))
        {
            session.NowPlayingQueue = new List<QueueItem> { new() { Id = channel.Id } };
            session.FullNowPlayingItem = channel;

            // Record the last-played channel for this device (the resume / continue-watching signal).
            // Mirrors the chokepoint in BuildAudioPlayerResponse; needed here because the
            // direct-remote stream URL has no /Videos/ segment for LastPlayedResponseInterceptor to parse.
            string? deviceId = context?.System?.Device?.DeviceID;
            if (!string.IsNullOrEmpty(deviceId))
            {
                Plugin.Instance?.DeviceQueueManager?.RecordLastPlayed(deviceId, channel.Id.ToString(), DeviceQueueManager.LaunchRoute.VideoApp);
            }
        }

        return response;
    }

    /// <summary>
    /// Build a VideoApp.Launch response for an audiobook RESUME, pointing at the resume-aware
    /// HLS playlist (<c>?start=&lt;ticks&gt;</c>). The position slices the playlist
    /// (<c>?start=</c>, the active mechanism; ExoPlayer ignores <c>#EXT-X-START</c>, hardware-verified);
    /// VideoApp.Launch has no offset parameter, so this keeps the seek bar AND resumes at position. Use the book's parent-folder ID for the concat stream.
    /// JF-505: on a device without the VideoApp interface the directive is rejected by
    /// the platform; audiobooks are audio, so the builder degrades to the AudioPlayer
    /// resume (which supports an offset) instead of failing the play.
    /// Moved here from BaseHandler (JF-315 batch 5) beside
    /// <see cref="BuildVideoAppAudioResponse"/> (the fresh-play audiobook sibling).
    /// </summary>
    /// <param name="item">An audiobook chapter item (its ParentId is the book folder).</param>
    /// <param name="startTicks">Resume position in .NET ticks.</param>
    /// <param name="user">The plugin user (fallback audio stream URL on screenless devices).</param>
    /// <param name="context">The Alexa context, for the JF-505 screenless-device check. Null (or a context without capability data) keeps the VideoApp path.</param>
    /// <param name="libraryManager">The caller's library manager for the verified climb (JF-794; the contract lives on <see cref="BuildVideoAppAudioResponse(string, BaseItem, Entities.User, string?, Context?, Guid?, long, ILibraryManager?, bool)"/>'s parameter of the same name: null fails closed to the flat chapter resume).</param>
    /// <returns>A VideoApp.Launch SkillResponse targeting the resume playlist, or an AudioPlayer resume on a screenless device.</returns>
    internal SkillResponse BuildAudiobookResumeResponse(
        MediaBrowser.Controller.Entities.BaseItem item,
        long startTicks,
        Entities.User user,
        Context? context,
        ILibraryManager? libraryManager = null)
    {
        if (!Interface.VideoAppCapabilities.DeviceSupportsVideoApp(context))
        {
            _logger.LogDebug(
                "BuildAudiobookResumeResponse: device {DeviceId} has no VideoApp interface, book item {ItemId} degrades to AudioPlayer resume",
                context?.System?.Device?.DeviceID ?? "unknown", item.Id);
            return BuildFlatChapterResume(item, startTicks, user, context);
        }

        // JF-794: the climb is the ONE shared verified climb (SitsDirectlyInside).
        // The pre-JF-794 raw climb had a fallback to the item's OWN id (an empty or
        // rejected ParentId minted audiobook/{ownId}, a URL the concat endpoint 404s
        // on because a leaf has no audio children); every production caller reaches
        // the sliced arm only with a WARM tracker, which a real folder-keyed concat
        // serve wrote, so the fallback served only dead URLs. The rejected/unverifiable
        // shapes now degrade to the flat AudioPlayer chapter resume (the screenless
        // branch's shape), which always plays.
        if (AudiobookItems.TryResolveVerifiedParentFolder(item, libraryManager) is not { } resumeBookFolder)
        {
            _logger.LogInformation(
                "BuildAudiobookResumeResponse: book item {ItemId} ('{Title}') has no verified book folder (shared container, unresolvable ParentId, or no library manager threaded); resuming as its own single track (JF-794)",
                item.Id, item.Name);
            long safeTicks = ClampResumeTicksToRuntime(item, Math.Max(startTicks, 0), "Audiobook rejected-climb resume");
            if (startTicks > 0 && safeTicks == 0)
            {
                // Gate-marker F2 + blocker coherence: the mark under this book's read
                // key names a foreign timeline (a pre-JF-794 merged-container value,
                // or another book's segments under the shared container key), and the
                // monotonic high-water mark can never be displaced by this book's own
                // smaller records - a stale beyond-runtime value is poison, so clear
                // the key the reads resolve through and let the fresh listen re-arm
                // it. The SCREENLESS arm deliberately does NOT clear (a valid
                // whole-book position under a verified folder key must survive).
                Plugin.Instance?.AudiobookPositionTracker?.Clear(
                    AudiobookItems.ResolveTrackedBookKey(item, libraryManager));
            }

            return BuildFlatChapterResume(item, safeTicks, user, context);
        }

        // JF-567: this GUID feeds a URL path segment, so it keeps the default dashed
        // Guid format. It is NOT the tracker bookKey (ResumeMath.GetAudiobookBookKey's
        // "N" string); AudiobookPositionTracker.NormalizeKey canonicalizes both shapes,
        // so the segment-record path (URL dashed) and the resume-read path ("N") agree
        // in the tracker dictionary. Since JF-798 the verified climb returns the
        // OUTERMOST book ancestor (for a flat book the item's ParentId; for a
        // multi-part book the book folder above the part), and the JF-694 read key
        // resolves through the SAME seam (ResolveTrackedBookKey), so this URL
        // segment and the read key still name the same folder.
        Guid parentId = resumeBookFolder.Id;
        // JF-858: the URL key (the concat folder) and the ledger item (the CHAPTER
        // leaf) are the two halves the stream link pairs; each string is minted once.
        string streamKey = parentId.ToString();
        string ledgerItemId = item.Id.ToString();
        string videoAudioUrl = GetAudiobookResumeUrl(streamKey, startTicks, user);

        _logger.LogDebug(
            "BuildAudiobookResumeResponse: itemId={ItemId}, parentId={ParentId}, startTicks={Ticks}, url={Url}",
            item.Id, parentId, startTicks, RequestLogRedactor.RedactUrl(videoAudioUrl));

        // JF-687: the resume URL above minted a token-gated URL; with an empty secret
        // the route gate would 503 every fetch, so the resume refuses instead of
        // launching (JF-699 item 1: the throwing guard, translated once by
        // RequestPipeline). The refusal runs BEFORE the last-played record below: one
        // refusal-ledger policy at every launch site, so a refused launch never flips
        // the device's real last-played entry.
        EnsureStreamTokenDeliverable(videoAudioUrl);

        // JF-563 review: record the device last-played ledger here (this VideoApp launch
        // bypasses the BuildAudioPlayerResponse chokepoint that owns the record, and the
        // response interceptor skips audiobook-concat URLs; see BuildVideoAppAudioResponse).
        string? ledgerDeviceId = context?.System?.Device?.DeviceID;
        if (!string.IsNullOrEmpty(ledgerDeviceId))
        {
            DeviceQueueManager? ledger = Plugin.Instance?.DeviceQueueManager;
            // JF-894: every record this builder writes follows the accepted verified
            // climb above (the rejected shapes returned via BuildFlatChapterResume),
            // so this launch is always a verified book concat and the ledger records
            // the book verdict beside the chapter id.
            ledger?.RecordLastPlayed(ledgerDeviceId, ledgerItemId, DeviceQueueManager.LaunchRoute.VideoAppAudiobook);
            // JF-858: the concat stream is served under the parent folder id while the
            // ledger records the CHAPTER leaf, so the segment-observed stamp refresh
            // needs the launch-time link (see BuildVideoAppAudioResponse's identical
            // call).
            ledger?.RecordVideoAudioStreamLink(ledgerDeviceId, streamKey, ledgerItemId);
        }

        // JF-732: the throw-or-launch pin; this member verifies its own outward return.
        return EnsureLaunchResponse(new SkillResponse
        {
            Version = "1.0",
            Response = new ResponseBody
            {
                // VideoApp.Launch must NOT include shouldEndSession.
                ShouldEndSession = null,
                Directives = new List<IDirective>
                {
                    new Directive.VideoAppLaunchDirective
                    {
                        VideoItem = new Directive.VideoItem
                        {
                            Source = videoAudioUrl,
                            Metadata = new Directive.VideoItemMetadata
                            {
                                Title = item.Name ?? string.Empty,
                                Subtitle = GetSubtitle(item)
                            }
                        }
                    }
                }
            }
        });
    }

    /// <summary>
    /// The flat AudioPlayer resume of a SINGLE chapter, shared by the two arms that
    /// cannot serve the book's concat playlist: the screenless-device degrade (the
    /// JF-505 branch) and the JF-794 rejected-climb degrade (the chapter's ParentId
    /// is a shared container or an unverified/unresolvable folder, so no book
    /// timeline exists to slice). The single chapter plays flat, but startTicks may
    /// count a timeline the chapter-flat stream cannot express (the whole-book
    /// concat timeline of a tracker-first resolution): the JF-565 clamp applies
    /// (code-review F2), so a position at or beyond the chapter's runtime restarts
    /// the chapter from 0 instead of saturating at an end-of-stream offset, and an
    /// UNKNOWN runtime fails closed to a fresh start too (the same JF-565 rule the
    /// episode and audio-route launches apply).
    /// MARK POLICY (gate-marker blocker 1, the load-bearing split): the tracker
    /// mark is PRESERVED. On the SCREENLESS branch a beyond-runtime position is a
    /// VALID whole-book position (the user is hours into a verified book; the mark
    /// lives under the folder key the capable-device resume still reads), so
    /// clearing it there was data loss; the rejected-climb arm performs its own
    /// narrower clear beside its call site (the container-timeline poison case).
    /// </summary>
    /// <param name="item">The audiobook chapter to resume flat.</param>
    /// <param name="startTicks">The resume position in .NET ticks (the JF-565 clamp applies; an already-clamped value passes through idempotently).</param>
    /// <param name="user">The plugin user (static stream URL).</param>
    /// <param name="context">The Alexa context.</param>
    /// <returns>The AudioPlayer.Play resume response.</returns>
    private SkillResponse BuildFlatChapterResume(
        MediaBrowser.Controller.Entities.BaseItem item,
        long startTicks,
        Entities.User user,
        Context? context)
    {
        long clampedTicks = ClampResumeTicksToRuntime(item, Math.Max(startTicks, 0), "Audiobook flat resume");

        return BuildAudioPlayerResponse(
            PlayBehavior.ReplaceAll,
            GetStreamUrl(item.Id.ToString(), user),
            item.Id.ToString(),
            item,
            user,
            context,
            ResumeMath.TicksToMs(clampedTicks));
    }

    /// <summary>
    /// The shared audiobook VideoApp fresh-launch composition (JF-567): the launch build
    /// plus the JF-501 progressive-announce attachment. One home for the
    /// screenless-degradation rule (SpeakVideoLaunchAnnounceAsync degrades to riding the
    /// final response on a device without the VideoApp interface, where the AudioPlayer
    /// fallback has no progressive cut). PlayBook fresh-start, YesIntent's JF-361
    /// PlayBook confirmation, and StartOver's book restart differ only in the announce
    /// speech and the item they launch.
    /// </summary>
    /// <param name="itemId">The launch item id (stream URL + AudioPlayer token shape).</param>
    /// <param name="item">The audiobook item to launch.</param>
    /// <param name="announce">The announce speech (book title now-playing or restart notice).</param>
    /// <param name="user">The plugin user (announce toggles + stream URLs).</param>
    /// <param name="context">The Alexa context, for device capability detection.</param>
    /// <param name="request">The skill request, for the progressive-response vehicle.</param>
    /// <param name="libraryManager">The caller's library manager for the JF-794 concat discriminator (see <see cref="BuildVideoAppAudioResponse(string, BaseItem, Entities.User, string?, Context?, Guid?, long, ILibraryManager?, bool)"/>).</param>
    /// <returns>The VideoApp.Launch response with the announce attached.</returns>
    internal async Task<SkillResponse> BuildAudiobookVideoAppLaunchResponseAsync(
        string itemId,
        MediaBrowser.Controller.Entities.BaseItem item,
        IOutputSpeech? announce,
        Entities.User user,
        Context? context,
        Request? request,
        ILibraryManager? libraryManager = null)
    {
        // JF-799: the book-chapter launch context. Every caller here (PlayBook's
        // fresh arm, YesIntent's confirm, StartOver's book restart) holds an item
        // that is a book chapter BY CONSTRUCTION: the PlayBook flow's item comes
        // from the book's own chapters enumeration, StartOver's from a book launch
        // it just replayed, so the concat climb may be type-agnostic (remapped
        // Audio-typed rows concat; the flag's full music-safety contract lives on
        // the callee's parameter doc).
        SkillResponse response = BuildVideoAppAudioResponse(itemId, item, user, context: context, libraryManager: libraryManager, bookChapterLaunch: true);
        // JF-501: the announce rides the progressive vehicle on a VideoApp launch; a
        // screenless device degrades to AudioPlayer, where it stays on the final response.
        // JF-687: not onto the empty-secret refusal Tell, which already carries the
        // configuration message (and no directive the announce could ride with).
        if (HasLaunchDirective(response))
        {
            response.Response.OutputSpeech = await SpeakVideoLaunchAnnounceAsync(context, request, announce).ConfigureAwait(false);
        }

        // JF-732: the throw-or-launch pin; this member verifies its own outward return.
        return EnsureLaunchResponse(response);
    }

    /// <summary>
    /// The ONE stream-URL builder behind <see cref="GetStreamUrl"/> and
    /// <see cref="GetVideoStreamUrl"/> (JF-950 item 2): with
    /// <see cref="PluginConfiguration.StreamProxyEnabled"/> (default) it emits the
    /// signed-token proxy URL, whose item kind the endpoint derives from the item itself
    /// (so the Audio/Videos path segment is a LEGACY-only concern); with the flag off it
    /// emits the legacy api_key-bearing static URL byte-identical to the pre-JF-950
    /// shape (the rollback switch). The proxy URL carries the JF-309 item-scoped token,
    /// so it flows through the same <see cref="EnsureStreamTokenDeliverable"/> gate as
    /// the other token-gated URLs and is refused loudly when the secret is empty.
    /// </summary>
    /// <param name="pathSegment">Legacy-only Audio/ or Videos/ path segment (ignored
    /// when the proxy is enabled).</param>
    /// <param name="itemId">Id of the item to stream.</param>
    /// <param name="user">The user: the legacy URL carries its Jellyfin token, the proxy
    /// URL carries its plugin user id as the fetch selector (<c>&amp;u=</c>).</param>
    /// <returns>Streamable url of the requested item.</returns>
    private string BuildStreamUrl(string pathSegment, string itemId, Entities.User user)
    {
        if (_config.StreamProxyEnabled)
        {
            // JF-950 review round: the proxy route carries the CALLER-DECLARED kind
            // (audio/video, derived from the same pathSegment the legacy URL used),
            // never re-derived from item metadata (podcast Episodes are
            // MediaType=Video but launch through the audio route).
            string kind = pathSegment == "Videos/" ? "video" : "audio";
            return BuildProxyStreamUrl(_config, kind, itemId, user.Id);
        }

        return new Uri(new Uri(_config.ServerAddress), $"{pathSegment}{itemId}/stream?static=true&api_key={user.JellyfinToken}").ToString();
    }

    /// <summary>
    /// The ONE proxy stream-URL mint (the route/token-shape convention lives here): the
    /// JF-950 signed-token proxy URL every stream consumer rides, so the path segment,
    /// the <c>?token=</c> HMAC, and the <c>&amp;u=</c> fetch selector cannot drift between
    /// the Echo builders and the cast mint.
    /// </summary>
    /// <param name="config">The configuration (server address, token secret).</param>
    /// <param name="kind">The caller-declared stream kind (audio/video).</param>
    /// <param name="itemId">Id of the item to stream.</param>
    /// <param name="pluginUserId">The plugin user id the fetch selects (<c>&amp;u=</c>).</param>
    /// <returns>The proxy stream URL.</returns>
    private static string BuildProxyStreamUrl(PluginConfiguration config, string kind, string itemId, Guid pluginUserId, TimeSpan? tokenTtl = null)
        => new Uri(new Uri(config.ServerAddress), $"{Controller.AlexaSkillController.ApiBaseUri}stream/{kind}/{itemId}?token={StreamTokenHelper.Mint(itemId, config.StreamTokenSecret, tokenTtl)}&u={pluginUserId}").ToString();

    /// <summary>
    /// The cast token TTL: SHORTER than the Echo path's 10h BY DESIGN (JF-1011, the
    /// spike's fact d): both cast arms hand the stream URL to a device queue the sender
    /// no longer controls, and the Chromecast receiver BROADCASTS media.contentId
    /// (the full URL, token included) in MEDIA_STATUS to every sender on the LAN,
    /// live-confirmed on 2026-12-08. Two hours bounds the exposure of any one token
    /// while covering a long listening session; a queue still playing past the TTL
    /// loses its not-yet-fetched tail tracks (each item's URL is fetched when the
    /// receiver reaches it), the documented cost of the bound.
    /// </summary>
    internal static readonly TimeSpan CastTokenTtl = TimeSpan.FromHours(2);

    /// <summary>
    /// Get the CAST stream URL for an item (JF-923.5 tier A, TTL tightened JF-1011): the
    /// signed-token proxy URL shape, minted by the SAME one-mint builder the Echo URLs
    /// use (the route/token-shape convention lives here), with the cast-specific
    /// short TTL (see <see cref="CastTokenTtl"/>): item-scoped HMAC <c>?token=</c> plus
    /// the plugin user id <c>&amp;u=</c> fetch selector, and NEVER an api_key or a
    /// Jellyfin token (design section 6). Null when the proxy is disabled or the token
    /// secret is empty: the cast path treats that as a precondition miss (the legacy
    /// api_key fallback shape is FORBIDDEN here, it would put a long-lived Jellyfin
    /// credential into the speaker's queue). Static and config-only: the URL is a pure
    /// function of the config, so the dispatcher mints without instantiating the launch
    /// builder.
    /// </summary>
    /// <param name="config">The live plugin configuration.</param>
    /// <param name="itemId">Id of the item to stream.</param>
    /// <param name="pluginUserId">The plugin user id the fetch selects (<c>&amp;u=</c>).</param>
    /// <returns>The proxy stream URL, or null when the credential-free shape is unavailable.</returns>
    internal static string? BuildCastStreamUrl(PluginConfiguration config, string itemId, Guid pluginUserId)
    {
        if (!config.StreamProxyEnabled || string.IsNullOrEmpty(config.StreamTokenSecret))
        {
            return null;
        }

        return BuildProxyStreamUrl(config, "audio", itemId, pluginUserId, CastTokenTtl);
    }

    /// <summary>
    /// Whether <see cref="BuildCastStreamUrl"/> can mint for this configuration at all
    /// (JF-923.5): the proxy flag on and a non-empty token secret, exactly the mint's own
    /// null conditions read as flags, so a precondition gate pays no HMAC mint. MUST stay
    /// in sync with the mint's conditions; the dispatcher's URL-shape battery
    /// (Launch_Urls_AreCredentialFreeProxyShape) guards that sync.
    /// </summary>
    /// <param name="config">The live plugin configuration.</param>
    /// <returns>True when the credential-free cast URL shape is available.</returns>
    internal static bool CanMintCastUrl(PluginConfiguration config)
        => config.StreamProxyEnabled && !string.IsNullOrEmpty(config.StreamTokenSecret);

    /// <summary>
    /// Get a cover art image URL for the given item (JF-950 item 2): the signed-token
    /// image-proxy URL when <see cref="PluginConfiguration.StreamProxyEnabled"/> (default),
    /// the legacy api_key-bearing Items image URL otherwise (byte-identical rollback).
    /// </summary>
    /// <param name="itemId">Id of the item.</param>
    /// <param name="user">The user: the legacy URL carries its Jellyfin token, the proxy
    /// URL carries its plugin user id as the fetch selector (<c>&amp;u=</c>).</param>
    /// <returns>URL of the item's primary image.</returns>
    public string GetImageUrl(string itemId, Entities.User user)
    {
        // JF-950 review findings 2+6: images mint ONLY against a real secret (an
        // empty one falls back to the legacy api_key URL, so a broken-config
        // install keeps its screens instead of shipping dead-at-birth art URLs;
        // the play path still refuses loudly through EnsureStreamTokenDeliverable),
        // and the token expiry is quantized to the UTC day so the URL is STABLE
        // within the day: the Echo's URL-keyed art cache keeps hitting instead
        // of re-downloading cover art on every screen render.
        if (_config.StreamProxyEnabled && !string.IsNullOrEmpty(_config.StreamTokenSecret))
        {
            long unixNow = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long dayStart = unixNow - (unixNow % 86400);
            string token = StreamTokenHelper.MintAt(itemId, _config.StreamTokenSecret, dayStart + 86400 + 3600);
            return new Uri(new Uri(_config.ServerAddress), $"{Controller.AlexaSkillController.ApiBaseUri}stream/image/{itemId}?token={token}&u={user.Id}").ToString();
        }

        return new Uri(new Uri(_config.ServerAddress), "Items/" + itemId + "/Images/Primary?api_key=" + user.JellyfinToken).ToString();
    }

    /// <summary>
    /// Get a video-audio URL that combines album art with audio into an HLS stream
    /// for Echo Show VideoApp playback with native progress bar controls.
    /// HLS provides correct duration and seek support from the very first play.
    /// </summary>
    /// <param name="itemId">Id of the audio item.</param>
    /// <returns>URL to the HLS video-audio endpoint.</returns>
    internal string GetVideoAudioUrl(string itemId)
        => new Uri(new Uri(_config.ServerAddress), $"alexaskill/api/video-audio/{itemId}/stream.m3u8?token={StreamTokenHelper.Mint(itemId, _config.StreamTokenSecret)}").ToString();

    /// <summary>
    /// Get a video-audio URL for an audiobook that concatenates all chapters into
    /// one continuous HLS stream. The parent ID is the book folder containing all
    /// AudioBook chapter items. Segments are served by the existing segment endpoint
    /// using the parent GUID as the cache key (no collision with single-item entries).
    /// The token carries the launching user's library scope (JF-767, see
    /// <see cref="GetAudiobookResumeUrl"/>).
    /// </summary>
    /// <param name="parentId">Id of the audiobook parent folder.</param>
    /// <param name="user">The launching plugin user (whose library scope the token carries).</param>
    /// <returns>URL to the audiobook HLS concat endpoint.</returns>
    private string GetAudiobookVideoAudioUrl(string parentId, Entities.User? user)
        => GetAudiobookResumeUrl(parentId, startTicks: 0, user);

    /// <summary>
    /// Get the video-audio URL for the AUDIO-ONLY episode transcode (JF-507): the item's
    /// audio track alone (-map 0:a:0, AAC stereo) as an HLS stream, for AudioPlayer
    /// launches of video items whose audio codec has no Echo decoder (the raw
    /// <c>/Audio/{id}/stream?static=true</c> URL serves the undecodable bytes and the Dot
    /// dies at 1ms). Optional <paramref name="startTicks"/> seeks the encode (ffmpeg -ss):
    /// the returned stream's timeline starts AT that position, so the AudioPlayer.Play
    /// directive must carry offset 0 for it. Token is the same item-scoped HMAC as the
    /// other video-audio endpoints (JF-309).
    /// </summary>
    /// <param name="itemId">Id of the video item.</param>
    /// <param name="startTicks">Resume position in .NET ticks (0 to play from the start).</param>
    /// <returns>URL to the audio-only episode HLS endpoint.</returns>
    private string GetEpisodeAudioUrl(string itemId, long startTicks = 0)
    {
        string query = startTicks > 0
            ? $"?start={startTicks}&token={StreamTokenHelper.Mint(itemId, _config.StreamTokenSecret)}"
            : $"?token={StreamTokenHelper.Mint(itemId, _config.StreamTokenSecret)}";
        return new Uri(new Uri(_config.ServerAddress), $"alexaskill/api/video-audio/episode/{itemId}/audio.m3u8{query}").ToString();
    }

    /// <summary>
    /// Build a subtitle string from item metadata for display on Echo Show/Fire TV.
    /// </summary>
    internal static string GetSubtitle(BaseItem? item)
    {
        if (item is MediaBrowser.Controller.Entities.Audio.Audio audio)
        {
            return audio.Artists?.Count > 0
                ? audio.Artists[0]
                : audio.Album ?? string.Empty;
        }

        if (item is MediaBrowser.Controller.Entities.TV.Episode episode)
        {
            return episode.SeriesName ?? string.Empty;
        }

        return string.Empty;
    }

    /// <summary>
    /// Attach the gated now-playing announce to a MUSIC play response when the caller passes a
    /// locale and the audio-announce toggle is on. Only music handlers pass announceLocale, so the
    /// gate is <see cref="GetAnnounceAudioPlays"/> (opt-in, default false per JF-352.4), which is
    /// NOT the video/book <see cref="GetAnnounceNowPlaying"/> toggle. When offsetMs &gt; 0 the announce is a
    /// resume ("Resuming X") rather than a fresh "Now playing X". The OutputSpeech-occupied guard
    /// is idempotency only: callers that set a more specific announcement (e.g. FoundAlbumInstead)
    /// do so AFTER this call and overwrite it themselves.
    /// </summary>
    private void AttachAnnounceIfEnabled(SkillResponse response, MediaBrowser.Controller.Entities.BaseItem? item, Entities.User? user, string? announceLocale, int offsetInMilliseconds = 0)
    {
        if (string.IsNullOrEmpty(announceLocale) || item is null || response.Response.OutputSpeech is not null)
        {
            return;
        }

        if (!GetAnnounceAudioPlays(user))
        {
            return;
        }

        response.Response.OutputSpeech = offsetInMilliseconds > 0
            ? SpeechBuilder.BuildOutputSpeech("ResumingSsml", "Resuming", announceLocale, item.Name)
            : SpeechBuilder.BuildNowPlayingSpeech(item.Name, announceLocale, announceOn: true);
    }

    /// <summary>
    /// Attach the gated JF-1017 latest-available announce to a podcast launch
    /// response: the resolved episode of the podcast launcher IS always the
    /// series' newest (the launcher's Limit-1 DateCreated-desc query), so the
    /// announce says so ("title, latest available episode" with the it-IT
    /// date-title formatter when the locale carries one). Same gate as the
    /// music plays (<see cref="GetAnnounceAudioPlays"/>, opt-in, default
    /// false): a user who muted the audio announces stays muted here, and an
    /// OutputSpeech already present (the no-episodes Tell can never reach this
    /// site; the guard is the same idempotency shape as the sibling above)
    /// wins.
    /// </summary>
    internal void AttachPodcastLatestAnnounceIfEnabled(SkillResponse response, MediaBrowser.Controller.Entities.BaseItem? episode, Entities.User? user, string? announceLocale)
    {
        if (string.IsNullOrEmpty(announceLocale) || episode is null || response.Response.OutputSpeech is not null)
        {
            return;
        }

        if (!GetAnnounceAudioPlays(user))
        {
            return;
        }

        string title = SpeechBuilder.FormatEpisodeAnnounceTitle(episode, announceLocale) ?? episode.Name;
        response.Response.OutputSpeech = new PlainTextOutputSpeech(
            ResponseStrings.Get("PodcastLatestAvailableAnnounce", announceLocale, title));
    }

    /// <summary>
    /// Gets the effective "speak the now-playing announce on MUSIC plays" preference for a user,
    /// falling back to the global <see cref="Configuration.PluginConfiguration.AnnounceAudioPlays"/>
    /// default (false, i.e. audio plays are silent by default, JF-352.4). Per-user setting takes
    /// precedence. Video/book launches use the <see cref="GetAnnounceNowPlaying"/> resolver instead.
    /// The precedence and the source log lines live on the shared <see cref="PerUserOverride"/>
    /// core (JF-1005).
    /// </summary>
    private bool GetAnnounceAudioPlays(Entities.User? user)
        => PerUserOverride.Resolve(
            "AnnounceAudioPlays",
            user,
            u => u.AnnounceAudioPlays,
            () => _config.AnnounceAudioPlays,
            _logger,
            valueName: "on");

    /// <summary>
    /// Gets the effective "speak the now-playing announce on launch" preference for a user,
    /// falling back to the global default. Per-user setting (when explicitly set) takes precedence.
    /// Moved here from BaseHandler (JF-315 batch 5) next to <see cref="GetAnnounceAudioPlays"/>
    /// (the MUSIC-plays sibling, JF-352.4): both are per-user-override-then-global resolvers
    /// feeding the same now-playing speech; both ride the shared <see cref="PerUserOverride"/>
    /// core (JF-1005).
    /// </summary>
    internal bool GetAnnounceNowPlaying(Entities.User? user)
        => PerUserOverride.Resolve(
            "AnnounceNowPlaying",
            user,
            u => u.AnnounceNowPlaying,
            () => _config.DefaultAnnounceNowPlaying,
            _logger,
            valueName: "on");

    /// <summary>
    /// Gets the effective "play music via VideoApp" preference for a user, falling back to the
    /// global <see cref="Configuration.PluginConfiguration.NativeControlsForAudio"/> default.
    /// Per-user setting (when explicitly set, i.e. non-null) takes precedence. When true, music
    /// (Audio items) is routed through VideoApp.Launch (native seek bar, ffmpeg video-audio
    /// encode); when false, music uses plain AudioPlayer.Play with the raw stream URL. Audiobooks
    /// are governed by <c>NativeControlsForBooks</c> and are not affected by this resolver.
    /// The precedence and the source log lines live on the shared <see cref="PerUserOverride"/>
    /// core (JF-1005).
    /// </summary>
    internal bool GetVideoAppForAudio(Entities.User? user)
        => PerUserOverride.Resolve(
            "VideoAppForAudio",
            user,
            u => u.VideoAppForAudio,
            () => _config.NativeControlsForAudio,
            _logger);

    /// <summary>
    /// JF-501 delivery vehicle for the video-launch announce: speak it as an awaited
    /// progressive response AFTER the launch URL is resolved and BEFORE the final launch
    /// response returns (the send is strictly between the two: the URL is a call argument,
    /// so it has evaluated by the time the handler reaches this method, and the device only
    /// plays a progressive response that arrives before the full response), so the final
    /// VideoApp.Launch response carries the directive only (no OutputSpeech). Device
    /// evidence (JF-498 verification 2026-09-06): when the announce rides the final
    /// response, the VideoApp player takes the audio channel before the TTS finishes on
    /// fast-start HLS routes (~0.6s playlist), cutting the announcement mid-sentence; a
    /// progressive response is spoken BEFORE the final response reaches the device, so the
    /// announce completes before the player opens. Amazon contracts this relies on ("Send
    /// the User a Progressive Response"): progressive responses exist only for
    /// IntentRequest and LaunchRequest, the speech must be valid SSML wrapped in speak
    /// tags, and the device only plays a progressive response that arrives before the full
    /// response, hence the awaited send. A FAILED send (2s timeout, auth rejection,
    /// network error) falls back to the announce riding the final response, the pre-JF-501
    /// shape, so a progressive failure can no longer lose the announce. The guard set
    /// mirrors the launch shapes that cannot use the vehicle and keep the announce on the
    /// final response instead: a null announce (toggle off; today's silent shape), a
    /// request type the progressive API cannot serve (UserEvent carousel taps), a null
    /// context (DeviceSupportsVideoApp fails OPEN on absent capability data, so the null
    /// case needs its own gate to keep the send from dereferencing it), and a device
    /// without the VideoApp interface (the launch degrades to a capability Tell or to
    /// AudioPlayer, whose audio announce has no such cut).
    /// Moved here from BaseHandler (JF-315 batch 5): the progressive send itself stays
    /// VIRTUAL on BaseHandler (the JF-501 test seam ~15 harnesses override); this
    /// builder reaches it through the composition-time delegate (see the constructor).
    /// </summary>
    /// <param name="context">The Alexa context (device capability check).</param>
    /// <param name="request">The skill request; null or a non-intent/launch request keeps the classic final-response announce.</param>
    /// <param name="announce">The launch announce to speak, or null when the announce toggle is off.</param>
    /// <returns>The OutputSpeech the final response should carry: null when the announce was
    /// spoken progressively and the send succeeded; the announce itself when the vehicle was
    /// unusable or the send failed (it rides the final response).</returns>
    internal async Task<IOutputSpeech?> SpeakVideoLaunchAnnounceAsync(Context? context, Request? request, IOutputSpeech? announce)
    {
        if (announce is null
            || request is not (IntentRequest or LaunchRequest)
            || context is null // DeviceSupportsVideoApp fails OPEN on absent capability data; the send would NRE.
            || !Interface.VideoAppCapabilities.DeviceSupportsVideoApp(context))
        {
            // JF-843 residual instrumentation (2026-10-09): the live device log
            // showed the announce VANISHING on the capable post-elicit path with
            // none of the branches this method can take explaining it; this line
            // names the exact short-circuit so the next device session closes the
            // question (remove once attributed; the task file carries the case).
            _logger.LogDebug(
                "VideoAnnounceGate short-circuited: announceNull={AnnounceNull} requestType={RequestType} contextNull={ContextNull} deviceSupportsVideoApp={DeviceSupportsVideoApp}",
                announce is null,
                request?.GetType().Name,
                context is null,
                context is not null && Interface.VideoAppCapabilities.DeviceSupportsVideoApp(context));
            return announce;
        }

        // SSML speech is already speak-wrapped; plain text must be wrapped (and
        // XML-escaped) per the progressive-response contract, unlike OutputSpeech,
        // which accepts bare text.
        string? progressiveSpeech = announce switch
        {
            SsmlOutputSpeech ssml => ssml.Ssml,
            PlainTextOutputSpeech plain when !string.IsNullOrWhiteSpace(plain.Text) => $"<speak>{SpeechBuilder.EscapeXml(plain.Text)}</speak>",
            _ => null
        };
        if (progressiveSpeech is null)
        {
            return announce;
        }

        // Awaited, unlike the fire-and-forget SearchingMedia ping: the device only
        // plays a progressive response that arrives before the full response. A failed
        // send falls back to the announce riding the final response (the pre-JF-501
        // shape) instead of being lost.
        bool sent = await _sendProgressiveResponse(context, request, progressiveSpeech).ConfigureAwait(false);
        // JF-843 residual instrumentation (2026-10-09): the send's outcome at Debug
        // (the seam logs the attempt; this logs whether Alexa accepted it), same
        // removal clause as the gate line above.
        _logger.LogDebug(
            "VideoAnnounceGate progressive send result: sent={Sent} requestType={RequestType}",
            sent,
            request?.GetType().Name);
        return sent ? null : announce;
    }

    /// <summary>
    /// Resume-aware video-launch announce: "Resuming X from Y" when the user has playback
    /// progress, else the now-playing announce. VideoApp.Launch cannot honor the offset, so
    /// this only informs the user where they left off (playback still starts from the
    /// beginning) - except where JF-565 applies: a caller that passes the position into
    /// <see cref="GetVideoAppLaunchUrl(BaseItem, Entities.User, long)"/> for an EPISODE slices the playlist and really
    /// resumes (TvNextUpService); the movie-shaped and fresh-play callers keep the
    /// informational-only meaning.
    /// The fresh-play announce (resumeTicks == 0) is suppressed when announceOn is false; the
    /// resume announce is always spoken (position info, not the now-playing readout).
    /// Moved here from BaseHandler (JF-315 batch 9): the announce speech pair the
    /// launch chokepoints consume (progressively via
    /// <see cref="SpeakVideoLaunchAnnounceAsync"/> on intent/launch paths). Instance
    /// (not static) to match the announce family's shape; the bodies use no instance state.
    /// </summary>
    internal IOutputSpeech? BuildVideoLaunchSpeech(BaseItem item, string locale, long resumeTicks, bool announceOn)
    {
        // TASK-HIGH.1: it-IT daily-podcast episodes speak the date instead of the raw
        // "Ep. N" name (the number would be read twice); every other case is null and
        // keeps item.Name. Display/APL metadata elsewhere keeps the raw name.
        string speechTitle = SpeechBuilder.FormatEpisodeAnnounceTitle(item, locale) ?? item.Name;
        if (resumeTicks > 0)
        {
            return new PlainTextOutputSpeech(ResponseStrings.Get("ResumingVideo", locale, speechTitle, ResumeMath.FormatPosition(resumeTicks)));
        }

        return SpeechBuilder.BuildNowPlayingSpeech(speechTitle, locale, announceOn);
    }

    /// <summary>
    /// Resume-aware video-launch announce that fetches the playback position itself. Falls back
    /// to the (gated) now-playing announce if the deps are unavailable.
    /// Moved here from BaseHandler (JF-315 batch 9) with its ticks sibling.
    /// </summary>
    internal IOutputSpeech? BuildVideoLaunchSpeech(BaseItem item, string locale, IUserDataManager? userDataManager, Jellyfin.Database.Implementations.Entities.User? jellyfinUser, bool announceOn)
    {
        long resumeTicks = (userDataManager is not null && jellyfinUser is not null)
            ? (userDataManager.GetUserData(jellyfinUser, item)?.PlaybackPositionTicks ?? 0)
            : 0;
        return BuildVideoLaunchSpeech(item, locale, resumeTicks, announceOn);
    }

    /// <summary>
    /// Build an AudioPlayer response with cover art metadata.
    /// </summary>
    /// <param name="playBehavior">The play behavior (ReplaceAll, Enqueue, ReplaceEnqueued).</param>
    /// <param name="streamUrl">The audio stream URL.</param>
    /// <param name="itemId">The item ID used as the stream token.</param>
    /// <param name="item">The media item for metadata (title, art), or null.</param>
    /// <param name="user">The user for building the image URL.</param>
    /// <param name="offsetInMilliseconds">Resume offset in milliseconds (default 0).</param>
    /// <returns>A SkillResponse containing the AudioPlayer directive with metadata.</returns>
    /// <summary>
    /// Context-less convenience overload (JF-505 simplify note): PRODUCTION-DEAD since the
    /// capability gate landed (every production caller passes the context so the
    /// native-controls delegation gate evaluates); only pre-existing tests use it. The
    /// hard-coded context:null means FAIL-OPEN (the VideoApp gate is skipped): do NOT
    /// call this from production code, thread the context overload instead.
    /// </summary>
    public SkillResponse BuildAudioPlayerResponse(PlayBehavior playBehavior, string streamUrl, string itemId, MediaBrowser.Controller.Entities.BaseItem? item, Entities.User user, int offsetInMilliseconds = 0)
    {
        return BuildAudioPlayerResponse(playBehavior, streamUrl, itemId, item, user, null, offsetInMilliseconds, announceLocale: null);
    }

    /// <summary>
    /// Build an AudioPlayer response with cover art metadata.
    /// </summary>
    /// <param name="playBehavior">The play behavior (ReplaceAll, Enqueue, ReplaceEnqueued).</param>
    /// <param name="streamUrl">The audio stream URL.</param>
    /// <param name="itemId">The item ID used as the stream token.</param>
    /// <param name="item">The media item for metadata (title, art), or null.</param>
    /// <param name="user">The user for building the image URL.</param>
    /// <param name="context">Optional Alexa context for enqueue previous-token tracking.</param>
    /// <param name="offsetInMilliseconds">Resume offset in milliseconds (default 0).</param>
    /// <param name="announceLocale">Optional locale for the now-playing announce.</param>
    /// <param name="queueManager">Optional per-device queue manager holding the launch-scope store (JF-522); null falls back to <c>Plugin.Instance</c>'s (pass one explicitly to keep unit tests off the shared plugin instance).</param>
    /// <param name="launchBaseMs">The item-absolute launch base of the stream this directive plays (<see cref="AudioLaunchSource.LaunchBaseMs"/>; 0 for raw-static/precomputed launches). Recorded at this chokepoint so the playback event writers can persist item-absolute positions (JF-522).</param>
    /// <param name="ratePerMille">The stream's playback rate in per-mille form (JF-636: 1000 = identity). Recorded beside the launch base so the event writers scale the stream's raw offsets; also disables the native-controls VideoApp delegation, which has no rate support and would silently drop the speed.</param>
    /// <param name="libraryManager">The caller's library manager, threaded into the native-controls VideoApp delegation so its audiobook concat climbs through the ONE JF-794 discriminator. Only the delegation edge consumes it; music-only callers omit it.</param>
    /// <returns>A SkillResponse containing the AudioPlayer directive.</returns>
    public SkillResponse BuildAudioPlayerResponse(PlayBehavior playBehavior, string streamUrl, string itemId, MediaBrowser.Controller.Entities.BaseItem? item, Entities.User user, Context? context, int offsetInMilliseconds = 0, string? announceLocale = null, DeviceQueueManager? queueManager = null, long launchBaseMs = 0, Guid? collectionParentId = null, long collectionStartTicks = 0, int ratePerMille = 1000, ILibraryManager? libraryManager = null)
    {
        // JF-758: the launch-pairing belt, first so a contract-breaking (itemId,
        // item) pair dies before ANY effect (the JF-687 refusal below, the ledger
        // record, the launch-scope write, the directive build). Runs before the
        // native-controls VideoApp delegation too, so both delivery routes inherit
        // the pairing verdict. Skips null items and ids the token codec cannot
        // resolve; both Guid formats and composite tokens compare by the item they
        // name (the constraints live on the guard's doc).
        EnsureItemPairsWithLaunchId(itemId, item);

        // JF-687: the delivery gate for every AudioPlayer.Play. A token-gated stream URL
        // (the JF-636 speed route, the JF-507 audio-only episode transcode) with an empty
        // secret is dead at the route gate; refuse the launch before any ledger record,
        // launch-scope write or directive build (JF-699 item 1: the throwing guard,
        // translated once by RequestPipeline). Static URLs (the modal music play) never
        // match and keep playing.
        EnsureStreamTokenDeliverable(streamUrl);

        string? deviceId = context?.System?.Device?.DeviceID;

        // Route initial playback through VideoApp when native controls are enabled for the
        // item's category. Enqueue/ReplaceEnqueued stay as AudioPlayer for queue building.
        // Resume (offset > 0) also stays as AudioPlayer since VideoApp has no offset support
        // (audiobook resume is handled separately via a resume-aware HLS playlist).
        // AudioBook items use a special concat HLS endpoint that joins all chapters into
        // one continuous stream, giving the full book duration in the seek bar.
        // JF-636: a non-identity rate stays on AudioPlayer too. The atempo stream is
        // an AudioPlayer re-launch by design, and the VideoApp delegation below would
        // rebuild the URL from the plain video-audio endpoint, silently dropping the
        // speed (speed on the VideoApp seek path is refused honestly by the
        // SetPlaybackSpeed handler instead of being dropped here).
        if (playBehavior == PlayBehavior.ReplaceAll && offsetInMilliseconds == 0 && ratePerMille == 1000)
        {
            bool wantsNativeControls = false;
            if (item != null)
            {
                if (AudiobookItems.IsAudioBook(item))
                {
                    wantsNativeControls = Plugin.Instance?.Configuration?.NativeControlsForBooks == true;
                }
                else if (item is MediaBrowser.Controller.Entities.Audio.Audio)
                {
                    wantsNativeControls = GetVideoAppForAudio(user);
                }
            }

            // JF-505: native controls need the VideoApp interface; on a screenless device
            // (no VideoApp in SupportedInterfaces) fall through to the plain AudioPlayer
            // build below, which that device CAN play. This check is also the recursion
            // break for BuildVideoAppAudioResponse's own screenless fallback.
            if (wantsNativeControls && Interface.VideoAppCapabilities.DeviceSupportsVideoApp(context))
            {
                // The callee records the VideoApp route itself, AFTER its own refusal
                // guard, so a refused delegation leaves the ledger untouched (JF-699
                // code-review finding 3: the Audio-route record used to sit BEFORE
                // this return and flipped the ledger for a launch the delegation then
                // refused). JF-732: no pin here; the callee verifies its own outward
                // returns, so a delegation edge needs no second verdict.
                return BuildVideoAppAudioResponse(itemId, item, user, announceLocale, context, collectionParentId, collectionStartTicks, libraryManager);
            }
        }

        // JF-921: the audio-launch chokepoint's content gate, sitting exactly at the
        // ledger record it protects so every replay arm (the session-queue resume, the
        // resume-offer confirm, the queue advance, every play handler) is covered at
        // once. A live-TV item or one with an explicitly zero duration can never play
        // through the static /Audio URL this directive would fetch, so launching it only
        // hands the device a silent failure AND records it into the last-played ledger
        // that every later bare open replays (the 2026-10-31 incident loop: one
        // news-channel pick replayed forever). The composite owns the Movie/Episode
        // exemption (its doc carries the JF-950 rationale). The refusal throws so
        // RequestPipeline answers once with the localized MediaTypeNotAvailable Tell in
        // the request's own locale and no handler tail (queue writes, now-playing state)
        // runs on it, the JF-699 ordering policy the token refusal established.
        if (item != null && IsBlockedAudioLaunch(item))
        {
            throw new Exceptions.UnplayableByAudioLaunchException(itemId, item.Name, item.GetType().Name, item.RunTimeTicks);
        }

        // Record the last user-initiated play for this device (ReplaceAll = a new item starts).
        // This is the universal chokepoint: every play path flows through here, including APL
        // carousel taps and resume confirmations that bypass SetQueue. Captures VideoApp.Launch
        // plays too (which don't update context.AudioPlayer.Token), giving LaunchRequestHandler
        // a reliable device-specific "what did this Echo last play" signal.
        // JF-568: records the AUDIO route; the delegated VideoApp path above records its
        // own route inside the callee, so the route always names the directive that went
        // out, not the builder that started.
        if (playBehavior == PlayBehavior.ReplaceAll && !string.IsNullOrEmpty(deviceId))
        {
            DeviceQueueManager? launchQueueManager = queueManager ?? Plugin.Instance?.DeviceQueueManager;
            launchQueueManager?.RecordLastPlayed(deviceId, itemId, DeviceQueueManager.LaunchRoute.Audio);

            // JF-984 (issue #50): the same directive is also directive-time truth for
            // the JF-447 stop-order guard's queue-pointer premise, so the current-item
            // pointer advances HERE, strictly before the old stream's stop can arrive
            // (history and contract on RecordLaunchCurrentItem). The position is the
            // launched stream's item-absolute START (base + rate-scaled directive
            // offset, the event-side ComposeItemAbsolutePosition arithmetic without
            // its stale-base guard: at directive time the base is this launch's own,
            // so the guard's precondition cannot hold); the next stop of this stream
            // writes the real progressing position over it.
            long launchContentTicks = Util.PlaybackSpeed.StreamTicksToContent(
                TimeSpan.FromMilliseconds(Math.Max(offsetInMilliseconds, 0)).Ticks, ratePerMille);
            long launchPositionTicks = launchContentTicks + (launchBaseMs * TimeSpan.TicksPerMillisecond);
            launchQueueManager?.RecordLaunchCurrentItem(deviceId, itemId, launchPositionTicks);
        }

        // JF-522 launch-scope capture: the directive below is what actually creates the
        // device stream, so ITS base is the one the playback event writers must add to
        // raw device offsets. Recorded AFTER the native-controls delegation (a VideoApp
        // launch creates no AudioPlayer stream to scope) and split active/pending by
        // behavior: an Enqueue's stream has not started yet, and on a wrapped/repeat-one
        // queue it is the SAME item still playing, whose terminal events must keep
        // composing with the running stream's base until PlaybackStarted promotes.
        if (!string.IsNullOrEmpty(deviceId))
        {
            (queueManager ?? Plugin.Instance?.DeviceQueueManager)?.RecordLaunchBase(
                deviceId,
                itemId,
                launchBaseMs,
                playBehavior is PlayBehavior.Enqueue or PlayBehavior.ReplaceEnqueued,
                ratePerMille);
        }

        _logger.LogDebug("BuildAudioPlayerResponse: itemId={ItemId}, behavior={Behavior}, offsetMs={OffsetMs}, title={Title}, streamUrl={StreamUrl}",
            itemId, playBehavior, offsetInMilliseconds, item?.Name, RequestLogRedactor.RedactUrl(streamUrl));

        // JF-393 completion: the one missing event class. Every AudioPlayer.Play the
        // chokepoint issues, at Info with the [diag] prefix, gated on the same
        // per-user/global flag as the other diag lines (the reconstruct-JF-392 chain
        // needs issuance on the wire, not only the request that caused it).
        if (Diagnostics.InteractionDiagnostics.IsEnabled(user, _config))
        {
            _logger.LogInformation(
                "[diag] play issued: itemId={ItemId} behavior={Behavior} offsetMs={OffsetMs} token={Token}",
                itemId, playBehavior, offsetInMilliseconds, itemId);
        }
        string imageUrl = item != null ? GetImageUrl(itemId, user) : string.Empty;
        var imageSources = new AudioItemSources
        {
            Sources = new List<AudioItemSource> { new() { Url = imageUrl } }
        };

        // JF-636: a speed-stream URL carries the launching device as a ?d= hint so
        // the atempo endpoint can supersede only THIS device's abandoned variants
        // (tokens are item-scoped, queues per-device: another Echo may be consuming
        // another variant of the same item). Opaque, non-secret, and only ever
        // appended to atempo URLs.
        string directiveUrl = streamUrl;
        if (ratePerMille != 1000 && !string.IsNullOrEmpty(deviceId)
            && !streamUrl.Contains("?d=", StringComparison.Ordinal) && !streamUrl.Contains("&d=", StringComparison.Ordinal))
        {
            directiveUrl = streamUrl + (streamUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?") + "d=" + Uri.EscapeDataString(deviceId);
        }

        var stream = new AudioItemStream
        {
            Url = directiveUrl,
            // JF-655 review: same-item re-launches mint a launch-generation suffix so
            // their displaced old stream's late terminal event cannot classify REAL
            // and dark the active-audio flag; every other launch keeps the bare id.
            // JF-1018 (consult change 6): a SPEED launch mints the generation
            // suffix UNCONDITIONALLY. The device-side dedupe lesson (JF-1016
            // device round 1, attempt 2): the AudioPlayer dedupes by the
            // directive's stream token, and a repeated bare-item-id token on a
            // speed relaunch replayed the stale pre-roll buffer with ZERO
            // plugin fetches, because the prior stream's never-STARTED state
            // (no PlaybackStarted) keeps the JF-655 active-evidence gate
            // closed. A fresh generation every speed launch busts that
            // buffer, and every consumer already parses the composite shape
            // (StreamTokenCodec resolves the item id through the suffixes).
            Token = ratePerMille != 1000 && Util.PlaybackSpeed.IsValidPerMille(ratePerMille)
                ? StreamTokenCodec.WithLaunchGeneration(itemId)
                : MintStreamToken(context, itemId, queueManager),
            OffsetInMilliseconds = offsetInMilliseconds
        };

        if (playBehavior == PlayBehavior.Enqueue && context?.AudioPlayer?.Token != null)
        {
            stream.ExpectedPreviousToken = context.AudioPlayer.Token;

            // JF-691: the record, the durable twin of the ExpectedPreviousToken just
            // issued; this chokepoint is its ONE writer (contract:
            // DeviceQueue.LastEnqueueAfterToken / PlaybackFinishedEventHandler).
            if (!string.IsNullOrEmpty(deviceId))
            {
                (queueManager ?? Plugin.Instance?.DeviceQueueManager)?.RecordEnqueue(deviceId, context.AudioPlayer.Token, itemId);
            }
        }

        var directive = new AudioPlayerPlayDirective
        {
            PlayBehavior = playBehavior,
            AudioItem = new AudioItem
            {
                Stream = stream,
                Metadata = new AudioItemMetadata
                {
                    Title = item?.Name ?? string.Empty,
                    Subtitle = GetSubtitle(item),
                    Art = imageSources,
                    BackgroundImage = imageSources
                }
            }
        };

        var response = new SkillResponse
        {
            Version = "1.0",
            Response = new ResponseBody
            {
                ShouldEndSession = true,
                Directives = new List<IDirective> { directive }
            }
        };

        if (Plugin.Instance?.Configuration?.SeekEnabled == true && item != null
            && playBehavior != PlayBehavior.Enqueue)
        {
            string cardTitle = item.Name ?? string.Empty;
            var parts = new List<string>();

            if (item is MediaBrowser.Controller.Entities.Audio.Audio audio)
            {
                string? artist = audio.Artists?.Count > 0 ? audio.Artists[0] : null;
                if (!string.IsNullOrEmpty(artist))
                {
                    parts.Add(artist);
                }

                if (!string.IsNullOrEmpty(audio.Album))
                {
                    string album = audio.Album;
                    if (audio.IndexNumber.HasValue)
                    {
                        album = $"#{audio.IndexNumber.Value} — {album}";
                    }

                    parts.Add(album);
                }
                else if (audio.IndexNumber.HasValue)
                {
                    parts.Add($"Track #{audio.IndexNumber.Value}");
                }
            }

            string cardContent = parts.Count > 0
                ? $"{cardTitle}\n{string.Join("\n", parts)}"
                : cardTitle;

            long runTimeTicks = item.RunTimeTicks ?? 0;
            if (runTimeTicks > 0)
            {
                string total = ResumeMath.FormatPosition(runTimeTicks);
                if (offsetInMilliseconds > 0)
                {
                    long posTicks = (long)offsetInMilliseconds * TimeSpan.TicksPerMillisecond;
                    cardContent += $"\n{ResumeMath.FormatPosition(posTicks)} / {total}";
                }
                else
                {
                    cardContent += $"\n0:00 / {total}";
                }
            }

            response.Response.Card = new StandardCard
            {
                Title = cardTitle,
                Content = cardContent
            };
        }

        AttachAnnounceIfEnabled(response, item, user, announceLocale, offsetInMilliseconds);

        // JF-623 (live incident 2026-09-23): a fresh ReplaceAll play renders our
        // NowPlaying APL screen on capable devices. The Echo Show's own full-screen
        // player persists the LAST metadata it ever saw when nothing replaces it, so
        // without this the screen keeps showing a previous session's track while the
        // audio changes underneath. ReplaceAll only: an Enqueue must not re-render
        // the screen over the track that is still playing.
        if (playBehavior == PlayBehavior.ReplaceAll && item != null)
        {
            // JF-624 round 3: the bar needs REAL values. With the defaults (0/0) the
            // determinate AlexaProgressBar cannot compute a fill fraction and renders
            // the sweeping activity animation instead (live report: "un effetto che
            // scorre da sx a dx"). Thread the directive offset and the item runtime.
            long durationMs = (item.RunTimeTicks ?? 0) / TimeSpan.TicksPerMillisecond;
            TryAttachNowPlayingDirective(response, item, itemId, user, context, offsetInMilliseconds, durationMs);

            // JF-624 round 7 verdict (live experiment 2026-09-24): the Echo Show's native
            // now-playing surface (CardRenderer.PlayerInfo, synthesized at PlaybackStarted)
            // builds from the AudioItem METADATA alone; dropping the StandardCard from
            // APL-carrying responses changed nothing on the device (the document still only
            // flashes before the native player covers it for the whole playback). The card
            // stays: it serves the Alexa app on every device and costs nothing on screen
            // devices. Platform constraint documented in CLAUDE.md.
        }

        // JF-732: the throw-or-launch pin; the chokepoint every ungated
        // handler-side now-playing write rests on.
        return EnsureLaunchResponse(response);
    }

    /// <summary>
    /// JF-522 structural pairing overload for callers holding a resolved
    /// <see cref="AudioLaunchSource"/>: the directive is built from the source's
    /// URL/offset/base as one unsplittable triple, so a transcode launch minted with a
    /// non-zero base can never be recorded into the launch-scope store as base 0 by a
    /// caller that forgot to thread the value. Callers building a directive from a bare
    /// URL (plain plays, the precompute cache hit, whose base is genuinely 0) keep the
    /// string overload.
    /// </summary>
    /// <param name="playBehavior">The play behavior (ReplaceAll, Enqueue, ReplaceEnqueued).</param>
    /// <param name="source">The resolved launch source (URL + directive offset + launch base).</param>
    /// <param name="itemId">The item ID used as the stream token.</param>
    /// <param name="item">The media item for metadata (title, art), or null.</param>
    /// <param name="user">The user for building the image URL.</param>
    /// <param name="context">Optional Alexa context for enqueue previous-token tracking.</param>
    /// <param name="announceLocale">Optional locale for the now-playing announce.</param>
    /// <param name="queueManager">Optional per-device queue manager holding the launch-scope store; null falls back to <c>Plugin.Instance</c>'s.</param>
    /// <param name="libraryManager">The caller's library manager for the native-controls delegation's JF-794 concat discriminator (see the string overload).</param>
    /// <returns>A SkillResponse containing the AudioPlayer directive.</returns>
    public SkillResponse BuildAudioPlayerResponse(
        PlayBehavior playBehavior,
        AudioLaunchSource source,
        string itemId,
        MediaBrowser.Controller.Entities.BaseItem? item,
        Entities.User user,
        Context? context,
        string? announceLocale = null,
        DeviceQueueManager? queueManager = null,
        Guid? collectionParentId = null,
        long collectionStartTicks = 0,
        ILibraryManager? libraryManager = null)
        => BuildAudioPlayerResponse(
            playBehavior,
            source.Url,
            itemId,
            item,
            user,
            context,
            source.OffsetMs,
            announceLocale,
            queueManager,
            source.LaunchBaseMs,
            collectionParentId,
            collectionStartTicks,
            source.RatePerMille,
            libraryManager);

    /// <summary>
    /// Build a VideoApp.Launch response for audio playback using the video-audio
    /// endpoint, which combines album art with audio into a streamable MP4.
    /// Gives native progress bar / scrubber on Echo Show.
    /// For AudioBook items, uses a special concat HLS endpoint that joins all chapters
    /// into one continuous stream so the seek bar shows the full book duration.
    /// JF-505: on a device without the VideoApp interface the directive is rejected by
    /// the platform, and the content here is AUDIO, which a screenless speaker can
    /// still play, so the builder degrades to the plain AudioPlayer response instead
    /// of failing the play.
    /// </summary>
    /// <param name="itemId">The item ID to play.</param>
    /// <param name="item">The media item for metadata.</param>
    /// <param name="user">The user for the stream URL.</param>
    /// <param name="announceLocale">Optional locale for the now-playing announce.</param>
    /// <param name="context">The Alexa context, for the screenless-device check. Null (or a context without capability data) keeps the VideoApp path.</param>
    /// <param name="bookChapterLaunch">JF-799: the caller vouches the item is a BOOK CHAPTER by construction (it came from a book chapters enumeration or an already-climbed book flow), so the concat climb below is TYPE-AGNOSTIC (an Audio-typed remapped chapter concats like an AudioBook one, agreeing with the type-agnostic resume builder and the JF-784 concat endpoint that serves both row kinds). The DEFAULT keeps the AudioBook GATE (only an AudioBook item may climb; semantically the gated <see cref="AudiobookItems.TryResolveBookFolder(BaseItem?, ILibraryManager?)"/> twin, which stays the search paths' seam) because this member is also the MUSIC video-audio path (the chokepoint's GetVideoAppForAudio delegation): a plain song sits directly inside its MusicAlbum, so an unconditionally type-agnostic climb would album-concat every music launch through the audiobook URL/tracker machinery. Thread this ONLY from book launch compositions whose items are book chapters by construction (see <see cref="BuildAudiobookVideoAppLaunchResponseAsync"/>); it is a caller-intent discriminator, stronger than any parent-shape heuristic (a MusicAlbum/Playlist deny-list still passes plain music folders, and a CollectionType walk costs an ancestry query per launch).</param>
    /// <param name="libraryManager">The caller's library manager, verifying the audiobook concat's ParentId through the ONE JF-793 shared-container discriminator (JF-794). Null (or an unresolvable/unverified parent) fails CLOSED: the leaf plays as its own single-item stream, never a potentially-merged container concat.</param>
    /// <returns>A VideoApp.Launch response, or an AudioPlayer response on a screenless device.</returns>
    public SkillResponse BuildVideoAppAudioResponse(string itemId, BaseItem? item, Entities.User user, string? announceLocale = null, Context? context = null, Guid? collectionParentId = null, long collectionStartTicks = 0, ILibraryManager? libraryManager = null, bool bookChapterLaunch = false)
    {
        // JF-758: the same launch-pairing belt as the AudioPlayer chokepoint. This
        // member accepts the same INDEPENDENT (itemId, item) pair, and two direct
        // call sites reach it without passing through the belted chokepoint (the
        // builder-internal audiobook launch composition, carrying PlayBook,
        // YesIntent and StartOver through it, and Resume's book arm), so its VideoApp
        // branch needs its own verdict; the chokepoint's native-controls delegation
        // and the screenless degrade below re-enter belted code, where the pair is
        // checked again harmlessly.
        EnsureItemPairsWithLaunchId(itemId, item);

        if (!Interface.VideoAppCapabilities.DeviceSupportsVideoApp(context))
        {
            _logger.LogDebug(
                "BuildVideoAppAudioResponse: device {DeviceId} has no VideoApp interface, item {ItemId} degrades to AudioPlayer",
                context?.System?.Device?.DeviceID ?? "unknown", itemId);
            AudioLaunchSource source = ResolveAudioLaunchSource(item, itemId, user, 0);
            return BuildAudioPlayerResponse(
                PlayBehavior.ReplaceAll,
                source,
                itemId,
                item,
                user,
                context,
                announceLocale);
        }

        bool isAudioBook = AudiobookItems.IsAudioBook(item);

        // JF-794: the audiobook concat's ParentId climbs through the ONE shared
        // verified climb (the JF-793 shared-container discriminator plus the
        // JF-798 outermost-book-ancestor walk; the full contract lives on
        // AudiobookItems.TryResolveVerifiedParentFolder). When the climb ACCEPTS,
        // bookFolder.Id is the verified book ancestor: the raw ParentId for the
        // flat shapes (the pre-JF-794 URL byte-identical), the BOOK folder above
        // the part since the JF-798 walk for the multi-part shapes; when it is
        // REJECTED or unverifiable (the shared-container census shape, a dangling
        // ParentId, or no manager threaded) the leaf falls through to the
        // single-item stream below, never a potentially-merged container concat.
        // JF-799: WHO may climb is the one gate this arm owns: an AudioBook item
        // (the pre-JF-799 rule, identical to the AudioBook-gated
        // AudiobookItems.TryResolveBookFolder twin by construction) OR a
        // BOOK-CHAPTER LAUNCH (the caller-intent flag above), so a
        // metadata-remapped chapter (Audio-typed rows under the book folder, the
        // shape the JF-784 concat endpoint serves) concats on the fresh arm
        // exactly as it does on the type-agnostic tracked-resume arm; and the
        // concat serves write folder-keyed book-timeline marks a single-item
        // serve never writes (the write gate's leaf branch requires an AudioBook
        // leaf). Everything else (the music this builder also serves) never
        // climbs, which is the music-safety half of the flag's contract.
        bool typeAgnosticClimb = isAudioBook || bookChapterLaunch;
        Folder? bookFolder = typeAgnosticClimb
            ? AudiobookItems.TryResolveVerifiedParentFolder(item, libraryManager)
            : null;
        if (typeAgnosticClimb && bookFolder is null)
        {
            // 'book item', not 'audiobook item': since JF-799 this arm also fires
            // for Audio-typed book-chapter launches (the remapped shape). item?.
            // matches the single-item arm's log: bookChapterLaunch alone can
            // reach this guard with a null item (the pairing belt admits the
            // deliberate null shape).
            _logger.LogInformation(
                "BuildVideoAppAudioResponse: book item {ItemId} ('{Title}') has no verified book folder (shared container, unresolvable ParentId, or no library manager threaded); serving outside the book concat machinery (its own single-item stream, or the album collection for the empty-ParentId corner; JF-794)",
                itemId, item?.Name);
        }

        string videoAudioUrl;
        string streamKey;
        // JF-898: set only on the single-item arm below, and only when the book
        // discriminator vouched the launch (typeAgnosticClimb): the arm is then the
        // REJECTED-CLIMB book shape (the climb failed closed to the leaf's own
        // stream), unreachable for music, so the ledger record below still mints the
        // book-intent route exactly as the accepted arms do. The album-concat arm
        // keeps the bare VideoApp route (the JF-625 music machinery).
        bool singleItemBookServe = false;
        if (bookFolder is not null)
        {
            // Multi-chapter audiobook: use concat HLS endpoint keyed by parent book ID.
            // The endpoint concatenates all chapters into one continuous HLS stream,
            // giving the full book duration in the Echo Show seek bar.
            streamKey = bookFolder.Id.ToString();
            videoAudioUrl = GetAudiobookVideoAudioUrl(streamKey, user);
            // JF-580: the URL carries the signed JF-309 stream token; log it masked.
            _logger.LogDebug("BuildVideoAppAudioResponse: itemId={ItemId}, parentId={ParentId}, title={Title}, url={Url} (audiobook concat)", itemId, bookFolder.Id, item!.Name, RequestLogRedactor.RedactUrl(videoAudioUrl));
        }
        else if (!bookChapterLaunch && (!isAudioBook || item!.ParentId == Guid.Empty) && collectionParentId is Guid concatParent)
        {
            // JF-625 queue-as-concat: a music-album play in seek mode launches the
            // WHOLE album as one continuous video-audio stream (the audiobook chapter
            // shape with tracks), keyed by the album GUID. The seek bar spans the full
            // album; collectionStartTicks is the album-level resume offset (the summed
            // runtime of the tracks before the resume track) threaded by the album play
            // service. The guard keeps the pre-JF-794 routing byte-identical for every
            // shape EXCEPT one deliberate reroute: an AudioBook with a NON-EMPTY
            // ParentId whose climb was rejected (the shared-container census shape)
            // now takes the single-item arm instead of this album concat, because the
            // album key and the book tracker machinery must not mix; an AudioBook
            // with an EMPTY ParentId riding an album collection keeps the album
            // concat exactly as before (gate-marker finding 6). JF-799: a
            // book-chapter launch never takes this arm either (the book compositions
            // thread no collection; the belt keeps a book launch off the album
            // machinery even if a future caller passes both).
            streamKey = concatParent.ToString();
            videoAudioUrl = GetAudiobookResumeUrl(streamKey, collectionStartTicks, user);
            _logger.LogDebug("BuildVideoAppAudioResponse: itemId={ItemId}, collectionParent={ParentId}, startTicks={StartTicks}, title={Title}, url={Url} (album concat)", itemId, concatParent, collectionStartTicks, item?.Name, RequestLogRedactor.RedactUrl(videoAudioUrl));
        }
        else
        {
            singleItemBookServe = typeAgnosticClimb;
            streamKey = itemId;
            videoAudioUrl = GetVideoAudioUrl(itemId);
            // JF-580: the URL carries the signed JF-309 stream token; log it masked.
            _logger.LogDebug("BuildVideoAppAudioResponse: itemId={ItemId}, title={Title}, url={Url}", itemId, item?.Name, RequestLogRedactor.RedactUrl(videoAudioUrl));
        }

        // JF-687: every VideoApp branch above minted a token-gated URL, so an empty
        // secret would hand the device a URL the route gate 503s. The refusal runs
        // BEFORE the last-played record below: one refusal-ledger policy at every
        // launch site (the chokepoint refuses before its record too), so a refused
        // launch never flips the device's real last-played entry (JF-699 item 1: the
        // throwing guard, translated once by RequestPipeline with the request's own
        // locale, replacing the per-call-site locale/announceLocale fold).
        EnsureStreamTokenDeliverable(videoAudioUrl);

        // JF-563 review: the device last-played ledger records HERE too. Direct VideoApp
        // callers bypass the BuildAudioPlayerResponse chokepoint that owns the record,
        // and the response interceptor deliberately skips audio-via-VideoApp and
        // audiobook-concat URLs, so without this a VideoApp-launched play would vanish
        // from the ledger the launch resume-offer reads. NOT idempotent under the JF-568
        // route-marked ledger: when this builder runs after the chokepoint recorded
        // the same item with route Audio (the delegation shape), RecordLastPlayed's
        // item-AND-route short-circuit deliberately does NOT fire and the route
        // FLIPS to VideoApp, which is the truth for this launch; the screenless
        // degrade above records through the chokepoint (route Audio) as before.
        string? ledgerDeviceId = context?.System?.Device?.DeviceID;
        if (!string.IsNullOrEmpty(ledgerDeviceId))
        {
            DeviceQueueManager? ledger = Plugin.Instance?.DeviceQueueManager;
            // JF-894: the book-concat arm (bookFolder accepted) is a VERIFIED book
            // launch, so the ledger records the book verdict beside the chapter id.
            // JF-898 extends the verdict to the rejected-climb single-item arm
            // (singleItemBookServe above: a book-intent launch whose climb failed
            // closed); every other arm (album concat, music single-item) keeps the
            // bare VideoApp route the kind ladder classifies today.
            DeviceQueueManager.LaunchRoute recordedRoute = bookFolder is not null || singleItemBookServe
                ? DeviceQueueManager.LaunchRoute.VideoAppAudiobook
                : DeviceQueueManager.LaunchRoute.VideoApp;
            ledger?.RecordLastPlayed(ledgerDeviceId, itemId, recordedRoute);
            // JF-858: link the stream key this launch minted to the ledger entry it
            // just recorded, so the segment-observed stamp refresh
            // (DeviceQueueManager.RefreshLastPlayedStampForStream) can keep the
            // entry fresh while the stream is genuinely live (the belt residual
            // shrink). The link map's contract lives on its field.
            ledger?.RecordVideoAudioStreamLink(ledgerDeviceId, streamKey, itemId);
        }

        var response = new SkillResponse
        {
            Version = "1.0",
            Response = new ResponseBody
            {
                // VideoApp.Launch must NOT include shouldEndSession; Alexa rejects it.
                // Null omits the field from JSON serialization.
                ShouldEndSession = null,
                Directives = new List<IDirective>
                {
                    new Directive.VideoAppLaunchDirective
                    {
                        VideoItem = new Directive.VideoItem
                        {
                            Source = videoAudioUrl,
                            Metadata = new Directive.VideoItemMetadata
                            {
                                Title = item?.Name ?? string.Empty,
                                Subtitle = GetSubtitle(item)
                            }
                        }
                    }
                }
            }
        };

        AttachAnnounceIfEnabled(response, item, user, announceLocale);

        // JF-732: the throw-or-launch pin; this member verifies its own outward return.
        return EnsureLaunchResponse(response);
    }

    /// <summary>
    /// JF-507 decision point for every AUDIO-SHAPED launch of an item: which stream URL
    /// the AudioPlayer.Play directive should point at, and the offset to pair with it.
    /// A VIDEO item (Movie/Episode) whose audio codec has no Echo decoder (eac3/ac3/
    /// truehd/dts) cannot ride the raw static <c>/Audio/{id}/stream?static=true</c> URL:
    /// that endpoint serves the source bytes (here the whole MKV with its EAC3 track)
    /// and the Dot's AudioPlayer dies at 1ms (live incident 2026-09-06 corr=f0240020,
    /// MEDIA_ERROR_SERVICE_UNAVAILABLE). Those items route to the audio-only episode
    /// HLS transcode instead, and the offset moves into the URL (<c>?start=</c>, an
    /// ffmpeg -ss seek at encode time: a from-zero encode runs at ~49x realtime, so the
    /// segment a deep offset maps to does not exist on the first fetch), so the paired
    /// offset is 0. Everything else (audio items, video items with decodable audio)
    /// keeps today's raw static URL and the caller's offset unchanged.
    /// Sits next to <see cref="BuildVideoAppAudioResponse"/>'s screenless degradation
    /// (its mirror case: a VideoApp-shaped launch of audio content degrading to
    /// AudioPlayer) so every audio-shaped launch of a video item benefits; the wired
    /// sites are the resume-yes path, the ResumeIntent tail, the session-queue resume,
    /// JumpToPosition (absolute target), the degradation itself and the RepeatIntent
    /// music restart (JF-562).
    /// JF-522: the resolve is a PURE decision (no store writes). The launch base it
    /// computes rides out on <see cref="AudioLaunchSource.LaunchBaseMs"/> and is
    /// recorded in the device's launch-SCOPE store only when the caller issues the
    /// directive (the BuildAudioPlayerResponse chokepoint) - a precompute that never
    /// directs must not touch the scope the running stream's events compose with
    /// (the wrapped-queue clobber the JF-521 rejection documented).
    /// </summary>
    /// <param name="item">The item being launched (null keeps the raw static URL).</param>
    /// <param name="itemId">The item ID (stream token and URL path).</param>
    /// <param name="user">The user, for the raw static URL's api_key.</param>
    /// <param name="offsetMs">The resume offset the caller wants (item-relative). MUST be known item-absolute when the caller suspects the item routes to the transcode: a device/stream-relative offset minted into <c>?start=</c> seeks the wrong position (resume callers holding a stream-relative offset go through <see cref="ResolveResumedAudioLaunch"/> instead).</param>
    /// <param name="knownAudioCodec">A codec the caller already resolved (JF-520: <see cref="ResolveResumedAudioLaunch"/> probes before delegating); null probes here. A legitimately-null fail-open probe result also arrives as null and re-probes - one extra read only in that rare case.</param>
    /// <param name="ratePerMille">Playback rate in per-mille form (JF-636: 1000 keeps the codec-routed/static decision unchanged; any other served rate routes to the atempo speed endpoint, which supersedes the codec decision because atempo requires re-encoding anyway).</param>
    /// <returns>The launch source for the AudioPlayer.Play directive (URL + directive offset + launch base).</returns>
    public AudioLaunchSource ResolveAudioLaunchSource(BaseItem? item, string itemId, Entities.User user, int offsetMs, string? knownAudioCodec = null, int ratePerMille = 1000)
    {
        // JF-636 speed route FIRST: a rate other than identity redirects the launch
        // to the atempo endpoint regardless of item kind or codec (the filter
        // re-encodes to AAC, so the EAC3-family concern the JF-507 branch solves is
        // solved here too). The caller's offset is item-absolute CONTENT position:
        // it moves into the URL (?start=, an input seek) so a progressive encode
        // never stalls on a deep offset, and the directive offset is 0 (the served
        // output timeline starts at the seek point).
        if (ratePerMille != 1000 && Util.PlaybackSpeed.IsValidPerMille(ratePerMille))
        {
            long startTicks = Math.Max((long)offsetMs * TimeSpan.TicksPerMillisecond, 0);
            _logger.LogDebug(
                "Audio launch of item {ItemId} at rate {RatePerMille}/1000: routing to the atempo speed endpoint (start={StartTicks} content ticks)",
                itemId, ratePerMille, startTicks);
            return new AudioLaunchSource(GetAudioSpeedUrl(itemId, ratePerMille, startTicks), 0, LaunchBaseMs: offsetMs, RatePerMille: ratePerMille);
        }

        if (item is MediaBrowser.Controller.Entities.Movies.Movie
            or MediaBrowser.Controller.Entities.TV.Episode)
        {
            string? audioCodec = knownAudioCodec;
            if (audioCodec is null ? RoutesToAudioTranscode(item, out audioCodec) : VideoAppStreamPolicy.AudioRequiresTranscode(audioCodec))
            {
                long startTicks = Math.Max((long)offsetMs * TimeSpan.TicksPerMillisecond, 0);
                _logger.LogDebug(
                    "Audio launch of video item {ItemId}: audio codec '{AudioCodec}' has no Echo decoder, routing to the audio-only HLS transcode (start={StartTicks} ticks)",
                    itemId, audioCodec, startTicks);
                return new AudioLaunchSource(GetEpisodeAudioUrl(itemId, startTicks), 0, LaunchBaseMs: offsetMs);
            }
        }

        // Raw-static route (audio items, Echo-decodable video, and a Movie/Episode
        // whose codec the Dot plays): the output timeline IS the item timeline, so
        // the launch base is 0.
        return new AudioLaunchSource(GetStreamUrl(itemId, user), offsetMs, LaunchBaseMs: 0);
    }

    /// <summary>
    /// JF-520: the ONE resume-offset resolver, wrapping <see cref="ResolveAudioLaunchSource"/>
    /// with the JF-514 provenance correction so every resume path (the Yes-side confirm of a
    /// resume offer, the ResumeIntent tail) applies it identically. The caller states what it
    /// knows about the offset's timeline: <paramref name="offsetIsStreamRelative"/> true means
    /// device-derived (relative to the previous playback's OUTPUT timeline, which for a
    /// transcode-routed Movie/Episode starts at that stream's <c>?start=</c> base), in which
    /// case the stream's launch-scoped base is ADDED (minted <c>?start=</c> = base + offset,
    /// both terms item-absolute) and a MISSING scope drops the offset to 0 (never mint a
    /// stream-relative value silently). False means item-absolute: pass through unchanged.
    /// Raw-static launches keep the caller's offset on every path (the correction is
    /// transcode-routed only).
    /// JF-522: the base read is the LAUNCH-SCOPED store (active at the directive
    /// chokepoint), not the JF-514 last-resolve ledger it replaces: under that ledger
    /// a precompute or a wrapped-queue resolve could rewrite the entry for the same
    /// item mid-playback without any stream change, while the stream-relative offset
    /// counts the base of the stream that actually played.
    /// JF-521 hard clamp: when the item's runtime is known, a composed base+offset that
    /// reaches or exceeds it is never minted (the raw offset wins); a legitimate
    /// composition cannot get there, so that shape means a stale base or a foreign
    /// position (the JF-520 review's F1 residual and F2 retry walk).
    /// STRUCTURAL ORDERING (JF-520, was comment-enforced at the callers): the base read
    /// happens INSIDE this helper, before the resolve/directive that overwrites it. Callers
    /// must not read the launch base around this call: a read after it would observe
    /// the base this very launch just recorded (deviceId/queueManager feed exactly
    /// this read).
    /// </summary>
    /// <param name="item">The item to resume (probe + resolve target).</param>
    /// <param name="itemId">The item ID (launch-scope key + stream token).</param>
    /// <param name="user">The user, for the raw static URL's api_key.</param>
    /// <param name="offsetMs">The caller's resume offset (interpretation per <paramref name="offsetIsStreamRelative"/>).</param>
    /// <param name="offsetIsStreamRelative">True when the offset counts the previous playback's output timeline.</param>
    /// <param name="deviceId">The Alexa device ID (launch-scope key). Null skips the scope entirely.</param>
    /// <param name="queueManager">The per-device queue manager holding the launch-scope store; null falls back to <c>Plugin.Instance</c>'s (tests pass theirs).</param>
    /// <param name="logLabel">Caller identity for the rebase/drop log lines (the existing provenance-logging style).</param>
    /// <returns>The resolved launch source; the caller's directive records the (possibly rebased) launch base at the BuildAudioPlayerResponse chokepoint.</returns>
    public AudioLaunchSource ResolveResumedAudioLaunch(
        BaseItem? item,
        string itemId,
        Entities.User user,
        int offsetMs,
        bool offsetIsStreamRelative,
        string? deviceId = null,
        DeviceQueueManager? queueManager = null,
        string logLabel = "Resume")
    {
        int effectiveOffsetMs = offsetMs;
        string? probedCodec = null;

        // JF-636: the launch scope's rate decides whether the device-derived offset
        // counts a rate-adjusted output timeline (an atempo stream) that must scale
        // BEFORE the base composes, and whether the resume itself relaunches at that
        // rate (the item continues at whatever rate this device last played it).
        // Base and rate are read as ONE snapshot (a concurrent record must not pair
        // base1 with rate2).
        (long? scopeBaseMs, int? scopeRate) = GetActiveLaunchScope(deviceId, itemId, queueManager);
        int activeRate = scopeRate ?? Util.PlaybackSpeed.NormalPerMille;
        bool rateAdjustedScope = activeRate != Util.PlaybackSpeed.NormalPerMille;
        long scaledOffsetMs = Util.PlaybackSpeed.StreamMsToContent(offsetMs, activeRate);

        if (offsetIsStreamRelative && offsetMs > 0
            && (rateAdjustedScope || RoutesToAudioTranscode(item, out probedCodec)))
        {
            if (scopeBaseMs.HasValue)
            {
                long composedMs = Math.Min(scopeBaseMs.Value + scaledOffsetMs, int.MaxValue);
                // JF-521 hard clamp: a legitimate composition can never reach the item's
                // runtime (the stream-relative offset counts at most the REMAINING
                // runtime past the base), so a composed ?start= at or beyond it means a
                // stale base or a foreign position is in play (the JF-520 review's F1/F2
                // shapes). Never mint it; the rate-adjusted offset WITHOUT the base is
                // the more conservative truth (JF-636 review: the unscaled raw offset is
                // not in content units on an atempo stream, and below 1x it is LARGER
                // than the composition being guarded, which could mint a past-runtime
                // seek). Also bounds the F2 retry walk (a resolve whose directive never
                // played advances the launch scope while the offset source stays
                // frozen): once a walk's composition reaches the runtime it clamps and
                // stops growing.
                long? runtimeTicks = item?.RunTimeTicks;
                if (runtimeTicks is > 0 && composedMs * TimeSpan.TicksPerMillisecond >= runtimeTicks.Value)
                {
                    effectiveOffsetMs = (int)Math.Min(scaledOffsetMs, int.MaxValue);
                    _logger.LogInformation(
                        "{Label}: composed ?start= of {ComposedMs}ms (launch base {BaseMs}ms + stream-relative offset {OffsetMs}ms at rate {RatePerMille}/1000) for item {ItemId} reaches or exceeds the item runtime ({RuntimeMs}ms); a legitimate composition cannot, so a stale base or foreign position is in play; clamping to the rate-adjusted {ScaledMs}ms offset without the base as the more conservative truth",
                        logLabel, composedMs, scopeBaseMs.Value, offsetMs, activeRate, itemId, runtimeTicks.Value / TimeSpan.TicksPerMillisecond, effectiveOffsetMs);
                }
                else
                {
                    effectiveOffsetMs = (int)composedMs;
                    _logger.LogInformation(
                        "{Label}: item {ItemId} resume offset ({OffsetMs}ms) is device-derived (stream-relative at rate {RatePerMille}/1000); recorded launch base {BaseMs}ms, minting ?start={StartMs}ms (item-absolute)",
                        logLabel, itemId, offsetMs, activeRate, scopeBaseMs.Value, effectiveOffsetMs);
                }
            }
            else
            {
                effectiveOffsetMs = 0;
                _logger.LogInformation(
                    "{Label}: item {ItemId} has a transcode/speed-routed resume offset ({OffsetMs}ms) that is device-derived (stream-relative) but no launch base is recorded for device {DeviceId}; dropping it so playback restarts instead of minting a false ?start=",
                    logLabel, itemId, offsetMs, deviceId);
            }
        }

        // probedCodec (null on the fail-open path, where the resolve re-probes) saves
        // the resolve's second media-streams DB read (JF-520 simplify finding E1).
        return ResolveAudioLaunchSource(
            item, itemId, user, effectiveOffsetMs, probedCodec,
            rateAdjustedScope ? activeRate : Util.PlaybackSpeed.NormalPerMille);
    }

    /// <summary>
    /// Same probe, handing back the resolved codec so callers that log it (the
    /// resolve branch) do not pay a second media-streams DB read (JF-514 review).
    /// </summary>
    private bool RoutesToAudioTranscode(BaseItem? item, out string? audioCodec)
    {
        audioCodec = null;
        if (item is not (MediaBrowser.Controller.Entities.Movies.Movie
            or MediaBrowser.Controller.Entities.TV.Episode))
        {
            return false;
        }

        audioCodec = TryResolveAudioCodec(item);
        return VideoAppStreamPolicy.AudioRequiresTranscode(audioCodec);
    }

    /// <summary>
    /// JF-522 read side of the launch-scope store: the ACTIVE launch base for an item
    /// on a device (the base of the stream the device is actually playing), or null
    /// when none is recorded. Wrapper shape mirrors the RecordLastPlayed chokepoint
    /// idiom (null device reads null; manager falls back to <c>Plugin.Instance</c>'s).
    /// </summary>
    /// <param name="deviceId">The Alexa device ID, or null to read null.</param>
    /// <param name="itemId">The item ID in any GUID format.</param>
    /// <param name="queueManager">The caller's queue manager, or null to use <c>Plugin.Instance</c>'s.</param>
    /// <returns>The active launch base in milliseconds, or null when none is recorded.</returns>
    internal long? GetActiveLaunchBaseMs(string? deviceId, string itemId, DeviceQueueManager? queueManager = null)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return null;
        }

        return (queueManager ?? Plugin.Instance?.DeviceQueueManager)?.GetActiveLaunchBase(deviceId, itemId);
    }

    /// <summary>
    /// JF-636 rate half of the launch-scope read side: the ACTIVE playback rate
    /// for an item on a device (the rate of the stream whose device offsets the
    /// callers are about to interpret), normal-null when no scope is recorded.
    /// Wrapper shape mirrors <see cref="GetActiveLaunchBaseMs"/>; the two reads
    /// always describe the SAME launch scope.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID, or null to read null.</param>
    /// <param name="itemId">The item ID in any GUID format.</param>
    /// <param name="queueManager">The caller's queue manager, or null to use <c>Plugin.Instance</c>'s.</param>
    /// <returns>The active playback rate in per-mille form, or null when none is recorded.</returns>
    internal int? GetActivePlaybackRate(string? deviceId, string itemId, DeviceQueueManager? queueManager = null)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return null;
        }

        return (queueManager ?? Plugin.Instance?.DeviceQueueManager)?.GetActivePlaybackRate(deviceId, itemId);
    }

    /// <summary>
    /// JF-636 combined launch-scope read: base AND rate in one lock acquisition,
    /// for every caller that uses both (the event-side composition, the resume
    /// rebase). Two individual reads can straddle a concurrent
    /// <see cref="DeviceQueueManager.RecordLaunchBase"/> and pair base1 with
    /// rate2; this snapshot cannot.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID, or null to read nulls.</param>
    /// <param name="itemId">The item ID in any GUID format.</param>
    /// <param name="queueManager">The caller's queue manager, or null to use <c>Plugin.Instance</c>'s.</param>
    /// <returns>The active launch base in milliseconds and the active playback rate in per-mille form, null when not recorded.</returns>
    internal (long? BaseMs, int? RatePerMille) GetActiveLaunchScope(string? deviceId, string itemId, DeviceQueueManager? queueManager = null)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return (null, null);
        }

        return (queueManager ?? Plugin.Instance?.DeviceQueueManager)?.GetActiveLaunchScope(deviceId, itemId)
            ?? (null, null);
    }

    /// <summary>
    /// Handler-side probe of an item's first audio stream codec (JF-507). Fail-open:
    /// any failure (no statically injected MediaSourceManager under tests, DB read
    /// error) yields null so the launch keeps the raw static URL; the transcode
    /// endpoint re-probes server-side and picks its own ffmpeg arguments.
    /// </summary>
    /// <param name="item">The item to probe.</param>
    /// <returns>Lowercase audio codec, or null when unavailable.</returns>
    private string? TryResolveAudioCodec(BaseItem item)
    {
        try
        {
            return VideoAppStreamPolicy.ExtractCodecs(item.GetMediaStreams()).AudioCodec;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Audio launch codec probe: could not read media streams for item {ItemId}", item.Id);
            return null;
        }
    }

    /// <summary>
    /// Attach an APL NowPlaying screen directive to a response when the device supports APL.
    /// No-op on non-APL devices, when visuals are disabled, or when the response has no
    /// AudioPlayer directive (e.g. VideoApp path).
    /// Moved here from BaseHandler (JF-315 batch 4, closing the batch-3 deferral):
    /// unlike the list/carousel attachers in AplDirectiveAttacher, it resolves the
    /// cover-art URL via <see cref="GetImageUrl"/>, which reads plugin config (server
    /// address + user token), so it is not Logger-only state and belongs with the
    /// launch builder that owns the URL vocabulary.
    /// </summary>
    public void TryAttachNowPlayingDirective(
        SkillResponse response,
        MediaBrowser.Controller.Entities.BaseItem item,
        string itemId,
        Entities.User user,
        Context? context,
        long progressMs = 0,
        long durationMs = 0)
    {
        if (!Apl.AplHelper.VisualsEnabled || !Apl.AplHelper.DeviceSupportsApl(context))
        {
            return;
        }

        // Only attach when the response carries an AudioPlayer.Play directive.
        // VideoApp responses render their own UI and don't need APL.
        if (!response.Response.Directives.Any(d => d is AudioPlayerPlayDirective))
        {
            return;
        }

        AttachNowPlayingCore(response, item, itemId, user, context, progressMs, durationMs);
    }

    /// <summary>
    /// JF-635 (live 2026-09-25): attach the NowPlaying APL document to a Q&amp;A/writer
    /// Tell that answers DURING VideoApp seek-mode playback. Device evidence: a one-shot
    /// Tell with no visual directive dismisses the playing video surface (RateItem's
    /// plain Tell closed the album), while a Tell carrying a RenderDocument (MediaInfo)
    /// left the audio stream running. The doc is the screen-content keep-alive; the
    /// attach is medium-gated by the caller (only when a VideoApp-routed ledger entry
    /// says a video-audio stream owns the screen).
    /// </summary>
    public void AttachNowPlayingKeepAlive(
        SkillResponse response,
        MediaBrowser.Controller.Entities.BaseItem item,
        string itemId,
        Entities.User user,
        Context? context)
    {
        if (!Apl.AplHelper.VisualsEnabled || !Apl.AplHelper.DeviceSupportsApl(context))
        {
            return;
        }

        AttachNowPlayingCore(response, item, itemId, user, context, 0, 0);
    }

    private void AttachNowPlayingCore(
        SkillResponse response,
        MediaBrowser.Controller.Entities.BaseItem item,
        string itemId,
        Entities.User user,
        Context? context,
        long progressMs,
        long durationMs)
    {
        string imageUrl = GetImageUrl(itemId, user);
        var directive = Apl.AplHelper.BuildNowPlayingDirective(item, imageUrl, imageUrl, context, progressMs, durationMs);
        if (directive != null)
        {
            response.Response.Directives.Add(directive);
        }
        else
        {
            _logger.LogDebug("APL BuildNowPlayingDirective returned null for item '{ItemName}'", item.Name);
        }
    }
}

/// <summary>
/// The resolved stream source of an AUDIO-SHAPED launch (AudioPlayer.Play): the URL
/// plus the offset the directive must carry for it (JF-507). The triple is
/// unsplittable by design (JF-522): a caller holding a source cannot issue the
/// directive without its launch base reaching the launch-scope store - pass the
/// whole struct to the AudioLaunchSource overload of BuildAudioPlayerResponse.
/// </summary>
/// <param name="Url">The stream URL (raw static, the audio-only episode transcode, or the JF-636 atempo speed stream).</param>
/// <param name="OffsetMs">The offsetInMilliseconds the AudioPlayer.Play directive must carry with that URL (0 on the transcode route, where the seek lives in the URL).</param>
/// <param name="LaunchBaseMs">The item-absolute base of the resolved stream (the minted <c>?start=</c> on the transcode route, 0 on the raw-static route).</param>
/// <param name="RatePerMille">The stream's playback rate in per-mille form (JF-636: 1000 = identity; an atempo stream's device offsets scale by this at every playback event, so the launch-scope write the chokepoint performs carries it).</param>
public readonly record struct AudioLaunchSource(string Url, int OffsetMs, long LaunchBaseMs, int RatePerMille = 1000);
