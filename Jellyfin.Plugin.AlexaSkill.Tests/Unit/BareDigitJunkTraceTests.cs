using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Unit;

/// <summary>
/// The 2026-12-06 live device case (corr 4f1fefd3, minix request
/// amzn1.echo-api.request.ce1e73ff): a spoken "due" ("suona ... due") arrives at
/// PlayArtistSongsIntent as slot value "2" (the production trainer delivers the
/// digit, the JF-923.4 lab-run finding) and the device answered a 5-WAY artist
/// disambiguation listing scene-release artist names. This suite is the
/// diagnostic evidence artifact for that case: it pins WHERE the five names came
/// from and where they did NOT come from.
/// <para>
/// VERDICT (diagnostic, branch jf-baredigit-junk-trace): the junk list did NOT
/// come through any artist-search tier. The live request carried
/// ER_SUCCESS_MATCH on the JellyfinArtist catalog authority with FIVE canonical
/// values (rank 1 the Pavement scene name), and the 5-way prompt is the JF-690
/// multi-value ER gate (MultiValueErDisambiguation.TryArbitrate resolving every
/// canonical EXACTLY to a library artist, then AskMultipleArtists). The search
/// chain never ran for the request (the gate's Ask short-circuits before
/// SearchAsync; the live log window holds zero ArtistSearch tier lines).
/// </para>
/// <para>
/// The uncovered path is the CATALOG mint: JF-923.4's
/// <see cref="SpokenNumbers.DigitSynonyms"/> appends EVERY bare digit run of a
/// digit-bearing artist name as a catalog synonym, so the release-metadata runs
/// "2" (of "2CD") and "2002" ride the Pavement/Dave Matthews/Lou Reed scene
/// names exactly the way "2" rides "U2". Spoken "due" arrives as "2", Amazon ER
/// matches the synonym "2" on five entries at once, and the gate (correctly, by
/// its own design) asks. The search-side guard family (the JF-381 containment
/// band, the fuzzy length band, SpokenNumbers' own IsBareSingleDigit "most
/// promiscuous shape there is" refusal) all hold; the mint side has no
/// equivalent identity-shape restriction. The fix (the JF-1006 identity-shape
/// mint restriction, approved on the backlog night note 2026-12-06) now lives in
/// <see cref="SpokenNumbers.DigitRunIsIdentityShaped"/>; Leg 3 pins both sides of
/// it, the flipped scene names and the kept identity shapes.
/// </para>
/// </summary>
public class BareDigitJunkTraceTests
{
    private static readonly ILogger Logger = Microsoft.Extensions.Logging.LoggerFactory.Create(b => { }).CreateLogger("BareDigitJunkTrace");

    // The five live library artists, names and ids verbatim from the live
    // request's ER authority (rank order; the ids are the parsed
    // jellyfin_artist_* ids the device round-tripped through disambig_matches).
    private static BaseItem Pavement()
        => new MusicArtist { Name = "Pavement-Slanted_And_Enchanted_(Luxe_And_Reduxe)-2CD-RETAIL-2002-ESC", Id = Guid.Parse("08772f69-22c2-8960-ed6a-d52ab18d376c") };

    private static BaseItem DaveMatthews()
        => new MusicArtist { Name = "Dave_Matthews-Some_Devil_(Limited_Edition)-2CD-2003-KSi", Id = Guid.Parse("22150ebe-fb3a-4942-bd37-7e93f7dc1343") };

    private static BaseItem LouReed()
        => new MusicArtist { Name = "Lou_Reed-NYC_Man-The_Ultimate_Collection-RETAIL-2CD-2003-ESC", Id = Guid.Parse("3dae6eef-785a-27d0-f57c-5e7c81e2dd75") };

    private static BaseItem U2()
        => new MusicArtist { Name = "U2", Id = Guid.Parse("68c8accc-6553-bc2b-139d-468ce4802186") };

    private static BaseItem U2Pavarotti()
        => new MusicArtist { Name = "U2 featuring Luciano Pavarotti", Id = Guid.Parse("a2e3e69a-d0f6-ce60-dc81-c135d98514cc") };

    private readonly List<string> _dbSearchTerms = new();

