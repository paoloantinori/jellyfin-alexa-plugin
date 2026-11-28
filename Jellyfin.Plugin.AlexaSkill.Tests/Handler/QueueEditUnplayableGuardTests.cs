using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using global::Alexa.NET.Request;
using global::Alexa.NET.Request.Type;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Exceptions;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-921 review finding F1 pins: the queue-editing intents (AddToQueue,
/// PlayNext) must refuse a blocked song BEFORE any queue or now-playing write,
/// honoring the JF-699 derive-then-commit ordering the chokepoint documents. A
/// guard placed after the RehydrateAndEnqueueToBothStores write (or after the
/// session.FullNowPlayingItem assignment on the start-playback branch) would
/// leave a phantom enqueued queue head and now-playing pointer behind while the
/// pipeline answers the localized MediaTypeNotAvailable refusal Tell. Both pins
/// drive the real handler with a real <see cref="DeviceQueueManager"/> over a
/// registered temp dir and assert NOTHING landed: no device queue was created
/// for the device and the session's now-playing item stayed null.
/// </summary>
[Collection("Plugin")]
public class QueueEditUnplayableGuardTests : PluginTestBase, IDisposable
{
    private readonly Mock<ISessionManager> _sessionManagerMock = new();
    private readonly Mock<ILibraryManager> _libraryManagerMock = new();
    private readonly Mock<IUserManager> _userManagerMock = new();
    private readonly PluginConfiguration _config = new();
    private readonly ILoggerFactory _loggerFactory = LoggerFactory.Create(b => { });
    private readonly DeviceQueueManager _queueManager;

    private sealed class RecordingAddToQueueHandler : AddToQueueIntentHandler
    {
        public RecordingAddToQueueHandler(
            ISessionManager sessionManager,
            PluginConfiguration config,
            ILibraryManager libraryManager,
            IUserManager userManager,
            ILoggerFactory loggerFactory,
            DeviceQueueManager queueManager)
            : base(sessionManager, config, libraryManager, userManager, loggerFactory, queueManager: queueManager)
        {
        }

        protected override Task<bool> SendProgressiveResponse(global::Alexa.NET.Request.Context context, global::Alexa.NET.Request.Type.Request request, string message)
            => Task.FromResult(true);
    }

    private sealed class RecordingPlayNextHandler : PlayNextIntentHandler
    {
        public RecordingPlayNextHandler(
            ISessionManager sessionManager,
            PluginConfiguration config,
            ILibraryManager libraryManager,
            IUserManager userManager,
            ILoggerFactory loggerFactory,
            DeviceQueueManager queueManager)
            : base(sessionManager, config, libraryManager, userManager, loggerFactory, queueManager: queueManager)
        {
        }

        protected override Task<bool> SendProgressiveResponse(global::Alexa.NET.Request.Context context, global::Alexa.NET.Request.Type.Request request, string message)
            => Task.FromResult(true);
    }

    public QueueEditUnplayableGuardTests()
    {
        TestHelpers.SetServerAddress(_config, "https://test.example.com");
        _queueManager = TestHelpers.CreateDeviceQueueManager("jf921-f1");
        _userManagerMock.Setup(u => u.GetUserById(It.IsAny<Guid>()))
            .Returns(TestHelpers.CreateJellyfinUser());
    }

    public void Dispose() => _queueManager.Dispose();

    private static MediaBrowser.Controller.Entities.Audio.Audio BlockedSong()
    {
        var song = TestHelpers.CreateSong("Zero Duration Song", Guid.NewGuid());
        song.RunTimeTicks = 0;
        return song;
    }

    private static IntentRequest CreateQueueEditRequest(string intentName)
        => new()
        {
            Locale = "en-US",
            RequestId = "test-req",
            Intent = new Intent
            {
                Name = intentName,
                Slots = new Dictionary<string, Slot>
                {
                    ["song"] = new Slot { Name = "song", Value = "zero duration song" },
                    // The handler reads the musician slot through the direct
                    // indexer, so the key must exist; an empty value keeps the
                    // artist-scoped path out of the pin.
                    ["musician"] = new Slot { Name = "musician", Value = string.Empty }
                }
            }
        };

    [Fact]
    public async Task AddToQueue_BlockedSong_RefusesBeforeAnyQueueOrNowPlayingWrite_JF921()
    {
        var song = BlockedSong();
        _libraryManagerMock
            .Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { song });
        var session = TestHelpers.CreateTestSession(_sessionManagerMock.Object, _loggerFactory);
        var handler = new RecordingAddToQueueHandler(
            _sessionManagerMock.Object, _config, _libraryManagerMock.Object, _userManagerMock.Object, _loggerFactory, _queueManager);

        await Assert.ThrowsAsync<UnplayableByAudioLaunchException>(
            () => handler.HandleAsync(
                CreateQueueEditRequest(IntentNames.AddToQueue),
                TestHelpers.CreateTestContext("echo-dot"),
                TestHelpers.CreateTestUser(),
                session,
                CancellationToken.None));

        Assert.Null(_queueManager.GetQueue("echo-dot"));
        Assert.Null(session.FullNowPlayingItem);
    }

    [Fact]
    public async Task PlayNext_BlockedSong_RefusesBeforeAnyQueueOrNowPlayingWrite_JF921()
    {
        var song = BlockedSong();
        _libraryManagerMock
            .Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { song });
        var session = TestHelpers.CreateTestSession(_sessionManagerMock.Object, _loggerFactory);
        var handler = new RecordingPlayNextHandler(
            _sessionManagerMock.Object, _config, _libraryManagerMock.Object, _userManagerMock.Object, _loggerFactory, _queueManager);

        await Assert.ThrowsAsync<UnplayableByAudioLaunchException>(
            () => handler.HandleAsync(
                CreateQueueEditRequest(IntentNames.PlayNext),
                TestHelpers.CreateTestContext("echo-dot"),
                TestHelpers.CreateTestUser(),
                session,
                CancellationToken.None));

        Assert.Null(_queueManager.GetQueue("echo-dot"));
        Assert.Null(session.FullNowPlayingItem);
    }
}
