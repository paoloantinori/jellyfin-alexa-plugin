using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Jellyfin.Plugin.AlexaSkill.Alexa.Apl;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Entities;
using MediaBrowser.Controller.Session;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Cast;

/// <summary>
/// JF-1027 phase 5, the cast picker's launch leg: relaunch a pending play on
/// the tapped room through the SAME seams a spoken "play X in &lt;room&gt;"
/// takes. The tap rebuilds the exact intent request the original ask would
/// have delivered (the JF-624 tap-synthesis contract: RequestId and Locale
/// ride the tap's own) with the tapped room added as the
/// <see cref="IntentNames.Slots.CastTarget"/> fill, runs the REAL play handler
/// (search, queue, launch build: every gate the spoken ask runs), and hands
/// the response to <see cref="CastDispatcher.TryCastAsync"/>: the controller's
/// post-pipeline seam rejects UserEvent requests by class (the dispatcher's
/// IntentRequest/LaunchRequest gate), so the relaunch is the ONE place a tap
/// reaches the cast launch machinery. Every degrade comes from the seams
/// themselves: a non-play answer (disambiguation ask, not-found) passes through
/// untouched, and a cast miss (flag off, uncastable queue, target failure)
/// leaves the ordinary Echo play in place, byte-identically.
/// The pending intent is WHITELISTED to the four cast-capable play intents
/// (the ones that declare the castTarget slot); anything else in the session
/// attribute is a malformed payload and answers null for the caller's degrade.
/// </summary>
public sealed class CastPendingPlayRelauncher
{
    private readonly CastDispatcher _castDispatcher;
    private readonly Func<string, BaseHandler?> _handlerLookup;

    /// <summary>
    /// Initializes a new instance of the <see cref="CastPendingPlayRelauncher"/> class
    /// with the production handler set (the four cast-capable play intents).
    /// </summary>
    /// <param name="castDispatcher">The one cast seam (the launch and its spoken-target resolution).</param>
    /// <param name="playSongHandler">The PlaySong entry (the JF-876 typed singleton).</param>
    /// <param name="playAlbumHandler">The PlayAlbum entry.</param>
    /// <param name="playArtistSongsHandler">The PlayArtistSongs entry.</param>
    /// <param name="playMoodMusicHandler">The PlayMoodMusic entry.</param>
    public CastPendingPlayRelauncher(
        CastDispatcher castDispatcher,
        PlaySongIntentHandler playSongHandler,
        PlayAlbumIntentHandler playAlbumHandler,
        PlayArtistSongsIntentHandler playArtistSongsHandler,
        PlayMoodMusicIntentHandler playMoodMusicHandler)
        : this(castDispatcher, ProductionLookup(playSongHandler, playAlbumHandler, playArtistSongsHandler, playMoodMusicHandler))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CastPendingPlayRelauncher"/> class
    /// with an explicit intent-name lookup (the test seam: the pin suite stages the
    /// play answer without driving a real search path's progressive sends).
    /// </summary>
    /// <param name="castDispatcher">The one cast seam.</param>
    /// <param name="handlerLookup">The intent-name to handler lookup; a null answer is the malformed-pending degrade.</param>
    internal CastPendingPlayRelauncher(CastDispatcher castDispatcher, Func<string, BaseHandler?> handlerLookup)
    {
        _castDispatcher = castDispatcher;
        _handlerLookup = handlerLookup;
    }

    /// <summary>
    /// Relaunch the pending play on the chosen room. Returns null when the
    /// pending payload names an intent outside the whitelist (the caller
    /// degrades to the bare selected-room answer with a warning).
    /// </summary>
    /// <param name="tapEvent">The tap request (the RequestId and Locale source).</param>
    /// <param name="chosenRoomName">The tapped row's name, as the castTarget fill.</param>
    /// <param name="pending">The pending play contract from the picker state.</param>
    /// <param name="context">The tap's Alexa context (the device id for the queue).</param>
    /// <param name="user">The resolved plugin user.</param>
    /// <param name="session">The Jellyfin session.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The relaunch response, or null on a malformed pending intent.</returns>
    public async Task<SkillResponse?> RelaunchAsync(
        AplUserEventRequest tapEvent,
        string chosenRoomName,
        PendingPlayRequest pending,
        Context context,
        Jellyfin.Plugin.AlexaSkill.Entities.User user,
        SessionInfo session,
        CancellationToken cancellationToken)
    {
        BaseHandler? handler = _handlerLookup(pending.IntentName);
        if (handler == null)
        {
            return null;
        }

        // The chosen room rides the castTarget slot and OVERRIDES any fill the
        // original ask carried (the tap is the newer, explicit room choice).
        var slots = pending.Slots.ToDictionary(kv => kv.Key, kv => kv.Value);
        slots[IntentNames.Slots.CastTarget] = chosenRoomName;

        IntentRequest tapRequest = IntentRequestSynthesis.Synthesize(
            pending.IntentName,
            tapEvent.RequestId,
            tapEvent.Locale,
            slots.Select(kv => (kv.Key, kv.Value)).ToArray());

        long playStartTimestamp = Stopwatch.GetTimestamp();
        SkillResponse playResponse = await handler.HandleAsync(tapRequest, context, user, session, cancellationToken).ConfigureAwait(false);

        // The elapsed time the play build consumed feeds the dispatcher's skip
        // gate (the F2 fix of the phase-5 code review): from Alexa's side the
        // tap request's ~8s window includes this play build, so a slow search
        // must skip the cast exactly like the spoken path's pipeline does. The
        // cast's own budget is its internal CTS either way.
        TimeSpan pipelineElapsed = Stopwatch.GetElapsedTime(playStartTimestamp);
        string deviceId = context.System?.Device?.DeviceID ?? string.Empty;
        return await _castDispatcher.TryCastAsync(
            tapRequest,
            deviceId,
            playResponse,
            user.Id,
            pipelineElapsed,
            sessionAttributes: null).ConfigureAwait(false);
    }

    private static Func<string, BaseHandler?> ProductionLookup(
        PlaySongIntentHandler playSong,
        PlayAlbumIntentHandler playAlbum,
        PlayArtistSongsIntentHandler playArtistSongs,
        PlayMoodMusicIntentHandler playMoodMusic)
        => name => name switch
        {
            IntentNames.PlaySong => playSong,
            IntentNames.PlayAlbum => playAlbum,
            IntentNames.PlayArtistSongs => playArtistSongs,
            IntentNames.PlayMoodMusic => playMoodMusic,
            _ => null
        };
}