    private Task<IReadOnlyList<BaseItem>> RecordingDbQuery(InternalItemsQuery q, CancellationToken t)
    {
        _dbSearchTerms.Add(q.SearchTerm ?? q.NameStartsWith ?? q.NameContains ?? string.Empty);
        return Task.FromResult<IReadOnlyList<BaseItem>>(new List<BaseItem>());
    }

    // ---------------------------------------------------------------
    // Leg 1: the search chain is CLEAN for the bare digit "2". The
    // failing-first probe for this case asserted the dispatcher's hypothesis
    // (SearchAsync returning the five live names for query "2"); it FAILED:
    // the chain returns [U2] alone, because the JF-381 band (name <= query
    // length + 10) rejects every 30+ char name at tier 1 and the fuzzy length
    // band (max(2 x query length, 15)) rejects them again at tier 4. These
    // tests are that refutation, pinned.
    // ---------------------------------------------------------------

    [Fact]
    public async Task SearchAsync_BareDigitQuery_WarmPool_ReturnsOnlyU2()
    {
        var index = new FakeArtistIndex(new BaseItem[] { Pavement(), DaveMatthews(), LouReed(), U2(), U2Pavarotti() });

        var result = await ArtistSearch.SearchAsync(
            "2",
            user: null,
            libraryManager: Mock.Of<ILibraryManager>(),
            artistIndex: index,
            logger: Logger,
            dbQuery: RecordingDbQuery,
            locale: "it-IT",
            cancellationToken: CancellationToken.None);

        var match = Assert.Single(result);
        Assert.Equal("U2", match.Name);
        Assert.Empty(_dbSearchTerms);
    }

    [Fact]
    public async Task SearchAsync_BareDigitQuery_WithoutExactU2_ReturnsEmpty_NeverTheSceneNames()
    {
        // Even with U2 absent (so tier 1 is empty and the chain runs tiers
        // 2-4 to exhaustion), the scene names cannot enter: the prefix tiers
        // match nothing (no name starts with "2"), the word-coverage tier
        // skips single-token queries, and tier 4's fuzzy length band excludes
        // every 30+ char candidate. The honest answer is the empty list (the
        // caller's not-found), never a junk list.
        var index = new FakeArtistIndex(new BaseItem[] { Pavement(), DaveMatthews(), LouReed(), U2Pavarotti() });

        var result = await ArtistSearch.SearchAsync(
            "2",
            user: null,
            libraryManager: Mock.Of<ILibraryManager>(),
            artistIndex: index,
            logger: Logger,
            dbQuery: RecordingDbQuery,
            locale: "it-IT",
            cancellationToken: CancellationToken.None);

        Assert.Empty(result);
        Assert.Empty(_dbSearchTerms);
    }

    // ---------------------------------------------------------------
    // Leg 2: the ACTUAL uncovered path, reproducing the device behavior at
    // the unit level. The slot carries the live ER shape (value "2",
    // ER_SUCCESS_MATCH, five catalog canonicals) and the warm pool holds the
    // five live artists: the JF-690 gate resolves all five EXACTLY and asks
    // the 5-way prompt, and the artist search never runs.
    // ---------------------------------------------------------------

    [Fact]
    public async Task Composite_BareDigitSlotWithFiveErValues_AsksFiveArtists_NeverRunsTheSearch()
    {
        var artists = new[] { Pavement(), DaveMatthews(), LouReed(), U2(), U2Pavarotti() };
        var libraryManager = new Mock<ILibraryManager>();
        var request = new IntentRequest
        {
            Intent = new Intent
            {
                Name = IntentNames.PlayArtistSongs,
                Slots = new Dictionary<string, Slot>
                {
                    ["musician"] = TestHelpers.ResolvedSlotMultiValue(
                        "2",
                        artists[0].Name!, artists[1].Name!, artists[2].Name!, artists[3].Name!, artists[4].Name!)
                }
            },
            Locale = "it-IT",
            RequestId = "corr-4f1fefd3"
        };

        var gate = await MultiValueErDisambiguation.TryArbitrateOrSearchArtistsAsync(
            request,
            TestHelpers.CreateTestUser(),
            new FakeArtistIndex(artists),
            libraryManager.Object,
            Logger,
            "it-IT",
            searchMusician: "2",
            arbitrate: true);

        // The 5-way ask, in Amazon's rank order (the scene name leads: the
        // device spoke "Ho trovato 5 artisti: Pavement-..., Dave_..., Lou_...").
        Assert.NotNull(gate.Ask);
        TestHelpers.AssertMultiArtistAsk(gate.Ask!, artists);

        // The search chain never ran: the gate's Ask short-circuits before
        // SearchAsync, so no database query of any tier shape was issued.
        libraryManager.Verify(l => l.GetItemList(It.IsAny<InternalItemsQuery>()), Times.Never);
    }

