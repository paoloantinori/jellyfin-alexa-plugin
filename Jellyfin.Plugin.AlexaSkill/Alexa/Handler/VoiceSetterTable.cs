using System;
using System.Collections.Generic;
using System.Linq;
using Alexa.NET;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

/// <summary>
/// The voice-setter table (JF-1027 phase 1): ONE declarative row per per-user
/// setting that voice can flip, so the next setter costs a row instead of a
/// class. A row pairs the intent's routing name with its slot, the on/off
/// decision words (the ids "on"/"off" are the shared cross-locale key space;
/// the raw fills are the belt for a resolution-miss delivery of a well-formed
/// value, mirroring each locale's OnOffMode/PodcastAdvanceMode vocabulary),
/// the per-user setter delegate, and the confirmation locale keys. The shared
/// model-side vocabulary lives in the templates' OnOffMode type (the
/// generalized JF-1017 PodcastAdvanceMode trick: the VALUE name is the form
/// the locale's one-shot wrapper tail presents, so the JF-965 twin rule holds
/// by construction).
/// </summary>
/// <remarks>
/// HARD RULE (the maintainer's consult verdict, JF-1027): every row's
/// <see cref="VoiceSetterRow.Apply"/> writes a PER-USER field ONLY, never the
/// global <see cref="PluginConfiguration"/>. A voice setter writing global
/// config lets anyone at any Echo change behavior for everyone, invisibly.
/// Any row whose setting has no per-user field does NOT belong in this table.
/// Responses are session-closing Tells: a settings utterance opens no
/// conversation and carries no reprompt.
/// The flow lives in <see cref="Execute"/> and is the ONE response path for
/// every row: id-first raw-fallback decision, not-understood Tell on a miss,
/// Apply, persist, spoken confirmation. Handlers keep their class and
/// CanHandle and delegate here; the PodcastAdvanceIntentHandler refactor
/// (tests unchanged) is the zero-behavior pin of this contract.
/// </remarks>
public static class VoiceSetterTable
{
    /// <summary>
    /// The JF-1017 podcast episode-advance setter. "on" maps to
    /// <see cref="PodcastEpisodeAdvance.NewestUnplayed"/>, "off" to
    /// <see cref="PodcastEpisodeAdvance.SilenceAfterLatest"/> (the default).
    /// The third value, <see cref="PodcastEpisodeAdvance.CurrentBehavior"/>,
    /// stays deliberately not voice-reachable (the legacy opt-out has no
    /// natural spoken formula). The raw words are the it-IT vocabulary the
    /// handler carried before the table existed (kept byte-identical by the
    /// zero-behavior refactor pin). DOCUMENTED ASYMMETRY (JF-1027 phase 1):
    /// this belt covers it-IT raw fills only; the other 16 locales deliver
    /// their "on"/"off" through the resolved id (the normal ER path, served
    /// by every locale's OnOffMode/PodcastAdvanceMode vocabulary) and answer
    /// the not-understood Tell on a no-id delivery of an unknown raw word.
    /// A future per-locale belt belongs to the shared vocabulary decision,
    /// not to per-row copies.
    /// </summary>
    public static readonly VoiceSetterRow PodcastAdvance = new(
        IntentNames.PodcastAdvance,
        IntentNames.Slots.PodcastAdvanceAction,
        "PodcastAdvance",
        new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["on"] = true,
            ["attiva"] = true,
            ["attivare"] = true,
            ["attivazione"] = true,
            ["accendi"] = true,
            ["accendere"] = true,
            ["off"] = false,
            ["disattiva"] = false,
            ["disattivare"] = false,
            ["disattivazione"] = false,
            ["spegni"] = false,
            ["spegnere"] = false,
        },
        static (user, on) => user.PodcastEpisodeAdvance = on
            ? PodcastEpisodeAdvance.NewestUnplayed
            : PodcastEpisodeAdvance.SilenceAfterLatest,
        "PodcastAdvanceOn",
        "PodcastAdvanceOff",
        "PodcastAdvanceNotUnderstood",
        // No global exists for this setting: unset IS the off default
        // (SilenceAfterLatest). The effective read is the ADVANCE behavior,
        // so BOTH advancing policies read on: the voice-reachable
        // NewestUnplayed AND the legacy CurrentBehavior opt-in (the resolver
        // chain preserved verbatim; it advances too, just with the older
        // pick). Reading CurrentBehavior as off would tell the user episodes
        // stay silent while they keep advancing.
        new VoiceSetterRead(
            static (user, _) => user.PodcastEpisodeAdvance
                is PodcastEpisodeAdvance.NewestUnplayed or PodcastEpisodeAdvance.CurrentBehavior,
            "SettingsPodcastAdvanceName",
            "SettingsPodcastAdvanceOnPhrase",
            "SettingsPodcastAdvanceOffPhrase"));

    /// <summary>
    /// The JF-1027 phase-2 post-play behavior setter: what happens when the
    /// last queued song finishes. The mapping rides the user's INTENT, not a
    /// literal on/off: "on" = <see cref="PostPlayBehavior.AutoPlay"/> ("when
    /// it ends, keep going with similar music"), "off" =
    /// <see cref="PostPlayBehavior.Stop"/> ("when it ends, stop"). The
    /// decision words are the PostPlay intent phrases of the shared OnOffMode
    /// vocabulary (the on family: the continue-with-similar-music phrases;
    /// the off family: the stop-at-the-end phrases); the raw words here are
    /// the it-IT vocabulary, the same documented phase-1 asymmetry as the
    /// PodcastAdvance belt (the other 16 locales deliver through the
    /// resolved id, the normal ER path). The raw words carry the it-IT
    /// PHRASE families the slot can deliver raw (the continue/stop synonyms
    /// plus the id keys), not the full OnOffMode value set (attivare and
    /// kin resolve through the ids); "continua a suonare musica simile" is
    /// an extra delivery shape outside the type vocabulary, accepted here
    /// for the same coverage-over-precision doctrine as the templates; the
    /// per-locale belt question stays the phase-1 shared-vocabulary decision).
    /// The utterance shape rides the end-of-song carrier per locale ("quando
    /// finisce ..."), which the Gate-1 lookup proved absent in every locale;
    /// the bare similarity phrases themselves stay owned by the radio
    /// families. SHARED-BLOCK NOTE: the PostPlay phrases ride the same
    /// OnOffMode block the PodcastAdvance slot reads (and vice versa); the
    /// semantics align today (both setters' on/off agree), so a future setter
    /// whose decision words map a shared phrase DIFFERENTLY must not reuse
    /// this block.
    /// </summary>
    public static readonly VoiceSetterRow PostPlay = new(
        IntentNames.PostPlayBehavior,
        IntentNames.Slots.PostPlayMode,
        "PostPlay",
        new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["on"] = true,
            ["continuare con musica simile"] = true,
            ["continua con musica simile"] = true,
            ["continuare"] = true,
            ["continua a suonare musica simile"] = true,
            ["off"] = false,
            ["fermarsi alla fine"] = false,
            ["fermati alla fine"] = false,
            ["fermati"] = false,
            ["fermarsi"] = false,
        },
        static (user, on) => user.PostPlayBehavior = on
            ? PostPlayBehavior.AutoPlay
            : PostPlayBehavior.Stop,
        "PostPlayOn",
        "PostPlayOff",
        "PostPlayNotUnderstood",
        // The effective read mirrors Progress.GetPostPlayBehavior exactly,
        // including the LIVE global-default read (the JF-1005 item-1 shape:
        // a config save replaces the configuration object, and a captured
        // reference would serve a stale DefaultPostPlayBehavior until
        // restart; the display shows what actually happens now).
        new VoiceSetterRead(
            static (user, config) => Util.PerUserOverride.Resolve(
                "PostPlayBehavior",
                user,
                u => u.PostPlayBehavior,
                () => (Plugin.Instance?.Configuration ?? config).DefaultPostPlayBehavior) == PostPlayBehavior.AutoPlay,
            "SettingsPostPlayName",
            "SettingsPostPlayOnPhrase",
            "SettingsPostPlayOffPhrase"));

    /// <summary>
    /// The JF-1027 phase-3 music-play announcement setter: whether the
    /// "now playing" title is spoken when music starts. Unlike PostPlay the
    /// flag is a LITERAL on/off, so the shared ids map directly ("on" =
    /// <see langword="true"/>, "off" = <see langword="false"/>) and the
    /// decision words are the announce phrases of the shared OnOffMode
    /// vocabulary (the on family: announce-the-song phrases; the off family:
    /// don't-announce phrases). The raw words here are the it-IT vocabulary,
    /// the same documented phase-1 asymmetry as the sibling rows (the other
    /// 16 locales deliver through the resolved id, the normal ER path). The
    /// per-user hard rule carries the consult's split: the write lands on
    /// <see cref="Entities.User.AnnounceAudioPlays"/> ONLY; the global
    /// <see cref="PluginConfiguration.AnnounceAudioPlays"/> default and
    /// <see cref="PluginConfiguration.DefaultAnnounceNowPlaying"/> (video and
    /// book launches, the OPPOSITE default) stay UI-reachable, because two
    /// flags with opposite defaults behind one voice phrase is a trap; the
    /// confirmation strings therefore name the flag they changed. The
    /// utterance shape rides the music-starts carrier per locale ("quando
    /// parte la musica ..."), which the Gate-1 lookup proved absent in every
    /// locale; the bare announce phrases are absent from every template, so
    /// they ride behind the carrier only as slot synonyms, never as rows.
    /// SHARED-BLOCK NOTE: the announce phrases ride the same OnOffMode block
    /// the sibling setters read; the semantics align (on/off agree), so a
    /// future setter whose decision words map a shared phrase DIFFERENTLY
    /// must not reuse this block. CARRIER-CAPTURE CLASS (the phase-3 review's
    /// accepted residual): because the ids are shared, a decision phrase
    /// spoken behind a SIBLING setter's carrier can flip the sibling instead
    /// (de/nl/hi/ja short generic off-synonyms behind a post-play carrier
    /// flip PostPlay); every confirmation string names the flag it changed,
    /// so the wrong-flag outcome is heard immediately and undone with the
    /// inverse phrase. If you are tracing "user said don't announce, PostPlay
    /// flipped": this is that class, measured and accepted, not a bug.
    /// </summary>
    public static readonly VoiceSetterRow AnnounceAudioPlays = new(
        IntentNames.AnnounceAudioPlays,
        IntentNames.Slots.AnnounceAudioPlaysMode,
        "AnnounceAudioPlays",
        new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["on"] = true,
            ["annunciare il brano"] = true,
            ["off"] = false,
            ["non annunciare il brano"] = false,
        },
        static (user, on) => user.AnnounceAudioPlays = on,
        "AnnounceAudioPlaysOn",
        "AnnounceAudioPlaysOff",
        "AnnounceAudioPlaysNotUnderstood",
        // The effective read mirrors PlaybackLaunchBuilder.GetAnnounceAudioPlays:
        // the per-user override, else the global AUDIO flag default (false).
        // This is the READ side only; the setter stays per-user-only by the
        // hard rule above, and the display naming the effective state is
        // not a write path to the global.
        new VoiceSetterRead(
            static (user, config) => Util.PerUserOverride.Resolve(
                "AnnounceAudioPlays",
                user,
                u => u.AnnounceAudioPlays,
                () => config.AnnounceAudioPlays),
            "SettingsAnnounceAudioPlaysName",
            "SettingsAnnounceAudioPlaysOnPhrase",
            "SettingsAnnounceAudioPlaysOffPhrase"));

    /// <summary>
    /// The registry: every row reachable by its intent name, so a new setter
    /// costs one entry here and nothing else (the dispatch seam a future
    /// generic handler or a second row consumer drives).
    /// </summary>
    private static readonly Dictionary<string, VoiceSetterRow> Rows = new(StringComparer.Ordinal)
    {
        [PodcastAdvance.IntentName] = PodcastAdvance,
        [PostPlay.IntentName] = PostPlay,
        [AnnounceAudioPlays.IntentName] = AnnounceAudioPlays,
    };

    /// <summary>
    /// Every registered row, so the per-row invariant tests (the confirmation
    /// keys are locale keys) enumerate the table instead of hand-listing rows:
    /// a new row is covered without a test edit.
    /// </summary>
    public static IReadOnlyList<VoiceSetterRow> AllRows { get; } =
        Rows.Values.ToArray();

    /// <summary>
    /// The row for an intent name, or null when the intent is not a setter.
    /// </summary>
    /// <param name="intentName">The intent request's name.</param>
    /// <returns>The matching row, or null.</returns>
    public static VoiceSetterRow? For(string intentName)
        => Rows.TryGetValue(intentName, out var row) ? row : null;

    /// <summary>
    /// The ONE response path for every row: resolve the on/off decision
    /// (resolved id first, raw slot fill as the belt), apply the per-user
    /// write on a hit, and confirm in a session-closing Tell; an
    /// unresolvable slot answers the not-understood Tell without touching
    /// the stored value. No elicit: the setter intents carry no dialog
    /// registration to re-ask against, so the honest re-ask rides the
    /// session-ending Tell and the user repeats the whole utterance.
    /// </summary>
    /// <param name="row">The setter row to execute.</param>
    /// <param name="intentRequest">The intent request.</param>
    /// <param name="locale">The request locale (confirmation-string key).</param>
    /// <param name="user">The skill user whose per-user field is written.</param>
    /// <param name="logger">The handler's logger.</param>
    /// <returns>The confirmation or not-understood Tell.</returns>
    public static SkillResponse Execute(
        VoiceSetterRow row, IntentRequest intentRequest, string locale, Entities.User user, ILogger logger)
    {
        var slot = intentRequest.Intent.Slots != null
            && intentRequest.Intent.Slots.TryGetValue(row.SlotName, out var foundSlot)
                ? foundSlot
                : null;

        // The canonical id ("on"/"off") is the routing truth; the resolved
        // VALUE name is the fallback so a resolution-miss delivery of a
        // well-formed raw fill still routes (the slot-value-gotcha pairing,
        // id first then raw).
        string? id = SlotValueHelper.GetResolvedValue(intentRequest, row.SlotName)?.Id;
        string? raw = SlotValueHelper.GetSlotValue(intentRequest, row.SlotName);
        string decision = id ?? raw ?? string.Empty;

        logger.LogDebug(
            "{Prefix}: entered, locale={Locale}, slotValue={SlotValue}, resolvedId={ResolvedId}",
            row.LogPrefix, locale, slot?.Value, id);

        if (!row.OnOffWords.TryGetValue(decision, out bool on))
        {
            logger.LogDebug("{Prefix}: no resolvable on/off slot, returning the not-understood Tell", row.LogPrefix);
            BaseHandler.LogMiss(logger, row.NotUnderstoodKey, intentRequest);
            return ResponseBuilder.Tell(ResponseStrings.Get(row.NotUnderstoodKey, locale));
        }

        object? applied = row.Apply(user, on);
        Plugin.Instance?.Configuration.PersistUnderLedgerLock();

        logger.LogInformation(
            "{Prefix}: per-user policy set to {Policy} (spoken decision '{Decision}')",
            row.LogPrefix, applied, decision);

        string key = on ? row.OnConfirmationKey : row.OffConfirmationKey;
        return ResponseBuilder.Tell(ResponseStrings.Get(key, locale));
    }
}

