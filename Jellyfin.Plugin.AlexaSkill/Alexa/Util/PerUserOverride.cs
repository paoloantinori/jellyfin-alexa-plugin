using System;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Util;

/// <summary>
/// The ONE per-user-nullable-over-global-default resolver core (JF-1005, the
/// consolidation of the hand-rolled instances that had already drifted once:
/// the stale <c>DefaultPostPlayBehavior</c> read in ProgressReporter read a
/// singleton-captured config object while every sibling read live, because
/// each copy owned its own global-default expression). The helper owns the
/// precedence (a non-null per-user value that passes <c>isValid</c> wins, else
/// the global default) and the shared <c>source=PerUser</c>/<c>source=GlobalDefault</c>
/// debug-log shape; each call site keeps its setting label, its log value name
/// (<c>mode</c>/<c>on</c>/<c>value</c>) and its own global-default expression,
/// which is where the LIVE <c>Plugin.Instance?.Configuration</c> read belongs
/// (a config save replaces the configuration object, so a captured reference
/// serves a stale flag until restart; this is the <c>IsMusicEnabled</c> shape).
/// DELIBERATE SPLIT (2026-12-06, tried and reverted the same day): only
/// ProgressReporter's PostPlayBehavior and AlbumPlayService's AlbumResumeEnabled
/// read the global default LIVE; five sites keep the ctor-captured
/// <c>_config</c> reference (SearchService, AnnounceAudioPlays,
/// AnnounceNowPlaying, VideoAppForAudio, CrossMediaArtistSuggestion) and one
/// site is static with a constant default and no config at all
/// (PlaybackSpeed.ResolveStandingRate). Unifying the five onto the live read
/// broke nine tests in one fixture (AlbumAnnounceVehicleTests, ctor-injected
/// flags bypassed) and made config-sensitive tests order-dependent on the
/// static shared plugin instance (parallel collections racing on one
/// Configuration object), for a staleness window the captured sites have
/// always accepted. Do not re-unify without redesigning the test seam first.
/// The log is optional: static resolvers without a logger (PlaybackSpeed's
/// standing rate) keep their silent behavior by passing none.
/// </summary>
internal static class PerUserOverride
{
    /// <summary>
    /// Resolve the effective value for a user: the per-user override when the
    /// user is present, the property is set and (when given) <paramref name="isValid"/>
    /// accepts it; otherwise the global default.
    /// </summary>
    /// <typeparam name="T">The setting's value type (always a value type; the per-user property is its nullable form).</typeparam>
    /// <param name="setting">The setting label for the debug log lines (each call site's own name).</param>
    /// <param name="user">The plugin user (per-user override), or null for the global default.</param>
    /// <param name="perUser">Reads the user's nullable override property.</param>
    /// <param name="globalDefault">Reads the global default (evaluate live config through here).</param>
    /// <param name="logger">Optional logger for the source decision lines; null stays silent.</param>
    /// <param name="valueName">The value placeholder name the call site's log lines use (mode/on/value), so the rendered text keeps each site's historic shape.</param>
    /// <param name="isValid">Optional validity gate on the per-user value; a rejected value falls back to the global default.</param>
    /// <returns>The effective value.</returns>
    public static T Resolve<T>(
        string setting,
        Entities.User? user,
        Func<Entities.User, T?> perUser,
        Func<T> globalDefault,
        ILogger? logger = null,
        string valueName = "value",
        Func<T, bool>? isValid = null)
        where T : struct
    {
        if (user is not null && perUser(user) is { } userValue && (isValid is null || isValid(userValue)))
        {
            logger?.LogDebug("{Setting}: user={UserId} {ValueName}={Value} source=PerUser", setting, user.Id, valueName, userValue);
            return userValue;
        }

        T effective = globalDefault();
        logger?.LogDebug("{Setting}: user={UserId} {ValueName}={Value} source=GlobalDefault", setting, user?.Id, valueName, effective);
        return effective;
    }
}
