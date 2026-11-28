using System;
using System.Threading.Tasks;
using global::Alexa.NET.Request;
using global::Alexa.NET.Response;
using global::Alexa.NET.Response.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa.Exceptions;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.LiveTv;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Unit;

/// <summary>
/// JF-921 pins for the audio-launch content gate: an item that can never play through
/// the static /Audio URL (a live-TV kind, or an explicitly zero duration: the
/// live-content signature; a NULL runtime is deliberately not a signal, the .strm
/// shape) must be REFUSED at the BuildAudioPlayerResponse chokepoint before the last-played
/// ledger record, because launching it only hands the device a silent failure and
/// poisons the ledger every later bare open replays (the 2026-10-31 incident loop:
/// one news-channel pick replayed forever on a screenless Echo). The refusal is the
/// typed <see cref="UnplayableByAudioLaunchException"/> (RequestPipeline translates
/// it into the localized MediaTypeNotAvailable Tell, pinned in PipelineTests'
/// refusal family). The no-overblock half holds the JF-950 constraint: podcast
/// Episodes are MediaType=Video and may carry no runtime (.strm shape), yet MUST keep
/// playing through /Audio, so Movie/Episode are exempt at the chokepoint and a normal
/// song's launch stays byte-identical (directive out, ledger recorded).
/// </summary>
[Collection("Plugin")]
public class PlaybackLaunchBuilderUnplayableAudioLaunchTests : PluginTestBase, IDisposable
{
    private readonly PluginConfiguration _config = new();
    private readonly PlaybackLaunchBuilder _launch;
    private DeviceQueueManager? _ownedQueueManager;

    public PlaybackLaunchBuilderUnplayableAudioLaunchTests()
    {
        TestHelpers.SetServerAddress(_config, "https://test.example.com");
        _launch = TestHelpers.CreateLaunchBuilder(_config);
    }

    private static Entities.User CreateUser()
        => TestHelpers.CreateTestUser(jellyfinToken: "tok");

    /// <summary>Creates the per-test ledger over a registered temp dir and tracks it
    /// for Dispose so a failing assert cannot leave the persist debounce armed.</summary>
    private DeviceQueueManager NewQueue()
        => _ownedQueueManager = TestHelpers.CreateDeviceQueueManager("jf921");

    public void Dispose() => _ownedQueueManager?.Dispose();

    private static LiveTvChannel LiveChannel(string name = "100% NEWS (576p)")
        => new() { Name = name, Id = Guid.NewGuid() };

    private static string StaticUrl(BaseItem item)
        => $"https://test.example.com/Audio/{item.Id}/stream?static=true&api_key=tok";

    // ---- Family: the chokepoint refuses unplayable items and records nothing ----

    [Fact]
    public void AudioPlayerPlay_LiveTvChannel_ThrowsAndRecordsNoLedgerEntry()
    {
        // The incident shape: a live channel reaching the AUDIO launch path. Its
        // static /Audio URL serves an HLS manifest AudioPlayer cannot play.
        var channel = LiveChannel();
        var user = CreateUser();
        var queueManager = NewQueue();
        Context context = TestHelpers.CreateScreenlessContext("echo-dot");

        Assert.Throws<UnplayableByAudioLaunchException>(() => _launch.BuildAudioPlayerResponse(
            PlayBehavior.ReplaceAll, StaticUrl(channel), channel.Id.ToString(), channel, user, context, queueManager: queueManager));

        Assert.Null(queueManager.GetLastPlayedItemId("echo-dot"));
    }

    [Fact]
    public void AudioPlayerPlay_LiveTvProgram_ThrowsAndRecordsNoLedgerEntry()
    {
        var program = new LiveTvProgram { Name = "News", Id = Guid.NewGuid(), RunTimeTicks = null };
        var user = CreateUser();
        var queueManager = NewQueue();
        Context context = TestHelpers.CreateScreenlessContext("echo-dot");

        Assert.Throws<UnplayableByAudioLaunchException>(() => _launch.BuildAudioPlayerResponse(
            PlayBehavior.ReplaceAll, StaticUrl(program), program.Id.ToString(), program, user, context, queueManager: queueManager));

        Assert.Null(queueManager.GetLastPlayedItemId("echo-dot"));
    }

    [Fact]
    public void AudioPlayerPlay_ZeroRuntimeAudio_ThrowsAndRecordsNoLedgerEntry()
    {
        // The masquerade shape: NOT a live-TV kind, but zero duration (a live
        // source recorded under a playable kind). The runtime signal is what
        // catches it; the kind clause alone would miss it.
        var song = TestHelpers.CreateSong("Zero Duration Song");
        song.RunTimeTicks = 0;
        var user = CreateUser();
        var queueManager = NewQueue();
        Context context = TestHelpers.CreateScreenlessContext("echo-dot");

        Assert.Throws<UnplayableByAudioLaunchException>(() => _launch.BuildAudioPlayerResponse(
            PlayBehavior.ReplaceAll, StaticUrl(song), song.Id.ToString(), song, user, context, queueManager: queueManager));

        Assert.Null(queueManager.GetLastPlayedItemId("echo-dot"));
    }

    // ---- Family: the no-overblock half (byte-identical playback for playable items) ----

