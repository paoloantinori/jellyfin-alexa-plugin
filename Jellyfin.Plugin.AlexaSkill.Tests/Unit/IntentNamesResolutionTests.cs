using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Unit;

/// <summary>
/// JF-1005: pins of the ONE intent-name core (<see cref="IntentNames.TryGetIntentName"/>)
/// and its two convention wrappers, especially the NULL-NAME edge the three former
/// hand-rolled copies answered differently (the pipeline logs "none", the registry and
/// the metrics counter fall back to the request type). The empty-string-name row pins
/// that an empty name is PRESENT (the pre-JF-1005 ternaries passed it through; only a
/// null name is "no name").
/// </summary>
public class IntentNamesResolutionTests
{
    private static IntentRequest NamedIntent(string name)
        => new() { Intent = new Intent { Name = name } };

    [Fact]
    public void TryGetIntentName_NamedIntent_ReturnsTheName()
        => Assert.Equal("PlayAlbumIntent", IntentNames.TryGetIntentName(NamedIntent("PlayAlbumIntent")));

    [Fact]
    public void TryGetIntentName_NullNameEdge_ReadsNull()
    {
        // The null-name edge. A null INTENT is the reachable shape: Alexa.NET's
        // Intent.Name setter itself throws on a null string (IntentSignature
        // NRE), so a null Name cannot be constructed to arrive at the helpers.
        Assert.Null(IntentNames.TryGetIntentName(new IntentRequest { Intent = null }));
    }

    [Fact]
    public void TryGetIntentName_EmptyName_IsPresentNotMissing()
        => Assert.Equal(string.Empty, IntentNames.TryGetIntentName(NamedIntent(string.Empty)));

    [Theory]
    [InlineData(false)] // LaunchRequest: a non-intent request
    [InlineData(true)] // a null request
    public void TryGetIntentName_NonIntentShapes_ReadNull(bool nullRequest)
        => Assert.Null(IntentNames.TryGetIntentName(nullRequest ? null : new LaunchRequest()));

    [Fact]
    public void IntentNameOrType_UnnamedIntent_FallsBackToTheRequestType()
    {
        Assert.Equal("IntentRequest", IntentNames.IntentNameOrType(new IntentRequest { Intent = null }, "IntentRequest"));
        Assert.Equal("SessionEndedRequest", IntentNames.IntentNameOrType(new SessionEndedRequest(), "SessionEndedRequest"));
        Assert.Equal("unknown", IntentNames.IntentNameOrType(null, "unknown"));
    }

    [Fact]
    public void IntentNameOrNone_UnnamedIntent_ReadsNone()
    {
        // The pipeline convention: "none" ONLY for an intent request without a
        // name; a non-intent request still reads as its request type.
        Assert.Equal("none", IntentNames.IntentNameOrNone(new IntentRequest { Intent = null }, "IntentRequest"));
        Assert.Equal("LaunchRequest", IntentNames.IntentNameOrNone(new LaunchRequest(), "LaunchRequest"));
        Assert.Equal("unknown", IntentNames.IntentNameOrNone(null, "unknown"));
    }

    [Fact]
    public void BothConventions_AgreeOnEveryNamedIntent()
    {
        Request named = NamedIntent("FindSongIntent");
        Assert.Equal("FindSongIntent", IntentNames.IntentNameOrType(named, "IntentRequest"));
        Assert.Equal("FindSongIntent", IntentNames.IntentNameOrNone(named, "IntentRequest"));
    }
}
