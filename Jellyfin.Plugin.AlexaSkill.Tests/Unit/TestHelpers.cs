using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Alexa.NET.Response.Directive;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler.Intent;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Alexa.ModelDeployment;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Alexa.Catalog;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Controller;
using Jellyfin.Plugin.AlexaSkill.Entities;
using Jellyfin.Plugin.AlexaSkill.Lwa;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Chapters;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using System.Text.Json;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Unit;

/// <summary>
/// The ONE shared fuzzy-match candidate shape (JF-573; replaces the four
/// private per-file copies: two positional records, one mutable class, one
/// new record). Callers construct positionally or via object initializer.
/// </summary>
internal record TestCandidate(string Name, Guid Id);

internal static class TestHelpers
{
    /// <summary>
    /// The flag-honoring tracks-page server for the resume-probe era mocks (JF-797):
    /// the deep-resume discriminator issues <c>IsPlayed</c> and <c>IsResumable</c>
    /// Limit-1 probe queries on the same scoped ParentId shape as the page and the
    /// unpaged deep fetch, so a mock that ignores the flags would model the server
    /// as finding progress on every fresh ask and silently green the
    /// skip-the-deep-fetch pins. Rows are filtered by the flags BEFORE paging (the
    /// server filters first, then skips), the unflagged queries keep the caller's
    /// full-list total (the head's InitialPageHasMore reads total vs page count),
    /// and a flagged probe query reports the FILTERED row count (the probe reads
    /// items only; the honest shape keeps the result self-consistent). A flag whose
    /// matcher is null matches no row (a fresh collection), so a fixture that does
    /// not model progress never accidentally triggers the probe.
    /// </summary>
    /// <param name="tracks">The full ordered track list the mock serves.</param>
    /// <param name="query">The incoming tracks query.</param>
    /// <param name="playedRow">Which rows the user has Played=true (the IsPlayed probe's matcher).</param>
    /// <param name="resumableRow">Which rows carry in-progress user data (the IsResumable probe's matcher).</param>
    /// <returns>The paged, flag-filtered result.</returns>
    internal static QueryResult<BaseItem> ServePagedTracks(
        IReadOnlyList<BaseItem> tracks,
        InternalItemsQuery query,
        Func<BaseItem, bool>? playedRow = null,
        Func<BaseItem, bool>? resumableRow = null)
    {
        IEnumerable<BaseItem> rows = tracks;
        bool probe = false;
        if (query.IsPlayed == true)
        {
            probe = true;
            rows = playedRow != null ? rows.Where(playedRow) : Enumerable.Empty<BaseItem>();
        }
        else if (query.IsResumable == true)
        {
            probe = true;
            rows = resumableRow != null ? rows.Where(resumableRow) : Enumerable.Empty<BaseItem>();
        }

        List<BaseItem> page = rows.Skip(query.StartIndex ?? 0).Take(query.Limit ?? tracks.Count).ToList();
        return new QueryResult<BaseItem>
        {
            Items = page,
            TotalRecordCount = probe ? page.Count : tracks.Count
        };
    }

    /// <summary>
    /// The ONE paging-honoring album-tracks mock setup (the JF-803 hoist of the
    /// census the JF-796/JF-804 rounds recorded: the five inline
    /// <c>GetItemsResult</c> paging lambdas in AlbumAnnounceVehicleTests, the
    /// continuation fixture in ProgressiveQueueTests, and SetupDeepResumeAlbum's
    /// own lambda), answering the matched tracks queries through the
    /// flag-honoring <see cref="ServePagedTracks"/> engine. The mock comes in as
    /// a parameter so the different backings fit: AlbumAnnounceVehicleTests'
    /// per-test <c>new Mock&lt;ILibraryManager&gt;()</c> and the fixtures'
    /// <c>_fx.LibraryManager</c> alike. Callers that model progress pass the
    /// probe matchers so the discriminator's IsPlayed/IsResumable queries are
    /// answered the way the server answers them; a fresh collection passes
    /// neither and both probes miss (see <see cref="ServePagedTracks"/>).
    /// TRAP (code-review JF-803 F2): a fixture that models deep progress ONLY
    /// through the IUserDataManager mock MUST still pass <paramref name="resumableRow"/>
    /// (and <paramref name="playedRow"/> where applicable) - with no matcher the
    /// probes answer EMPTY, the deep-resume gate stays cold, and the test
    /// silently exercises the shallow path (the pre-hoist inline mocks were
    /// flag-blind, so they answered all-rows and never had this failure mode).
    /// <paramref name="matches"/> narrows which queries the setup answers (a
    /// multi-query fixture keeps its original scoping instead of widening to
    /// ANY); null answers every query. Beside
    /// <see cref="HandlerTestFixture.SetupAlbumTracks"/>, the non-paging
    /// single-album setup this generalizes (the fixture keeps its own instance
    /// shape; this one serves any paging depth, including the unpaged deep
    /// fetch).
    /// </summary>
    /// <param name="library">The library mock to install the tracks setup on.</param>
    /// <param name="tracks">The full ordered track list the mock serves (page order = list order).</param>
    /// <param name="queries">Optional capture of every matched tracks query issued against the mock.</param>
    /// <param name="playedRow">Which rows the user has Played=true (the IsPlayed probe's matcher).</param>
    /// <param name="resumableRow">Which rows carry in-progress user data (the IsResumable probe's matcher).</param>
    /// <param name="matches">Optional query predicate narrowing the setup; null matches every query.</param>
    internal static void SetupAlbumPages(
        Mock<ILibraryManager> library,
        IReadOnlyList<BaseItem> tracks,
        List<InternalItemsQuery>? queries = null,
        Func<BaseItem, bool>? playedRow = null,
        Func<BaseItem, bool>? resumableRow = null,
        Func<InternalItemsQuery, bool>? matches = null)
    {
        library.Setup(l => l.GetItemsResult(It.Is<InternalItemsQuery>(q => matches == null || matches(q))))
            .Returns((InternalItemsQuery q) =>
            {
                queries?.Add(q);
                return ServePagedTracks(tracks, q, playedRow, resumableRow);
            });
    }

    internal static Entities.User CreateTestUser(
        Guid? id = null,
        string invocationName = "test",
        string jellyfinToken = "test-token",
        IReadOnlyList<string>? allowedLibraryIds = null,
        SearchResponseMode? searchResponseMode = null)
    {
        return new Entities.User
        {
            Id = id ?? Guid.NewGuid(),
            InvocationName = invocationName,
            JellyfinToken = jellyfinToken,
            AllowedLibraryIds = allowedLibraryIds?.ToList(),
            SearchResponseMode = searchResponseMode
        };
    }

    /// <summary>
    /// The ONE SMAPI-capable plugin-user factory for catalog-sync suites: the
    /// <see cref="CreateTestUser"/> shape plus the device token, skill id and
    /// vendor id the sync entry gates require. Hoisted here on the third
    /// identical private construction (JF-695; the CreateLaunchBuilder
    /// convention). Tests needing an expired token overwrite
    /// <c>SmapiDeviceToken</c> after construction.
    /// </summary>
    internal static Entities.User CreateSyncUser(
        Guid? id = null,
        IReadOnlyList<string>? allowedLibraryIds = null)
    {
        return new Entities.User
        {
            Id = id ?? Guid.NewGuid(),
            InvocationName = "test",
            JellyfinToken = "test-token",
            SmapiDeviceToken = CreateTestDeviceToken(
                accessToken: "access-token", refreshToken: "refresh-token", expireTimestamp: 9999999999),
            UserSkill = new UserSkill { SkillId = "amzn1.ask.skill.test-id" },
            VendorId = "test-vendor-id",
            AllowedLibraryIds = allowedLibraryIds?.ToList(),
            // JF-946: production default OFF for 1.1.2.0 (flipped back the
            // same evening after the full-suite findings; see User.cs). The
            // initializer here makes the legacy suites' assumption explicit
            // rather than inherited, so a future default flip does not
            // silently change their SMAPI traffic. The song behavior has its
            // own suite (LibrarySyncServiceSongTests) with explicit flag
            // values.
            CatalogSongSyncEnabled = false
        };
    }