    [Fact]
    public void Rank1Dominance_SceneNameScoresZeroForBareDigit_TheBypassCannotSaveTheAsk()
    {
        // Why the JF-885 rank-1 dominance bypass refused to collapse this ask
        // (the numbers the gate computed live): rank-1 "Pavement-..." scores 0
        // against the rendition "2" (the fuzzy length band max(2 x 1, 15)
        // excludes the 68-char name) while U2 scores 90 (the containment
        // shortcut), a margin of -90 far below the JF-420 bar of 20. The
        // bypass is working as designed; it cannot arbitrate a catalog that
        // put the junk at rank 1.
        Assert.Equal(0, FuzzyMatcher.Score("2", Pavement().Name!));
        Assert.Equal(90, FuzzyMatcher.Score("2", U2().Name!));
    }

    // ---------------------------------------------------------------
    // Leg 3: the root cause at the mint, now FIXED by the JF-1006
    // identity-shape restriction (approved design, backlog night note
    // 2026-12-06). The bare-digit mint only fires on IDENTITY-shaped runs:
    // a letters+digits compound token ("U2", "M83") or a whole digit token
    // of a short band name ("Sum 41", "The 1975", "2 Unlimited",
    // "Blink-182"). The release-metadata shapes (the "2" of "2CD", the bare
    // years of the scene names) no longer mint, so ER can no longer match a
    // spoken "due" to the scene-release artists at all: the multi-value ask
    // this suite's Leg 2 reproduces is unbuildable from this catalog.
    // ---------------------------------------------------------------

    [Theory]
    [InlineData("Pavement-Slanted_And_Enchanted_(Luxe_And_Reduxe)-2CD-RETAIL-2002-ESC")]
    [InlineData("Dave_Matthews-Some_Devil_(Limited_Edition)-2CD-2003-KSi")]
    [InlineData("Lou_Reed-NYC_Man-The_Ultimate_Collection-RETAIL-2CD-2003-ESC")]
    [InlineData("Artist-Greatest_Hits-x264-2007-GRP")]
    [InlineData("Some_Band-Album-720p-WEB-2020-GRP")]
    [InlineData("Old_Band-Album-MP3-2005-GRP")]
    [InlineData("Artist-Live-2002-CD")]
    [InlineData("Beatles - 1962-1966")]
    [InlineData("Some_Band-Album-AC3-2003-GRP")]
    [InlineData("Some_Band-Album-M4A-2003")]
    public void DigitSynonyms_SceneReleaseNames_MintNoBareDigit_FlipOfTheRootCause(string name)
    {
        // The general invariant, not the three hardcoded digits: ONLY the bare-digit
        // mint can produce a digit-only synonym (the spaced family keeps the name's
        // words, the spelled families carry letter words), so a digit-only synonym
        // anywhere on the entry is the junk mint relapsing, whatever new digit run a
        // fixture row may grow.
        Assert.All(
            SpokenNumbers.DigitSynonyms(name, "it-IT"),
            s => Assert.False(s.All(char.IsDigit), $"digit-only synonym minted: '{s}'"));
    }

    [Theory]
    [InlineData("U2", "2")]
    [InlineData("M83", "83")]
    [InlineData("Blink-182", "182")]
    [InlineData("Sum 41", "41")]
    [InlineData("The 1975", "1975")]
    [InlineData("2 Unlimited", "2")]
    [InlineData("U2 featuring Luciano Pavarotti", "2")]
    public void DigitSynonyms_IdentityShapedNames_KeepTheBareDigit(string name, string digit)
    {
        // The shapes the bare-digit synonym exists for (JF-923.4: the trainer
        // delivers "2" for spoken "due", so a digit-bearing band's catalog
        // entry needs the digit for ER to resolve it at all). The collab
        // deliberately mints "2": it carries the compound token "U2", and the
        // resulting two-value ER (U2 + the collab) is exactly what the JF-885
        // dominance bypass was built to arbitrate (rendition "2" scores 90
        // against U2, 0 against the collab, margin 90 >= 20, U2 plays).
        Assert.Contains(digit, SpokenNumbers.DigitSynonyms(name, "it-IT"));
    }

