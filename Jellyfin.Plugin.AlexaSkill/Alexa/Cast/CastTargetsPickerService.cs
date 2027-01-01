using System;
using System.Collections.Generic;
using System.Linq;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Response;
using Jellyfin.Plugin.AlexaSkill.Alexa.Apl;
using Jellyfin.Plugin.AlexaSkill.Alexa.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Alexa.Pipeline;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Cast;

/// <summary>
/// The SHARED cast-target picker service (JF-1027 phase 5 logic, ported for the
/// gradino-zero browse entry): answers the "which rooms" ask, callable WITHOUT
/// the phase-5 intent (the browse-entry branch of
/// <see cref="Handler.BrowseLibraryIntentHandler"/> is the caller this port
/// exists for). Two shapes, decided by the device surface and the admin table:
/// - A screen device with the APL gate open gets the INTERACTIVE picker: the
///   device-verified AlexaTextList document, one row per USABLE configured
///   target, riding an OPEN session (the interactive-APL rule: an interactive
///   RenderDocument on a session-ending response silently drops taps), with the
///   <see cref="CastPickerSessionData"/> row snapshot in the session attributes
///   so the tap leg in <see cref="Handler.Intent.AplUserEventHandler"/> can
///   resolve the tapped ordinal against exactly what was rendered.
/// - Everywhere else the spoken status list answers: a session-ending Tell.
/// The empty/unusable table and the cast-disabled flag degrade through the
/// JF-1014 terminal class: the existing CastNoTargetsConfigured line, never a
/// different speaker and never a fabricated room.
/// </summary>
public static class CastTargetsPickerService
{
    /// <summary>
    /// The ONE session-attribute key the picker's state rides (the
    /// FindSongSessionData idiom: a JSON-serialized DTO string, never a
    /// ValueTuple). Held here because the service owns the write and the tap
    /// leg in <see cref="Handler.Intent.AplUserEventHandler"/> owns the read.
    /// </summary>
    internal const string SessionDataKey = "cast_picker";

    /// <summary>
    /// Build the picker answer: the interactive tappable room list on an APL
    /// surface, the spoken names Tell everywhere else, and the JF-1014
    /// no-targets line when nothing is launchable.
    /// </summary>
    /// <param name="locale">The request locale.</param>
    /// <param name="user">The resolved plugin user (the fuzzy-threshold source).</param>
    /// <param name="config">The live plugin configuration.</param>
    /// <param name="context">The Alexa request context, or null.</param>
    /// <param name="sessionAttributes">The request's session attributes, or null.</param>
    /// <param name="logger">The logger for the debug triage lines.</param>
    /// <returns>The picker response.</returns>
    public static SkillResponse BuildPickerResponse(
        string locale,
        Entities.User user,
        PluginConfiguration config,
        Context? context,
        Dictionary<string, object>? sessionAttributes,
        ILogger logger)
    {
        // The picker answers only when the cast feature itself is on and at
        // least one USABLE target exists; every other shape is the JF-1014
        // terminal class (the dispatcher's own no-targets line, one definition
        // of "there is nothing to choose from").
        if (!config.CastEnabled)
        {
            logger.LogDebug("Cast picker: cast disabled, answering the no-targets line");
            return ResponseBuilder.Tell(ResponseStrings.Get("CastNoTargetsConfigured", locale));
        }

        var names = CastDispatcher.UsableCastTargetNames(config);
        if (names.Count == 0)
        {
            logger.LogDebug("Cast picker: no usable configured targets, answering the no-targets line");
            return ResponseBuilder.Tell(ResponseStrings.Get("CastNoTargetsConfigured", locale));
        }

        // A pending play carried by an earlier picker ask in the same session
        // survives the re-ask (the row snapshot is refreshed above; the
        // launch-on-tap contract is not).
        CastPickerSessionData? previous = ReadSessionData(sessionAttributes);
        var pickerState = new CastPickerSessionData
        {
            RowNames = names,
            Pending = previous?.Pending
        };

        // The spoken status list is shared by both shapes: the screenless Tell
        // here and the interactive picker's lead-in below (one join, no drift).
        string namesSpeech = BuildNamesSpeech(locale, names);

        // The INTERACTIVE picker only when the APL gate opens; every other
        // surface gets the spoken status list. The gate is the DISAMBIGUATION
        // family's (AplEnhancedScreens additionally to the base visuals flag),
        // inherited verbatim from the phase-5 picker this port preserves: the
        // tappable room list reuses that family's document and keeps its gate
        // (a stricter opt-in than the settings list's base visuals gate, which
        // is the phase-4 surface's own baseline).
        if (!AplHelper.DisambiguationListEnabled(context))
        {
            logger.LogDebug("Cast picker: no APL surface ({Count} target(s) spoken)", names.Count);
            return ResponseBuilder.Tell(namesSpeech);
        }

        // The interactive-APL rule: the tappable document rides an OPEN session
        // (ShouldEndSession false), or the device silently drops the taps. The
        // response deliberately carries NO reprompt: a spoken reply to a
        // reprompt would dead-end in the NLU while the open session promised
        // otherwise; the tap is the answer the list exists for.
        SkillResponse response = ResponseBuilder.Tell(namesSpeech);
        response.Response.ShouldEndSession = false;

        // The disambiguation family's own tappable text list (JF-624 item 3):
        // reusing the device-verified AlexaTextList document rather than adding
        // a new component keeps the picker inside the verified surface class.
        AplRenderDocumentDirective? directive = AplHelper.BuildDisambiguationListDirective(
            ResponseStrings.Get("CastPickerTitle", locale),
            names.Select(n => new ListDisplayItem(n, n)).ToList(),
            AplHelper.CastPickerTapAction);
        if (directive != null)
        {
            response.Response.Directives.Add(directive);
        }

        response.SessionAttributes = new Dictionary<string, object>
        {
            [SessionDataKey] = JsonConvert.SerializeObject(pickerState)
        };

        // JF-398 discipline: the picker is a conversational flow; mounting it
        // supersedes every other flow's stale state (and any later flow's ask
        // supersedes the picker's).
        ConversationalFlows.MarkOthersInactive(response, SessionDataKey);

        logger.LogDebug("Cast picker: {Count} target(s) rendered on an open session", names.Count);
        return response;
    }

    /// <summary>
    /// The spoken status list: the names in one breath, the same join the
    /// dispatcher's spoken not-found answer uses, prefixed by the picker's own
    /// lead-in (shared by the Ask speech and the screenless Tell).
    /// </summary>
    /// <param name="locale">The request locale.</param>
    /// <param name="names">The usable target names, in configuration order.</param>
    /// <returns>The spoken names line.</returns>
    private static string BuildNamesSpeech(string locale, IReadOnlyList<string> names)
        => ResponseStrings.Get("CastPickerNames", locale, string.Join(", ", names));

    /// <summary>
    /// Read the picker's session state (the FindSongSessionData idiom: a
    /// JSON-string attribute; absent or malformed answers null, never throws,
    /// so a tampered attribute degrades to the bare shape).
    /// </summary>
    /// <param name="sessionAttributes">The request's session attributes, or null.</param>
    /// <returns>The picker state, or null when absent or unreadable.</returns>
    internal static CastPickerSessionData? ReadSessionData(Dictionary<string, object>? sessionAttributes)
    {
        if (sessionAttributes == null || !sessionAttributes.TryGetValue(SessionDataKey, out var value))
        {
            return null;
        }

        string? json = value?.ToString();
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonConvert.DeserializeObject<CastPickerSessionData>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
