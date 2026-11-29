using System.Linq;
using global::Alexa.NET;
using global::Alexa.NET.Request.Type;
using global::Alexa.NET.Response;
using global::Alexa.NET.Response.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Unit;

/// <summary>
/// JF-983 (issue #48): the PlaybackController tap-command response contract,
/// enforced on the success path by
/// <see cref="BaseHandler.ApplyPlaybackControllerResponseContract(SkillResponse)"/>
/// (the failure paths join the event-aware degrade via
/// <see cref="BaseHandler.IsEventRequest"/>). Amazon's PlaybackController
/// Interface Reference: "When responding to any PlaybackController request, you
/// can only respond with AudioPlayer directives. The response can't include any
/// of the standard properties such as outputSpeech, card, or reprompt"; the
/// per-command sections add "Any other directives from other interfaces, such a
/// Dialog directive"; the reporter's hardware error text (PauseCommandIssued,
/// issue #48) adds "Response may not have shouldEndSession set to false". Amazon
/// discards the WHOLE response for a violation, which is how the pause tap's
/// AudioPlayer.Stop directive used to be silently thrown away.
/// </summary>
public class PlaybackControllerResponseContractTests
{
    /// <summary>
    /// The reporter's exact invalid shape: speech + open session + Stop directive
    /// (the JF-482 flag-on pause response sent to a PauseCommandIssued).
    /// </summary>
    private static SkillResponse InvalidTapResponse()
    {
        SkillResponse response = BaseHandler.BuildPauseResponse(true, "en-US");
        response.Response.Card = new StandardCard { Title = "t", Content = "c" };
        response.Response.Reprompt = new Reprompt { OutputSpeech = new PlainTextOutputSpeech { Text = "r" } };
        response.Response.Directives.Add(new DialogElicitSlot("slot"));
        return response;
    }

    [Fact]
    public void StripsSpeechCardReprompt_ForcesSessionClosed_KeepsAudioPlayerDirectives()
    {
        SkillResponse response = InvalidTapResponse();

        var fixes = BaseHandler.ApplyPlaybackControllerResponseContract(response);

        Assert.Null(response.Response.OutputSpeech);
        Assert.Null(response.Response.Card);
        Assert.Null(response.Response.Reprompt);
        Assert.True(response.Response.ShouldEndSession);
        // The Stop directive SURVIVES: losing it was the bug (the tap must stop
        // playback).
        Assert.Contains(response.Response.Directives, d => d is StopDirective);
        Assert.DoesNotContain(response.Response.Directives, d => d is DialogElicitSlot);
        Assert.Contains(fixes, f => f.Contains("outputSpeech", System.StringComparison.Ordinal));
        Assert.Contains(fixes, f => f.Contains("card", System.StringComparison.Ordinal));
        Assert.Contains(fixes, f => f.Contains("reprompt", System.StringComparison.Ordinal));
        Assert.Contains(fixes, f => f.Contains("shouldEndSession", System.StringComparison.Ordinal));
        Assert.Contains(fixes, f => f.Contains("non-AudioPlayer directives", System.StringComparison.Ordinal));
    }

    [Fact]
    public void CompliantResponse_NoFixesApplied()
    {
        // The flag-off pause shape (silent, session ended, Stop directive): the
        // pause tap leg's source shape, so the sanitizer stays quiet on the happy
        // path and a firing sanitizer is a leg-bug signal.
        SkillResponse response = BaseHandler.BuildPauseResponse();

        var fixes = BaseHandler.ApplyPlaybackControllerResponseContract(response);

        Assert.Empty(fixes);
        Assert.Contains(response.Response.Directives, d => d is StopDirective);
    }

    [Fact]
    public void EmptyResponse_NoFixesApplied()
    {
        // ResponseBuilder.Empty(): ShouldEndSession=true, no standard properties,
        // no directives (the library shape the already-PLAYING resume arm and the
        // adjacent-serve edges rely on). Already compliant.
        SkillResponse response = ResponseBuilder.Empty();

        var fixes = BaseHandler.ApplyPlaybackControllerResponseContract(response);

        Assert.Empty(fixes);
        Assert.True(response.Response.ShouldEndSession);
    }

    [Fact]
    public void VideoAppLaunchDirective_Stripped_BeforeShouldEndSessionFix()
    {
        // A VideoApp.Launch directive is banned on the tap class AND implements
        // IEndSessionDirective, whose value the ResponseBody.ShouldEndSession
        // getter prefers over the stored one. The contract must strip the
        // directive BEFORE reading shouldEndSession, so the false->true fix reads
        // the store (false) rather than the directive's null.
        var response = new SkillResponse
        {
            Version = "1.0",
            Response = new ResponseBody { ShouldEndSession = false }
        };
        response.Response.Directives.Add(new VideoAppDirective());

        var fixes = BaseHandler.ApplyPlaybackControllerResponseContract(response);

        Assert.Empty(response.Response.Directives);
        Assert.True(response.Response.ShouldEndSession);
        Assert.Contains(fixes, f => f.Contains("non-AudioPlayer directives", System.StringComparison.Ordinal));
        Assert.Contains(fixes, f => f.Contains("shouldEndSession", System.StringComparison.Ordinal));
    }

    [Fact]
    public void ClearQueueDirective_Kept_AllThreeAudioPlayerFamiliesAllowed()
    {
        var response = new SkillResponse
        {
            Version = "1.0",
            Response = new ResponseBody { ShouldEndSession = true }
        };
        response.Response.Directives.Add(new StopDirective());
        response.Response.Directives.Add(new ClearQueueDirective { ClearBehavior = ClearBehavior.ClearAll });
        response.Response.Directives.Add(new AudioPlayerPlayDirective());

        var fixes = BaseHandler.ApplyPlaybackControllerResponseContract(response);

        Assert.Empty(fixes);
        Assert.Equal(3, response.Response.Directives.Count);
        Assert.All(response.Response.Directives, d => Assert.StartsWith("AudioPlayer.", d.Type, System.StringComparison.Ordinal));
    }
}
