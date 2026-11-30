using System;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Alexa.NET.Response.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

/// <summary>
/// Handler for JumpToPositionIntent. Jumps to an absolute time position in the currently playing media.
/// </summary>
public class JumpToPositionIntentHandler : BaseHandler
{
    /// <summary>
    /// Initializes a new instance of the <see cref="JumpToPositionIntentHandler"/> class.
    /// </summary>
    public JumpToPositionIntentHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILoggerFactory loggerFactory,
        Playback.DeviceQueueManager? queueManager = null) : base(sessionManager, config, loggerFactory)
    {
        _queueManager = queueManager;
    }

    /// <summary>
    /// Round-3 review: the same-item seek re-launch below threads its manager into
    /// the chokepoint so the launch-token mint reads the same store the event
    /// handlers write (the JF-522 per-call idiom; null keeps the fallback).
    /// </summary>
    private readonly Playback.DeviceQueueManager? _queueManager;

    /// <inheritdoc/>
    public override bool CanHandle(Request request)
    {
        IntentRequest? intentRequest = request as IntentRequest;
        return intentRequest != null && string.Equals(intentRequest.Intent.Name, IntentNames.JumpToPosition, StringComparison.Ordinal);
    }

    /// <summary>
    /// Jump to a specific time position in the currently playing media.
    /// </summary>
    public override Task<SkillResponse> HandleAsync(Request request, Context context, Entities.User user, SessionInfo session, CancellationToken cancellationToken)
    {
        string locale = GetLocale(request);

        Logger.LogDebug("JumpToPosition: entered, locale={Locale}", locale);

        SkillResponse? disabled = IfFeatureDisabled(c => c.SeekEnabled, request);
        if (disabled != null)
        {
            return Task.FromResult(disabled);
        }

        if (session.FullNowPlayingItem == null)
        {
            Logger.LogDebug("JumpToPosition: no media playing, returning Tell");
            LogMiss("NoMediaPlaying", (IntentRequest)request);
            return Task.FromResult(ResponseBuilder.Tell(ResponseStrings.Get("NoMediaPlaying", locale)));
        }

        // Parse slots
        IntentRequest intentRequest = (IntentRequest)request;
        int hours = 0, minutes = 0, seconds = 0;

        if (intentRequest.Intent.Slots != null)
        {
            if (intentRequest.Intent.Slots.TryGetValue("position_hours", out Slot? hoursSlot)
                && int.TryParse(hoursSlot.Value, out int parsedHours) && parsedHours > 0)
            {
                hours = parsedHours;
            }

            if (intentRequest.Intent.Slots.TryGetValue("position_minutes", out Slot? minutesSlot)
                && int.TryParse(minutesSlot.Value, out int parsedMinutes) && parsedMinutes > 0)
            {
                minutes = parsedMinutes;
            }

            if (intentRequest.Intent.Slots.TryGetValue("position_seconds", out Slot? secondsSlot)
                && int.TryParse(secondsSlot.Value, out int parsedSeconds) && parsedSeconds > 0)
            {
                seconds = parsedSeconds;
            }
        }

        long targetTicks = TimeSpan.FromHours(hours).Ticks
                         + TimeSpan.FromMinutes(minutes).Ticks
                         + TimeSpan.FromSeconds(seconds).Ticks;

        if (targetTicks <= 0)
        {
            targetTicks = 0;
        }

        long runtimeTicks = session.NowPlayingItem?.RunTimeTicks ?? 0;

        Logger.LogDebug("JumpToPosition: target={Hours}h{Minutes}m{Seconds}s ({TargetTicks} ticks), runtime={RuntimeTicks} ticks", hours, minutes, seconds, targetTicks, runtimeTicks);

        // Past-end check
        if (runtimeTicks > 0 && targetTicks >= runtimeTicks)
        {
            string runtimeStr = ResumeMath.FormatTimeSpan(TimeSpan.FromTicks(runtimeTicks), locale);
            return Task.FromResult(ResponseBuilder.Tell(
                ResponseStrings.Get("PositionPastEnd", locale, runtimeStr)));
        }

        int offsetMs = (int)TimeSpan.FromTicks(targetTicks).TotalMilliseconds;
        string positionStr = ResumeMath.FormatTimeSpan(TimeSpan.FromTicks(targetTicks), locale);

        // JF-507: shared codec-gated audio-launch decision. The jump target is
        // item-absolute, which is exactly the ?start= the transcoded shape wants; an
        // audio item keeps the raw static URL and the directive offset.
        // JF-636: a seek during atempo listening continues at the stream's launch-scope
        // rate (the target is CONTENT-absolute, so it mints straight into the speed
        // URL's ?start=); without this the seek silently reverted the speed to 1x.
        string itemId = session.FullNowPlayingItem.Id.ToString();
        int launchRatePerMille = Launch.GetActivePlaybackRate(context.GetDeviceId(), itemId)
            ?? Util.PlaybackSpeed.NormalPerMille;
        AudioLaunchSource source = Launch.ResolveAudioLaunchSource(session.FullNowPlayingItem, itemId, user, offsetMs, ratePerMille: launchRatePerMille);
        var response = Launch.BuildAudioPlayerResponse(
            PlayBehavior.ReplaceAll,
            source,
            itemId,
            session.FullNowPlayingItem,
            user,
            context,
            queueManager: _queueManager);

        // JF-693: the transcode/speed-routed source can be token-gated, so the confirm
        // rides a delivered launch; the JF-687 refusal Tell keeps its message.
        PlaybackLaunchBuilder.AttachAnnounceIfLaunched(
            response,
            new PlainTextOutputSpeech
            {
                Text = ResponseStrings.Get("JumpedToPosition", locale, positionStr)
            });

        return Task.FromResult(response);
    }
}