    /// <summary>
    /// The shared SHA-256 hex digest for suites that derive an expected hash
    /// independently of the production hashing site (the JF-950 linking-token
    /// suites; independent derivation is the point, only the expression is
    /// shared).
    /// </summary>
    internal static string Sha256Hex(string value)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));

    /// <summary>
    /// The ONE Jellyfin-user factory for tests that need a server-side user value
    /// (the JF-571 batch migrated all raw constructions here; the optional
    /// parameters absorb the non-default name/provider sites).
    /// </summary>
    internal static Jellyfin.Database.Implementations.Entities.User CreateJellyfinUser(
        string name = "testuser",
        string authProviderId = "test",
        string passwordProviderId = "test",
        Guid? id = null)
    {
        var user = new Jellyfin.Database.Implementations.Entities.User(name, authProviderId, passwordProviderId);
        if (id.HasValue)
        {
            user.Id = id.Value;
        }

        return user;
    }

    /// <summary>
    /// The ONE direct-construction PlaybackLaunchBuilder factory for the suites that
    /// test builder members without a handler host: the caller's config (suites mutate
    /// it before construction), an empty logger, and the truthful progressive-send
    /// delegate stand-in (the JF-501 virtual seam; no member these suites exercise
    /// sends a progressive response). Hoisted here on the third identical private
    /// construction (the CreateSong convention, JF-315 batch 9).
    /// </summary>
    internal static PlaybackLaunchBuilder CreateLaunchBuilder(PluginConfiguration config)
        => new(config, LoggerFactory.Create(b => { }).CreateLogger<PlaybackLaunchBuilder>(), (_, _, _) => Task.FromResult(true));

    /// <summary>
    /// The plain localhost builder the builder-pin suites share (JF-799 hoist on
    /// the third identical private construction): <see cref="CreateLaunchBuilder"/>
    /// over a default configuration pointing at the local test server, for pins
    /// that exercise the concat/climb decision and assert URL SHAPES (path,
    /// query) rather than real addresses.
    /// </summary>
    internal static PlaybackLaunchBuilder CreateLocalhostLaunchBuilder()
        => CreateLaunchBuilder(new PluginConfiguration { ServerAddress = "http://localhost:8096/" });

    /// <summary>
    /// JF-794: the VERIFIED book-folder fixture the VideoApp builders' shared
    /// discriminator demands (the chapter file sits DIRECTLY inside the resolved
    /// folder, so the climb is accepted and the concat URL mints under the folder
    /// id). Pins that drive a builder's audiobook concat arm hand the mock manager
    /// to the builder's <c>libraryManager</c> parameter; without it the climb fails
    /// closed and the leaf launches as its own single-item stream (pinned separately
    /// in PlaybackLaunchBuilderBookFolderDiscriminatorTests).
    /// </summary>
    internal static (MediaBrowser.Controller.Entities.AudioBook Chapter, Folder BookFolder, Mock<ILibraryManager> Library) CreateVerifiedBookChapter(string name = "Chapter 1")
    {
        Guid folderId = Guid.NewGuid();
        var chapter = new MediaBrowser.Controller.Entities.AudioBook
        {
            Name = name,
            Id = Guid.NewGuid(),
            ParentId = folderId,
            Path = "/audiobooks/the-book/ch01.mp3"
        };
        var folder = new Folder { Name = "The Book", Id = folderId, Path = "/audiobooks/the-book" };
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(folderId)).Returns(folder);
        return (chapter, folder, library);
    }

    /// <summary>
    /// The ONE JF-793 census fixture: a collapsed single-file book whose ParentId
    /// is the SHARED container while its file sits inside its own subfolder below
    /// it (the live "Managing Humans" shape; the climb must reject and the leaf
    /// plays as its own track). Shared by the JF-794 builder-discriminator pins and
    /// the JF-798 altitude pins.
    /// </summary>
    internal static (MediaBrowser.Controller.Entities.AudioBook Book, Folder Container, Mock<ILibraryManager> Library) CreateCollapsedBookUnderContainer()
    {
        Guid containerId = Guid.NewGuid();
        var book = new MediaBrowser.Controller.Entities.AudioBook
        {
            Name = "Managing Humans",
            Id = Guid.NewGuid(),
            ParentId = containerId,
            RunTimeTicks = TimeSpan.FromMinutes(20).Ticks,
            Path = "/audiobooks/Managing Humans/Managing Humans.m4b"
        };
        var container = new Folder { Name = "Audiobooks", Id = containerId, Path = "/audiobooks" };
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(containerId)).Returns(container);
        return (book, container, library);
    }

    /// <summary>
    /// The Audio-typed remap twin of <see cref="CreateCollapsedBookUnderContainer"/>
    /// (the JF-799 remap doctrine: the same census shape with the row re-typed after
    /// the scan, a metadata state the books-library scanner cannot produce): the
    /// collapsed row's ParentId is the SHARED container while its file sits inside
    /// its own subfolder below it, so the verified climb rejects and a book-intent
    /// launch of the leaf plays it as its own single-item stream (the JF-898
    /// rejected-climb arm; the Audio typing is what makes the kind ladder
    /// misclassify the bare-VideoApp-routed entry as seek-mode music).
    /// </summary>
    internal static (Audio RemappedRow, Folder Container, Mock<ILibraryManager> Library) CreateCollapsedRemappedRowUnderContainer()
    {
        Guid containerId = Guid.NewGuid();
        var remappedRow = new Audio
        {
            Name = "Managing Humans",
            Id = Guid.NewGuid(),
            ParentId = containerId,
            RunTimeTicks = TimeSpan.FromMinutes(20).Ticks,
            Path = "/audiobooks/Managing Humans/Managing Humans.mp3"
        };
        var container = new Folder { Name = "Audiobooks", Id = containerId, Path = "/audiobooks" };
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(containerId)).Returns(container);
        return (remappedRow, container, library);
    }

    /// <summary>
    /// The ONE interaction-model type-node extractor for the catalog suites'
    /// PUT-body assertions (JF-717 hoist of LegIsolationTests' GetTypeNode,
    /// the CreateSyncUser convention on the third private copy): parses a raw
    /// interaction-model JSON body and returns the language-model slot-type
    /// node with the given name. Clone() keeps the element valid after the
    /// owning document is disposed.
    /// </summary>
    internal static JsonElement GetModelTypeNode(string modelJson, string typeName)
    {
        using var doc = JsonDocument.Parse(modelJson);
        return doc.RootElement
            .GetProperty("interactionModel")
            .GetProperty("languageModel")
            .GetProperty("types")
            .EnumerateArray()
            .Single(t => t.GetProperty("name").GetString() == typeName)
            .Clone();
    }

    /// <summary>
    /// The ONE all-SUCCEEDED skill-status JSON body carrying a per-locale map,
    /// for the catalog fakes (JF-725 hoist of the four private constructions,
    /// the CreateSyncUser convention on the third-and-beyond identical copy):
    /// manifest SUCCEEDED plus one SUCCEEDED interactionModel entry per given
    /// locale. A locale ABSENT from the map makes the post-PUT fallback tracker
    /// (CatalogManager.WaitForModelBuildOutcomeViaSkillStatusAsync) poll its full
    /// ~150s budget, hanging the pin for minutes: every locale a fake's pins sync
    /// must be listed (the status GET is per-skill and carries no locale
    /// parameter, so the map must enumerate its keys). Shapes outside this body
    /// stay hand-written: status maps that are not uniformly SUCCEEDED (e.g. an
    /// IN_PROGRESS pin) and manifest-only bodies with no interactionModel map
    /// (SmapiManagementWiringTests serves one; the helper would append an empty
    /// map, a different byte shape).
    /// </summary>
    internal static string SmapiSkillStatusJson(params string[] succeededLocales)
    {
        string entries = string.Join(",", succeededLocales.Select(l =>
            $"\"{l}\":{{\"lastUpdateRequest\":{{\"status\":\"SUCCEEDED\"}}}}"));
        return $"{{\"manifest\":{{\"lastUpdateRequest\":{{\"status\":\"SUCCEEDED\"}}}},\"interactionModel\":{{{entries}}}}}";
    }

    internal static DeviceToken CreateTestDeviceToken(
        string accessToken = "access",
        string refreshToken = "refresh",
        string tokenType = "Bearer",
        long expireTimestamp = 12345)
    {
        return new DeviceToken(accessToken, refreshToken, tokenType, expireTimestamp);
    }

    internal static void SetServerAddress(PluginConfiguration config, string address)
    {
        config.ServerAddress = address;
    }

    internal static SessionInfo CreateTestSession(ISessionManager sessionManager, ILoggerFactory loggerFactory)
    {
        return new SessionInfo(sessionManager, loggerFactory.CreateLogger<SessionInfo>());
    }

    /// <summary>
    /// Non-blocking form of <c>task.Wait(delay)</c>: true when the task
    /// completed within the delay. Used by the concurrency tests for the
    /// "cannot have completed yet" assertions (JF-449).
    /// </summary>
    /// <param name="task">The task to observe.</param>
    /// <param name="delay">How long to observe it.</param>
    /// <returns>True when the task completed within the delay.</returns>
    internal static async Task<bool> CompletedWithinAsync(Task task, TimeSpan delay)
        => await Task.WhenAny(task, Task.Delay(delay)).ConfigureAwait(false) == task;

    internal static Context CreateTestContext(string deviceId = "test-device")
    {
        return new Context
        {
            System = new global::Alexa.NET.Request.AlexaSystem
            {
                User = new global::Alexa.NET.Request.User { AccessToken = Guid.NewGuid().ToString() },
                Device = new Device { DeviceID = deviceId }
            }
        };
    }

    internal static Context CreateContextWithApl()
    {
        return new Context
        {
            System = new AlexaSystem
            {
                Device = new Device
                {
                    DeviceID = "test-device",
                    SupportedInterfaces = new Dictionary<string, object>
                    {
                        { "Alexa.Presentation.APL", new { } }
                    }
                },
                ApiAccessToken = "test-token",
                Application = new Application { ApplicationId = "test-app" }
            }
        };
    }

    /// <summary>
    /// The ONE Audio factory for play-response suites (name + optional id; the
    /// JF-315 batch-4 reuse pass hoisted the third private copy here).
    /// </summary>
    internal static MediaBrowser.Controller.Entities.Audio.Audio CreateSong(
        string name = "Test Song", Guid? id = null, string[]? genres = null)
    {
        var audio = new MediaBrowser.Controller.Entities.Audio.Audio { Name = name, Id = id ?? Guid.NewGuid() };
        if (genres != null)
        {
            audio.Genres = genres;
        }

        return audio;
    }

    /// <summary>
    /// The ONE plain Movie factory (name + optional id), the CreateSong shape
    /// beside it (JF-781 hoist: the fourth private construction crossed the
    /// third-copy rule; the pre-existing per-suite privates repoint here as
    /// they are touched, no bulk migration).
    /// </summary>
    internal static MediaBrowser.Controller.Entities.Movies.Movie CreateMovie(
        string name = "Test Movie", Guid? id = null)
        => new() { Name = name, Id = id ?? Guid.NewGuid() };

    /// <summary>
    /// The ONE blocked-audio fixture factory beside <see cref="CreateSong"/>: the
    /// JF-921 zero-runtime blocked shape (an EXPLICITLY zero RunTimeTicks is the
    /// live-content signature; the bare CreateSong null runtime is the launchable
    /// .strm production shape). JF-979 hoist on the fourth local copy, the
    /// CreateMovie repoint-as-touched policy: pre-existing per-suite privates
    /// repoint here as they are touched, no bulk migration.
    /// </summary>
    internal static MediaBrowser.Controller.Entities.Audio.Audio CreateBlockedSong(
        string name = "Zero Duration Song", Guid? id = null)
    {
        var song = CreateSong(name, id ?? Guid.NewGuid());
        song.RunTimeTicks = 0;
        return song;
    }

    /// <summary>
    /// The playable twin beside <see cref="CreateBlockedSong"/> (the JF-979/980
    /// suites' per-suite private, hoisted here on the third copy for the JF-981
    /// coupled-seam suite; the older suite privates repoint as touched, no bulk
    /// migration).
    /// </summary>
    internal static MediaBrowser.Controller.Entities.Audio.Audio CreatePlayableSong(
        string name = "Playable Song")
        => CreateSong(name, Guid.NewGuid());

    /// <summary>
    /// The queue-order assertion atom (the line the JF-979/980
    /// AssertLaunchedPlayable helpers embedded; hoisted as a named helper for the
    /// JF-981 suite's post-continuation queue checks, and delegated to by the
    /// blocked-skip assertion below so the atom has ONE body).
    /// </summary>
    internal static void AssertQueueIs(
        MediaBrowser.Controller.Session.SessionInfo session,
        params MediaBrowser.Controller.Entities.BaseItem[] expectedInOrder)
        => Assert.Equal(
            expectedInOrder.Select(t => t.Id).ToArray(),
            session.NowPlayingQueue!.Select(q => q.Id).ToArray());

    /// <summary>
    /// The JF-979/980 blocked-skip assertion (hoisted here on the third copy for
    /// the JF-981 suite): the first playable launches (stream URL carries its id,
    /// never the blocked one), the committed queue holds exactly the playables in
    /// order, and the now-playing item is the launched head.
    /// </summary>
    internal static void AssertLaunchedPlayable(
        SkillResponse response,
        MediaBrowser.Controller.Session.SessionInfo session,
        MediaBrowser.Controller.Entities.BaseItem blocked,
        params MediaBrowser.Controller.Entities.BaseItem[] playablesInOrder)
    {
        AudioPlayerPlayDirective? directive = GetPlayDirective(response);
        Assert.NotNull(directive);
        Assert.NotNull(directive!.AudioItem.Stream?.Url);
        Assert.Contains(playablesInOrder[0].Id.ToString(), directive!.AudioItem.Stream!.Url!, StringComparison.Ordinal);
        Assert.DoesNotContain(blocked.Id.ToString(), directive!.AudioItem.Stream!.Url!, StringComparison.Ordinal);
        Assert.NotNull(session.NowPlayingQueue);
        AssertQueueIs(session, playablesInOrder);
        Assert.NotNull(session.FullNowPlayingItem);
        Assert.Equal(playablesInOrder[0].Id, session.FullNowPlayingItem!.Id);
    }

    /// <summary>
    /// The JF-979/980 all-blocked exhaustion assertion (hoisted here on the third
    /// copy for the JF-981 suite): no play directive, nothing committed to the
    /// queue or now-playing, and the Tell speaks the expected fragment.
    /// </summary>
    internal static void AssertExhaustedToTell(
        SkillResponse response,
        MediaBrowser.Controller.Session.SessionInfo session,
        string expectedFragment)
    {
        Assert.Null(GetPlayDirective(response));
        // SessionInfo seeds NowPlayingQueue with an empty list in its ctor, so
        // "nothing committed" is zero entries, never a null queue.
        Assert.True(session.NowPlayingQueue?.Count == 0, "no queue entry may be committed on the all-blocked Tell");
        Assert.Null(session.FullNowPlayingItem);
        string? speech = GetSpeechTextOrNull(response);
        Assert.NotNull(speech);
        Assert.Contains(expectedFragment, speech!, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Wires a library-manager mock to resolve the given items by id (the
    /// GetItemById setup every medium-classifier suite needs; JF-890 hoist on
    /// the third active copy, the CreateMovie policy: pre-existing per-suite
    /// privates repoint here as they are touched, no bulk migration).
    /// </summary>
    internal static void SetupLibraryResolves(
        Moq.Mock<MediaBrowser.Controller.Library.ILibraryManager> libraryManager,
        params MediaBrowser.Controller.Entities.BaseItem[] items)
    {
        foreach (MediaBrowser.Controller.Entities.BaseItem item in items)
        {
            libraryManager.Setup(l => l.GetItemById(item.Id)).Returns(item);
        }
    }

    internal static Context CreateContextWithoutApl()
    {
        return new Context
        {
            System = new AlexaSystem
            {
                Device = new Device
                {
                    DeviceID = "test-device",
                    SupportedInterfaces = new Dictionary<string, object>()
                },
                ApiAccessToken = "test-token",
                Application = new Application { ApplicationId = "test-app" }
            }
        };
    }

    /// <summary>
    /// The ONE owner of the CatalogController stored-payload cache field
    /// lookup (JF-954.8; the per-test reset in PluginCollection.ClearCatalogPayloadCache
    /// reads through <see cref="TryGetCatalogPayloadCache"/> too, so the field
    /// name has exactly one owner in the test assembly). The per-test reset
    /// empties the cache, so its contents are THIS test's sync/export
    /// activity alone.
    /// </summary>
    /// <returns>The cache dictionary, or null when the field is missing or
    /// reshaped (the caller decides whether that is best-effort or loud).
    /// </returns>
    internal static System.Collections.IDictionary? TryGetCatalogPayloadCache()
    {
        var cacheField = typeof(global::Jellyfin.Plugin.AlexaSkill.Controller.CatalogController).GetField(
            "CatalogCache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        return cacheField?.GetValue(null) as System.Collections.IDictionary;
    }

    /// <summary>
    /// The loud form of <see cref="TryGetCatalogPayloadCache"/> for the pins
    /// that assert against the cache's contents.
    /// </summary>
    /// <returns>The cache dictionary.</returns>
    private static System.Collections.IDictionary CatalogPayloadCache()
    {
        System.Collections.IDictionary? cache = TryGetCatalogPayloadCache();
        Assert.True(cache != null, "CatalogController.CatalogCache must still exist (this pin's lookup target)");
        return cache!;
    }

    /// <summary>
    /// Reads the catalog payload the sync stored for SMAPI to fetch (the
    /// static CatalogController cache), selecting the entry that contains the
    /// given marker.
    /// </summary>
    /// <param name="marker">A string the wanted payload carries verbatim.</param>
    /// <returns>The stored payload JSON.</returns>
    internal static string ReadStoredCatalogPayloadContaining(string marker)
    {
        System.Reflection.PropertyInfo? payloadProp = null;
        foreach (System.Collections.DictionaryEntry entry in CatalogPayloadCache())
        {
            // Every entry is the same CacheEntry shape; resolve and pin the
            // Payload property once, then scan for the marker.
            payloadProp ??= entry.Value!.GetType().GetProperty("Payload");
            Assert.True(payloadProp != null, "CatalogController.CacheEntry must still expose Payload (this pin's lookup target)");
            string payload = (string)payloadProp.GetValue(entry.Value)!;
            if (payload.Contains(marker, StringComparison.Ordinal))
            {
                return payload;
            }
        }

        throw new Xunit.Sdk.XunitException($"No stored catalog payload contains the marker '{marker}'");
    }

    /// <summary>
    /// The stored-payload cache's entry count, read through
    /// <see cref="CatalogPayloadCache"/> so a cache reshape breaks ONE assert.
    /// A zero count after an operation proves that operation registered
    /// nothing in the single-fetch payload cache.
    /// </summary>
    /// <returns>The number of entries currently stored.</returns>
    internal static int StoredCatalogPayloadCount() => CatalogPayloadCache().Count;

    /// <summary>
    /// JF-505: a screen-capable device (SupportedInterfaces reports the VideoApp key,
    /// the Echo Show shape).
    /// </summary>
    internal static Context CreateContextWithVideoApp(string deviceId = "echo-show")
    {
        return new Context
        {
            System = new AlexaSystem
            {
                User = new global::Alexa.NET.Request.User { AccessToken = Guid.NewGuid().ToString() },
                Device = new Device
                {
                    DeviceID = deviceId,
                    SupportedInterfaces = new Dictionary<string, object> { { "VideoApp", new { } } }
                }
            }
        };
    }

    /// <summary>
    /// JF-505: a screenless device (it reports interfaces but NOT VideoApp, the Echo
    /// Dot shape that rejects VideoApp.Launch with an audible platform error).
    /// </summary>
    internal static Context CreateScreenlessContext(string deviceId = "echo-dot")
    {
        return new Context
        {
            System = new AlexaSystem
            {
                User = new global::Alexa.NET.Request.User { AccessToken = Guid.NewGuid().ToString() },
                Device = new Device
                {
                    DeviceID = deviceId,
                    SupportedInterfaces = new Dictionary<string, object> { { "AudioPlayer", new { } } }
                }
            }
        };
    }

    /// <summary>
    /// The first AudioPlayer.Play directive of a response, or null (shared by the
    /// cross-media fallback test suites).
    /// </summary>
    internal static AudioPlayerPlayDirective? GetPlayDirective(SkillResponse response)
        => response.Response?.Directives?.FirstOrDefault(d => d is AudioPlayerPlayDirective) as AudioPlayerPlayDirective;

    /// <summary>
    /// The first AudioPlayer.Play directive of a response, asserting it exists: the
    /// NotNull+return wrapper the album-resume suites both carried as a private copy
    /// (JF-1005 hoist, both suites in the same change per the task note).
    /// </summary>
    internal static AudioPlayerPlayDirective GetRequiredPlayDirective(SkillResponse response)
    {
        AudioPlayerPlayDirective? playDirective = GetPlayDirective(response);
        Assert.NotNull(playDirective);
        return playDirective!;
    }

    /// <summary>
    /// A slot carrying an ER authority: an ER_SUCCESS_MATCH resolving
    /// <paramref name="rawValue"/> to <paramref name="canonical"/> by default, or
    /// any other status code for the no-match shapes (JF-659 hoist; the shared
    /// builder of the JF-642/JF-659 suites). JF-653 folded the last four per-class
    /// ER-graph builders in here (the speed, episode-position and genre suites):
    /// a null <paramref name="canonical"/> stays the bare raw-value slot, and
    /// <paramref name="id"/> rides the authority value's Id next to the canonical
    /// name (never a graph trigger on its own; no suite mints an id-only match).
    /// </summary>
    /// <param name="slotName">The slot's name; defaults to the musician slot the
    /// JF-659 suites exercise.</param>
    internal static Slot ResolvedSlot(string rawValue, string? canonical, string statusCode = "ER_SUCCESS_MATCH", string slotName = "musician", string? id = null)
    {
        var slot = new Slot { Name = slotName, Value = rawValue };
        if (canonical != null)
        {
            slot.Resolution = new Resolution
            {
                Authorities = new[]
                {
                    new ResolutionAuthority
                    {
                        Status = new ResolutionStatus { Code = statusCode },
                        Values = new[]
                        {
                            new ResolutionValueContainer
                            {
                                Value = new ResolutionValue { Name = canonical, Id = id }
                            }
                        }
                    }
                }
            };
        }

        return slot;
    }

    /// <summary>
    /// JF-690: a slot carrying a MULTI-VALUE ER authority: an ER_SUCCESS_MATCH
    /// listing several canonical values in Amazon's likelihood-rank order (the
    /// shared-first-word catalog-synonym shape, live: raw "pink" resolving to
    /// [P!nk, Pink Floyd]). The single-value <see cref="ResolvedSlot"/> shape
    /// cannot express it; this builder mirrors its construction otherwise.
    /// Delegates to <see cref="ResolvedSlotMultiValueNamed"/> (the ONE
    /// construction body) on the musician slot the JF-690 suites exercise.
    /// </summary>
    /// <param name="rawValue">The raw spoken slot value.</param>
    /// <param name="canonicalValues">The matched canonical names, rank #1 first.</param>
    internal static Slot ResolvedSlotMultiValue(string rawValue, params string[] canonicalValues)
        => ResolvedSlotMultiValueNamed(rawValue, "musician", canonicalValues);

    /// <summary>
    /// JF-877: the slot-named form of <see cref="ResolvedSlotMultiValue"/> (the
    /// movie multi-value ER gate's shape: raw «il gruffalò» on the movie slot
    /// resolving to [Il Gruffalò e la sua piccolina, Il Gruffalò]). A DISTINCT
    /// NAME, not an overload: an additional (rawValue, slotName, params)
    /// overload would capture existing (rawValue, value, value) calls in
    /// normal form and silently rebind them.
    /// </summary>
    /// <param name="rawValue">The raw spoken slot value.</param>
    /// <param name="slotName">The slot's name (e.g. "movie").</param>
    /// <param name="canonicalValues">The matched canonical names, rank #1 first.</param>
    internal static Slot ResolvedSlotMultiValueNamed(string rawValue, string slotName, params string[] canonicalValues)
    {
        var slot = new Slot { Name = slotName, Value = rawValue };
        slot.Resolution = new Resolution
        {
            Authorities = new[]
            {
                new ResolutionAuthority
                {
                    Status = new ResolutionStatus { Code = "ER_SUCCESS_MATCH" },
                    Values = canonicalValues
                        .Select(v => new ResolutionValueContainer { Value = new ResolutionValue { Name = v } })
                        .ToArray()
                }
            }
        };
        return slot;
    }

    /// <summary>
    /// JF-715: the ONE PlaySongIntent request builder (hoisted from the private
    /// copies the two multi-value-ER suites carried; the CountingArtistIndex
    /// convention): the song + musician slot pair on the it-IT wire shape.
    /// </summary>
    /// <param name="song">The raw song slot value.</param>
    /// <param name="musicianSlot">The musician slot (any ER shape).</param>
    /// <param name="locale">The request locale.</param>
    /// <returns>The intent request.</returns>
    internal static IntentRequest CreatePlaySongIntent(string song, Slot musicianSlot, string locale = "it-IT")
    {
        var intent = new Intent { Name = IntentNames.PlaySong };
        intent.Slots = new Dictionary<string, Slot>
        {
            ["song"] = new Slot { Name = "song", Value = song },
            ["musician"] = musicianSlot
        };
        return new IntentRequest { Intent = intent, Locale = locale, RequestId = "test-req" };
    }

    /// <summary>
    /// JF-877: the ONE PlayMovieIntent request builder (the JF-715 hoist
    /// pattern, on the second private copy): the movie slot on the wire shape.
    /// A null slot lands as no entry (the absent-slot legs); the PlayVideo
    /// sibling suite's private builder repoints here as it is touched, no bulk
    /// migration (the CreateMovie policy).
    /// </summary>
    /// <param name="movieSlot">The movie slot (any ER shape).</param>
    /// <param name="locale">The request locale, defaulting to it-IT: PlayMovieIntent
    /// ships it-IT only (JF-874), so the gate suite exercises the locale strings
    /// the device actually speaks (code-review F5, 2026-10-19).</param>
    /// <returns>The intent request.</returns>
    internal static IntentRequest CreatePlayMovieIntent(Slot? movieSlot, string locale = "it-IT")
    {
        var intent = new Intent { Name = IntentNames.PlayMovie };
        if (movieSlot != null)
        {
            intent.Slots = new Dictionary<string, Slot> { ["movie"] = movieSlot };
        }

        return new IntentRequest { Intent = intent, Locale = locale, RequestId = "test-req" };
    }

    /// <summary>
    /// The ONE generic slotted-intent request builder (JF-980 hoist on the FOURTH
    /// near-identical copy: ListHeadUnplayableSkipTests' CreateSlotsIntent and the
    /// MusicPrimaryPathGate/ContentAccessEmptyKindsGate CreateIntent privates are
    /// the same tuple shape; the KanaTagged/PlaylistEdit variants stay separate,
    /// their locale and dialog deltas are real). The repoint-as-touched policy
    /// applies: the older suite privates repoint here as they are touched, no bulk
    /// migration (the CreateBlockedSong convention).
    /// </summary>
    /// <param name="intentName">The intent name.</param>
    /// <param name="slots">The name/value slot pairs to seed.</param>
    /// <returns>The intent request.</returns>
    internal static IntentRequest CreateSlotsIntent(string intentName, params (string Name, string Value)[] slots)
        => CreateSlotsIntent(intentName, slots, "en-US");

    /// <summary>
    /// JF-1027: the ONE voice-setter request builder (the hoist pattern on the
    /// second near-identical copy: the PodcastAdvance and PostPlay setter
    /// suites build the same resolved-single-slot intent request shape). A
    /// null slot lands as no entry (the absent-slot not-understood legs).
    /// </summary>
    /// <param name="intentName">The setter intent name.</param>
    /// <param name="slotName">The decision slot name.</param>
    /// <param name="slot">The resolved slot (any ER shape), or null.</param>
    /// <param name="locale">The request locale.</param>
    /// <param name="dialogState">The dialog state.</param>
    /// <returns>The intent request.</returns>
    internal static IntentRequest CreateResolvedSlotIntent(
        string intentName, string slotName, Slot? slot, string locale = "it-IT", string dialogState = "COMPLETED")
    {
        var intent = new Intent { Name = intentName, Slots = new Dictionary<string, Slot>() };
        if (slot != null)
        {
            intent.Slots[slotName] = slot;
        }

        return new IntentRequest { Intent = intent, Locale = locale, RequestId = "test-req", DialogState = dialogState };
    }

    /// <summary>
    /// The locale-taking twin of the params overload above (JF-994: the
    /// genre/decade/miss-logging suites exercise non-en-US locale strings; C#
    /// forbids an optional parameter after a params array, so the locale rides
    /// this overload instead). The slots dictionary is always created, even
    /// when empty: a NULL-Slots intent stays direct construction at its test.
    /// </summary>
    /// <param name="intentName">The intent name.</param>
    /// <param name="slots">The name/value slot pairs to seed.</param>
    /// <param name="locale">The request locale.</param>
    /// <returns>The intent request.</returns>
    internal static IntentRequest CreateSlotsIntent(string intentName, (string Name, string Value)[] slots, string locale)
    {
        var intent = new Intent { Name = intentName, Slots = new Dictionary<string, Slot>() };
        foreach ((string name, string value) in slots)
        {
            intent.Slots[name] = new Slot { Name = name, Value = value };
        }

        return new IntentRequest { Intent = intent, Locale = locale, RequestId = "test-req" };
    }

    /// <summary>
    /// The ONE bare AMAZON.YesIntent request (JF-980 hoist on the THIRD active
    /// copy: YesIntentHandlerTests and ShowMoreIntentHandlerTests carry the same
    /// private; the bare shape relies on GetLocale's en-US default, matching both).
    /// </summary>
    /// <returns>The yes-intent request.</returns>
    internal static IntentRequest CreateYesIntentRequest()
        => new() { Intent = new Intent { Name = "AMAZON.YesIntent" } };

    /// <summary>
    /// The ONE disambiguation session-attribute builder (JF-980 hoist on the THIRD
    /// byte-identical copy: YesIntentHandlerTests and NoIntentHandlerTests carry
    /// the same private), delegating to production's own single definition of the
    /// wire shape (<see cref="DisambiguationHelper.BuildAttributes"/>, the JF-430
    /// doctrine: a shape change there cannot leave the tests emitting a stale
    /// payload).
    /// </summary>
    /// <param name="matches">The candidate matches to store.</param>
    /// <param name="index">The cursor index of the match being presented.</param>
    /// <param name="type">The media type being disambiguated.</param>
    /// <param name="action">The origin action a "yes" must run (JF-1001); the
    /// default keeps the action key absent, the play-ask wire shape.</param>
    /// <returns>The session-attributes dictionary.</returns>
    internal static Dictionary<string, object> CreateDisambiguationAttrs(
        List<DisambiguationHelper.MatchInfo> matches,
        int index,
        string type,
        string action = DisambiguationHelper.ActionPlay)
        => DisambiguationHelper.BuildAttributes(matches, index, type, action);

    /// <summary>
    /// JF-562/JF-564: a context whose AudioPlayer carries the given stream token on a
    /// PLAYING device (the token-vs-ledger displacement shape the transport suites
    /// exercise; previously one private copy per suite). JF-315 batch 5: the player
    /// activity is parameterizable (the IsActivelyPlaying theory pins every activity
    /// state) and the token nullable (activity-only shapes).
    /// </summary>
    internal static Context CreateContextWithToken(string? token, string deviceId = "test-device", string playerActivity = "PLAYING")
    {
        var context = CreateTestContext(deviceId);
        context.AudioPlayer = new PlaybackState
        {
            Token = token,
            OffsetInMilliseconds = 90_000,
            PlayerActivity = playerActivity
        };
        return context;
    }

    /// <summary>
    /// JF-562/JF-564: asserts the response carries NO AudioPlayer.Play directive (the
    /// honest-refusal shape; a mid-video audio launch is the JF-564 bug class).
    /// </summary>
    internal static void AssertNoAudioPlayDirective(SkillResponse response)
        => Assert.DoesNotContain(
            response.Response.Directives ?? new List<IDirective>(),
            d => d is AudioPlayerPlayDirective);

    /// <summary>
    /// The kana album suites' ONE album fixture (hoisted on the third identical
    /// private copy, JF-776): a MusicAlbum plus its single track, for pairing
    /// with <see cref="HandlerTestFixture.SetupExactMissWithFuzzyAlbums"/> and
    /// <see cref="HandlerTestFixture.SetupAlbumTracks"/>.
    /// </summary>
    internal static (MediaBrowser.Controller.Entities.Audio.MusicAlbum Album, List<BaseItem> Tracks) MakeAlbum(string name)
    {
        var album = new MediaBrowser.Controller.Entities.Audio.MusicAlbum { Name = name, Id = Guid.NewGuid() };
        var tracks = new List<BaseItem> { new MediaBrowser.Controller.Entities.Audio.Audio { Name = $"{name} track 1", Id = Guid.NewGuid(), ParentId = album.Id } };
        return (album, tracks);
    }

    /// <summary>
    /// The playlist-surface suites' acceptance assertion (hoisted on the second
    /// copy, JF-776, because it is the load-bearing convention): the Folder
    /// stand-ins resolve no tracks (GetManageableItems is DB-coupled in the unit
    /// host), so an ACCEPTED match surfaces the session-ending PlaylistEmpty
    /// Tell, reachable only past every acceptance point.
    /// </summary>
    internal static void AssertPlaylistAccepted(SkillResponse response, string locale, string romanizedQuery)
    {
        AssertNoAudioPlayDirective(response);
        Assert.True(response.Response.ShouldEndSession == true, "an accepted match with unresolvable tracks ends in the PlaylistEmpty Tell");
        string speech = GetSpeechText(response);
        Assert.Contains(ResponseStrings.Get("PlaylistEmpty", locale), speech, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ResponseStrings.Get("NotFoundPlaylist", locale, romanizedQuery), speech, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The playlist-surface suites' refusal assertion (hoisted with
    /// <see cref="AssertPlaylistAccepted"/>, JF-776): the honest outcome is the
    /// session-ending NotFoundPlaylist Tell and the bait's name is never spoken.
    /// </summary>
    internal static void AssertPlaylistRefusedAsNotFound(SkillResponse response, string locale, string romanizedQuery, string baitName)
    {
        AssertNoAudioPlayDirective(response);
        Assert.True(response.Response.ShouldEndSession == true, "the honest outcome is the playlist not-found Tell");
        string speech = GetSpeechText(response);
        Assert.Contains(ResponseStrings.Get("NotFoundPlaylist", locale, romanizedQuery), speech, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(baitName, speech, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The VideoApp pause/cancel Tell assertion (hoisted at JF-868, when the same
    /// 4-line block had just been re-edited six times across the JF-858 and JF-868
    /// sweeps): the video-stopped line is spoken, the session ends as a Tell, the
    /// AudioPlayer.Stop directive is kept, and no AudioPlayer.Play may leave.
    /// </summary>
    internal static void AssertVideoStoppedTell(SkillResponse response)
        => AssertStoppedByVoiceTell(response, "VideoStoppedByVoice");

    /// <summary>
    /// The audiobook branch of the VideoApp pause/cancel Tell (JF-870): the
    /// book-stopped line is spoken, the video line is NOT, and the rest of the
    /// <see cref="AssertVideoStoppedTell"/> invariants hold unchanged.
    /// </summary>
    internal static void AssertBookStoppedTell(SkillResponse response)
        => AssertStoppedByVoiceTell(response, "BookStoppedByVoice", "VideoStoppedByVoice");

    /// <summary>
    /// The seek-mode music branch of the VideoApp pause/cancel Tell (JF-871/JF-872):
    /// the music-stopped line is spoken, the video line is NOT, and the rest of the
    /// <see cref="AssertVideoStoppedTell"/> invariants hold unchanged.
    /// </summary>
    internal static void AssertMusicStoppedTell(SkillResponse response)
        => AssertStoppedByVoiceTell(response, "MusicStoppedByVoice", "VideoStoppedByVoice");

    /// <summary>
    /// The shared core of the per-medium stopped-Tell entry points above (the
    /// JF-870 parameterization, so the response-shape invariants live once and
    /// a future shape change does not re-edit them per medium): the medium's
    /// stopped line is spoken (and the forbidden line, when given, is not), the
    /// session ends as a Tell, the AudioPlayer.Stop directive is kept, and no
    /// AudioPlayer.Play may leave.
    /// </summary>
    private static void AssertStoppedByVoiceTell(SkillResponse response, string lineKey, string? forbiddenLineKey = null)
    {
        string speech = GetSpeechText(response);
        Assert.Contains(ResponseStrings.Get(lineKey, "en-US"), speech, StringComparison.OrdinalIgnoreCase);
        if (forbiddenLineKey is not null)
        {
            Assert.DoesNotContain(ResponseStrings.Get(forbiddenLineKey, "en-US"), speech, StringComparison.OrdinalIgnoreCase);
        }

        Assert.True(response.Response.ShouldEndSession == true, "the VideoApp pause/cancel response ends the session");
        AssertHasAudioPlayerStopDirective(response);
        AssertNoAudioPlayDirective(response);
    }

    /// <summary>
    /// The always-NotFound <see cref="AlbumPlayService.FuzzyMissHandler"/> stub
    /// the AlbumPlayService unit suites inject (JF-776: was the same discard
    /// lambda in three files, re-edited once already for the delegate's
    /// speechSelector parameter; one shared definition stops the next
    /// signature change costing another N-file sweep).
    /// </summary>
    internal static AlbumPlayService.FuzzyMissHandler FuzzyMissNotFound { get; } =
        (_, _, _, _, _, _, _, _, _) => Task.FromResult((BaseHandler.FuzzyMissOutcome.NotFound, (SkillResponse?)null));

    /// <summary>
    /// JF-420.2/JF-707: the stored-state contract of a multi-artist ask: the
    /// FULL resolved list (ids and names in rank order, winner first, the
    /// entry a plain "yes" plays), type artist, cursor 0. The ask's SPOKEN
    /// prompt names only the top
    /// <see cref="DisambiguationHelper.MultipleArtistsSpeakCap"/> matches
    /// while this state keeps every match (the yes/no cycling walks the full
    /// list); <see cref="AssertMultiArtistAsk"/> composes this contract with
    /// the cap-aware speech asserts.
    /// </summary>
    internal static void AssertStoredArtistMatches(SkillResponse response, params BaseItem[] expected)
    {
        var state = DisambiguationHelper.ReadState(response.SessionAttributes);
        Assert.NotNull(state);
        Assert.Equal(expected.Select(a => a.Id.ToString()), state!.Value.Matches.Select(m => m.Id));
        Assert.Equal(expected.Select(a => a.Name), state.Value.Matches.Select(m => m.Name));
        Assert.Equal(DisambiguationHelper.MediaTypeArtist, state.Value.MediaType);
        Assert.Equal(0, state.Value.Index);
    }

    /// <summary>
    /// JF-690: asserts a response carries NO disambiguation session state (the
    /// complement of <see cref="AssertMultiArtistAsk"/>; hoisted from the
    /// twin private copies in both MusicianMultiValueEr suites, which had
    /// drifted to different key subsets). Checks both state keys: the primary
    /// match list and the type marker.
    /// </summary>
    internal static void AssertNoDisambiguationState(SkillResponse response)
    {
        Assert.Null(response.SessionAttributes?.GetValueOrDefault(DisambiguationHelper.AttrMatches));
        Assert.Null(response.SessionAttributes?.GetValueOrDefault(DisambiguationHelper.AttrType));
    }

    /// <summary>
    /// JF-690/JF-707: the ONE oracle for the multi-artist disambiguation ask
    /// (hoisted from the twin private copies in both MusicianMultiValueEr
    /// suites): open session, no play directive, the stored FULL resolved list
    /// via <see cref="AssertStoredArtistMatches"/>, and CAP-AWARE speech
    /// asserts: the top <see cref="DisambiguationHelper.MultipleArtistsSpeakCap"/>
    /// candidates must be spoken, every candidate beyond the cap must NOT be
    /// (JF-707), so a leg with more than three expected artists pins the
    /// capped breath instead of failing on correct behavior. Beware substring
    /// fixtures: a tail name contained in a spoken head name would trip the
    /// DoesNotContain pass.
    /// </summary>
    internal static void AssertMultiArtistAsk(SkillResponse response, params BaseItem[] expected)
    {
        AssertSessionOpen(response, "the ask keeps the session open");
        Assert.Null(GetPlayDirective(response));
        AssertStoredArtistMatches(response, expected);
        string speech = GetSpeechText(response);
        foreach (BaseItem artist in expected.Take(DisambiguationHelper.MultipleArtistsSpeakCap))
        {
            Assert.Contains(artist.Name, speech, StringComparison.OrdinalIgnoreCase);
        }

        foreach (BaseItem artist in expected.Skip(DisambiguationHelper.MultipleArtistsSpeakCap))
        {
            Assert.DoesNotContain(artist.Name, speech, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// JF-687/JF-693: the ONE oracle for the empty-StreamTokenSecret refusal Tell:
    /// no playback directive of either kind (the production predicate), the response
    /// is a session-ending Tell, and the speech is the localized
    /// <c>StreamTokenNotConfigured</c> string (hoisted from the builder suite when
    /// the JF-693 handler pins started re-inlining it; the en-US flavor is the
    /// default-locale call).
    /// </summary>
    internal static void AssertStreamTokenRefusalTell(SkillResponse response, string locale = "en-US")
    {
        Assert.False(
            PlaybackLaunchBuilder.HasLaunchDirective(response),
            "a refused launch must not deliver any playback directive");
        Assert.True(response.Response.ShouldEndSession, "the configuration answer is a Tell");
        var speech = Assert.IsType<PlainTextOutputSpeech>(response.Response.OutputSpeech);
        Assert.Equal(ResponseStrings.Get("StreamTokenNotConfigured", locale), speech.Text);
    }

    /// <summary>
    /// JF-564: asserts the response carries the AudioPlayer.Stop directive (the
    /// audio-stop invariant every pause/stop/cancel path must keep).
    /// </summary>
    internal static void AssertHasAudioPlayerStopDirective(SkillResponse response)
    {
        Assert.NotNull(response.Response.Directives);
        Assert.Contains(response.Response.Directives, d => d is StopDirective);
    }

    /// <summary>
    /// The speech text of a response whose OutputSpeech may legitimately be null (a
    /// silent AudioPlayer start): null means no speech at all, which is exactly what
    /// the announce-off tests want to prove. SSML announcements count as speech: the
    /// markup is stripped so content assertions see the spoken words.
    /// </summary>
    internal static string? GetSpeechTextOrNull(SkillResponse response)
        => response.Response?.OutputSpeech switch
        {
            PlainTextOutputSpeech plain => plain.Text,
            SsmlOutputSpeech ssml => GetSpeechText(response),
            _ => null,
        };

    /// <summary>
    /// JF-358/JF-667 shared pin: Jellyfin initializes MediaTypes to an empty array,
    /// so the contract is "no MediaTypes filter", not the field's exact null/empty
    /// shape.
    /// </summary>
    internal static void AssertNoMediaTypesFilter(InternalItemsQuery query, string what)
        => Assert.True(
            query.MediaTypes == null || query.MediaTypes.Length == 0,
            $"{what} must not filter via MediaTypes (JF-358/JF-667)");

    /// <summary>
    /// Extract speech text from a SkillResponse, handling both plain text and SSML output.
    /// Strips SSML markup for content assertions.
    /// </summary>
    internal static string GetSpeechText(SkillResponse response)
    {
        if (response.Response.OutputSpeech is SsmlOutputSpeech ssml)
        {
            string raw = ssml.Ssml;
            raw = raw.Replace("<speak>", string.Empty).Replace("</speak>", string.Empty);
            raw = Regex.Replace(raw, "<break[^>]*>", " ");
            raw = Regex.Replace(raw, "<say-as[^>]*>", string.Empty);
            raw = raw.Replace("</say-as>", string.Empty);
            raw = Regex.Replace(raw, "<prosody[^>]*>", string.Empty);
            raw = raw.Replace("</prosody>", string.Empty);
            raw = Regex.Replace(raw, "<w[^>]*>", string.Empty);
            raw = raw.Replace("</w>", string.Empty);
            raw = Regex.Replace(raw, @"\s+", " ").Trim();
            return raw;
        }

        var speech = global::Xunit.Assert.IsType<PlainTextOutputSpeech>(response.Response.OutputSpeech);
        return speech.Text;
    }

    /// <summary>
    /// Asserts that the response keeps the session open (ShouldEndSession is explicitly false).
    /// This is more precise than checking null || false — ResponseBuilder.Ask() always sets false.
    /// </summary>
    internal static void AssertSessionOpen(SkillResponse response, string message = "Session should remain open")
    {
        global::Xunit.Assert.NotNull(response);
        global::Xunit.Assert.False(response.Response.ShouldEndSession ?? true, message);
    }

    /// <summary>
    /// Asserts the elicit-response shape (JF-549/JF-550): open session, a
    /// Dialog.ElicitSlot directive targeting the given slot of the given intent,
    /// and a reprompt. The one shared assertion for every dead-mic sweep pin
    /// (was eight per-file copies).
    /// </summary>
    internal static void AssertElicitsSlot(SkillResponse response, string slotToElicit, string intentName, IEnumerable<string>? expectedSlotSet = null)
    {
        AssertSessionOpen(response, "a question must keep the session open or the mic never listens");
        global::Xunit.Assert.NotNull(response.Response.Reprompt);
        var elicit = response.Response.Directives?.FirstOrDefault(d => d.Type == "Dialog.ElicitSlot")
            as Jellyfin.Plugin.AlexaSkill.Alexa.Directive.ElicitSlotDirective;
        global::Xunit.Assert.NotNull(elicit);
        global::Xunit.Assert.Equal(slotToElicit, elicit!.SlotToElicit);
        global::Xunit.Assert.Equal(intentName, elicit.UpdatedIntent.Name);
        if (expectedSlotSet != null)
        {
            // JF-612 review: the updatedIntent slot set is the live mirror of the
            // allSlotNames the Phase 8 checker validates; a drift between them
            // must fail here, not only in CI.
            var actual = elicit.UpdatedIntent.Slots?.Keys.ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>();
            global::Xunit.Assert.Equal(expectedSlotSet.ToHashSet(StringComparer.Ordinal), actual);
        }
    }

    /// <summary>
    /// Asserts that a locale's ledger row is a CLEAN catalog-sync success
    /// authored by the GET-modify-PUT writer (JF-495 source label, SUCCEEDED
    /// build, no canary error) and returns the row so a pin can chain
    /// site-specific extras (e.g. Caveat=None) without re-fetching. The
    /// shared bundle for the catalog-sync suite (extracted at the fourth
    /// verbatim site by JF-703, the JF-692 zero-assert-diff mandate: the
    /// pre-existing call sites keep exactly the asserts they had). Known
    /// remaining PARTIAL sites, deliberately unconverted for that same
    /// mandate (converting them would ADD asserts, a strengthening to be made
    /// deliberately, not as a ride-along): LibrarySyncServiceLegIsolationTests
    /// carries two blocks that assert SUCCEEDED with a differing field set
    /// and no Source label.
    /// </summary>
    internal static LocaleModelStatus AssertCatalogSyncLedgerSucceeded(string locale)
    {
        var ledger = Plugin.Instance!.Configuration.GetLocaleModelStatus(locale);
        Assert.NotNull(ledger);
        Assert.Equal(Jellyfin.Plugin.AlexaSkill.Alexa.Catalog.LibrarySyncService.CatalogSyncLedgerSource, ledger!.Source);
        Assert.Equal("SUCCEEDED", ledger.Status);
        Assert.Null(ledger.Error);
        return ledger;
    }

    /// <summary>
    /// Ensures a real Plugin instance exists (funnel/controller tests that read
    /// Plugin.Instance.Configuration deep inside the request path). Thin wrapper
    /// over <see cref="EnsurePluginInstance"/>: the construction block has ONE
    /// owner; this only pins the ServerAddress the funnel's session lookup reads.
    /// </summary>
    internal static void EnsureRealPlugin()
        => EnsurePluginInstance(
            new PluginConfiguration(),
            LoggerFactory.Create(b => { }),
            c => c.ServerAddress = "http://localhost:8096",
            "alexa-skill-test");

    /// <summary>
    /// Mints <c>&lt;suffix&gt;-&lt;guid&gt;</c> under the temp path, creates it, and
    /// registers it with PluginTempDirCleanup for deletion at process exit
    /// (JF-453/JF-486). Test code minting GUID temp dirs MUST go through this
    /// helper so the Register call cannot be forgotten.
    /// </summary>
    internal static string CreateRegisteredTempDir(string suffix)
    {
        var dir = Path.Combine(Path.GetTempPath(), suffix + "-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        PluginTempDirCleanup.Shared.Register(dir);
        return dir;
    }

    /// <summary>
    /// A real <see cref="AudiobookPositionTracker"/> on a registered temp dir (the class
    /// is sealed, so tests use the real thing). Disposal: via
    /// <see cref="SwapPluginPositionTracker"/> when the tracker is swapped onto the
    /// plugin (the scope owns it), or manually (Dispose in a finally) when used
    /// off-plugin; the swap scope disposes ONLY swapped-in instances.
    /// </summary>
    internal static AudiobookPositionTracker CreatePositionTracker(string nameSuffix)
        => new(
            CreateRegisteredTempDir(nameSuffix + "-abt"),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AudiobookPositionTracker>.Instance);

    /// <summary>
    /// JF-540: the ONE DeviceQueueManager factory on its own registered temp dir
    /// (<paramref name="nameSuffix"/> + "-dq"). The ctor loads every queue_*.json in
    /// its data dir, so a shared root makes each fixture cross-load (and
    /// <c>PersistAll</c> rewrite) the whole accumulating pool at every teardown; the
    /// registered dir sweeps at process exit. Disposal stays the caller's belt (the
    /// 2s debounce teardown, JF-535).
    /// </summary>
    internal static DeviceQueueManager CreateDeviceQueueManager(
        string nameSuffix,
        ILogger<DeviceQueueManager>? logger = null)
        => new DeviceQueueManager(
            CreateRegisteredTempDir(nameSuffix + "-dq"),
            logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<DeviceQueueManager>.Instance);

    /// <summary>
    /// JF-624 item 3: composes the APL tap handler with its two delegate handlers
    /// (real stateless instances over the caller's own mocks), the one factory for
    /// every construction site so a delegate-handler ctor change lands in one
    /// place. The delegates share the caller's queue manager so tap-driven plays
    /// land in the same per-test queue the assertions read.
    /// </summary>
    internal static AplUserEventHandler CreateAplTapHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        DeviceQueueManager queueManager,
        ILoggerFactory loggerFactory,
        IChapterManager? chapterManager = null,
        ITVSeriesManager? tvSeriesManager = null)
    {
        // The delegates share the caller's queue manager so tap-driven plays
        // land in the same per-test queue the assertions read; the phase-5
        // cast relauncher gets the same shared queue through its four play
        // entries plus a locally built dispatcher (its library manager is the
        // caller's, its target list empty: the tap tests that exercise the
        // relaunch build their own with a recording target).
        var sharedPlaySong = new PlaySongIntentHandler(
            sessionManager, config, libraryManager, userManager, userDataManager, loggerFactory, queueManager: queueManager);
        var castRelauncher = new Jellyfin.Plugin.AlexaSkill.Alexa.Cast.CastPendingPlayRelauncher(
            new Jellyfin.Plugin.AlexaSkill.Alexa.Cast.CastDispatcher(
                Array.Empty<Jellyfin.Plugin.AlexaSkill.Alexa.Cast.ICastTarget>(),
                libraryManager,
                queueManager,
                userManager,
                loggerFactory.CreateLogger<Jellyfin.Plugin.AlexaSkill.Alexa.Cast.CastDispatcher>()),
            sharedPlaySong,
            new PlayAlbumIntentHandler(
                sessionManager, config, libraryManager, userManager, userDataManager, loggerFactory, sharedPlaySong, queueManager),
            new PlayArtistSongsIntentHandler(
                sessionManager, config, libraryManager, userManager, userDataManager, loggerFactory, queueManager: queueManager),
            new PlayMoodMusicIntentHandler(
                sessionManager, config, libraryManager, userManager, userDataManager, loggerFactory, queueManager: queueManager));
        return new AplUserEventHandler(
            sessionManager,
            config,
            libraryManager,
            userManager,
            userDataManager,
            queueManager,
            loggerFactory,
            new YesIntentHandler(
                sessionManager, config, libraryManager, userManager, userDataManager, loggerFactory, queueManager),
            new FindSongIntentHandler(
                sessionManager, config, libraryManager, userManager, userDataManager, loggerFactory),
            new GoToChapterIntentHandler(
                sessionManager, config, libraryManager, chapterManager ?? Mock.Of<IChapterManager>(), loggerFactory),
            new PlayEpisodeIntentHandler(
                sessionManager, config, libraryManager, userManager, userDataManager, tvSeriesManager ?? Mock.Of<ITVSeriesManager>(), loggerFactory,
                new PlaySongIntentHandler(sessionManager, config, libraryManager, userManager, userDataManager, loggerFactory)),
            castRelauncher);
    }

    /// <summary>
    /// JF-789: backdates a device's last-played freshness stamp to the days-old
    /// shape for the ledger-recency proofs (<c>RecordLastPlayed</c> always stamps
    /// now, and the public DTO setter is the one backdating handle).
    /// </summary>
    internal static void BackdateLastPlayedStamp(DeviceQueueManager queue, string deviceId, TimeSpan age)
        => queue.GetQueue(deviceId)!.LastPlayedWrittenAt = DateTime.UtcNow - age;

    /// <summary>
    /// JF-630: the ONE Plugin.Instance.DeviceQueueManager swap scope (was four
    /// suite-level capture/assign/restore/dispose copies plus two method-level
    /// swap-to-null pairs). Contract lives on the shared core
    /// <see cref="PluginInstanceSwap{T}"/>: restore-before-dispose, scope-owned
    /// disposal, and restore-previous honestly covers the former swap-to-null sites
    /// (the test host's plugin instance is minted per test class and only
    /// SkillStartup, which never runs here, assigns the manager, so the captured
    /// previous value IS null there).
    /// </summary>
    internal static IDisposable SwapPluginQueueManager(DeviceQueueManager manager)
        => new PluginInstanceSwap<DeviceQueueManager>(
            manager, p => p.DeviceQueueManager, (p, v) => p.DeviceQueueManager = v);

    /// <summary>
    /// JF-627: the ONE per-test Plugin.Instance ledger scope (the
    /// EnsurePluginInstance + <see cref="SwapPluginQueueManager"/> + ResetInstance
    /// ceremony the resolver-fallback tests need; hoisted on the third identical
    /// copy, the JF-713 convention). Ensures the plugin instance (flag sync
    /// intentionally inert: the ledger tests read no configuration), installs the
    /// given ledger as the plugin's DeviceQueueManager, and on Dispose tears the
    /// swap down then restores the NULL-INSTANCE baseline the PluginTestBase
    /// classes start from, so ledger-off pins in the same class stay hermetic
    /// regardless of test order.
    /// </summary>
    internal static IDisposable SwapPluginLedgerScope(
        PluginConfiguration config,
        ILoggerFactory loggerFactory,
        DeviceQueueManager ledger,
        string tempDirSuffix)
    {
        EnsurePluginInstance(config, loggerFactory, c => { }, tempDirSuffix);
        IDisposable swap = SwapPluginQueueManager(ledger);
        return new ResetInstanceOnDispose(swap);
    }

    /// <summary>The Dispose chain behind <see cref="SwapPluginLedgerScope"/>:
    /// swap teardown first, then the null-instance baseline restore.</summary>
    private sealed class ResetInstanceOnDispose : IDisposable
    {
        private readonly IDisposable _inner;

        internal ResetInstanceOnDispose(IDisposable inner) => _inner = inner;

        public void Dispose()
        {
            try
            {
                _inner.Dispose();
            }
            finally
            {
                Plugin.ResetInstance();
            }
        }
    }

    /// <summary>
    /// JF-633: the ONE Plugin.Instance.AudiobookPositionTracker swap scope (was ten
    /// method-level assign / restore-null / dispose finallys). Same shared-core
    /// contract as <see cref="SwapPluginQueueManager"/>: restore-before-dispose and
    /// scope-owned tracker disposal (the persist debounce teardown), with
    /// restore-previous honestly covering the former restore-to-null sites (only
    /// SkillStartup.StartAsync, which never runs in the test host, assigns the
    /// tracker in production, so the captured previous value IS null here too).
    /// </summary>
    internal static IDisposable SwapPluginPositionTracker(AudiobookPositionTracker tracker)
        => new PluginInstanceSwap<AudiobookPositionTracker>(
            tracker, p => p.AudiobookPositionTracker, (p, v) => p.AudiobookPositionTracker = v);

    /// <summary>
    /// Warms a position tracker to an arbitrary point into the collection and
    /// swaps it onto the plugin instance; dispose the returned scope. The
    /// generalized core of <see cref="WarmTrackerFiveMinutesIn"/>, added at
    /// JF-804: the beyond-the-page tracker pin needs a position deeper than the
    /// shared five-minute warm-up. The segment count is seconds/10 + 1 so the
    /// conservative high-water minus one reads back <paramref name="position"/>
    /// FLOORED TO THE 10s SEGMENT GRID (pass a multiple of 10 seconds for an
    /// exact read; 5135s reads back 5130s).
    /// </summary>
    internal static IDisposable WarmTrackerAt(Guid collectionId, TimeSpan position, string nameSuffix)
    {
        var tracker = CreatePositionTracker(nameSuffix);
        int segments = (int)(position.TotalSeconds / 10) + 1;
        for (int seg = 1; seg <= segments; seg++)
        {
            tracker.RecordSegment(collectionId.ToString(), seg);
        }

        return SwapPluginPositionTracker(tracker);
    }

    /// <summary>
    /// Warms a position tracker to 5 minutes into the collection (31 segments
    /// recorded; the conservative high-water minus one lands 300s) and swaps it
    /// onto the plugin instance; dispose the returned scope. The shared warm-up
    /// of the JF-625/JF-796/JF-805 criterion-3 pins (hoisted from
    /// AlbumAnnounceVehicleTests at JF-805, the CreateSong convention on the
    /// second identical private copy).
    /// </summary>
    internal static IDisposable WarmTrackerFiveMinutesIn(Guid collectionId, string nameSuffix)
        => WarmTrackerAt(collectionId, TimeSpan.FromMinutes(5), nameSuffix);

    /// <summary>
    /// The ONE BaseItem statics stub scope (JF-713 hoist, the CreateSong
    /// convention on the third identical private construction): the playlist
    /// suites' visibility filter and linked-child resolution walk the STATIC
    /// <c>BaseItem.LibraryManager</c>/<c>BaseItem.Logger</c>, unset in the
    /// unit-test host. Wires <paramref name="libraryManagerMock"/>'s
    /// GetCollectionFolders to empty, installs the mock plus a null logger, and
    /// restores both previous values on Dispose. The suite runs sequentially
    /// (the "[Collection(\"Plugin\")]" classes), so the transient static mutation
    /// cannot race. Former per-file twins: PlayPlaylistIntentHandlerTests,
    /// KanaOriginPlaylistSurfaceTests, AlbumPlayServicePlaylistShuffleTests.
    /// </summary>
    internal static IDisposable StubBaseItemStatics(Mock<ILibraryManager> libraryManagerMock)
    {
        ILibraryManager? prevLibraryManager = BaseItem.LibraryManager;
        ILogger<BaseItem>? prevLogger = BaseItem.Logger;

        libraryManagerMock.Setup(l => l.GetCollectionFolders(It.IsAny<BaseItem>()))
            .Returns(new List<Folder>());
        BaseItem.LibraryManager = libraryManagerMock.Object;
        BaseItem.Logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<BaseItem>.Instance;

        return new RestoreBaseItemStatics(prevLibraryManager, prevLogger);
    }

    private sealed class RestoreBaseItemStatics : IDisposable
    {
        private readonly ILibraryManager? _libraryManager;
        private readonly ILogger<BaseItem>? _logger;

        internal RestoreBaseItemStatics(ILibraryManager? libraryManager, ILogger<BaseItem>? logger)
        {
            _libraryManager = libraryManager;
            _logger = logger;
        }

        public void Dispose()
        {
            BaseItem.LibraryManager = _libraryManager;
            BaseItem.Logger = _logger;
        }
    }

    /// <summary>
    /// Swaps the plugin's LIVE <see cref="Plugin.Configuration"/> object for the
    /// duration of a test scope, restoring the previous one on Dispose (the
    /// JF-630 swap-scope family, hoisted here on its second per-class copy by the
    /// JF-1005 uniform live-read round: the per-user resolvers and other
    /// config-reading paths resolve (Plugin.Instance?.Configuration ?? captured)
    /// at CALL time, so a test driving a resolver's global default through the
    /// live path swaps the configuration object here rather than hand-rolling
    /// reflection per test class). The swap goes through reflection because the
    /// property's setter is protected outside the plugin assembly, and
    /// deliberately NOT through UpdateConfiguration (which fires the
    /// ConfigurationChanged handlers and serializes). Unlike
    /// <see cref="PluginInstanceSwap{T}"/> the previous value is NOT required to
    /// be null (EnsurePluginInstance legitimately installs a configuration) and
    /// nothing is disposed.
    /// </summary>
    internal static IDisposable SwapPluginConfiguration(Configuration.PluginConfiguration configuration)
    {
        Plugin plugin = Plugin.Instance!;
        var previous = plugin.Configuration;
        typeof(Plugin).GetProperty(nameof(Plugin.Configuration))!.SetValue(plugin, configuration);
        // Restore through the CAPTURED plugin (not Plugin.Instance at Dispose
        // time): anything inside the scope that resets or replaces the instance
        // would otherwise land the restore on the wrong target or throw.
        return new RestoreScope(() => typeof(Plugin).GetProperty(nameof(Plugin.Configuration))!.SetValue(plugin, previous));
    }

    /// <summary>A trivial restore-only scope (no disposal, no null-previous contract).</summary>
    private sealed class RestoreScope : IDisposable
    {
        private readonly Action _restore;
        private bool _restored;

        internal RestoreScope(Action restore) => _restore = restore;

        public void Dispose()
        {
            if (!_restored)
            {
                _restored = true;
                _restore();
            }
        }
    }

    /// <summary>
    /// The ONE Plugin.Instance swap core behind <see cref="SwapPluginQueueManager"/>
    /// and <see cref="SwapPluginPositionTracker"/> (JF-633: the ordering invariant
    /// lives in exactly one place, not one hand-copied scope class per property).
    /// Captures the previous value via <paramref name="get"/>, assigns
    /// <paramref name="swappedIn"/> via <paramref name="assign"/>, and on Dispose
    /// restores the captured previous value BEFORE disposing the swapped-in instance
    /// (nothing may read a disposed instance through the plugin). The scope owns the
    /// swapped-in instance's disposal: pass one whose lifetime ends with the scope
    /// (every site creates a fresh one for exactly this shape).
    /// </summary>
    private sealed class PluginInstanceSwap<T> : IDisposable
        where T : class, IDisposable
    {
        private readonly Action<Plugin, T?> _assign;
        private readonly T? _previous;
        private readonly T _swappedIn;

        internal PluginInstanceSwap(T swappedIn, Func<Plugin, T?> get, Action<Plugin, T?> assign)
        {
            // Loud by design (the JF-630 review's call): a swap issued before
            // EnsurePluginInstance must THROW, not silently skip the assign while
            // Dispose still disposes the instance (a green test never exercising the
            // swapped value). Every call site runs EnsurePluginInstance first.
            Plugin plugin = Plugin.Instance!;
            _previous = get(plugin);
            _swappedIn = swappedIn;
            _assign = assign;

            // The restore contract's assumption made LOUD (the JF-633 review): every
            // swap site starts from a null previous (SkillStartup, the only production
            // assigner, never runs in the test host). A future test that installs one
            // of these properties without this scope would make the NEXT swap capture
            // it as previous and re-install it at teardown, possibly disposed; this
            // assertion fires at the moment that first happens instead.
            if (_previous is not null)
            {
                throw new InvalidOperationException(
                    $"Plugin.Instance already holds a {_previous.GetType().Name} (a non-swap assignment leaked). The swap scopes assume a null previous; assign via the swap helpers only.");
            }

            assign(plugin, swappedIn);
        }

        public void Dispose()
        {
            // The dispose is guaranteed even when the restore throws (the JF-633
            // review: a null Instance at teardown previously skipped it, leaking the
            // armed persist debounce the scope exists to tear down).
            try
            {
                _assign(Plugin.Instance!, _previous);
            }
            finally
            {
                _swappedIn.Dispose();
            }
        }
    }

    /// <summary>
    /// The SANCTIONED EXCEPTION to the swap core (JF-527 harness,
    /// EventHandlerTests.RecordPreviousPlayOnHarnessDevice): that site deliberately
    /// assigns and disposes a manager in place, leaving the disposed-but-readable
    /// instance attached for the handler under test. It must NOT convert to the
    /// swap scopes (restore-before-dispose would unplug it before the handler
    /// reads); any new swap call in its class will trip the null-previous
    /// assertion above, pointing here.
    /// </summary>

    /// <summary>
    /// Sets Plugin.Instance with the provided configuration so IfFeatureDisabled
    /// can read from Plugin.Instance.Configuration. When the instance already exists,
    /// only the specific flag is synced via <paramref name="syncFlag"/>. The temp
    /// dir minted for the mocked paths is registered with PluginTempDirCleanup for
    /// deletion at process exit (JF-453).
    /// </summary>
    internal static void EnsurePluginInstance(
        PluginConfiguration config,
        ILoggerFactory loggerFactory,
        Action<PluginConfiguration> syncFlag,
        string tempDirSuffix)
    {
        if (Plugin.Instance != null)
        {
            syncFlag(Plugin.Instance.Configuration);
            return;
        }

        var tmpDir = CreateRegisteredTempDir(tempDirSuffix);

        var appPaths = new Mock<IApplicationPaths>();
        appPaths.Setup(p => p.PluginsPath).Returns(tmpDir);
        appPaths.Setup(p => p.PluginConfigurationsPath).Returns(tmpDir);
        appPaths.Setup(p => p.DataPath).Returns(tmpDir);
        appPaths.Setup(p => p.CachePath).Returns(tmpDir);
        appPaths.Setup(p => p.LogDirectoryPath).Returns(tmpDir);
        appPaths.Setup(p => p.ConfigurationDirectoryPath).Returns(tmpDir);
        appPaths.Setup(p => p.SystemConfigurationFilePath).Returns(Path.Combine(tmpDir, "system.xml"));
        appPaths.Setup(p => p.ProgramDataPath).Returns(tmpDir);
        appPaths.Setup(p => p.ProgramSystemPath).Returns(tmpDir);
        appPaths.Setup(p => p.TempDirectory).Returns(tmpDir);
        appPaths.Setup(p => p.VirtualDataPath).Returns(tmpDir);

        var xmlSerializer = new Mock<IXmlSerializer>();
        xmlSerializer
            .Setup(x => x.DeserializeFromFile(typeof(PluginConfiguration), It.IsAny<string>()))
            .Returns(config);

        var userManager = new Mock<IUserManager>();

        var plugin = new Plugin(
            appPaths.Object,
            xmlSerializer.Object,
            loggerFactory,
            userManager.Object);

        // The serializer mock the shared plugin instance persists through
        // (JF-724 gate-marker round 2 F3): recorded at construction, so any
        // test in the collection can prove a REAL SaveConfiguration reached
        // the framework serializer (BasePluginOfT delegates to the injected
        // IXmlSerializer, which in this seam is this mock).
        ConfigSerializerMock = xmlSerializer;

        plugin.Configuration.ServerAddress = "http://localhost:8096";
    }

    /// <summary>The Moq serializer the shared plugin instance was constructed
    /// with (set by <see cref="EnsurePluginInstance"/> on first construction);
    /// read-only surface for pins that assert a save really ran. Moq records
    /// invocations without any Setup, so reading
    /// <c>ConfigSerializerMock.Invocations</c> observes every SerializeToFile
    /// the plugin performed, across the whole collection run.</summary>
    internal static Mock<IXmlSerializer>? ConfigSerializerMock { get; private set; }

    /// <summary>
    /// Polls <paramref name="condition"/> until it returns true or the timeout
    /// elapses (JF-419.3: shared by the index services' timing tests instead of
    /// duplicating the deadline/while loop).
    /// </summary>
    /// <returns>True when the condition was met before the timeout.</returns>
    internal static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null, int pollMs = 25)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(pollMs).ConfigureAwait(false);
        }

        return condition();
    }

    /// <summary>
    /// The ONE hardware Play-button request (PlaybackControllerRequest's request
    /// type is read-only, so it is deserialized from the wire JSON). Was an inline
    /// literal in PauseResumeStateTests and DispatchRoutingTests (JF-433 simplify).
    /// </summary>
    internal static global::Alexa.NET.Request.Type.PlaybackControllerRequest CreatePlayCommand()
    {
        const string json = @"{""requestId"":""test"",""type"":""PlaybackController.PlayCommandIssued"",""timestamp"":""2024-01-01T00:00:00Z"",""locale"":""en-US"",""playbackRequestMethod"":""PLAY""}";
        return Newtonsoft.Json.JsonConvert.DeserializeObject<global::Alexa.NET.Request.Type.PlaybackControllerRequest>(json)!;
    }

    /// <summary>
    /// JF-720: the ONE object-initializer AudioPlayer-event request factory (the
    /// <see cref="CreatePlayCommand"/> convention), hoisted from the five private
    /// per-suite PlaybackNearlyFinished copies (the hoist-on-the-third convention
    /// had long fired) plus the byte-equivalent type-general twin EventHandlerTests
    /// had carried all along (the /simplify reuse round's find; it delegates here
    /// now too). The suites keep their local factory names as one-line delegations
    /// so their scene defaults (the refusal suite's mid-listen offset, the nullable
    /// token) stay where their fixtures read them, with ONE deliberate delta:
    /// PreEnqueueOnStartTests' former copy set RequestId = "test-req", dropped
    /// here because no assertion or exercised production path reads it (RequestId
    /// is consumed only by diagnostics/progressive-response correlation, which
    /// these direct-HandleAsync scenes never run). The type is the raw wire string
    /// (e.g. "AudioPlayer.PlaybackNearlyFinished"), so any AudioPlayer-event suite
    /// can share this. The JSON-deserializing AlexaRequestFactory variant
    /// (PostPlayHandlerTests) is deliberately separate: it populates the
    /// readonly requestId/timestamp/locale fields this initializer shape leaves
    /// null, a different wire shape, not a duplicate.
    /// </summary>
    /// <param name="type">The AudioPlayer event type string.</param>
    /// <param name="token">The stream token; null mints a random GUID (the no-token scenes).</param>
    /// <param name="offsetMs">The reported playback offset in milliseconds.</param>
    /// <returns>The AudioPlayer event request.</returns>
    internal static AudioPlayerRequest CreateAudioPlayerEventRequest(string type, string? token = null, long offsetMs = 0)
        => new()
        {
            Type = type,
            Token = token ?? Guid.NewGuid().ToString(),
            OffsetInMilliseconds = offsetMs
        };

    /// <summary>
    /// The ONE PlaybackNearlyFinished request (hoisted on the third byte-identical
    /// suite copy for the JF-981 suite: ProgressiveQueueTests and
    /// GaplessPlaybackTests carry the same private; the repoint-as-touched policy
    /// applies, no bulk migration). The token is required: every continuation
    /// consumer keys the current item off it or the now-playing item.
    /// </summary>
    /// <param name="token">The currently playing item's stream token.</param>
    /// <returns>The PlaybackNearlyFinished event request.</returns>
    internal static AudioPlayerRequest CreateNearlyFinishedRequest(string token)
        => CreateAudioPlayerEventRequest("AudioPlayer.PlaybackNearlyFinished", token);

    /// <summary>
    /// JF-440: the ONE song-index fake (was duplicated as FakeSongIndex in
    /// PlayArtistSongsIntentHandlerTests and FakeNgramIndex in PlaySongTitleFallbackTests).
    /// Returns the fixed scored set from both stages (no test distinguishes them).
    /// </summary>
    internal sealed class FakeSongIndex : ISongNgramIndex
    {
        private readonly List<(BaseItem Item, double Score)> _results;
        public bool IsReady => true;
        public bool IsDisabled => false;
        public int SongCount => _results.Count;
        public int NgramCount => _results.Count;

        public FakeSongIndex(params (BaseItem Item, double Score)[] results) => _results = results.ToList();

        public List<(BaseItem Item, double Score)> Search(string[] keywordTokens, string locale, Guid[]? topParentIds = null) => _results;
        public List<(BaseItem Item, double Score)> SearchPhonetic(string[] keywordTokens, string locale, Guid[]? topParentIds = null) => _results;
    }

    /// <summary>
    /// The ONE MediaStream factory (JF-520): was a private <c>Stream(...)</c> copy in
    /// the resume suites; the other seam users built <c>new MediaStream {...}</c>
    /// inline to the same shape.
    /// </summary>
    internal static MediaStream TestStream(MediaStreamType type, string codec) => new() { Type = type, Codec = codec };

    /// <summary>
    /// JF-520: the ONE <c>BaseItem.GetMediaStreams()</c> override seam (Episode twin).
    /// Overriding the streams lets wiring tests exercise the REAL codec probe +
    /// routing decision (under the test host there is no statically injected
    /// MediaSourceManager, so a plain item's probe degrades to unknown codec and
    /// keeps the static URL). Was 3 private <c>EpisodeWithStreams</c> copies across
    /// the resume/yes suites; the Movie twin is <see cref="TestMovieWithStreams"/>.
    /// </summary>
    internal sealed class TestEpisodeWithStreams : MediaBrowser.Controller.Entities.TV.Episode
    {
        private readonly List<MediaStream> _streams;

        public TestEpisodeWithStreams(string name, Guid id, params MediaStream[] streams)
        {
            Name = name;
            Id = id;
            _streams = streams.ToList();
        }

        public override IReadOnlyList<MediaStream> GetMediaStreams() => _streams;
    }

    /// <summary>
    /// JF-808: the ONE Folder double whose GetItemList answers from a fixed list,
    /// for tests that drive the production <c>((Folder)item).GetItemList(query)</c>
    /// shape (the YesIntent playlist confirm arm). Overriding the virtual
    /// GetItemsInternal skips the recursive folder machinery
    /// (QueryRecursive/CollapseBoxSetItems), which reads server-injected statics
    /// (BaseItem.ConfigurationManager) the test host does not stub; a real Folder
    /// NREs there instead of reaching the mocked LibraryManager.
    /// </summary>
    internal sealed /// COST OF THE BYPASS (JF-808 gate-marker tail): the override ignores the
    /// InternalItemsQuery entirely - MediaTypes, User visibility, and Recursive are
    /// all dropped - so any pin needing the arm's FILTER semantics (a video-only or
    /// not-visible playlist answering PlaylistEmpty in production) tests the double,
    /// not the arm, and a regression dropping MediaTypes from the production query
    /// is unobservable through this seam. Current pins only need the item list; when
    /// a filter-sensitive pin arrives, extend the double or use the real machinery.
    class TestItemsFolder : Folder
    {
        private readonly IReadOnlyList<BaseItem> _items;

        public TestItemsFolder(string name, Guid id, IReadOnlyList<BaseItem> items)
        {
            Name = name;
            Id = id;
            Tags = Array.Empty<string>();
            _items = items;
        }

        protected override QueryResult<BaseItem> GetItemsInternal(InternalItemsQuery query)
            => new() { Items = _items.ToList(), TotalRecordCount = _items.Count };
    }

    /// <summary>
    /// The ONE AlbumPlayService composition local (the JF-985 hoist on the
    /// fourth identical private construction, the CreateSong convention: the
    /// no-op progressive launch callback, the search/crossMedia collaborators,
    /// the 6s budget, and the FuzzyMissNotFound delegate; the announce-vehicle
    /// suite's capturing variant stays its own). The pre-existing per-suite
    /// privates repoint here as they are touched, no bulk migration.
    /// </summary>
    internal static AlbumPlayService CreateAlbumPlayService(
        PluginConfiguration config,
        ILoggerFactory loggerFactory)
    {
        ILogger logger = loggerFactory.CreateLogger<AlbumPlayService>();
        var launch = new PlaybackLaunchBuilder(config, logger, (_, _, _) => Task.FromResult(false));
        var search = new SearchService(config, logger, requestTimeoutMs: 6000);
        var crossMedia = new CrossMediaFallback(config, logger, launch, requestTimeoutMs: 6000);
        return new AlbumPlayService(
            config, logger, launch, search, crossMedia, requestTimeoutMs: 6000,
            FuzzyMissNotFound);
    }

    /// <summary>
    /// JF-974: the ONE album fixture owner (the SetupPlaylist hoist precedent:
    /// the second copy was the hoist point). A real <see cref="MusicAlbum"/>
    /// with N direct-child <see cref="Audio"/> tracks (ParentId set): GetItemById
    /// answers the byId map (album included), GetItemList serves the MusicAlbum
    /// kind and the Audio kind (the unpaged track fetch and the JF-338 AlbumIds
    /// retry share the Audio matcher), and GetUserById answers the test user.
    /// duplicateFirstTrack appends a DUPLICATE of track 0 to the Audio rows (the
    /// JF-927 first-occurrence dedupe pin's shape). blockedIndexes swaps those
    /// rows for the zero-runtime blocked fixture (the JF-985 residual suite's
    /// shape; ParentId kept so the direct-child contract survives the swap).
    /// Was 2 private copies (AlbumPlayServiceAlbumShuffleTests and
    /// ShufflePlayIntentHandlerTests): the second copy was the hoist point.
    /// </summary>
    internal static (MusicAlbum Album, List<Audio> Tracks) SetupAlbum(
        Mock<ILibraryManager> libraryManagerMock,
        Mock<IUserManager> userManagerMock,
        string name = "thriller",
        int trackCount = 5,
        bool duplicateFirstTrack = false,
        int[]? blockedIndexes = null)
    {
        blockedIndexes ??= Array.Empty<int>();
        var album = new MusicAlbum { Name = name, Id = Guid.NewGuid(), Tags = Array.Empty<string>() };
        var tracks = Enumerable.Range(0, trackCount)
            .Select(i =>
            {
                if (blockedIndexes.Contains(i))
                {
                    Audio blocked = CreateBlockedSong($"{name} track {i}");
                    blocked.ParentId = album.Id;
                    return blocked;
                }

                return new Audio { Id = Guid.NewGuid(), Name = $"{name} track {i}", ParentId = album.Id, Tags = Array.Empty<string>() };
            })
            .ToList();

        var byId = tracks.ToDictionary(t => t.Id, t => (BaseItem)t);
        byId[album.Id] = album;
        libraryManagerMock.Setup(l => l.GetItemById(It.IsAny<Guid>()))
            .Returns((Guid id) => byId.TryGetValue(id, out BaseItem? item) ? item : null!);
        libraryManagerMock.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(
                q => q.IncludeItemTypes != null && q.IncludeItemTypes.Length > 0 && q.IncludeItemTypes.Contains(BaseItemKind.MusicAlbum))))
            .Returns(new List<BaseItem> { album });
        var trackRows = tracks.Cast<BaseItem>().ToList();
        if (duplicateFirstTrack)
        {
            trackRows.Add(tracks[0]);
        }

        libraryManagerMock.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(
                q => q.IncludeItemTypes != null && q.IncludeItemTypes.Length > 0 && q.IncludeItemTypes.Contains(BaseItemKind.Audio))))
            .Returns(trackRows);
        userManagerMock.Setup(u => u.GetUserById(It.IsAny<Guid>()))
            .Returns(CreateJellyfinUser());
        return (album, tracks);
    }

    /// <summary>
    /// JF-1005 hoist (both suites in the same change, per the task note): the ONE
    /// deep-resume album fixture, previously byte-duplicated as
    /// AlbumDeepResumeTests.SetupDeepResumeAlbum with AlbumResumeFlagTests.SetupAlbum
    /// as its fixed-shape special case (a 1-minute position, no played rows). A
    /// paging-honoring tracks mock (initial page 5, the deep unpaged fetch all; the
    /// zero-padded Names keep mock insertion order equal to the server's SortName
    /// order) over a fixture-owned LibraryManager, with optional in-progress
    /// UserData on the track at <paramref name="progressTrackIndex"/> (only when
    /// <paramref name="positionTicks"/> is positive) and optional played rows at
    /// <paramref name="playedIndexes"/>. Recorded track queries land in
    /// <paramref name="queries"/> when given. <paramref name="endUnknownPage"/>
    /// simulates the JF-673/JF-753 NRE-class server: the paged tracks queries NRE
    /// on GetItemsResult (the head's SafeGetItemsResult then serves the page
    /// through the GetItemList fallback with the SENTINEL total), while the
    /// unpaged deep query answers normally. Both arms route through the
    /// flag-honoring <see cref="ServePagedTracks"/> so the resume-probe queries
    /// the discriminator issues are answered like the server answers them.
    /// </summary>
    internal static (MusicAlbum Album, List<BaseItem> Tracks) SetupDeepResumeAlbum(
        HandlerTestFixture fx,
        int trackCount,
        string albumName = "Deep Resume Album",
        int? progressTrackIndex = null,
        long positionTicks = 0,
        List<InternalItemsQuery>? queries = null,
        bool endUnknownPage = false,
        List<int>? playedIndexes = null)
    {
        var album = new MusicAlbum { Name = albumName, Id = Guid.NewGuid(), ProductionYear = 2020 };
        List<BaseItem> tracks = Enumerable.Range(1, trackCount)
            .Select(i => (BaseItem)new Audio
            {
                Name = $"{albumName} track {i:00}",
                Id = Guid.NewGuid(),
                Album = album.Name,
                ParentId = album.Id,
                RunTimeTicks = TimeSpan.FromMinutes(4).Ticks
            })
            .ToList();

        HashSet<Guid> playedIds = playedIndexes?.Select(i => tracks[i].Id).ToHashSet() ?? new HashSet<Guid>();
        Guid? progressRowId = progressTrackIndex is int idx ? tracks[idx].Id : null;

        // The probe matchers model the user data once for BOTH mock arms below
        // (the GetItemsResult page mock and the endUnknownPage fallback).
        Func<BaseItem, bool> playedRow = c => playedIds.Contains(c.Id);
        Func<BaseItem, bool> resumableRow = c => c.Id == progressRowId && positionTicks > 0;

        // The album search resolves the album (any GetItemList query).
        fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { album });

        // The tracks query honors paging, then the flags (the ONE paging-honoring
        // album mock, JF-803's hoist).
        SetupAlbumPages(
            fx.LibraryManager,
            tracks,
            queries,
            playedRow: playedRow,
            resumableRow: resumableRow);

        if (progressRowId != null || playedIds.Count > 0)
        {
            var inProgress = new UserItemData
            {
                Key = "test",
                Played = false,
                PlaybackPositionTicks = positionTicks
            };
            var played = new UserItemData { Key = "test", Played = true, PlaybackPositionTicks = 0 };
            fx.UserDataManager.Setup(x => x.GetUserData(It.IsAny<Jellyfin.Database.Implementations.Entities.User>(), It.IsAny<BaseItem>()))
                .Returns((Jellyfin.Database.Implementations.Entities.User _, BaseItem item) =>
                    item.Id == progressRowId && positionTicks > 0 ? inProgress
                    : playedIds.Contains(item.Id) ? played
                    : null);
        }

        if (endUnknownPage)
        {
            // Registered AFTER the generic setups so Moq's last-match-wins order
            // routes the paged tracks queries here: they NRE on GetItemsResult and
            // the head's SafeGetItemsResult serves them through the GetItemList
            // fallback (which, under the head's unknownTotalOnFallback, reports
            // the SENTINEL total). The unpaged deep query (Limit == null) keeps
            // the generic paging mock and its honest count. The fallback honors
            // the flag probes the same way (a probe served by the fallback must
            // still see only progress-carrying rows).
            fx.LibraryManager.Setup(l => l.GetItemsResult(It.Is<InternalItemsQuery>(q => q.Limit != null)))
                .Throws(new NullReferenceException());
            fx.LibraryManager.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q =>
                    q.Limit != null && q.IncludeItemTypes != null && q.IncludeItemTypes.Contains(BaseItemKind.Audio))))
                .Returns((InternalItemsQuery q) => ServePagedTracks(
                    tracks,
                    q,
                    playedRow: playedRow,
                    resumableRow: resumableRow).Items);
        }

        return (album, tracks);
    }

    /// <summary>
    /// JF-1005 hoist: the PlayAlbumIntentHandler construction the two album-resume
    /// suites carried as identical private copies (the fixture's mocks plus the
    /// suite's device queue manager and the fixture's PlaySong delegation target).
    /// </summary>
    internal static PlayAlbumIntentHandler CreatePlayAlbumHandler(HandlerTestFixture fx, DeviceQueueManager queueManager)
        => new(
            fx.SessionManager.Object,
            fx.Config,
            fx.LibraryManager.Object,
            fx.UserManager.Object,
            fx.UserDataManager.Object,
            fx.LoggerFactory,
            fx.CreateSongHandler(),
            queueManager);

    /// <summary>
    /// JF-1005 hoist: the en-US PlayAlbum intent request the two album-resume
    /// suites built identically (album name in the album slot, "test-req").
    /// Delegates to the ONE generic slotted-intent builder (JF-980): a plain
    /// string slot is exactly its tuple shape.
    /// </summary>
    internal static IntentRequest CreatePlayAlbumIntentRequest(string album)
        => CreateSlotsIntent(IntentNames.PlayAlbum, ("album", album));

    /// <summary>
    /// JF-1005 hoist: the session shape the two album-resume suites built
    /// identically (the shared test session with DeviceId pinned to
    /// <c>test-device</c>, matching the fixture context's device).
    /// </summary>
    internal static SessionInfo CreateDeviceTestSession(Mock<ISessionManager> sessionManager, ILoggerFactory loggerFactory, string deviceId = "test-device")
    {
        var session = CreateTestSession(sessionManager.Object, loggerFactory);
        session.DeviceId = deviceId;
        return session;
    }

    /// <summary>
    /// JF-1005 hoist (the task's item 3): the ONE ConfigurationController test
    /// construction, previously five inline copies (ConfigurationControllerRecreateTests,
    /// LinkingTokenFlowTests, UserSkillApiTests, LocaleModelStatusCaveatTests,
    /// RecentAlexaDevicesTests) whose shared tail (a real ModelDeploymentManager and
    /// CatalogLivenessChecker over the caller's logger factory, Mock.Of for the
    /// manager seams) was copied verbatim. Every parameter is optional: pass only
    /// the seams a test actually drives (its configured mocks), the rest default
    /// to Mock.Of. The plugin instance must exist first (the controller ctor reads
    /// Plugin.Instance.LwaAuthorizationRequestHandler).
    /// </summary>
    internal static ConfigurationController CreateConfigurationController(
        ILoggerFactory loggerFactory,
        IUserManager? userManager = null,
        ISessionManager? sessionManager = null,
        IInteractionModelRedeployer? redeployer = null,
        ITaskManager? taskManager = null)
        => new(
            userManager ?? Mock.Of<IUserManager>(),
            sessionManager ?? Mock.Of<ISessionManager>(),
            Mock.Of<ILibraryManager>(),
            loggerFactory,
            new ModelDeploymentManager(
                Mock.Of<IHttpClientFactory>(),
                loggerFactory.CreateLogger<ModelDeploymentManager>()),
            redeployer ?? Mock.Of<IInteractionModelRedeployer>(),
            new CatalogLivenessChecker(loggerFactory.CreateLogger<CatalogLivenessChecker>()),
            taskManager ?? Mock.Of<ITaskManager>());

    /// <summary>
    /// JF-808: the ONE resolvable-playlist fixture owner (the
    /// StubBaseItemStatics mock-parameter shape). A real <see cref="Playlist"/>
    /// whose LinkedChildren carry the track ids and resolve through the stubbed
    /// BaseItem statics: GetItemById answers the byId map (the linked-child path
    /// and the caller's own first-track lookup share it; the playlist itself is
    /// in the map for handlers that re-resolve the matched item), and the 12.x
    /// batched linked-child ref (GetItemList) is served for any list query
    /// (10.11 never asks it; the flow's own queries go to GetItemsResult).
    /// blockedIndexes swaps those rows for the zero-runtime blocked fixture (the
    /// JF-985 residual suite's shape). Was 2 private copies
    /// (AlbumPlayServicePlaylistShuffleTests and the JF-808 handler pins): the
    /// second copy was the hoist point.
    /// </summary>
    internal static (Playlist Playlist, List<Audio> Tracks) SetupPlaylist(
        Mock<ILibraryManager> libraryManagerMock,
        Mock<IUserManager> userManagerMock,
        string name = "road trip songs",
        int trackCount = 5,
        int[]? blockedIndexes = null)
    {
        blockedIndexes ??= Array.Empty<int>();
        var tracks = Enumerable.Range(0, trackCount)
            .Select(i => blockedIndexes.Contains(i)
                ? CreateBlockedSong($"Track {i}")
                : new Audio { Id = Guid.NewGuid(), Name = $"Track {i}", Tags = Array.Empty<string>() })
            .ToList();

        var playlist = new Playlist { Name = name, Id = Guid.NewGuid(), Tags = Array.Empty<string>() };
        playlist.LinkedChildren = tracks.Select(t => new LinkedChild { ItemId = t.Id }).ToArray();

        var byId = tracks.ToDictionary(t => t.Id, t => (BaseItem)t);
        byId[playlist.Id] = playlist;
        libraryManagerMock.Setup(l => l.GetItemById(It.IsAny<Guid>()))
            .Returns((Guid id) => byId.TryGetValue(id, out BaseItem? item) ? item : null!);
        libraryManagerMock.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(tracks.Cast<BaseItem>().ToList());
        userManagerMock.Setup(u => u.GetUserById(It.IsAny<Guid>()))
            .Returns(CreateJellyfinUser());
        libraryManagerMock.Setup(l => l.GetItemsResult(It.IsAny<InternalItemsQuery>()))
            .Returns(new QueryResult<BaseItem>
            {
                Items = new List<BaseItem> { playlist },
                TotalRecordCount = 1
            });

        return (playlist, tracks);
    }

    /// <summary>
    /// The ONE remux-eligible episode fixture (h264 video + EAC3 audio, one hour of
    /// runtime, the JF-565 clamp's resumable shape): routes to the episode HLS remux on
    /// the VideoApp path and to the audio-only transcode on the AudioPlayer path. Was 2
    /// private RemuxEpisode copies (PlaybackLaunchBuilderEpisodeResumeTests, the JF-687
    /// stream-token-secret suite).
    /// </summary>
    internal static TestEpisodeWithStreams RemuxEpisode(Guid? id = null)
        => new(
            "The Convention",
            id ?? Guid.NewGuid(),
            TestStream(MediaStreamType.Video, "h264"),
            TestStream(MediaStreamType.Audio, "eac3"))
        {
            RunTimeTicks = TimeSpan.FromMinutes(60).Ticks
        };

    /// <summary>
    /// Movie twin of <see cref="TestEpisodeWithStreams"/> (ResolveAudioLaunchSource and
    /// the VideoApp launch routing match Movie and Episode). Was 2 private copies
    /// (MovieWithStreams in PlayVideoIntentHandlerTests, the awkwardly-named
    /// EpisodeWithStreamsTestMovie in ResumeIntentAudioVariantOffsetTests).
    /// </summary>
    internal sealed class TestMovieWithStreams : MediaBrowser.Controller.Entities.Movies.Movie
    {
        private readonly List<MediaStream> _streams;

        public TestMovieWithStreams(string name, Guid id, params MediaStream[] streams)
        {
            Name = name;
            Id = id;
            _streams = streams.ToList();
        }

        public override IReadOnlyList<MediaStream> GetMediaStreams() => _streams;
    }

    /// <summary>
    /// The warming-pin readiness mocks (the JF-806/JF-807 idiom): the two
    /// artist-index states the Layer-1 entry-gate pins drive. ONE shared owner
    /// (hoisted by the JF-807 code review from the per-file private pairs) so a
    /// future gate-contract change (a new readiness flag EnsureReady reads)
    /// updates one site instead of every pin file in lockstep.
    /// </summary>
    internal static IArtistIndex WarmingArtistIndex()
        => Mock.Of<IArtistIndex>(i => i.IsReady == false);

    internal static IArtistIndex ReadyArtistIndex()
        => Mock.Of<IArtistIndex>(i => i.IsReady == true);

    /// <summary>
    /// The third readiness shape beside the pair above: a warming-gate-DISABLED
    /// index (the JF-419 MaxLoadAttempts state). Hoisted here from
    /// SpokenNumbersSearchTests' private copy (the JF-807 one-owner rule): the
    /// JF-923.4 cold-lane retry pins drive it (no pool to validate the variants
    /// against, so the DB retry validates its RESULTS through the guard).
    /// </summary>
    internal static IArtistIndex DisabledArtistIndex()
        => Mock.Of<IArtistIndex>(i => i.IsReady == false && i.IsDisabled == true);
}

/// <summary>
/// JF-446: the ONE ready artist-index fake. History: one private copy lived in
/// ArtistSearchTests at HEAD and was hoisted here (unchanged shape) so the new
/// JF-446 gate tests could share it. Ready by default (pass
/// <c>isReady: false</c> for warming-gate shapes); phonetic codes are optional so a
/// test can exercise either the phonetic or the plain FuzzyMatcher overload.
/// JF-755: romaji keys are derived in the constructor exactly like the
/// production load path (TryRomanize of every kana-containing name), so a fake
/// over a kana-tagged fixture mirrors the real index's symmetric behavior
/// without each test wiring it by hand. INVARIANT (production pairs these, the
/// fake does not enforce it): production derives a kana artist's phonetic codes
/// from the SAME romaji (one load loop), so a test that hand-writes
/// phoneticCodes for a kana artist from its RAW name creates a state production
/// never serves (romaji key + empty codes); use
/// <see cref="CodesFromArtistNames"/> for the production-mirror table.
/// </summary>
internal sealed class FakeArtistIndex : IArtistIndex
{
    private readonly IReadOnlyList<BaseItem> _artists;
    private readonly Dictionary<Guid, (string Primary, string? Alternate)> _phoneticCodes;
    private readonly Dictionary<Guid, string> _romajiNames;
    private readonly bool _isReady;

    public FakeArtistIndex(
        IEnumerable<BaseItem> artists,
        Dictionary<Guid, (string Primary, string? Alternate)>? phoneticCodes = null,
        bool isReady = true)
    {
        _artists = artists.ToList();
        _phoneticCodes = phoneticCodes ?? new Dictionary<Guid, (string Primary, string? Alternate)>();
        _romajiNames = new Dictionary<Guid, string>();
        foreach (BaseItem artist in _artists)
        {
            if (KatakanaRomanizer.TryRomanize(artist.Name, out string? romaji))
            {
                _romajiNames[artist.Id] = romaji;
            }
        }

        _isReady = isReady;
    }

    public bool IsReady => _isReady;
    public bool IsDisabled => false;
    public int Count => _artists.Count;

    public IReadOnlyList<BaseItem> GetArtists(Guid[]? topParentIds = null) => _artists;

    public bool TryGetPhoneticCode(Guid artistId, out (string Primary, string? Alternate) codes)
    {
        codes = default;
        return _phoneticCodes.TryGetValue(artistId, out codes);
    }

    public bool TryGetRomajiName(Guid artistId, out string romajiName)
        => _romajiNames.TryGetValue(artistId, out romajiName!);

    // The fake's state is fixed per instance, so it is already pinned: capture is the
    // identity (the same contract ArtistIndexService.SnapshotView honors).
    public IArtistIndex CaptureSnapshot() => this;

    /// <summary>
    /// Phonetic-code table for a <see cref="FakeArtistIndex"/> from the artists'
    /// own names, via the production encoder and the production derivation gate
    /// (the KN collision between Queen and Keane is the live tie shape, not a
    /// hand-written assumption). Hoisted here (JF-660) from the kana test family;
    /// the two pre-existing private copies (KanaOriginAcceptanceTests,
    /// MusicianErCanonicalTests) fold in on their next edit. JF-755: mirrors the
    /// production load path exactly, romaji form for kana-containing names (the
    /// raw-kana code is empty, the encoder has no kana arm), raw name otherwise.
    /// </summary>
    public static Dictionary<Guid, (string Primary, string? Alternate)> CodesFromArtistNames(params BaseItem[] artists)
        => artists.ToDictionary(
            a => a.Id,
            a => KatakanaRomanizer.TryRomanize(a.Name, out string? romaji)
                ? DoubleMetaphone.Encode(romaji)
                : DoubleMetaphone.Encode(a.Name!));
}

/// <summary>
/// Delegating <see cref="IArtistIndex"/> wrapper with one GetArtists call
/// counter, for the pool-sharing/pool-threading pins (JF-702 introduced it
/// privately in MusicianMultiValueErAdoptionTests; JF-715 hoisted it here for
/// the suites that need the same count: FakeArtistIndex is sealed, so counting
/// runs through this wrapper). JF-715 rework (F4, test-fake honesty):
/// CaptureSnapshot returns a CAPTURING view whose READINESS is frozen at
/// capture time, the property production SnapshotView owns that the pin-shape
/// tests depend on; the artist LIST and Count stay live through the delegated
/// inner fake (rework review: not a full mirror, and deliberately so, the
/// counting contract needs the live delegation), so a test pinning readiness
/// capture cannot pass green against the fake while breaking against the real
/// view. Every GetArtists the chain issues through the view still lands on the
/// counter.
/// </summary>
internal sealed class CountingArtistIndex : IArtistIndex
{
    private readonly IArtistIndex _inner;
    internal int GetArtistsCalls { get; private set; }

    internal CountingArtistIndex(IArtistIndex inner) => _inner = inner;

    public IReadOnlyList<BaseItem> GetArtists(Guid[]? topParentIds = null)
    {
        GetArtistsCalls++;
        return _inner.GetArtists(topParentIds);
    }

    public bool IsReady => _inner.IsReady;
    public bool IsDisabled => _inner.IsDisabled;
    public int Count => _inner.Count;
    public bool TryGetPhoneticCode(Guid artistId, out (string Primary, string? Alternate) codes)
        => _inner.TryGetPhoneticCode(artistId, out codes);

    public bool TryGetRomajiName(Guid artistId, out string romajiName)
        => _inner.TryGetRomajiName(artistId, out romajiName);

    public IArtistIndex CaptureSnapshot()
        => new SnapshotCountingView(this, _inner.IsReady, _inner.IsDisabled);

    /// <summary>
    /// The pinned read view: readiness frozen at capture, every read delegated
    /// back through the owner wrapper so the call counter stays complete,
    /// capture-on-the-view the identity (pinned twice is still pinned once).
    /// </summary>
    private sealed class SnapshotCountingView : IArtistIndex
    {
        private readonly CountingArtistIndex _owner;
        private readonly bool _isReady;
        private readonly bool _isDisabled;

        internal SnapshotCountingView(CountingArtistIndex owner, bool isReady, bool isDisabled)
        {
            _owner = owner;
            _isReady = isReady;
            _isDisabled = isDisabled;
        }

        public bool IsReady => _isReady;
        public bool IsDisabled => _isDisabled;
        public int Count => _owner.Count;

        public IReadOnlyList<BaseItem> GetArtists(Guid[]? topParentIds = null)
            => _owner.GetArtists(topParentIds);

        public bool TryGetPhoneticCode(Guid artistId, out (string Primary, string? Alternate) codes)
            => _owner.TryGetPhoneticCode(artistId, out codes);

        public bool TryGetRomajiName(Guid artistId, out string romajiName)
            => _owner.TryGetRomajiName(artistId, out romajiName);

        public IArtistIndex CaptureSnapshot() => this;
    }
}


/// <summary>
/// JF-645: the shared genre-flow test doubles (the ONE mock dispatcher, the
/// standard vocabulary rows, and the vocabulary-query predicate) for the JF-643
/// kana genre-resolution tier's handler and SearchService tests; hoisted at the
/// fourth copy (PlayByGenre's JF-643 original plus the three JF-645 siblings,
/// the suite's hoist-on-the-third-copy rule).
/// </summary>
internal static class GenreFlow
{
    /// <summary>Whether an <see cref="InternalItemsQuery"/> is the tier's
    /// genre-vocabulary fetch (Genre/MusicGenre kinds), the predicate every
    /// genre-flow mock dispatcher branches on.</summary>
    internal static bool IsVocabularyQuery(InternalItemsQuery q)
        => q.IncludeItemTypes?.Contains(BaseItemKind.Genre) == true
           || q.IncludeItemTypes?.Contains(BaseItemKind.MusicGenre) == true;

    /// <summary>The standard genre vocabulary the kana-tier tests scan
    /// (Jazz/Rock/Pop): 'ジャズ' romanizes to 'jazu' and Double-Metaphone-collides
    /// with 'Jazz' (the load-bearing JF-643 property) while 'クラシック' matches
    /// none of them. The resolver only reads Name/Id from vocabulary rows, so any
    /// BaseItem stand-in is faithful to what the mock returns.</summary>
    internal static IReadOnlyList<BaseItem> VocabularyRows() => new List<BaseItem>
    {
        new MediaBrowser.Controller.Entities.Audio.MusicArtist { Name = "Jazz", Id = Guid.NewGuid() },
        new MediaBrowser.Controller.Entities.Audio.MusicArtist { Name = "Rock", Id = Guid.NewGuid() },
        new MediaBrowser.Controller.Entities.Audio.MusicArtist { Name = "Pop", Id = Guid.NewGuid() }
    };

    /// <summary>The genre-flow mock dispatcher: vocabulary queries return
    /// <see cref="VocabularyRows"/> and report through <paramref name="onVocabularyQuery"/>;
    /// genre-scoped queries resolve through the genre table (exact Genres equality,
    /// missing = miss) and report themselves through <paramref name="genreQueriesSeen"/>.</summary>
    internal static IReadOnlyList<BaseItem> Dispatch(InternalItemsQuery q, Dictionary<string, BaseItem> genreTable, List<string> genreQueriesSeen, Action? onVocabularyQuery = null)
    {
        if (IsVocabularyQuery(q))
        {
            onVocabularyQuery?.Invoke();
            return VocabularyRows();
        }

        string? genre = q.Genres?.FirstOrDefault();
        if (genre != null)
        {
            genreQueriesSeen.Add(genre);
            return genreTable.TryGetValue(genre, out BaseItem? item)
                ? new List<BaseItem> { item }
                : new List<BaseItem>();
        }

        return new List<BaseItem>();
    }
}

/// <summary>
/// JF-465: the ONE handler-test fixture (the six standard mocks + config +
/// logger factory, and the SetupUserMock/CreateSession/CreateContext/CreateUser
/// builders). History: the block was copy-pasted across ~33 handler test classes
/// (seed: PlayByGenreFallbackTests vs PlayByGenreIntentHandlerTests, near
/// line-for-line) so every optional-ctor-dep edit touched every copy. Test classes
/// hold one instance and compose it, keeping their handler-specific CreateHandler
/// ctor call local. Handler subsets beyond these six mocks (extra indexes, queue
/// managers) stay as local fields in the owning test class.
/// </summary>
internal sealed class HandlerTestFixture
{
    internal Mock<ISessionManager> SessionManager { get; }
    internal Mock<ILibraryManager> LibraryManager { get; }
    internal Mock<IUserManager> UserManager { get; }
    internal Mock<IUserDataManager> UserDataManager { get; }
    internal Mock<ITVSeriesManager> TvSeriesManager { get; }
    internal PluginConfiguration Config { get; }
    internal ILoggerFactory LoggerFactory { get; }

    /// <summary>
    /// <paramref name="serverAddress"/> defaults to the shared test address; the few
    /// suites that pin localhost pass it explicitly, and passing null leaves the
    /// address untouched (the no-address suites). <paramref name="configure"/> runs
    /// BEFORE the address is set so a suite can pin any other flag it needs.
    /// </summary>
    internal HandlerTestFixture(
        string? serverAddress = "https://test.example.com",
        Action<PluginConfiguration>? configure = null)
    {
        SessionManager = new Mock<ISessionManager>();
        LibraryManager = new Mock<ILibraryManager>();
        UserManager = new Mock<IUserManager>();
        UserDataManager = new Mock<IUserDataManager>();
        TvSeriesManager = new Mock<ITVSeriesManager>();
        Config = new PluginConfiguration();
        configure?.Invoke(Config);
        if (serverAddress != null)
        {
            TestHelpers.SetServerAddress(Config, serverAddress);
        }

        LoggerFactory = Microsoft.Extensions.Logging.LoggerFactory.Create(b => { });
    }

    /// <summary>
    /// The standard GetUserById stub: a Jellyfin user named "testuser", so
    /// ResolveJellyfinUser-style paths have someone to resolve.
    /// </summary>
    internal void SetupUserMock()
        => UserManager.Setup(u => u.GetUserById(It.IsAny<Guid>()))
            .Returns(TestHelpers.CreateJellyfinUser());

    /// <summary>
    /// Stubs the fixture's LibraryManager to answer every GetItemList with an EMPTY
    /// library (the JF-994 miss-family fixtures: no playable items, no resume history),
    /// AND installs the standard <see cref="SetupUserMock"/> user stub as part of the
    /// same call (the miss-family fixtures always resolve a user). Hoisted on the third
    /// copy the JF-994 phase-2 review round added; the
    /// EnsurePluginInstance/AsReadOnly variant in KanaOriginEntityFallbackThreadingTests
    /// is deliberately NOT this shape.
    /// </summary>
    internal void SetupEmptyLibrary()
    {
        SetupUserMock();
        LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>());
    }

    /// <summary>
    /// Builds the PlaySong delegation target the JF-876/JF-882 song-carrier
    /// guard sites receive as their required ctor dependency, over the
    /// fixture's own mocks so a delegated ask runs against the same library
    /// the test staged.
    /// </summary>
    internal PlaySongIntentHandler CreateSongHandler()
        => new(
            SessionManager.Object,
            Config,
            LibraryManager.Object,
            UserManager.Object,
            UserDataManager.Object,
            LoggerFactory);

    /// <summary>
    /// Resolves a book FOLDER by id on the fixture's LibraryManager (JF-794): the
    /// one-line setup every verified-climb fixture needs (the builders' seam resolves
    /// the chapter's ParentId to a Folder whose Path the chapter file sits directly
    /// inside). Hoisted on the fifth copy the JF-794 round added.
    /// </summary>
    internal void SetupBookFolder(Guid folderId, string name, string path)
        => LibraryManager.Setup(l => l.GetItemById(folderId))
            .Returns(new Folder { Name = name, Id = folderId, Path = path });

    /// <summary>
    /// Mocks the JF-411 indefinite album-by-artist flow on the fixture's LibraryManager:
    /// artist lookup, the artist's albums in the given (insertion) order, per-album
    /// track counts for the JF-443 COUNT queries, and per-album playback results. The
    /// count semantics mirror the TWO server mechanisms (Jellyfin BaseItemRepository
    /// 10.11.8/10.11.11): ParentId answers by entity link (well-formed albums),
    /// AlbumIds answers by matching the track's RAW Album tag against the album
    /// entity's Name (f.Name == e.Album; the JF-338 malformed-folder shape). Queries
    /// are recorded into <paramref name="queries"/> (when given) for assertions.
    /// Hoisted from PlayAlbumIntentHandlerTests for the DialogDelegation slim
    /// (JF-442); pair it with the caller's own GetPlayedTrackToken-style extraction.
    /// </summary>
    internal void SetupIndefiniteAlbumCatalog(
        BaseItem artist,
        List<BaseItem> artistAlbums,
        List<BaseItem> allTracks,
        IReadOnlyDictionary<Guid, BaseItem> firstTrackByAlbumId,
        List<InternalItemsQuery>? queries = null)
    {
        var albumNameById = artistAlbums.ToDictionary(a => a.Id, a => a.Name);

        LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) =>
            {
                queries?.Add(q);
                if (q.IncludeItemTypes?.Contains(BaseItemKind.MusicArtist) == true)
                {
                    return new List<BaseItem> { artist };
                }

                if (q.IncludeItemTypes?.Contains(BaseItemKind.MusicAlbum) == true)
                {
                    return artistAlbums;
                }

                return new List<BaseItem>();
            });

        LibraryManager.Setup(l => l.GetItemsResult(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) =>
            {
                queries?.Add(q);
                // JF-443 count queries are COUNT-only (Limit=0): the ParentId primary
                // counts by entity link, the AlbumIds fallback by raw-tag name match.
                if (q.Limit == 0)
                {
                    int count = q.ParentId != Guid.Empty
                        ? allTracks.Count(t => t.ParentId == q.ParentId)
                        : allTracks.Count(t => q.AlbumIds is { Length: > 0 }
                            && albumNameById.TryGetValue(q.AlbumIds[0], out string? albumName)
                            && string.Equals(t.Album, albumName, StringComparison.Ordinal));
                    return new QueryResult<BaseItem>
                    {
                        Items = new List<BaseItem>(),
                        TotalRecordCount = count
                    };
                }

                // Playback page queries (nonzero Limit): ParentId first, then the JF-338
                // AlbumIds retry when the folder link finds nothing.
                Guid playKey = q.ParentId != Guid.Empty
                    ? q.ParentId
                    : q.AlbumIds is { Length: > 0 } ? q.AlbumIds[0] : Guid.Empty;
                return firstTrackByAlbumId.TryGetValue(playKey, out BaseItem? track)
                    ? new QueryResult<BaseItem> { Items = new[] { track }, TotalRecordCount = 1 }
                    : new QueryResult<BaseItem> { Items = new List<BaseItem>(), TotalRecordCount = 0 };
            });
    }

    internal SessionInfo CreateSession() => TestHelpers.CreateTestSession(SessionManager.Object, LoggerFactory);

    internal Context CreateContext() => TestHelpers.CreateTestContext();

    internal Entities.User CreateUser() => TestHelpers.CreateTestUser();

    /// <summary>
    /// Mocks the library so every album SearchTerm tier misses (PlayAlbum's exact
    /// tier and the cascade's tier 1) while the no-SearchTerm full-catalog scans
    /// (PlayAlbum's JF-336 arm and the cascade's tier 2) return
    /// <paramref name="fuzzyAlbums"/> IN ORDER (the JF-427 order-dependence
    /// pins ride the mock's list order). Hoisted on the THIRD identical private
    /// copy (JF-776; was private to KanaOriginAlbumFuzzyArmTests, then copied
    /// into KanaTaggedAlbumReachabilityTests and AlbumKanaBarRefuseAndContinueTests).
    /// </summary>
    internal void SetupExactMissWithFuzzyAlbums(List<BaseItem> fuzzyAlbums)
    {
        LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns<InternalItemsQuery>(q =>
            {
                // The exact tiers (MusicAlbum + SearchTerm): miss.
                if (q.IncludeItemTypes != null && q.IncludeItemTypes.Contains(BaseItemKind.MusicAlbum) && q.SearchTerm != null)
                {
                    return new List<BaseItem>();
                }

                // The full-catalog scans (MusicAlbum, no SearchTerm).
                if (q.IncludeItemTypes != null && q.IncludeItemTypes.Contains(BaseItemKind.MusicAlbum))
                {
                    return fuzzyAlbums;
                }

                // Everything else (artist fallback queries): empty.
                return new List<BaseItem>();
            });
    }

    /// <summary>
    /// Serves one album's track page for the ParentId (and JF-338 AlbumIds retry)
    /// chapter queries and an empty page for every other key. Hoisted with
    /// <see cref="SetupExactMissWithFuzzyAlbums"/> (the third-copy rule).
    /// </summary>
    internal void SetupAlbumTracks(MediaBrowser.Controller.Entities.Audio.MusicAlbum album, List<BaseItem> tracks)
    {
        LibraryManager.Setup(l => l.GetItemsResult(It.IsAny<InternalItemsQuery>()))
            .Returns<InternalItemsQuery>(q =>
            {
                Guid playKey = q.ParentId != Guid.Empty
                    ? q.ParentId
                    : q.AlbumIds is { Length: > 0 } ? q.AlbumIds[0] : Guid.Empty;
                return playKey == album.Id
                    ? new QueryResult<BaseItem> { Items = tracks, TotalRecordCount = tracks.Count }
                    : new QueryResult<BaseItem> { Items = new List<BaseItem>(), TotalRecordCount = 0 };
            });
    }
}

