namespace Jellyfin.Plugin.AlexaSkill.Configuration;

/// <summary>
/// Controls what the JF-324 episode auto-advance does when the finishing item is
/// the LATEST episode of a dated series (the 2026-12-22/24 podcast incident:
/// after the latest Morning episode finished, the advance enqueued an
/// 11-day-old episode because the unplayed-first-in-air-order pick degenerates
/// at the series' newest end). Finishes that are NOT the series' latest are
/// untouched by this setting: mid-series binge advance keeps today's behavior
/// under every value.
/// </summary>
public enum PodcastEpisodeAdvance
{
    /// <summary>
    /// After the latest episode of a dated series finishes, silence: no advance
    /// at all. The DEFAULT (also for existing users via the null-resolves-here
    /// rule): the user asked for the latest episode, so auto-starting an older
    /// one is the incident's failure shape.
    /// </summary>
    SilenceAfterLatest = 0,

    /// <summary>
    /// After the latest episode finishes, advance to the newest UNPLAYED older
    /// episode of the series (walking backwards, newest first) and stop when
    /// the unplayed set is exhausted.
    /// </summary>
    NewestUnplayed = 1,

    /// <summary>
    /// Today's resolver chain, preserved verbatim as opt-in: the first unplayed
    /// episode in ascending air order outside the skip-set (for a latest
    /// finish this is the oldest unplayed episode in the series).
    /// </summary>
    CurrentBehavior = 2
}
