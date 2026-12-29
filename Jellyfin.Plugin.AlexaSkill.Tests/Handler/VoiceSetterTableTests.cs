#nullable enable
using System;
using System.Collections.Generic;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-1027 phase-1 pins for the voice-setter table: the row registry routes
/// by intent name, the flow applies the per-user write only through the
/// row's delegate, an unresolvable slot keeps the stored value and answers
/// the not-understood Tell, and the confirmation is a session-closing Tell
/// resolved through the locale keys. The PodcastAdvanceIntentHandlerTests
/// remain the zero-behavior pin of the refactored handler.
/// </summary>
[Collection("Plugin")]
public class VoiceSetterTableTests : PluginTestBase, IDisposable
{
    private readonly PluginConfiguration _config = new();
    private readonly ILoggerFactory _loggerFactory = LoggerFactory.Create(b => { });
    private readonly ILogger _logger;

    public VoiceSetterTableTests()
    {
        TestHelpers.EnsurePluginInstance(_config, _loggerFactory, cfg => { }, "jf1027-table-test");
        _logger = _loggerFactory.CreateLogger<VoiceSetterTableTests>();
    }

    public void Dispose()
    {
        _loggerFactory.Dispose();
        GC.SuppressFinalize(this);
    }

    private static IntentRequest CreateRequest(string? raw, string? id)
        => TestHelpers.CreateResolvedSlotIntent(
            IntentNames.PodcastAdvance, IntentNames.Slots.PodcastAdvanceAction,
            raw != null ? TestHelpers.ResolvedSlot(raw, raw, slotName: IntentNames.Slots.PodcastAdvanceAction, id: id) : null);

    [Fact]
    public void For_RoutesByIntentName()
    {
        Assert.Same(VoiceSetterTable.PodcastAdvance, VoiceSetterTable.For(IntentNames.PodcastAdvance));
        Assert.Null(VoiceSetterTable.For(IntentNames.PlaySong));
        Assert.Null(VoiceSetterTable.For("NotASetterIntent"));
    }

    [Theory]
    [MemberData(nameof(SetterRows))]
    public void Row_ConfirmationKeys_AreLocaleKeysNotSpeech(VoiceSetterRow row)
    {
        // The per-user hard rule is the row's contract: the delegate writes
        // Entities.User fields only. The mechanical pin here: the
        // confirmation values ARE locale keys (ResponseStrings resolves them
        // per locale), never speech text baked into the row. One theory over
        // every row, so a new setter is covered without a new fact.
        foreach (var key in new[] { row.OnConfirmationKey, row.OffConfirmationKey, row.NotUnderstoodKey })
        {
            Assert.NotEqual(key, ResponseStrings.Get(key, "it-IT"));
            Assert.NotEqual(key, ResponseStrings.Get(key, "en-US"));
        }
    }

    public static TheoryData<VoiceSetterRow> SetterRows
    {
        get
        {
            var rows = new TheoryData<VoiceSetterRow>();
            foreach (var row in VoiceSetterTable.AllRows)
            {
                rows.Add(row);
            }

            return rows;
        }
    }

    [Fact]
    public void Execute_AppliesPerUserWrite_AndConfirmsSessionClosing()
    {
        var user = new Entities.User { Id = Guid.NewGuid() };

        var response = VoiceSetterTable.Execute(
            VoiceSetterTable.PodcastAdvance, CreateRequest("off", "off"), "en-US", user, _logger);

        Assert.Equal(PodcastEpisodeAdvance.SilenceAfterLatest, user.PodcastEpisodeAdvance);
        Assert.NotNull(response.Response.OutputSpeech);
        Assert.True(response.Response.ShouldEndSession);
    }

    [Fact]
    public void Execute_UnresolvableSlot_KeepsStoredValue_AnswersNotUnderstood()
    {
        var user = new Entities.User { Id = Guid.NewGuid(), PodcastEpisodeAdvance = PodcastEpisodeAdvance.NewestUnplayed };

        var response = VoiceSetterTable.Execute(
            VoiceSetterTable.PodcastAdvance, CreateRequest(null, null), "it-IT", user, _logger);

        Assert.Equal(PodcastEpisodeAdvance.NewestUnplayed, user.PodcastEpisodeAdvance);
        Assert.NotNull(response.Response.OutputSpeech);
        Assert.True(response.Response.ShouldEndSession);
    }

    [Fact]
    public void Execute_UnknownRawFill_AnswersNotUnderstood()
    {
        // A well-formed raw fill outside the decision words does NOT guess:
        // it answers the not-understood Tell and keeps the stored value.
        var user = new Entities.User { Id = Guid.NewGuid() };

        VoiceSetterTable.Execute(
            VoiceSetterTable.PodcastAdvance, CreateRequest("abilita", null), "it-IT", user, _logger);

        Assert.Null(user.PodcastEpisodeAdvance);
    }

    // ---- JF-1027 phase 2: the PostPlay row (the second voice-setter row) ----
    // The registry pin lives here; the PostPlay flow pins (the intent mapping,
    // the not-understood keep) live on PostPlayBehaviorIntentHandlerTests, the
    // real-dispatch level, so the flow is not asserted twice per row.

    [Fact]
    public void For_RoutesPostPlayRow()
    {
        Assert.Same(VoiceSetterTable.PostPlay, VoiceSetterTable.For(IntentNames.PostPlayBehavior));
    }

    // ---- JF-1027 phase 3: the AnnounceAudioPlays row (the third setter) ----
    // The registry pin lives here; the flow pins (the literal on/off write,
    // the never-touch-global rule, the not-understood keep) live on
    // AnnounceAudioPlaysIntentHandlerTests, the real-dispatch level.

    [Fact]
    public void For_RoutesAnnounceAudioPlaysRow()
    {
        Assert.Same(VoiceSetterTable.AnnounceAudioPlays, VoiceSetterTable.For(IntentNames.AnnounceAudioPlays));
    }
}
