#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AlexaSkill.Alexa.Catalog;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Catalog;

/// <summary>
/// JF-947 input-memo pins, the LibrarySyncServiceEquivalenceClassTests
/// pattern: the FULL sync runs against a fake SMAPI backend while the
/// PayloadBuildProbeForTest seam records every (type, locale) leg that
/// actually reaches the payload build. The JF-717 byte-keyed memo already
/// skipped the UPLOAD for a byte-identical payload, but the build, the
/// multi-megabyte serialize and the SHA256 still ran on EVERY locale leg
/// because the byte key is only computable after them. The JF-947 input
/// key (type, catalog id, locale prefix, the per-run item-tuples hash,
/// plus the per-locale seed term and the song toggle) is consulted BEFORE
/// the build, so a second locale leg with identical inputs skips the build
/// entirely. These pins hold both directions through the same public seam
/// the JF-717 pins use: a same-input second leg (same prefix, same
/// audiobook generic word) does NOT build while still receiving its model
/// PUT wired with the shared version, and legs whose per-locale seed term
/// differs (the audiobook generic word de vs en) DO build. The upload
/// counts stay exactly the pre-JF-947 numbers: the input layer only
/// removes builds, never changes an upload or skip decision.
/// </summary>
[Collection("Plugin")]
public class LibrarySyncServiceInputMemoTests : PluginTestBase, IDisposable
{
    private const string CatalogId = "amzn1.catalog.test.inputmemo-1";
    private const string Base = "https://api.amazonalexa.com";

    private readonly Mock<IUserDataManager> _userDataManagerMock = new();
    private readonly Mock<ILibraryManager> _libraryManagerMock;
    private readonly FakeSmapiHandler _smapiHandler;
    private readonly ILoggerFactory _loggerFactory;
    private readonly LibrarySyncService _service;
    private readonly List<(LogLevel Level, string Message)> _logCapture;
    private readonly List<(CatalogType Type, string Locale)> _payloadBuilds = new();
    private readonly string _originalCatalogSyncLocales;

    public LibrarySyncServiceInputMemoTests()
    {
        _libraryManagerMock = new Mock<ILibraryManager>();
        _smapiHandler = new FakeSmapiHandler();
        _logCapture = new List<(LogLevel, string)>();
        _loggerFactory = LoggerFactory.Create(b => b.AddProvider(TestCaptureLogger.Into(_logCapture)));

        var catalogManager = new CatalogManager(
            new StubHttpClientFactory(() => new HttpClient(_smapiHandler)),
            _loggerFactory.CreateLogger<CatalogManager>())
        {
            // The fake backend answers instantly (JF-725 seam).
            PollDelayMsForTest = 0
        };

        _service = new LibrarySyncService(
            _libraryManagerMock.Object,
            catalogManager,
            _userDataManagerMock.Object,
            _loggerFactory.CreateLogger<LibrarySyncService>())
        {
            // The fake backend needs no rate limiting (JF-717 seam).
            InterLocaleDelayMsForTest = 0,
            // JF-947 seam: every leg that reaches the payload build lands
            // here, so the pins can assert a memo-hit leg is ABSENT.
            PayloadBuildProbeForTest = (type, locale) => _payloadBuilds.Add((type, locale))
        };

        // SyncCatalogForLocaleAsync reads Plugin.Instance.Configuration.ServerAddress
        // when building the hosted catalog URL.
        TestHelpers.EnsurePluginInstance(
            new PluginConfiguration(),
            _loggerFactory,
            c => { },
            "alexa-input-memo-test");

        // Hermeticity (the EquivalenceClassTests pattern): pin the locale set
        // so the suite never leaves the fake; each test overrides within its
        // own body (the config restore rides the class Dispose).
        _originalCatalogSyncLocales = Plugin.Instance!.Configuration.CatalogSyncLocales;
        Plugin.Instance.Configuration.CatalogSyncLocales = string.Empty;
    }

    public void Dispose()
    {
        if (Plugin.Instance != null)
        {
            Plugin.Instance.Configuration.CatalogSyncLocales = _originalCatalogSyncLocales;
        }

        _loggerFactory.Dispose();
    }

