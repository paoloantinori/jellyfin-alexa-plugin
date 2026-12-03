using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml.Serialization;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Entities;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Unit;

/// <summary>
/// JF-950 item 1, the store half: the account-linking token is random
/// (32 bytes, hex), stored only as its SHA-256 hash, resolvable back to the
/// user, revocable, pruned at the per-user cap, and supplemented by the
/// legacy identifier fallback that keeps pre-upgrade links working.
/// </summary>
public class LinkingTokenStoreTests
{
    private static readonly Regex Hex64 = new("^[0-9A-F]{64}$", RegexOptions.Compiled);

    private static string ExpectedHash(string token)
        => TestHelpers.Sha256Hex(token);

    private static PluginConfiguration ConfigWithUser(out Entities.User user)
    {
        var config = new PluginConfiguration();
        user = new Entities.User { Id = Guid.NewGuid(), InvocationName = "test" };
        config.AddUser(user);
        return config;
    }

    [Fact]
    public void IssueToken_Returns64UppercaseHexChars()
    {
        ConfigWithUser(out var user);

        string token = LinkingTokenStore.IssueToken(user);

        Assert.Matches(Hex64, token);
        Assert.Equal(64, token.Length);
    }

    [Fact]
    public void IssueToken_UniqueAcrossCalls()
    {
        ConfigWithUser(out var user);

        string first = LinkingTokenStore.IssueToken(user);
        string second = LinkingTokenStore.IssueToken(user);

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void IssueToken_SetsStickyUpgradedFlag()
    {
        ConfigWithUser(out var user);

        Assert.False(user.LinkingTokenUpgraded);
        LinkingTokenStore.IssueToken(user);
        Assert.True(user.LinkingTokenUpgraded);
    }

    [Fact]
    public void IssueToken_StoresHashOnly_PlaintextAbsentFromSerializedConfig()
    {
        PluginConfiguration config = ConfigWithUser(out var user);

        string token = LinkingTokenStore.IssueToken(user);

        // The persisted form is the whole PluginConfiguration (the same class
        // XmlSerializer writes to disk in production).
        var serializer = new XmlSerializer(typeof(PluginConfiguration));
        using var writer = new StringWriter();
        serializer.Serialize(writer, config);
        string xml = writer.ToString();

        // The plaintext credential must not survive anywhere in the config...
        Assert.DoesNotContain(token, xml);
        // ...while its hash does, proving the entry itself persisted.
        Assert.Contains(ExpectedHash(token), xml);
        Assert.NotNull(user.ApiTokens);
        Assert.Single(user.ApiTokens);
        Assert.Equal(ExpectedHash(token), user.ApiTokens![0].TokenHash);
        Assert.StartsWith("linked ", user.ApiTokens[0].Label, StringComparison.Ordinal);
    }

    [Fact]
    public void TryResolve_ValidToken_ResolvesUser()
    {
        PluginConfiguration config = ConfigWithUser(out var user);
        string token = LinkingTokenStore.IssueToken(user);

        bool resolved = LinkingTokenStore.TryResolve(config, token, out var resolvedUser);

        Assert.True(resolved);
        Assert.Same(user, resolvedUser);
    }

    [Fact]
    public void TryResolve_RevokedByRemoval_StopsResolving()
    {
        PluginConfiguration config = ConfigWithUser(out var user);
        string token = LinkingTokenStore.IssueToken(user);
        string hash = ExpectedHash(token);
        Assert.True(LinkingTokenStore.Revoke(user, hash));

        Assert.False(LinkingTokenStore.TryResolve(config, token, out var resolvedUser));
        Assert.Null(resolvedUser);
        Assert.Empty(user.ApiTokens!);
    }

    [Fact]
    public void TryResolve_RevokedFlagEntry_NeverResolves()
    {
        // The endpoint removes entries, but a future or hand-edited config that
        // sets the flag instead must get the intended refusal, not a silent accept.
        PluginConfiguration config = ConfigWithUser(out var user);
        string token = LinkingTokenStore.IssueToken(user);
        user.ApiTokens![0].Revoked = true;

        Assert.False(LinkingTokenStore.TryResolve(config, token, out _));
    }

    [Fact]
    public void TryResolve_UnknownToken_DoesNotResolve()
    {
        PluginConfiguration config = ConfigWithUser(out var user);
        LinkingTokenStore.IssueToken(user);
        string unknown = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        Assert.False(LinkingTokenStore.TryResolve(config, unknown, out var resolvedUser));
        Assert.Null(resolvedUser);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void TryResolve_NullOrWhitespace_DoesNotResolve(string? token)
    {
        PluginConfiguration config = ConfigWithUser(out var user);
        LinkingTokenStore.IssueToken(user);

        Assert.False(LinkingTokenStore.TryResolve(config, token, out var resolvedUser));
        Assert.Null(resolvedUser);
    }

    [Fact]
    public void TryResolve_LegacyIdentifierShape_ResolvesUser()
    {
        // The migration fallback: an account linked before random tokens has
        // Amazon echoing the bare user GUID back as the access token.
        PluginConfiguration config = ConfigWithUser(out var user);

        bool resolved = LinkingTokenStore.TryResolve(config, user.Id.ToString(), out var resolvedUser);

        Assert.True(resolved);
        Assert.Same(user, resolvedUser);
    }

    [Fact]
    public void TryResolve_LegacyIdentifierUnknownUser_DoesNotResolve()
    {
        PluginConfiguration config = ConfigWithUser(out var user);

        Assert.False(LinkingTokenStore.TryResolve(config, Guid.NewGuid().ToString(), out var resolvedUser));
        Assert.Null(resolvedUser);
    }

    [Fact]
    public void TryResolve_RandomTokenDoesNotFallBackToGuidParse()
    {
        // A 64-hex token is never a valid Guid string form, so the legacy
        // fallback cannot accidentally resolve it.
        PluginConfiguration config = ConfigWithUser(out var user);
        string token = LinkingTokenStore.IssueToken(user);

        Assert.False(Guid.TryParse(token, out _));
        Assert.True(LinkingTokenStore.TryResolve(config, token, out _));
    }

    [Fact]
    public void IssueToken_PrunesOldest_AtCap()
    {
        PluginConfiguration config = ConfigWithUser(out var user);

        // Mint to the cap, then pin strictly increasing CreatedAt values so
        // the prune decision is deterministic (List.Sort is unstable and
        // consecutive UtcNow reads can tie).
        string[] tokens = new string[LinkingTokenStore.MaxTokensPerUser];
        for (int i = 0; i < tokens.Length; i++)
        {
            tokens[i] = LinkingTokenStore.IssueToken(user);
            user.ApiTokens![i].CreatedAt = DateTime.UtcNow.AddMinutes(i);
        }

        string overflow = LinkingTokenStore.IssueToken(user);

        Assert.Equal(LinkingTokenStore.MaxTokensPerUser, user.ApiTokens!.Count);
        // The oldest (tokens[0]) was pruned; the fresh token is live.
        Assert.False(LinkingTokenStore.TryResolve(config, tokens[0], out _));
        Assert.True(LinkingTokenStore.TryResolve(config, overflow, out _));
        Assert.True(LinkingTokenStore.TryResolve(config, tokens[^1], out _));
    }

    [Fact]
    public void Revoke_UnknownHash_ReturnsFalse()
    {
        PluginConfiguration config = ConfigWithUser(out var user);
        string token = LinkingTokenStore.IssueToken(user);

        Assert.False(LinkingTokenStore.Revoke(user, ExpectedHash(token + "x")));
        Assert.Single(user.ApiTokens!);
    }

    [Fact]
    public void Revoke_TargetsOnlyTheMatchingEntry()
    {
        PluginConfiguration config = ConfigWithUser(out var user);
        string first = LinkingTokenStore.IssueToken(user);
        string second = LinkingTokenStore.IssueToken(user);

        Assert.True(LinkingTokenStore.Revoke(user, ExpectedHash(first)));

        Assert.False(LinkingTokenStore.TryResolve(config, first, out _));
        Assert.True(LinkingTokenStore.TryResolve(config, second, out var survivor));
        Assert.Same(user, survivor);
    }

    [Fact]
    public void TryResolve_LegacyIdentifierShape_RetiredAfterFirstRandomMint()
    {
        // The convergence the config page promises: a re-link upgrades the
        // token shape, so the bare GUID stops authenticating that user.
        PluginConfiguration config = ConfigWithUser(out var user);
        Assert.True(LinkingTokenStore.TryResolve(config, user.Id.ToString(), out _));

        string token = LinkingTokenStore.IssueToken(user);

        Assert.False(LinkingTokenStore.TryResolve(config, user.Id.ToString(), out var retired));
        Assert.Null(retired);
        Assert.True(LinkingTokenStore.TryResolve(config, token, out _));
    }

    [Fact]
    public void TryResolve_LegacyIdentifierShape_StaysRetiredAfterRevokingAllTokens()
    {
        // The retirement is STICKY (JF-950 review): revoking every stored
        // token must not silently regress the authentication back to the
        // identifier-as-credential shape.
        PluginConfiguration config = ConfigWithUser(out var user);
        string token = LinkingTokenStore.IssueToken(user);
        Assert.True(LinkingTokenStore.Revoke(user, ExpectedHash(token)));

        Assert.False(LinkingTokenStore.TryResolve(config, user.Id.ToString(), out _));
    }
}
