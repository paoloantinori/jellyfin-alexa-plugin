using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Unit;

/// <summary>
/// JF-923.4: the spoken-number substitution at the <see cref="ArtistSearch.SearchAsync"/>
/// layer. Positive: "u due" substitutes to the digit form that NAMES the artist and
/// finds it. Negative (the mandatory guard, dossier section 3): the bare spoken
/// number word "due" never substitutes through a substring hit on "U2" / "Sum 41",
/// an already-matching query ("Due" the artist) is left alone, and out-of-scope
/// locales never convert at all.
/// </summary>
public class SpokenNumbersSearchTests
{
    private static readonly ILogger Logger = new Mock<ILogger>().Object;

    /// <summary>
    /// A dbQuery stub that records every SearchTerm it is asked and answers empty,
    /// so the tests can assert on the exact query texts that reached the database
    /// tiers (the observable of a substitution that happened too early).
    /// </summary>
    private readonly List<string> _dbSearchTerms = new();

    private Task<IReadOnlyList<BaseItem>> RecordingDbQuery(InternalItemsQuery q, CancellationToken t)
    {
        _dbSearchTerms.Add(EffectiveTerm(q));
        return Task.FromResult<IReadOnlyList<BaseItem>>(new List<BaseItem>());
    }

    /// <summary>
    /// The DB tiers set one of three fields per tier (SearchTerm, NameStartsWith,
    /// NameContains); the effective term is whichever one carries this tier's query.
    /// </summary>
    private static string EffectiveTerm(InternalItemsQuery q)
        => q.SearchTerm ?? q.NameStartsWith ?? q.NameContains ?? string.Empty;

    /// <summary>
    /// The F1 cold-lane stub: answers U2 for any digit-bearing term (exactly what
    /// the database's substring tiers do with "2" against a library containing
    /// "U2"), empty otherwise, recording every term it saw.
    /// </summary>
    private Task<IReadOnlyList<BaseItem>> DigitSubstringDbQuery(InternalItemsQuery q, CancellationToken t)
    {
        string term = EffectiveTerm(q);
        _dbSearchTerms.Add(term);
        IReadOnlyList<BaseItem> answer = term.Contains('2', StringComparison.Ordinal)
            ? new List<BaseItem> { new MusicArtist { Name = "U2", Id = Guid.NewGuid() } }
            : new List<BaseItem>();
        return Task.FromResult(answer);
    }

    [Fact]
    public async Task SearchAsync_NumberWordQuerySubstitutesWhenVariantNamesArtist_FindsIt()
    {
        var index = new FakeArtistIndex(new BaseItem[] { new MusicArtist { Name = "U2", Id = Guid.NewGuid() } });

        var result = await ArtistSearch.SearchAsync(
            "u due",
            user: null,
            libraryManager: Mock.Of<ILibraryManager>(),
            artistIndex: index,
            logger: Logger,
            dbQuery: RecordingDbQuery,
            locale: "it-IT",
            cancellationToken: CancellationToken.None);

        // "u due" -> variant "u2" whole-name-matches U2 in the warm index -> the
        // substitution runs and the artist is found in memory; the database is
        // never asked with the digit or the original word.
        var match = Assert.Single(result);
        Assert.Equal("U2", match.Name);
        Assert.Empty(_dbSearchTerms);
    }