    private static Entities.User CreateUser() => TestHelpers.CreateSyncUser();

    private void SetupLibraryWithArtist()
    {
        _libraryManagerMock.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) => q.IncludeItemTypes?[0] == BaseItemKind.MusicArtist
                ? new List<BaseItem> { new MusicArtist { Name = "Faith No More", Id = Guid.NewGuid() } }
                : new List<BaseItem>());
    }

    private void SetupLibraryWithAudiobooks(params string[] bookNames)
    {
        // Only the AudioBook query returns items, so all observed catalog
        // traffic and every recorded build is audiobook traffic.
        _libraryManagerMock.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) => q.IncludeItemTypes?[0] == BaseItemKind.AudioBook
                ? bookNames.Select(n => (BaseItem)new AudioBook { Name = n, Id = Guid.NewGuid() }).ToList()
                : new List<BaseItem>());
    }

    /// <summary>
    /// Extracts the pinned (catalogId, version) pair from a model PUT body's
    /// catalog-backed type definition.
    /// </summary>
    private static (string CatalogId, string Version) GetCatalogPinning(string modelJson, string slotTypeName)
    {
        var catalog = TestHelpers.GetModelTypeNode(modelJson, slotTypeName)
            .GetProperty("valueSupplier")
            .GetProperty("valueCatalog");
        return (catalog.GetProperty("catalogId").GetString()!, catalog.GetProperty("version").GetString()!);
    }

    /// <summary>
    /// CORE PIN: under a multi-locale run whose Artist legs are it-IT (the
    /// always-first default), es-MX then es-US (same "es" prefix, hence the
    /// same input key once the es-MX leg minted it), the es-US leg is served
    /// by the input memo and NEVER reaches the payload build, while the
    /// upload count, the version numbering and the es-US model PUT stay
    /// byte-identical to the pre-JF-947 behavior (two uploads: the it-IT
    /// class and the es class; es-US wires es-MX's fresh mint "2").
    /// </summary>
    [Fact]
    public async Task SyncUserLibraryAsync_SameInputSecondLocale_SkipsBuild_StillWiresSharedVersion()
    {
        SetupLibraryWithArtist();
        var user = CreateUser();
        var jellyfinUser = TestHelpers.CreateJellyfinUser();
        Plugin.Instance!.Configuration.CatalogSyncLocales = "es-MX,es-US";

        var result = await _service.SyncUserLibraryAsync(user, jellyfinUser, CancellationToken.None);

        Assert.True(result.Success);

        // The upload decisions are unchanged: one it-IT class upload plus ONE
        // es class upload; es-US skipped the version upload as before.
        Assert.Equal(2, _smapiHandler.VersionUploadsFor(CatalogId));

        // THE FIX: only the legs with UNSEEN inputs built. es-US's inputs
        // (type, resolved catalog id, "es" prefix, the per-run tuples hash)
        // match es-MX's, so it never reached the build.
        Assert.Equal(
            new[] { (CatalogType.Artist, "it-IT"), (CatalogType.Artist, "es-MX") },
            _payloadBuilds);

        // All three locales' models were PUT, the memo-served locale included.
        Assert.NotNull(_smapiHandler.ModelPutBodyFor("it-IT"));
        Assert.NotNull(_smapiHandler.ModelPutBodyFor("es-MX"));
        Assert.NotNull(_smapiHandler.ModelPutBodyFor("es-US"));

        // The version wiring is the JF-717 contract, unchanged: it-IT minted
        // "1", es-MX minted "2", and es-US wires es-MX's shared "2".
        Assert.Equal("1", GetCatalogPinning(_smapiHandler.ModelPutBodyFor("it-IT")!, "JellyfinArtist").Version);
        var (_, mxVersion) = GetCatalogPinning(_smapiHandler.ModelPutBodyFor("es-MX")!, "JellyfinArtist");
        var (usCatalog, usVersion) = GetCatalogPinning(_smapiHandler.ModelPutBodyFor("es-US")!, "JellyfinArtist");
        Assert.Equal("2", mxVersion);
        Assert.Equal(CatalogId, usCatalog);
        Assert.Equal(mxVersion, usVersion);

        // The skip surfaced through the JF-947 input layer (not the post-build
        // byte-hash path the es-US leg used before).
        Assert.Contains(_logCapture, l => l.Level == LogLevel.Information
            && l.Message.Contains("skipping the version upload and wiring the shared catalog version", StringComparison.Ordinal)
            && l.Message.Contains("es-US", StringComparison.Ordinal)
            && l.Message.Contains("the build, serialization and hash were skipped too (JF-947)", StringComparison.Ordinal));
    }

    /// <summary>
    /// PER-LOCALE SEED TERM pin, the audiobook generic word (the ONE seed
    /// term keyed by the full locale): under it-IT (the seed-title class),
    /// de-DE (word "Hörbuch"), en-US then en-GB (both word "audiobook"),
    /// every leg whose seed term DIFFERS from an earlier leg's still builds
    /// (it-IT, de-DE, en-US: three builds, three uploads, matching the
    /// pre-JF-947 upload count for three byte-distinct payloads), while the
    /// en-GB leg (same "en" prefix AND the same generic word as en-US, so
    /// the identical input key) skips the build and wires en-US's mint.
    /// </summary>
    [Fact]
    public async Task SyncUserLibraryAsync_AudiobookSeedTerm_DiffersBuilds_EqualsSkipsBuild()
    {
        SetupLibraryWithAudiobooks("Sapiens");
        var user = CreateUser();
        var jellyfinUser = TestHelpers.CreateJellyfinUser();
        Plugin.Instance!.Configuration.CatalogSyncLocales = "de-DE,en-US,en-GB";

        var result = await _service.SyncUserLibraryAsync(user, jellyfinUser, CancellationToken.None);

        Assert.True(result.Success);

        // Three byte-distinct payloads (the it-IT seed class, the de word
        // class, the en word class), so three uploads: the input layer
        // removed en-GB's build, not its class's upload decision.
        Assert.Equal(3, _smapiHandler.VersionUploadsFor(CatalogId));

        // The differing-seed-term legs all built; only the same-input leg
        // (en-GB, same prefix and word as en-US) was served by the memo.
        Assert.Equal(
            new[] { (CatalogType.Audiobook, "it-IT"), (CatalogType.Audiobook, "de-DE"), (CatalogType.Audiobook, "en-US") },
            _payloadBuilds);

        // en-GB still received its model PUT, wired with en-US's fresh mint.
        Assert.NotNull(_smapiHandler.ModelPutBodyFor("en-US"));
        Assert.NotNull(_smapiHandler.ModelPutBodyFor("en-GB"));
        var (_, usVersion) = GetCatalogPinning(_smapiHandler.ModelPutBodyFor("en-US")!, "AudiobookTitle");
        var (gbCatalog, gbVersion) = GetCatalogPinning(_smapiHandler.ModelPutBodyFor("en-GB")!, "AudiobookTitle");
        Assert.Equal("3", usVersion);
        Assert.Equal(CatalogId, gbCatalog);
        Assert.Equal(usVersion, gbVersion);
    }

    /// <summary>
    /// CROSS-CLASS RECORD pin, the byte-hit RecordInput site: an Artist run
    /// over hi-IN, en-US, en-GB (it-IT rides as the always-first default).
    /// hi and en are both no-generator prefixes (empty artist synonym
    /// families), so en-US's payload is BYTE-identical to hi-IN's while its
    /// INPUT key differs (different prefix): en-US builds, byte-hits, skips
    /// the upload, and records its input key; en-GB (same prefix as en-US)
    /// is then served by the INPUT layer without building. Deleting the
    /// byte-hit RecordInput call reverts exactly this cluster to a build
    /// per leg with every other test green.
    /// </summary>
    [Fact]
    public async Task SyncUserLibraryAsync_ByteIdenticalCrossClass_SecondClassMemberSkipsBuild()
    {
        SetupLibraryWithArtist();
        var user = CreateUser();
        var jellyfinUser = TestHelpers.CreateJellyfinUser();
        Plugin.Instance!.Configuration.CatalogSyncLocales = "hi-IN,en-US,en-GB";

        var result = await _service.SyncUserLibraryAsync(user, jellyfinUser, CancellationToken.None);

        Assert.True(result.Success);

        // it-IT (its own generator class) uploads once; the hi/en
        // no-generator byte class uploads once (hi-IN mints, en-US and
        // en-GB ride it).
        Assert.Equal(2, _smapiHandler.VersionUploadsFor(CatalogId));

        // hi-IN and en-US built (their input keys were unseen); en-GB was
        // served by the input record en-US's BYTE-HIT leg minted.
        Assert.Equal(
            new[] { (CatalogType.Artist, "it-IT"), (CatalogType.Artist, "hi-IN"), (CatalogType.Artist, "en-US") },
            _payloadBuilds);

        // en-US skipped through the BYTE layer (its line has no JF-947
        // tail), while en-GB skipped through the INPUT layer (the tail).
        Assert.Contains(_logCapture, l => l.Level == LogLevel.Information
            && l.Message.Contains("skipping the version upload and wiring the shared catalog version", StringComparison.Ordinal)
            && l.Message.Contains("en-US", StringComparison.Ordinal)
            && !l.Message.Contains("(JF-947)", StringComparison.Ordinal));
        Assert.Contains(_logCapture, l => l.Level == LogLevel.Information
            && l.Message.Contains("skipping the version upload and wiring the shared catalog version", StringComparison.Ordinal)
            && l.Message.Contains("en-GB", StringComparison.Ordinal)
            && l.Message.Contains("(JF-947)", StringComparison.Ordinal));

        // All three cluster locales wire the byte class's shared version.
        var (_, hiVersion) = GetCatalogPinning(_smapiHandler.ModelPutBodyFor("hi-IN")!, "JellyfinArtist");
        var (_, usVersion) = GetCatalogPinning(_smapiHandler.ModelPutBodyFor("en-US")!, "JellyfinArtist");
        var (gbCatalog, gbVersion) = GetCatalogPinning(_smapiHandler.ModelPutBodyFor("en-GB")!, "JellyfinArtist");
        Assert.Equal("2", hiVersion);
        Assert.Equal(hiVersion, usVersion);
        Assert.Equal(CatalogId, gbCatalog);
        Assert.Equal(hiVersion, gbVersion);
    }

    /// <summary>
    /// PURITY pin, the input-key soundness invariant's structural half: the
    /// build reads NO per-locale or per-user input outside the keyed terms
    /// (the drift-gate comment at the build site names the rule; this pin
    /// holds the two drift directions a comment cannot). Two builds over
    /// the same items and the same "en" prefix, under different FULL
    /// locales and users differing on unrelated knobs, must serialize
    /// byte-identically: a generator that starts dispatching on the full
    /// locale, or a new per-user build input, breaks this pin at the exact
    /// seam where it would otherwise surface as a stale memo hit on a
    /// device.
    /// </summary>
    [Fact]
    public void BuildFinalCatalogPayload_IgnoresUnkeyedLocaleAndUserDimensions()
    {
        var items = new List<BaseItem>
        {
            new MusicArtist { Name = "Faith No More", Id = Guid.NewGuid() },
            new MusicArtist { Name = "P!nk", Id = Guid.NewGuid() },
        };
        var userA = CreateUser();
        var userB = CreateUser();
        userB.FuzzyMatchBehavior = FuzzyMatchBehavior.AutoPlay;
        userB.SearchResponseMode = SearchResponseMode.Fast;

        string jsonA = System.Text.Json.JsonSerializer.Serialize(
            _service.BuildFinalCatalogPayload(userA, CatalogType.Artist, items, "en-US").Payload,
            CatalogManager.JsonOptions);
        string jsonB = System.Text.Json.JsonSerializer.Serialize(
            _service.BuildFinalCatalogPayload(userB, CatalogType.Artist, items, "en-GB").Payload,
            CatalogManager.JsonOptions);

        Assert.Equal(jsonA, jsonB);
    }

    /// <summary>
    /// Fake SMAPI backend, the EquivalenceClassTests fake's shape (per-file
    /// by policy, JF-725): per-catalog INCREMENTING versions, per-locale
    /// model PUT capture, a static model GET serving both catalog-backed
    /// type blocks these pins wire, and a skill status map covering every
    /// locale the pins sync (a locale absent from the map makes the
    /// post-PUT fallback tracker poll its full budget, hanging the pin).
    /// </summary>
    private sealed class FakeSmapiHandler : HttpMessageHandler
    {
        internal HashSet<string> ServedStatusLocales { get; } = new(StringComparer.Ordinal)
        { "it-IT", "es-MX", "es-US", "de-DE", "en-US", "en-GB", "hi-IN" };

        private readonly Dictionary<string, int> _versionCounterByCatalog = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _modelPutBodiesByLocale = new(StringComparer.Ordinal);

        public List<(HttpMethod Method, string Url, string? Body)> Requests { get; } = new();

        public int VersionUploadsFor(string catalogId) =>
            Requests.Count(r => r.Method == HttpMethod.Post
                && r.Url == $"{Base}/v1/skills/api/custom/interactionModel/catalogs/{catalogId}/versions");

        public string? ModelPutBodyFor(string locale) =>
            _modelPutBodiesByLocale.TryGetValue(locale, out string? body) ? body : null;

        private static string ModelJson =>
            """
            {"interactionModel":{"languageModel":{"invocationName":"mia collezione","intents":[{"name":"PlayArtistSongsIntent","slots":[{"name":"musician","type":"JellyfinArtist"}]},{"name":"PlayBookIntent","slots":[{"name":"book","type":"AudiobookTitle"}]}],"types":[{"name":"JellyfinArtist","values":[{"name":{"value":"Mina"}}]},{"name":"AudiobookTitle","values":[{"name":{"value":"Il Piccolo Principe"}}]}]}}}
            """;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = request.Content == null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            string url = request.RequestUri!.ToString();
            Requests.Add((request.Method, url, body));

            if (request.Method == HttpMethod.Post && url.EndsWith("/interactionModel/catalogs", StringComparison.Ordinal))
            {
                return Json($"{{\"catalogId\":\"{CatalogId}\"}}");
            }

            if (request.Method == HttpMethod.Post && url.EndsWith("/versions", StringComparison.Ordinal))
            {
                string catalogId = url.Split('/')[^2];
                int version = _versionCounterByCatalog.TryGetValue(catalogId, out int current) ? current + 1 : 1;
                _versionCounterByCatalog[catalogId] = version;

                return new HttpResponseMessage(HttpStatusCode.Accepted)
                {
                    Headers = { Location = new Uri($"{Base}/v1/skills/api/custom/interactionModel/catalogs/{catalogId}/updateRequest/req-1") }
                };
            }

            if (request.Method == HttpMethod.Get && url.EndsWith("/status", StringComparison.Ordinal))
            {
                return Json(TestHelpers.SmapiSkillStatusJson(ServedStatusLocales.ToArray()));
            }

            if (request.Method == HttpMethod.Get && url.Contains("/updateRequest/", StringComparison.Ordinal))
            {
                string catalogId = url.Split('/')[^3];
                int version = _versionCounterByCatalog.TryGetValue(catalogId, out int current) ? current : 1;
                return Json($"{{\"lastUpdateRequest\":{{\"status\":\"SUCCEEDED\",\"version\":\"{version}\"}}}}");
            }

            if (request.Method == HttpMethod.Get && url.Contains("/interactionModel/locales/", StringComparison.Ordinal))
            {
                return Json(ModelJson);
            }

            if (request.Method == HttpMethod.Put && url.Contains("/interactionModel/locales/", StringComparison.Ordinal))
            {
                string locale = url.Split('/')[^1];
                _modelPutBodiesByLocale[locale] = body ?? string.Empty;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent($"{{\"error\":\"unexpected {request.Method} {url}\"}}", Encoding.UTF8, "application/json")
            };
        }

        private static HttpResponseMessage Json(string json) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
    }
}