/// <summary>
/// JF-467: the ONE shared-gate probe handler. History: a private copy lived in
/// CrossMediaFallbackMusicGateTests at HEAD and was hoisted here (plus the album
/// cascade accessor) so MusicPrimaryPathGateTests could share it. Minimal concrete
/// BaseHandler exposing the shared cross-media gates for direct testing (same
/// pattern as ContentAccessTests' TestMediaTypeHandler): the album cascade is
/// still a protected BaseHandler member, while the entity fallback moved to the
/// CrossMediaFallback collaborator (JF-315 batch 7) and is reached through the
/// composed <c>CrossMedia</c> property.
/// </summary>
internal sealed class SharedGateProbeHandler : BaseHandler
{
    public SharedGateProbeHandler(ISessionManager sessionManager, PluginConfiguration config, ILoggerFactory loggerFactory)
        : base(sessionManager, config, loggerFactory)
    {
    }

    public override bool CanHandle(Request request) => true;

    public override Task<SkillResponse> HandleAsync(Request request, Context context, Entities.User user, SessionInfo session, CancellationToken cancellationToken)
        => Task.FromResult(ResponseBuilder.Tell("test"));

    public Task<SkillResponse?> CallTryEntityFallbackAsync(
        string slotText,
        Jellyfin.Database.Implementations.Entities.User jellyfinUser,
        Entities.User user,
        SessionInfo session,
        Context context,
        string locale,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        string logLabel,
        IArtistIndex? artistIndex,
        CancellationToken cancellationToken,
        string? notFoundMediaType = null,
        bool? kanaOrigin = null)
        => CrossMedia.TryEntityFallbackAsync(
            slotText, jellyfinUser, user, session, context, locale,
            libraryManager, userDataManager, null, artistIndex, logLabel, cancellationToken,
            notFoundMediaType, kanaOrigin);

