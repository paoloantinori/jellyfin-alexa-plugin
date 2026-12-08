using System;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Alexa.Cast;

/// <summary>
/// Pins the cast token TTL (JF-1011, the spike's fact d): the cast mint's whole point
/// is that the token riding a cast URL (broadcast verbatim by the Chromecast receiver
/// in MEDIA_STATUS to every LAN sender) lives HOURS, not the Echo path's 10h. The
/// TTL parameter is optional at the mint, so a future edit that drops it compiles
/// clean and silently reverts the bound: this pin is the guard (code-review A9).
/// </summary>
public sealed class CastStreamUrlTtlTests
{
    [Fact]
    public void BuildCastStreamUrl_MintsATokenAtTheCastTtl()
    {
        var config = new PluginConfiguration
        {
            ServerAddress = "https://example.org",
            StreamProxyEnabled = true,
            StreamTokenSecret = "ttl-pin-secret",
        };
        DateTime before = DateTime.UtcNow;

        string? url = PlaybackLaunchBuilder.BuildCastStreamUrl(config, Guid.NewGuid().ToString("N"), Guid.NewGuid());

        Assert.NotNull(url);
        // The URL shape: ...?token={expiresUnix}.{hmac}&u={userId}; the expiry is the
        // token's first dot-separated field.
        string token = url![(url.IndexOf("token=", StringComparison.Ordinal) + "token=".Length)..];
        token = token[..token.IndexOf('&')];
        long expiresUnix = long.Parse(token[..token.IndexOf('.')]);
        var expiry = DateTimeOffset.FromUnixTimeSeconds(expiresUnix).UtcDateTime;

        // The pin: the cast token expires at ~CastTokenTtl (2h), not the 10h default.
        // A 30-minute slack absorbs mint-side clock arithmetic without letting a 10h
        // regression pass (10h is 8h beyond the upper bound).
        TimeSpan age = expiry - before;
        Assert.InRange(age.TotalHours, PlaybackLaunchBuilder.CastTokenTtl.TotalHours - 0.5, PlaybackLaunchBuilder.CastTokenTtl.TotalHours + 0.5);
    }
}
