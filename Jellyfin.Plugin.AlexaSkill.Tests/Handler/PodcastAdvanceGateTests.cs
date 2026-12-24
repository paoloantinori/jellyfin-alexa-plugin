#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Alexa.NET.Response.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

using Episode = MediaBrowser.Controller.Entities.TV.Episode;
using Series = MediaBrowser.Controller.Entities.TV.Series;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-1017 pins: the latest-finish gate in the episode auto-advance
/// (PlaybackNearlyFinishedEventHandler's JF-324 branch). The per-user
/// <see cref="PodcastEpisodeAdvance"/> policy applies ONLY when the finishing
/// episode is the series' newest by DateCreated (the launcher's recency shape);
/// a non-latest finish and the CurrentBehavior opt-in both keep today's chain,
/// and CurrentBehavior additionally costs no latest-probe query.
/// </summary>
[Collection("Plugin")]
public class PodcastAdvanceGateTests : PluginTestBase, IDisposable
{
    private readonly Mock<ISessionManager> _sessionManagerMock = new();
    private readonly Mock<ILibraryManager> _libraryManagerMock = new();
    private readonly Mock<IUserManager> _userManagerMock = new();
    private readonly PluginConfiguration _config = new();
    private readonly ILoggerFactory _loggerFactory = LoggerFactory.Create(b => { });
    private readonly PlaybackNearlyFinishedEventHandler _handler;
    private readonly Guid _userId = Guid.NewGuid();
    private const string DeviceId = "jf1017-device";

    public PodcastAdvanceGateTests()
    {
        _handler = new PlaybackNearlyFinishedEventHandler(
            _sessionManagerMock.Object, _config,
            _libraryManagerMock.Object, _userManagerMock.Object, _loggerFactory);
        TestHelpers.EnsurePluginInstance(_config, _loggerFactory, cfg => { }, "jf1017-gate-test");
    }

    public void Dispose() => _loggerFactory.Dispose();

    [Fact]
    public async Task LatestFinish_DefaultPolicy_Silences()
    {
        // The incident policy: null (an existing user who never set the
        // preference) resolves to SilenceAfterLatest, so a latest-episode
        // finish advances to NOTHING even though the resolver's chain would
        // have picked the old episode.
        var seriesId = Guid.NewGuid();
        var currentId = Guid.NewGuid();
        var oldId = Guid.NewGuid();
        var (currentEpisode, request, context, user, session) = SetupFinishingEpisode(currentId, seriesId, "Gio 24 dic");

        var oldEpisode = CreateEpisode(oldId, seriesId, "Ven 11 dic");
        SetupLatestProbe(currentEpisode);
        SetupUnplayedInAirOrder(currentEpisode, oldEpisode);

        SkillResponse response = await _handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.Empty(response.Response.Directives ?? Array.Empty<IDirective>());
        Assert.Null(response.Response.OutputSpeech);
        Assert.Single(session.NowPlayingQueue);
    }

    [Fact]
    public async Task LatestFinish_NewestUnplayed_AdvancesNewestUnplayedOlder()
    {
        // The NewestUnplayed walk: the newest UNPLAYED older episode (first
        // answer of the DateCreated-desc query outside the skip-set) is the
        // advance pick, NOT the ascending air-order chain's oldest pick.
        var seriesId = Guid.NewGuid();
        var currentId = Guid.NewGuid();
        var newerId = Guid.NewGuid();
        var olderId = Guid.NewGuid();
        var (currentEpisode, request, context, user, session) = SetupFinishingEpisode(currentId, seriesId, "Gio 24 dic");
        user.PodcastEpisodeAdvance = PodcastEpisodeAdvance.NewestUnplayed;

        var newer = CreateEpisode(newerId, seriesId, "Lun 22 dic");
        var older = CreateEpisode(olderId, seriesId, "Ven 12 dic");
        SetupLatestProbe(currentEpisode);
        // Newest-first order: the walk must take the FIRST answer (newer),
        // where the legacy chain would have taken the OLDEST unplayed.
        SetupNewestUnplayedFirst(newer, older);
        _libraryManagerMock.Setup(lm => lm.GetItemById(newerId)).Returns(newer);

        SkillResponse response = await _handler.HandleAsync(request, context, user, session, CancellationToken.None);

        var playDirective = response.Response.Directives?.OfType<AudioPlayerPlayDirective>().FirstOrDefault();
        Assert.NotNull(playDirective);
        Assert.Equal(PlayBehavior.Enqueue, playDirective.PlayBehavior);
        Assert.Equal(newerId.ToString(), playDirective.AudioItem.Stream.Token);
        Assert.Equal(2, session.NowPlayingQueue.Count);
        Assert.Equal(newerId, session.NowPlayingQueue[1].Id);
    }