    /// <summary>
    /// JF-652: direct access to the JF-471 acceptance gate for the kana-bar tests
    /// (the kanaOrigin flag is only reachable through this signature).
    /// </summary>
    public bool CallPassesArtistMatchAcceptance(
        BaseItem artist,
        string query,
        Entities.User user,
        IArtistIndex? artistIndex,
        out int score,
        bool kanaOrigin = false)
        => CrossMedia.PassesArtistMatchAcceptance(artist, query, user, artistIndex, out score, kanaOrigin);

    /// <summary>
    /// JF-654: direct access to the inverse song fallback for the song-side
    /// kana-bar tests (the kanaOrigin flag is threaded through this signature).
    /// </summary>
    public SkillResponse? CallTrySongFallback(
        string musician,
        Entities.User user,
        SessionInfo session,
        Context context,
        string locale,
        ISongNgramIndex? songIndex,
        ILibraryManager libraryManager,
        CancellationToken cancellationToken,
        bool kanaOrigin = false)
        => CrossMedia.TrySongFallback(
            musician, user, session, context, locale, songIndex, libraryManager, "kana song probe", cancellationToken, kanaOrigin);

    public Task<SkillResponse?> CallTryAlbumFallbackAsync(
        string slotText,
        Jellyfin.Database.Implementations.Entities.User jellyfinUser,
        Entities.User user,
        SessionInfo session,
        Context context,
        string locale,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        string logLabel,
        CancellationToken cancellationToken,
        bool? kanaOrigin = null)
        => AlbumPlay.TryAlbumFallbackAsync(
            slotText, jellyfinUser, user, session, context, locale,
            libraryManager, userDataManager, null, logLabel,
            request: null, cancellationToken: cancellationToken, kanaOrigin: kanaOrigin);

