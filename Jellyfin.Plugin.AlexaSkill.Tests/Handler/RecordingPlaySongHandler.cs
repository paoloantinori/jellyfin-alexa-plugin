using System.Threading.Tasks;
using global::Alexa.NET.Request;
using global::Alexa.NET.Request.Type;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-501 test seam for PlaySong-miss suites: overrides
/// <c>SendProgressiveResponse</c> to capture the "searching" progressive ping so
/// a miss run never touches the Alexa API. Hoisted on the third verbatim copy the
/// JF-999 round added (MissCapabilityHintTests, CrossMediaVideoFallbackTests,
/// SongSuggestionVideoPreemptionTests); the primary-ctor variant in
/// RemainingSiteUnplayableSkipTests discards the capture and is deliberately NOT
/// this shape.
/// </summary>
internal sealed class RecordingPlaySongHandler : PlaySongIntentHandler
{
    public ProgressiveSpeechCapture Progressive { get; } = new();

    public RecordingPlaySongHandler(HandlerTestFixture fx)
        : base(
            fx.SessionManager.Object,
            fx.Config,
            fx.LibraryManager.Object,
            fx.UserManager.Object,
            fx.UserDataManager.Object,
            fx.LoggerFactory)
    {
    }

    protected override Task<bool> SendProgressiveResponse(Context context, Request request, string message)
        => Progressive.Record(context, request, message);
}