    // ---------------------------------------------------------------
    // Leg 4: the should-fix round on the whole-digit branch (the
    // code-review finding on top of the JF-1006b merge). The size screen
    // alone let clean-sized sequel and year-tail names through, because
    // their marker rides a SEPARATE token the compound branch's screen
    // never sees: "Hits Vol 2", "Artist Part 3", "Greatest Disc 2" minted
    // the bare ordinal, "Club Hits 2003" the bare year, and "ESC 2002 2CD"
    // kept its year mint because the refused "2CD" token did not
    // disqualify the NAME. The whole-digit branch now carries its own
    // name-level screens: the volume/sequel word list, the name-level
    // release-marker token screen, and the year-shape guard (a 4-digit
    // year mints only when the rest of the name is articles, which is how
    // "The 1975" keeps its deliberate mint).
    // ---------------------------------------------------------------

    [Theory]
    [InlineData("Hits Vol 2")]
    [InlineData("Artist Part 3")]
    [InlineData("Greatest Disc 2")]
    [InlineData("Club Hits 2003")]
    [InlineData("ESC 2002 2CD")]
    public void DigitSynonyms_SequelAndYearTailNames_MintNoBareDigit(string name)
    {
        // Same digit-only invariant as Leg 3: only the bare mint can produce
        // a digit-only synonym, so its absence proves the mint refused.
        Assert.All(
            SpokenNumbers.DigitSynonyms(name, "it-IT"),
            s => Assert.False(s.All(char.IsDigit), $"digit-only synonym minted: '{s}'"));
    }

    [Theory]
    [InlineData("U2", "2", "it-IT")]
    [InlineData("The 1975", "1975", "en-US")]
    [InlineData("Sum 41", "41", "it-IT")]
    [InlineData("2 Unlimited", "2", "en-US")]
    [InlineData("Room 101", "101", "en-US")]
    public void DigitSynonyms_IdentityShapes_SurviveTheNewScreens(string name, string digit, string language)
    {
        // The new screens must not cost a legitimate identity mint: the
        // deliberate year mint ("The 1975", article-only rest), the short
        // band digit ("Sum 41", "2 Unlimited"), the non-year whole digit
        // ("Room 101"), and the compound ("U2", untouched by the
        // whole-digit branch).
        Assert.Contains(digit, SpokenNumbers.DigitSynonyms(name, language));
    }

    // ---------------------------------------------------------------
    // Leg 5: the ContainingToken behaviors the predicate doc claims but
    // no row pinned. The walk spans letters, digits AND underscores, so
    // scene glue cannot split a compound: "U2_Remastered" is ONE 13-char
    // token, not "U2", and the compound cap refuses it (a tagged release
    // must not mint the band's digit). The compound cap's own refusals
    // ("192kbps", "ABC123XYZ") are pinned beside it.
    // ---------------------------------------------------------------

    [Fact]
    public void DigitSynonyms_UnderscoreGlue_DoesNotSplitTheCompoundIntoABandMint()
    {
        // If the walk split on the underscore, the containing token would
        // collapse to "U2" (2 chars, clean) and the tagged release would
        // mint the band's digit like the band itself. Spanning keeps the
        // 13-char glued token, which the compound cap refuses.
        Assert.All(
            SpokenNumbers.DigitSynonyms("U2_Remastered", "it-IT"),
            s => Assert.False(s.All(char.IsDigit), $"digit-only synonym minted: '{s}'"));
    }

    [Theory]
    [InlineData("192kbps")]
    [InlineData("ABC123XYZ")]
    public void DigitSynonyms_LongDigitBearingCompounds_StayAboveTheCap(string name)
    {
        Assert.All(
            SpokenNumbers.DigitSynonyms(name, "it-IT"),
            s => Assert.False(s.All(char.IsDigit), $"digit-only synonym minted: '{s}'"));
    }
}
