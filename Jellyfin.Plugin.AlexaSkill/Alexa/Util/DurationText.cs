using System;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Util;

/// <summary>
/// JF-1005 (the cast-round simplify skip): the ONE H:MM:SS-from-TimeSpan core
/// behind <c>SonosCastTarget.FormatHms</c> (the UPnP res <c>duration</c>
/// attribute, where hours are ALWAYS shown) and <c>AplHelper.FormatTime</c>
/// (the APL elapsed/total readouts, which drop the hours under 1h ON TOP of
/// this core). The core owns the shared rule: sub-second values ROUND, a
/// negative duration clamps to zero, the hours field prints unbounded, and
/// minutes/seconds are zero-padded.
/// </summary>
internal static class DurationText
{
    /// <summary>
    /// Formats <paramref name="duration"/> as <c>H:MM:SS</c>, sub-second values
    /// rounded and negatives clamped to <c>0:00:00</c>.
    /// </summary>
    /// <param name="duration">The duration.</param>
    /// <returns>The <c>H:MM:SS</c> text.</returns>
    public static string Hms(TimeSpan duration)
    {
        long totalSeconds = (long)Math.Round(duration.TotalSeconds);
        if (totalSeconds < 0)
        {
            totalSeconds = 0;
        }

        return $"{totalSeconds / 3600}:{(totalSeconds % 3600) / 60:D2}:{totalSeconds % 60:D2}";
    }
}
