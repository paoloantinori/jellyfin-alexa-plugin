using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Util;

/// <summary>
/// The browse-entry target the gradino-zero early branch delegates to, or None
/// when the category is an ordinary library browse (which must stay byte-identical
/// to the pre-branch behavior).
/// </summary>
public enum BrowseEntryTarget
{
    /// <summary>An ordinary library browse: no early delegation.</summary>
    None,

    /// <summary>The shared settings-read service (the "impostazioni" family).</summary>
    Settings,

    /// <summary>The shared cast-target picker service (the "stanze" family).</summary>
    CastTargets
}

/// <summary>
/// The gradino-zero browse-entry matcher (JF-1027 arena approach, step zero):
/// recognizes the settings ("impostazioni") and rooms ("stanze") categories on
/// the RAW browse_category fill of BrowseLibraryIntent, so the two shared
/// services are voice-reachable WITHOUT any new intent, sample row, or slot
/// value. it-IT only by construction (the step-A probe evidence locale); every
/// other category, every other locale, and every filter-carrier path falls
/// through untouched. The input is canonical-with-raw-fallback (the handler
/// feeds <c>SlotValueHelper.GetCanonicalValue(slot) ?? slot.Value</c>), then
/// normalized: lowercase, and the leading articles and possessive adjectives
/// stripped ("le mie impostazioni" and "le impostazioni" both reduce to
/// "impostazioni"; the step-A run's raw fills). The match is EXACT on the
/// normalized remainder, never containment: "mostra le impostazioni del
/// server" must stay an ordinary (unmatched) browse, and a category that
/// merely CONTAINS the word must never delegate.
/// </summary>
public static class BrowseEntryMatcher
{
    /// <summary>The normalized settings category word (it-IT).</summary>
    public const string SettingsWord = "impostazioni";

    /// <summary>The normalized rooms category word (it-IT).</summary>
    public const string CastTargetsWord = "stanze";

    /// <summary>
    /// The Italian leading articles and possessive adjectives stripped by
    /// <see cref="Normalize"/>. Possessives in Italian FOLLOW the article
    /// ("le mie impostazioni"), so the strip loops until no leading token is
    /// an article or a possessive.
    /// </summary>
    // NOT KeywordMatcher's it stop-word set and NOT ArtistSearch's leading-article
    // list: this matcher also strips possessives and must keep words those sets
    // drop ("di", "del" are content in a category remainder). The third parallel
    // set is deliberate; the siblings stay private and shape-different.
    private static readonly HashSet<string> StripTokens = new(StringComparer.Ordinal)
    {
        // Articles (including the elided form's token, which keeps no
        // apostrophe after the space split).
        "il", "lo", "la", "l", "i", "gli", "le", "un", "una", "uno",
        // Possessive adjectives, all persons and numbers.
        "mio", "mia", "miei", "mie",
        "tuo", "tua", "tuoi", "tue",
        "suo", "sua", "suoi", "sue",
        "nostro", "nostra", "nostri", "nostre",
        "vostro", "vostra", "vostri", "vostre"
    };

    /// <summary>
    /// Normalize a browse_category fill: lowercase invariant, trimmed, and the
    /// LEADING article/possessive tokens stripped iteratively. The remainder
    /// keeps everything after the stripped head, so "impostazioni del server"
    /// stays a multi-word remainder that the exact match below refuses.
    /// </summary>
    /// <param name="value">The raw or canonical category fill, or null.</param>
    /// <returns>The normalized remainder, or null when nothing survives.</returns>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        // The split is space-based: an elided article glued to the noun
        // ("l'impostazioni") survives as one token and the exact match below
        // refuses it, falling through to the ordinary browse (deliberate; no
        // such fill is in the step-A evidence).
        string lower = value.ToLowerInvariant().Trim();
        var tokens = new List<string>(lower
            .Replace('’', '\'')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim('\''))
            .Where(t => t.Length > 0));

        // Strip only the LEADING run of articles/possessives ("le mie" before
        // "impostazioni"); an article inside the remainder is content.
        int head = 0;
        while (head < tokens.Count && StripTokens.Contains(tokens[head]))
        {
            head++;
        }

        if (head >= tokens.Count)
        {
            return null;
        }

        return string.Join(" ", tokens.Skip(head));
    }

    /// <summary>
    /// Match a browse_category fill against the two gradino-zero entry words,
    /// it-IT only. The fill is the handler's canonical-with-raw-fallback value.
    /// </summary>
    /// <param name="category">The browse_category fill (canonical or raw), or null.</param>
    /// <param name="locale">The request locale.</param>
    /// <returns>The matched entry target, or None (including every non-it locale).</returns>
    public static BrowseEntryTarget Match(string? category, string locale)
    {
        if (!string.Equals(LocalePrefix.Of(locale), "it", StringComparison.OrdinalIgnoreCase))
        {
            return BrowseEntryTarget.None;
        }

        string? normalized = Normalize(category);
        return normalized switch
        {
            SettingsWord => BrowseEntryTarget.Settings,
            CastTargetsWord => BrowseEntryTarget.CastTargets,
            _ => BrowseEntryTarget.None
        };
    }
}
