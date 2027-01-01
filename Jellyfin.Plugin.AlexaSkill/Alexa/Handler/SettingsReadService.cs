using System;
using System.Collections.Generic;
using System.Linq;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Response;
using Jellyfin.Plugin.AlexaSkill.Alexa.Apl;
using Jellyfin.Plugin.AlexaSkill.Alexa.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

/// <summary>
/// The SHARED settings-read service (JF-1027 phase 4 logic, ported for the
/// gradino-zero browse entry): reads every <see cref="VoiceSetterTable"/> row's
/// EFFECTIVE per-user state (per-user override, else the global default) through
/// the table's read seam and renders it, callable WITHOUT the phase-4 intent
/// (the browse-entry branch of <see cref="BrowseLibraryIntentHandler"/> is the
/// caller this port exists for; the table-driven shape is the phase-4
/// consolidation contract kept verbatim). It changes NOTHING: read-only pinned
/// by test. Two renderings: the concise speech fallback (name plus state per
/// row, and the change-phrase hint for ONE row at most), and on APL devices the
/// NON-INTERACTIVE status list (no TouchWrapper/SendEvent anywhere, so the
/// response it rides may end the session).
/// </summary>
public static class SettingsReadService
{
    /// <summary>
    /// The ONE enumeration of the table (the read seam): no hand-rolled row copy
    /// lives here, so a registered setter cannot go unlisted.
    /// </summary>
    /// <param name="user">The user whose per-user values are read.</param>
    /// <param name="config">The live plugin configuration (the global-default read source).</param>
    /// <returns>Every table row with its effective on/off state, in registry order.</returns>
    public static List<(VoiceSetterRow Row, bool On)> ReadStates(Entities.User user, PluginConfiguration config)
        => VoiceSetterTable.AllRows
            .Select(row => (Row: row, On: row.Read.ReadEffective(user, config)))
            .ToList();

    /// <summary>
    /// Build the full settings answer: the concise spoken list, plus the
    /// non-interactive APL status list on APL devices. Session-closing Tell.
    /// </summary>
    /// <param name="locale">The request locale.</param>
    /// <param name="user">The user whose per-user values are read.</param>
    /// <param name="config">The live plugin configuration.</param>
    /// <param name="context">The Alexa request context, or null.</param>
    /// <param name="logger">The logger for the debug triage line.</param>
    /// <returns>The settings list response (session ends; a settings ask opens no conversation).</returns>
    public static SkillResponse BuildSettingsResponse(
        string locale,
        Entities.User user,
        PluginConfiguration config,
        Context? context,
        ILogger logger)
    {
        var states = ReadStates(user, config);

        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug(
                "SettingsRead: read {Count} setter rows for locale {Locale}, states {States}",
                states.Count, locale, string.Join(",", states.Select(s => $"{s.Row.LogPrefix}={(s.On ? "on" : "off")}")));
        }

        // The ONE projection shared by both renderings (no double locale lookup).
        var rows = Project(states, locale);
        var response = ResponseBuilder.Tell(BuildSpeech(rows, locale));

        if (AplHelper.SettingsListEnabled(context))
        {
            var directive = BuildDirective(rows, locale);
            if (directive != null)
            {
                response.Response.Directives.Add(directive);
            }
        }

        return response;
    }

    /// <summary>
    /// The ONE locale projection shared by both renderings: the row's display
    /// name, the locale's on/off state wording, and the FLIP phrase (the form
    /// that changes what is currently set), so speech and APL cannot drift.
    /// </summary>
    /// <param name="states">The table rows with their effective states.</param>
    /// <param name="locale">The request locale.</param>
    /// <returns>The projected row texts, in registry order.</returns>
    private static List<(string Name, string State, string Flip)> Project(
        List<(VoiceSetterRow Row, bool On)> states,
        string locale)
        => states.Select(s => (
            ResponseStrings.Get(s.Row.Read.NameKey, locale),
            ResponseStrings.Get(s.On ? "QuerySettingsStateOn" : "QuerySettingsStateOff", locale),
            ResponseStrings.Get(s.On ? s.Row.Read.OffPhraseKey : s.Row.Read.OnPhraseKey, locale))).ToList();

    /// <summary>
    /// The concise speech fallback: "name state" per row joined by the
    /// locale's separator, plus the change-phrase hint for the FIRST row only
    /// (four items read aloud are heavy, so the hint is bounded).
    /// </summary>
    /// <param name="rows">The projected row texts, in registry order.</param>
    /// <param name="locale">The request locale.</param>
    /// <returns>The spoken settings list.</returns>
    private static string BuildSpeech(
        List<(string Name, string State, string Flip)> rows,
        string locale)
    {
        string separator = ResponseStrings.Get("QuerySettingsRowSeparator", locale);
        string joined = string.Join(separator, rows.Select(r => $"{r.Name} {r.State}"));

        // The ONE spoken change hint: the first row's flip phrase.
        return ResponseStrings.Get("QuerySettingsSpeech", locale, joined, rows[0].Flip);
    }

    /// <summary>
    /// The APL status list rows: name, the locale's on/off state wording, and
    /// the flip phrase prefixed with the locale's change label (a text hint;
    /// the document is non-interactive, so the row carries no tap identity).
    /// </summary>
    /// <param name="rows">The projected row texts, in registry order.</param>
    /// <param name="locale">The request locale.</param>
    /// <returns>The render directive, or null when the row list is empty.</returns>
    private static AplRenderDocumentDirective? BuildDirective(
        List<(string Name, string State, string Flip)> rows,
        string locale)
    {
        string label = ResponseStrings.Get("QuerySettingsChangeLabel", locale);
        var displayRows = rows
            .Select(r => new SettingsDisplayRow(r.Name, r.State, $"{label} {r.Flip}"))
            .ToList();

        return AplHelper.BuildSettingsListDirective(
            ResponseStrings.Get("QuerySettingsTitle", locale), displayRows);
    }
}