    [Fact]
    public async Task LatestFinish_NewestUnplayed_NoneUnplayed_Silences()
    {
        // The walk's stop condition: no unplayed episode outside the skip-set
        // means silence, not a replay of the finishing episode.
        var seriesId = Guid.NewGuid();
        var currentId = Guid.NewGuid();
        var (currentEpisode, request, context, user, session) = SetupFinishingEpisode(currentId, seriesId, "Gio 24 dic");
        user.PodcastEpisodeAdvance = PodcastEpisodeAdvance.NewestUnplayed;

        SetupLatestProbe(currentEpisode);
        SetupNewestUnplayedFirst(currentEpisode);

        SkillResponse response = await _handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.Empty(response.Response.Directives ?? Array.Empty<IDirective>());
        Assert.Single(session.NowPlayingQueue);
    }

    [Fact]
    public async Task LatestFinish_CurrentBehavior_PreservesChain_AndSkipsProbe()
    {
        // The opt-in: today's ascending air-order chain, preserved verbatim,
        // and NO latest-probe query at all (CurrentBehavior costs nothing).
        var seriesId = Guid.NewGuid();
        var currentId = Guid.NewGuid();
        var oldId = Guid.NewGuid();
        var (currentEpisode, request, context, user, session) = SetupFinishingEpisode(currentId, seriesId, "Gio 24 dic");
        user.PodcastEpisodeAdvance = PodcastEpisodeAdvance.CurrentBehavior;

        var oldEpisode = CreateEpisode(oldId, seriesId, "Ven 11 dic");
        SetupUnplayedInAirOrder(currentEpisode, oldEpisode);
        _libraryManagerMock.Setup(lm => lm.GetItemById(oldId)).Returns(oldEpisode);

        SkillResponse response = await _handler.HandleAsync(request, context, user, session, CancellationToken.None);

        var playDirective = response.Response.Directives?.OfType<AudioPlayerPlayDirective>().FirstOrDefault();
        Assert.NotNull(playDirective);
        Assert.Equal(oldId.ToString(), playDirective.AudioItem.Stream.Token);
        _libraryManagerMock.Verify(
            lm => lm.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(Jellyfin.Data.Enums.BaseItemKind.Episode) && q.Limit == 1)),
            Times.Never);
    }

    [Fact]
    public async Task NonLatestFinish_DefaultPolicy_AdvancesUnchanged()
    {
        // A mid-series binge finish is untouched by every policy value: the
        // probe answers NOT-latest and the legacy chain runs.
        var seriesId = Guid.NewGuid();
        var currentId = Guid.NewGuid();
        var nextId = Guid.NewGuid();
        var (currentEpisode, request, context, user, session) = SetupFinishingEpisode(currentId, seriesId, "S03E05");

        var nextEpisode = CreateEpisode(nextId, seriesId, "S03E06");
        SetupLatestProbe(CreateEpisode(Guid.NewGuid(), seriesId, "S03E07"));
        SetupUnplayedInAirOrder(currentEpisode, nextEpisode);
        _libraryManagerMock.Setup(lm => lm.GetItemById(nextId)).Returns(nextEpisode);

        SkillResponse response = await _handler.HandleAsync(request, context, user, session, CancellationToken.None);

        var playDirective = response.Response.Directives?.OfType<AudioPlayerPlayDirective>().FirstOrDefault();
        Assert.NotNull(playDirective);
        Assert.Equal(nextId.ToString(), playDirective.AudioItem.Stream.Token);
    }

    // ------------------------------------------------------------------
    // Scaffolding (the PostPlayHandlerTests shape)
    // ------------------------------------------------------------------

    private static Episode CreateEpisode(Guid id, Guid seriesId, string name)
        => new() { Id = id, Name = name, SeriesId = seriesId, SeriesName = "Test Show" };

    private (Episode episode, Request request, Context context, Entities.User user, SessionInfo session)
        SetupFinishingEpisode(Guid currentId, Guid seriesId, string name)
    {
        _config.DefaultPostPlayBehavior = PostPlayBehavior.AutoPlay;
        var request = AlexaRequestFactory.CreateAudioPlayerRequest(
            "AudioPlayer.PlaybackNearlyFinished", currentId.ToString(), 0);
        var context = AlexaRequestFactory.CreateContextWithAudioPlayer(
            _userId.ToString(), DeviceId, currentId.ToString(), 0, "PLAYING");
        var user = new Entities.User { Id = _userId, JellyfinToken = "test-token" };
        var session = new SessionInfo(_sessionManagerMock.Object, _loggerFactory.CreateLogger<SessionInfo>());
        session.UserId = _userId;

        var currentEpisode = CreateEpisode(currentId, seriesId, name);
        session.NowPlayingQueue = new List<QueueItem> { new() { Id = currentId } };
        session.FullNowPlayingItem = currentEpisode;

        _libraryManagerMock.Setup(lm => lm.GetItemById(currentId)).Returns(currentEpisode);
        _userManagerMock.Setup(um => um.GetUserById(_userId))
            .Returns(TestHelpers.CreateJellyfinUser(authProviderId: "test", passwordProviderId: "test", id: _userId));
        _libraryManagerMock.Setup(lm => lm.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes.Contains(Jellyfin.Data.Enums.BaseItemKind.Series))))
            .Returns(new List<BaseItem> { new Series { Id = seriesId, Name = "Test Show" } }.AsReadOnly());

        return (currentEpisode, request, context, user, session);
    }

    /// <summary>The JF-1017 latest probe: the DateCreated-desc Limit-1 Episode query answers the given newest item.</summary>
    private void SetupLatestProbe(BaseItem newest)
        => _libraryManagerMock.Setup(lm => lm.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes.Contains(Jellyfin.Data.Enums.BaseItemKind.Episode) && q.Limit == 1)))
            .Returns(new List<BaseItem> { newest }.AsReadOnly());

    /// <summary>The legacy chain's ascending air-order query (ParentIndexNumberNotEquals gate, non-desc order).</summary>
    private void SetupUnplayedInAirOrder(params BaseItem[] episodes)
        => _libraryManagerMock.Setup(lm => lm.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes.Contains(Jellyfin.Data.Enums.BaseItemKind.Episode)
                && q.IsPlayed == false
                && q.AncestorIds.Length == 1
                && q.ParentIndexNumberNotEquals == 0
                && (q.OrderBy.Count == 0 || q.OrderBy[0].Item1 != ItemSortBy.DateCreated))))
            .Returns(episodes.ToList().AsReadOnly());

    /// <summary>The NewestUnplayed walk's DateCreated-desc query.</summary>
    private void SetupNewestUnplayedFirst(params BaseItem[] episodes)
        => _libraryManagerMock.Setup(lm => lm.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes.Contains(Jellyfin.Data.Enums.BaseItemKind.Episode)
                && q.IsPlayed == false
                && q.AncestorIds.Length == 1
                && q.ParentIndexNumberNotEquals == 0
                && q.OrderBy.Count == 1
                && q.OrderBy[0].Item1 == ItemSortBy.DateCreated)))
            .Returns(episodes.ToList().AsReadOnly());
}

