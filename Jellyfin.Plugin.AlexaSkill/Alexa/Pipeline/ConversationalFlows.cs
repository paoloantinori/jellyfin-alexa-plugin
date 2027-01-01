#nullable enable
using System.Collections.Generic;
using System.Linq;
using Alexa.NET.Response;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Pipeline;

/// <summary>
/// Conversational-flow mutual exclusion (JF-398). The interceptor merges incoming session
/// attributes onto every open-session response, so keys of DIFFERENT flows used to coexist
/// (a resume offer issued during an active pagination carried both), forcing the Yes/No
/// handlers to resolve collisions with a hard-coded priority chain and letting stale state
/// act later (the JF-394 class). Writers now declare which flow they are activating via
/// <c>MarkOthersInactive</c>: every OTHER flow's keys are marked for removal, so at
/// most one conversational flow is live per session. Backward compatible: the key formats
/// are unchanged, so in-flight sessions across a deploy keep working.
/// </summary>
public static class ConversationalFlows
{
    /// <summary>Session keys owned by the FindSong conversational search flow.</summary>
    public static readonly string[] FindSongKeys = { Handler.FindSongIntentHandler.SessionDataKey };

    /// <summary>Session keys owned by the resume-offer flow.</summary>
    public static readonly string[] ResumeKeys = { Handler.ResumeHelper.ResumeStateKey };

    /// <summary>Session keys owned by the list-pagination flow.</summary>
    public static readonly string[] PaginationKeys = { Handler.ListPaginationHelper.AttrKey };

    /// <summary>
    /// Session keys owned by the cast-target picker flow (JF-1027 phase 5): the
    /// ask opens an interactive session (the tappable room list), so a later
    /// flow's ask must supersede a stale picker state and the picker's ask must
    /// supersede every other flow's.
    /// </summary>
    public static readonly string[] CastPickerKeys = { Cast.CastTargetsPickerService.SessionDataKey };

    /// <summary>
    /// Session keys owned by the disambiguation flow, including the cross-media artist
    /// suggestion flavor (which reuses the disambig_* keys and adds the not-found context)
    /// and the JF-1001 origin-action key (so any later flow's ask supersedes a stale
    /// enqueue/play_next action with the rest of the family).
    /// </summary>
    public static readonly string[] DisambiguationKeys =
    {
        Handler.DisambiguationHelper.AttrMatches, Handler.DisambiguationHelper.AttrIndex,
        Handler.DisambiguationHelper.AttrType, Handler.DisambiguationHelper.AttrAction,
        DisambiguationHelper.AttrCrossmediaQuery, DisambiguationHelper.AttrCrossmediaType
    };

    /// <summary>
    /// Session keys owned by the PlaySong fuzzy-suggestion decline context (JF-871):
    /// the query a rejected "intendevi X?" suggestion is retried as a song-tier miss
    /// with. A SEPARATE family, not part of <see cref="DisambiguationKeys"/>: the
    /// intendevi ask that WRITES the key must keep it live (HandleFuzzyMiss adds the
    /// extras' keys to its active set), while any LATER ask (including the disambig
    /// family's own list and offer flavors) must supersede it; that is the exact
    /// asymmetry the active/others split expresses.
    /// </summary>
    public static readonly string[] SongSuggestionKeys = { Handler.DisambiguationHelper.AttrSongSuggestionQuery };

    private static readonly string[] AllFlowKeys = FindSongKeys
        .Concat(ResumeKeys)
        .Concat(PaginationKeys)
        .Concat(CastPickerKeys)
        .Concat(DisambiguationKeys)
        .Concat(SongSuggestionKeys)
        .ToArray();

    /// <summary>
    /// Marks every OTHER flow's session keys for removal on the response, so the flow being
    /// activated becomes the only live conversational state after the interceptor merge.
    /// </summary>
    /// <param name="response">The response that activates a flow.</param>
    /// <param name="activeKeys">The session keys owned by the flow being activated.</param>
    public static void MarkOthersInactive(SkillResponse response, params string[] activeKeys)
    {
        response.SessionAttributes ??= new System.Collections.Generic.Dictionary<string, object>();
        MarkOthersInactive(response.SessionAttributes, activeKeys);
    }

    /// <summary>
    /// Dictionary-level variant for flow writers that build the attributes dictionary
    /// directly (e.g. ListPaginationHelper.WriteState).
    /// </summary>
    /// <param name="attributes">The response session-attributes dictionary being written.</param>
    /// <param name="activeKeys">The session keys owned by the flow being activated.</param>
    public static void MarkOthersInactive(Dictionary<string, object> attributes, params string[] activeKeys)
    {
        IEnumerable<string> others = AllFlowKeys.Except(activeKeys);

        SessionAttributeRemoval.Mark(attributes, others.ToArray());
    }
}
