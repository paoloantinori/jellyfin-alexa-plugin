using System;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Exceptions;

/// <summary>
/// Thrown by the <c>BuildAudioPlayerResponse</c> chokepoint when the item about to be
/// launched through the AUDIO path matches
/// <see cref="Util.PlaybackLaunchBuilder.IsUnplayableByAudioLaunch"/> (a live-TV kind,
/// or an explicitly zero duration: JF-921 hardening): its static /Audio stream URL
/// serves content an
/// AudioPlayer device cannot play, and recording it into the last-played ledger would
/// make every later bare open replay the failure (the 2026-10-31 incident loop). The
/// request pipeline's single <see cref="SkillRefusalException"/> catch translates it
/// (see that base for the shared policy) into the localized
/// <c>MediaTypeNotAvailable</c> Tell in the request's locale, the same wording the
/// live-TV stream resolver's own unresolvable-stream refusal already uses, or the
/// speechless keep-alive on Alexa event requests; because the refusal propagates as an
/// exception, no handler tail (queue writes, now-playing state, persists) runs on it
/// (the JF-699 item 1 ordering policy). Warning rather than Error: no admin action
/// exists for a library's live or zero-duration rows, but the logged line is the
/// triage breadcrumb when a device unexpectedly answers that content is not available.
/// </summary>
public sealed class UnplayableByAudioLaunchException : SkillRefusalException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="UnplayableByAudioLaunchException"/> class.
    /// </summary>
    /// <param name="itemId">The ID of the item that was about to launch.</param>
    /// <param name="itemName">The item's display name.</param>
    /// <param name="itemKind">The item's runtime kind name.</param>
    /// <param name="runTimeTicks">The item's runtime ticks (explicitly zero or negative for live content; null means unknown).</param>
    public UnplayableByAudioLaunchException(string itemId, string itemName, string itemKind, long? runTimeTicks)
        : base(
            $"Audio launch refused for item {itemId} ('{itemName}', kind {itemKind}, runtime {runTimeTicks} ticks): a live-TV or zero-duration item cannot play through the audio path and would poison the last-played ledger (JF-921)",
            "MediaTypeNotAvailable",
            LogLevel.Warning)
    {
    }
}