/// <summary>
/// JF-1017 policy resolution and persistence pins: the null user value reads as
/// the SilenceAfterLatest default (the incident's argument), every explicit
/// value round-trips, and the stored value survives the plugin config's XML
/// serialization (the Entities.User XmlSerializer persistence shape).
/// </summary>
public class PodcastAdvancePolicyTests
{
    [Fact]
    public void Resolve_NullUserValue_DefaultsToSilenceAfterLatest()
    {
        Assert.Equal(
            PodcastEpisodeAdvance.SilenceAfterLatest,
            Jellyfin.Plugin.AlexaSkill.Alexa.Util.PodcastEpisodeResolver.ResolveAdvancePolicy(new Entities.User()));
        Assert.Equal(
            PodcastEpisodeAdvance.SilenceAfterLatest,
            Jellyfin.Plugin.AlexaSkill.Alexa.Util.PodcastEpisodeResolver.ResolveAdvancePolicy(null));
    }

    [Fact]
    public void Resolve_ExplicitValues_SurviveRoundTrip()
    {
        foreach (PodcastEpisodeAdvance value in Enum.GetValues<PodcastEpisodeAdvance>())
        {
            var user = new Entities.User { PodcastEpisodeAdvance = value };
            Assert.Equal(value, Jellyfin.Plugin.AlexaSkill.Alexa.Util.PodcastEpisodeResolver.ResolveAdvancePolicy(user));
        }
    }

    [Fact]
    public void UserProperty_XmlRoundTrip_PreservesValue()
    {
        var user = new Entities.User { Id = Guid.NewGuid(), PodcastEpisodeAdvance = PodcastEpisodeAdvance.NewestUnplayed };
        var serializer = new System.Xml.Serialization.XmlSerializer(typeof(Entities.User));
        using var stream = new System.IO.MemoryStream();
        serializer.Serialize(stream, user);
        stream.Position = 0;
        var restored = (Entities.User)serializer.Deserialize(stream)!;
        Assert.Equal(PodcastEpisodeAdvance.NewestUnplayed, restored.PodcastEpisodeAdvance);
    }
}
