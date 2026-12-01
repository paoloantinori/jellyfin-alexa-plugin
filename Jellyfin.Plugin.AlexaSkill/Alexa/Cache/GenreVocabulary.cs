using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Cache;

/// <summary>
/// The built genre vocabulary the kana resolution tier matches against: the
/// genre-tag candidates deduplicated by NAME (Genre and MusicGenre items can both
/// exist for the same tag) and the Double Metaphone code set computed once per
/// tag name at scan time. Built and consumed by
/// <see cref="Util.SearchService.ResolveKanaGenreTagAsync"/>; carried by
/// <see cref="GenreVocabularyCache"/>.
/// </summary>
/// <param name="Candidates">The deduplicated genre-tag candidates.</param>
/// <param name="PhoneticCodes">The per-candidate Double Metaphone codes, keyed by candidate id.</param>
public sealed record GenreVocabulary(
    IReadOnlyList<BaseItem> Candidates,
    IReadOnlyDictionary<Guid, (string Primary, string? Alternate)> PhoneticCodes)
{
    /// <summary>
    /// JF-994: how many genre names a constructive miss suggestion speaks.
    /// </summary>
    private const int MaxSuggestions = 3;

    /// <summary>
    /// JF-994: the longest genre name a suggestion may speak. Absurdly long
    /// auto-tag names make a spoken suggestion unwieldy without helping the
    /// user, so they are skipped rather than truncated.
    /// </summary>
    private const int MaxSuggestionNameLength = 30;

    /// <summary>
    /// JF-994: pick up to three suggestion names from this vocabulary:
    /// shortest first (a spoken suggestion stays snappy), names over
    /// <see cref="MaxSuggestionNameLength"/> skipped, ties broken
    /// deterministically (ordinal). The name stream is deduplicated
    /// case-insensitively here (the build contract already dedups, but the
    /// picker does not lean on the caller: a duplicate must never speak
    /// twice), keeping the first occurrence of each name.
    /// </summary>
    /// <returns>The joined names, or null when nothing survives the filters.</returns>
    // Test-only surface since JF-997 moved production to the static form (the index read); kept for the kana-tier record shape.
    public string? SuggestNames() => SuggestNames(Candidates);

    /// <summary>
    /// The static form of the picker for callers that hold a scoped candidate
    /// list without a vocabulary record (the JF-997 index read): the pick has
    /// this ONE definition either way.
    /// </summary>
    /// <param name="candidates">The candidate items to pick from.</param>
    /// <returns>The joined names, or null when nothing survives the filters.</returns>
    public static string? SuggestNames(IReadOnlyList<BaseItem> candidates)
    {
        // Quality gate (live 2026-12-01: the first real probe spoke "A, ---, 254",
        // tag noise from file metadata; the shortest-first pick needs it now that
        // the arm is live in every household): a speakable name carries at least
        // one letter and at least two characters.
        List<string> picked = candidates
            .Select(c => c.Name?.Trim())
            .Where(n => !string.IsNullOrWhiteSpace(n) && n!.Length >= 2 && n.Length <= MaxSuggestionNameLength && n.Any(char.IsLetter))
            .Select(n => n!)
            .GroupBy(n => n, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(n => n.Length)
            .ThenBy(n => n, StringComparer.Ordinal)
            .Take(MaxSuggestions)
            .ToList();

        return picked.Count > 0 ? string.Join(", ", picked) : null;
    }
}