/// <summary>
/// One voice-setter row. See <see cref="VoiceSetterTable"/> remarks for the
/// per-user hard rule and the shared flow.
/// </summary>
/// <param name="IntentName">The intent this row serves (routing truth).</param>
/// <param name="SlotName">The intent's on/off slot name.</param>
/// <param name="LogPrefix">The log line prefix (the handler's debug surface).</param>
/// <param name="OnOffWords">Decision word to on/off; exact ordinal match,
/// ids first and the locale raw fills as the belt.</param>
/// <param name="Apply">The per-user write. PER-USER FIELDS ONLY. Returns
/// the applied value for the confirmation log line.</param>
/// <param name="OnConfirmationKey">Locale key spoken when set to on.</param>
/// <param name="OffConfirmationKey">Locale key spoken when set to off.</param>
/// <param name="NotUnderstoodKey">Locale key for the unresolvable-slot Tell.</param>
/// <param name="Read">The READ seam (JF-1027 phase 4, ported for the gradino-zero
/// browse entry): how the settings read service displays this row's EFFECTIVE
/// on/off state (per-user override, else the global default) plus the three
/// locale keys it renders. Required, so a future fourth row cannot forget its
/// display: the read service is table-driven and lands the new setter for free.</param>
public sealed record VoiceSetterRow(
    string IntentName,
    string SlotName,
    string LogPrefix,
    IReadOnlyDictionary<string, bool> OnOffWords,
    Func<Entities.User, bool, object?> Apply,
    string OnConfirmationKey,
    string OffConfirmationKey,
    string NotUnderstoodKey,
    VoiceSetterRead Read);

/// <summary>
/// The read half of a <see cref="VoiceSetterRow"/> (JF-1027 phase 4): the
/// settings read service reads every row's effective state through this seam,
/// so the status list is table-driven and a future setter appears in it for
/// free. The read RESOLVES the effective value (per-user override, else the
/// global default) because the list answers "what happens now", which is what
/// the user asking "what are my settings" wants to know; it writes nothing.
/// </summary>
/// <param name="ReadEffective">The effective on/off read. PER-USER fields
/// plus the GLOBAL DEFAULT as the fallback read source; unlike
/// <see cref="VoiceSetterRow.Apply"/> this is a read, not a write, so touching
/// the global default here cannot change anyone's behavior.</param>
/// <param name="NameKey">Locale key: the setting's display name.</param>
/// <param name="OnPhraseKey">Locale key: the locale's resolvable phrase that
/// sets the row to on (the status list's change hint).</param>
/// <param name="OffPhraseKey">Locale key: the locale's resolvable phrase that
/// sets the row to off.</param>
public sealed record VoiceSetterRead(
    Func<Entities.User, PluginConfiguration, bool> ReadEffective,
    string NameKey,
    string OnPhraseKey,
    string OffPhraseKey);