    [Fact]
    public async Task SearchAsync_SingleNumberWordNeverSubstitutesViaSubstring_TheGuard()
    {
        // THE JF-923.4 mandatory pin: "due" -> "2" substring-matches "U2" (fork
        // defect: the search continued with the digit and the WRONG artist played;
        // the live pre-port simulator saw 'due' auto-play Thao). The guard requires
        // a whole-token or exact-name match, so no substitution happens: every
        // database query still carries the spoken word, never a bare digit.
        var index = new FakeArtistIndex(new BaseItem[]
        {
            new MusicArtist { Name = "U2", Id = Guid.NewGuid() },
            new MusicArtist { Name = "Sum 41", Id = Guid.NewGuid() },
            new MusicArtist { Name = "Thao", Id = Guid.NewGuid() },
        });

        var result = await ArtistSearch.SearchAsync(
            "due",
            user: null,
            libraryManager: Mock.Of<ILibraryManager>(),
            artistIndex: index,
            logger: Logger,
            dbQuery: RecordingDbQuery,
            locale: "it-IT",
            cancellationToken: CancellationToken.None);

        Assert.All(_dbSearchTerms, term => Assert.False(term.Contains('2', StringComparison.Ordinal), $"digit query leaked to the database: '{term}'"));
        Assert.DoesNotContain(result, a => string.Equals(a.Name, "U2", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result, a => string.Equals(a.Name, "Sum 41", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SearchAsync_AlreadyMatchingQueryLeftAlone()
    {
        // The guard's other half: an artist literally named "Due" makes the ORIGINAL
        // query an exact match, so the number-word conversion must not run at all
        // (the user gets the band called Due, not U2 captured through the digit).
        var index = new FakeArtistIndex(new BaseItem[]
        {
            new MusicArtist { Name = "Due", Id = Guid.NewGuid() },
            new MusicArtist { Name = "U2", Id = Guid.NewGuid() },
        });

        var result = await ArtistSearch.SearchAsync(
            "due",
            user: null,
            libraryManager: Mock.Of<ILibraryManager>(),
            artistIndex: index,
            logger: Logger,
            dbQuery: RecordingDbQuery,
            locale: "it-IT",
            cancellationToken: CancellationToken.None);

        Assert.DoesNotContain(result, a => string.Equals(a.Name, "U2", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result, a => string.Equals(a.Name, "Due", StringComparison.OrdinalIgnoreCase));
        Assert.All(_dbSearchTerms, term => Assert.False(term.Contains('2', StringComparison.Ordinal), $"digit query leaked to the database: '{term}'"));
    }

    [Fact]
    public async Task SearchAsync_DigitSpacedQueryFindsCompactName_ViaCompactVariant()
    {
        // Alexa also writes the digits with a space ("m 83"): the compact "m83"
        // variant is what exact-matches the library name.
        var index = new FakeArtistIndex(new BaseItem[] { new MusicArtist { Name = "M83", Id = Guid.NewGuid() } });

        var result = await ArtistSearch.SearchAsync(
            "m quatre vingt trois",
            user: null,
            libraryManager: Mock.Of<ILibraryManager>(),
            artistIndex: index,
            logger: Logger,
            dbQuery: RecordingDbQuery,
            locale: "fr-FR",
            cancellationToken: CancellationToken.None);

        var match = Assert.Single(result);
        Assert.Equal("M83", match.Name);
        Assert.Empty(_dbSearchTerms);
    }

    [Fact]
    public async Task SearchAsync_OutOfScopeLocaleNeverConverts()
    {
        // JF-923.4 scope: fr/en/it only. A de-DE request with the same number word
        // keeps the pre-port behavior: no variants, so no digit can ever reach the
        // database lane either.
        var index = new FakeArtistIndex(new BaseItem[] { new MusicArtist { Name = "U2", Id = Guid.NewGuid() } });

        var result = await ArtistSearch.SearchAsync(
            "u deux",
            user: null,
            libraryManager: Mock.Of<ILibraryManager>(),
            artistIndex: index,
            logger: Logger,
            dbQuery: RecordingDbQuery,
            locale: "de-DE",
            cancellationToken: CancellationToken.None);

        Assert.All(_dbSearchTerms, term => Assert.False(term.Contains('2', StringComparison.Ordinal), $"digit query leaked to the database: '{term}'"));
        Assert.DoesNotContain(result, a => string.Equals(a.Name, "U2", StringComparison.OrdinalIgnoreCase));
    }

    // ---------------------------------------------------------------
    // Cold lane (code-review F1): a warming-gate-disabled index has no pool to
    // validate the variants against, so the DB retry validates its RESULTS
    // through the same MatchesArtistName guard.
    // ---------------------------------------------------------------

    private static IArtistIndex DisabledArtistIndex()
        => Mock.Of<IArtistIndex>(i => i.IsReady == false && i.IsDisabled == true);

    [Fact]
    public async Task SearchAsync_ColdIndexDigitSubstringHitFromDatabase_Dropped()
    {
        // The database's substring tiers DO return U2 for the digit "2" (the stub
        // reproduces exactly that); the retry lane must drop it, because "2" does
        // not NAME "U2". The retry must actually have run and seen the hit, or the
        // test would pass trivially.
        var result = await ArtistSearch.SearchAsync(
            "due",
            user: null,
            libraryManager: Mock.Of<ILibraryManager>(),
            artistIndex: DisabledArtistIndex(),
            logger: Logger,
            dbQuery: DigitSubstringDbQuery,
            locale: "it-IT",
            cancellationToken: CancellationToken.None);

        Assert.Empty(result);
        Assert.Contains(_dbSearchTerms, term => term.Contains('2', StringComparison.Ordinal));
    }

    [Fact]
    public async Task SearchAsync_ColdIndexSpacedVariantRejected_CompactVariantAccepts()
    {
        // The ordered variants still land the right artist on the cold lane: "u 2"
        // is rejected against "U2" (whole tokens u/2 vs the single token u2), then
        // the compact "u2" exact-matches and is accepted.
        var result = await ArtistSearch.SearchAsync(
            "u due",
            user: null,
            libraryManager: Mock.Of<ILibraryManager>(),
            artistIndex: DisabledArtistIndex(),
            logger: Logger,
            dbQuery: DigitSubstringDbQuery,
            locale: "it-IT",
            cancellationToken: CancellationToken.None);

        var match = Assert.Single(result);
        Assert.Equal("U2", match.Name);
    }
}