    [Fact]
    public void AudioPlayerPlay_SongWithRuntime_StillPlaysAndRecordsLedger()
    {
        // The control twin of the refusal pins: a scanned song (runtime present)
        // launches exactly as before, directive out and ledger recorded, proving
        // the gate changed nothing for normal items.
        var song = TestHelpers.CreateSong("Scanned Song");
        song.RunTimeTicks = TimeSpan.FromMinutes(3).Ticks;
        var user = CreateUser();
        var queueManager = NewQueue();
        Context context = TestHelpers.CreateScreenlessContext("echo-dot");

        SkillResponse response = _launch.BuildAudioPlayerResponse(
            PlayBehavior.ReplaceAll, StaticUrl(song), song.Id.ToString(), song, user, context, queueManager: queueManager);

        var directive = Assert.IsType<AudioPlayerPlayDirective>(Assert.Single(response.Response.Directives));
        Assert.Contains(song.Id.ToString(), directive.AudioItem.Stream.Url, StringComparison.Ordinal);
        Assert.Equal(song.Id.ToString(), queueManager.GetLastPlayedItemId("echo-dot"));
    }

    [Fact]
    public void AudioPlayerPlay_ExplicitlyZeroRuntimeEpisode_StillPlays()
    {
        // The JF-950 constraint pin: podcast Episodes are MediaType=Video and the
        // .strm shape carries a zero or unknown runtime, yet they are live-verified
        // playable through /Audio (the JF-587 screenless degrade and JF-589
        // podcast-listen routes), so Movie/Episode are exempt from the chokepoint
        // refusal even when the runtime signal matches.
        var episode = new Episode { Name = "IlPost .strm episode", Id = Guid.NewGuid(), RunTimeTicks = 0 };
        var user = CreateUser();

        SkillResponse response = _launch.BuildAudioPlayerResponse(
            PlayBehavior.ReplaceAll, StaticUrl(episode), episode.Id.ToString(), episode, user, TestHelpers.CreateScreenlessContext());

        Assert.IsType<AudioPlayerPlayDirective>(Assert.Single(response.Response.Directives));
    }

    [Fact]
    public void AudioPlayerPlay_NullRuntimeAudio_StillPlays()
    {
        // The deliberate null exclusion: an unprobed or .strm audio item keeps a
        // null runtime yet plays through the static audio URL, so a NULL runtime
        // must not refuse the launch (the suite-wide bare-Audio convention pins
        // the same contract at handler level).
        var song = TestHelpers.CreateSong("Unprobed Song");
        song.RunTimeTicks = null;
        var user = CreateUser();

        SkillResponse response = _launch.BuildAudioPlayerResponse(
            PlayBehavior.ReplaceAll, StaticUrl(song), song.Id.ToString(), song, user, TestHelpers.CreateScreenlessContext());

        Assert.IsType<AudioPlayerPlayDirective>(Assert.Single(response.Response.Directives));
    }

    [Fact]
    public void AudioPlayerPlay_NullItem_StillBuildsDirective()
    {
        // Null items are a routine launch shape (the raw static URL contract on
        // ResolveAudioLaunchSource); the gate must keep today's behavior for them.
        string itemId = Guid.NewGuid().ToString();
        var user = CreateUser();

        SkillResponse response = _launch.BuildAudioPlayerResponse(
            PlayBehavior.ReplaceAll, $"https://test.example.com/Audio/{itemId}/stream?static=true&api_key=tok", itemId, null, user, TestHelpers.CreateScreenlessContext());

        Assert.IsType<AudioPlayerPlayDirective>(Assert.Single(response.Response.Directives));
    }

    // ---- Family: the shared predicate's exact contract ----

    [Fact]
    public void Predicate_LiveTvKinds_AreUnplayableRegardlessOfRuntime()
    {
        Assert.True(PlaybackLaunchBuilder.IsUnplayableByAudioLaunch(LiveChannel()));
        Assert.True(PlaybackLaunchBuilder.IsUnplayableByAudioLaunch(
            new LiveTvProgram { Name = "News", Id = Guid.NewGuid(), RunTimeTicks = TimeSpan.FromMinutes(30).Ticks }));
    }

    [Fact]
    public void Predicate_NullRuntimeIsNotASignal_ExplicitZeroOrNegativeIs()
    {
        var song = TestHelpers.CreateSong();
        song.RunTimeTicks = null;
        Assert.False(PlaybackLaunchBuilder.IsUnplayableByAudioLaunch(song));

        song.RunTimeTicks = 0;
        Assert.True(PlaybackLaunchBuilder.IsUnplayableByAudioLaunch(song));

        song.RunTimeTicks = -1;
        Assert.True(PlaybackLaunchBuilder.IsUnplayableByAudioLaunch(song));
    }

    [Fact]
    public void Predicate_ScannedSongAndNullItem_ArePlayable()
    {
        var song = TestHelpers.CreateSong();
        song.RunTimeTicks = TimeSpan.FromMinutes(3).Ticks;
        Assert.False(PlaybackLaunchBuilder.IsUnplayableByAudioLaunch(song));
        Assert.False(PlaybackLaunchBuilder.IsUnplayableByAudioLaunch(null));

        song.RunTimeTicks = null;
        Assert.False(PlaybackLaunchBuilder.IsUnplayableByAudioLaunch(song));
    }

    [Fact]
    public void Predicate_ExplicitlyZeroRuntimeEpisode_Matches_ConsumptionExemptsIt()
    {
        // The dictated predicate shape is exactly the two named signals (live-TV
        // kinds, zero duration), so an explicitly zero-runtime Episode DOES match
        // the raw verdict; the JF-950 podcast constraint is honored at the
        // consumption sites, which exempt Movie/Episode (pinned above).
        var episode = new Episode { Name = "Pilot", Id = Guid.NewGuid(), RunTimeTicks = 0 };
        Assert.True(PlaybackLaunchBuilder.IsUnplayableByAudioLaunch(episode));
    }
}