    /// <summary>
    /// JF-505: direct access to the shared VideoApp launch chokepoint for the
    /// capability-gate tests (gate present/absent/fail-open shapes).
    /// </summary>
    public SkillResponse CallBuildVideoAppLaunchResponse(
        Context? context,
        string locale,
        string sourceUrl,
        string title,
        IOutputSpeech? outputSpeech = null)
        => Launch.BuildVideoAppLaunchResponse(context, locale, sourceUrl, title, outputSpeech);
}

/// <summary>
/// JF-739: the ONE manual-clock <see cref="TimeProvider"/> for the test
/// assembly (the clock CORE; gate-marker GM-F4 hoisted it out of
/// PreEnqueueOnStartTests' private copy so the two fake clocks cannot drift).
/// The DeviceQueueManager freshness pins assign it through the manager's
/// instance <c>SetTimeForTest</c> seam and keep the clock frozen for
/// within-window pins or call <see cref="Advance"/> past the window for the
/// expiry pins, so no TTL test ever sleeps. The JF-424.2 static-seam tests
/// derive from it (see PreEnqueueOnStartTests' nested adapter) adding only
/// the NextTrackPrecomputeCache install/restore that global-state seam needs.
/// </summary>
internal class FakeTimeProvider : TimeProvider
{
    private DateTimeOffset _now;

    public FakeTimeProvider(DateTimeOffset start) => _now = start;

    /// <summary>Moves the fake clock forward deterministically.</summary>
    public void Advance(TimeSpan delta) => _now += delta;

    /// <summary>Parks the fake clock at an absolute instant (the JF-424.2
    /// tests' settable surface; kept beside Advance so both seam styles share
    /// the one clock core).</summary>
    public void SetUtcNow(DateTimeOffset utcNow) => _now = utcNow;

    public override DateTimeOffset GetUtcNow() => _now;
}
