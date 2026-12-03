using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Util;

/// <summary>
/// The account-linking token store (JF-950 item 1): the implicit-grant
/// response hands Amazon a RANDOM revocable token instead of the Jellyfin
/// user id, and the skill request path maps the presented token's SHA-256
/// back to the user. The plaintext token exists only in the redirect
/// fragment; storage keeps the hash, so the persisted config (and anything
/// that ever copies it) carries no reusable credential. The legacy
/// identifier shape (the bare user GUID Amazon echoes back for accounts
/// linked before this change) keeps resolving as the migration fallback;
/// the skill-binding gate in the request controller verifies the Amazon
/// identity on BOTH shapes, so this store widens nothing.
/// </summary>
internal static class LinkingTokenStore
{
    /// <summary>
    /// The maximum number of live tokens kept per user; the oldest entries are
    /// pruned when a fresh mint overflows the cap.
    /// </summary>
    internal const int MaxTokensPerUser = 5;

    /// <summary>
    /// Serializes every token-list write (mint, revoke) so concurrent writers
    /// cannot lose each other's entries. Readers take no lock: writers only
    /// ever REPLACE the <see cref="Entities.User.ApiTokens"/> property with a
    /// freshly built collection and never mutate a published list in place,
    /// so a reader enumerating the reference it grabbed always sees one
    /// consistent snapshot (the same discipline the Users collection itself
    /// uses for its hot-path readers).
    /// </summary>
    private static readonly object WriteLock = new();

    /// <summary>
    /// Mint a fresh random token for the user and record its hash. The caller
    /// persists the configuration afterwards (one save covers the JellyfinToken
    /// write and this entry together). Returns the PLAINTEXT token: it goes
    /// straight into the implicit-grant redirect fragment and nowhere else.
    /// </summary>
    /// <param name="user">The user completing account linking.</param>
    /// <returns>The hex-encoded 32-byte random token.</returns>
    internal static string IssueToken(Entities.User user)
    {
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var entry = new ApiToken
        {
            TokenHash = HashToken(token),
            CreatedAt = DateTime.UtcNow,
            Label = "linked " + DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        };

        lock (WriteLock)
        {
            // Sticky retirement (JF-950 review): the first mint permanently
            // retires the legacy identifier shape for this user, including
            // after every stored token is later revoked.
            user.LinkingTokenUpgraded = true;

            Collection<ApiToken> current = user.ApiTokens ?? new Collection<ApiToken>();
            var next = new List<ApiToken>(current) { entry };

            if (next.Count > MaxTokensPerUser)
            {
                // Oldest-first pruning at the per-user cap. The pruned token
                // STOPS RESOLVING: whichever device still holds it is silently
                // cut and must link again, so this is logged loudly (review
                // round: a revocation the admin never asked for must be visible).
                next.Sort(static (a, b) => a.CreatedAt.CompareTo(b.CreatedAt));
                int removing = next.Count - MaxTokensPerUser;
                for (int i = 0; i < removing; i++)
                {
                    PruneLogger().LogWarning(
                        "Pruning linking token for user {UserId} (label {Label}, created {CreatedAt}): the per-user cap of {Cap} tokens was exceeded; the device holding it must link again",
                        user.Id,
                        next[i].Label,
                        next[i].CreatedAt,
                        MaxTokensPerUser);
                }

                next.RemoveRange(0, removing);
            }

            user.ApiTokens = new Collection<ApiToken>(next);
        }

        return token;
    }

    /// <summary>
    /// Map a presented access token back to its user. A random linking token
    /// is matched by SHA-256 hash against the stored entries; the legacy
    /// identifier shape (a bare user GUID, the pre-JF-950 token) resolves
    /// exactly as the old direct lookup did for users that still hold no
    /// random tokens, so existing links keep working, and the first re-link
    /// retires the identifier shape for that user. Null, unknown, revoked, or
    /// retired tokens resolve to false and the caller answers the same
    /// unknown-user refusal the identifier-only lookup always produced.
    /// </summary>
    /// <param name="config">The plugin configuration holding the users.</param>
    /// <param name="token">The access token from the request context.</param>
    /// <param name="user">The resolved user, or null.</param>
    /// <returns>True when the token resolved to a user.</returns>
    internal static bool TryResolve(PluginConfiguration config, string? token, out Entities.User? user)
    {
        user = null;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        // The two shapes cannot collide: the random token is 64 hex chars
        // (never a valid Guid string form), and a legacy GUID's hash only
        // matches a stored entry if Amazon is echoing a token we minted.
        string hash = HashToken(token);
        foreach (Entities.User candidate in config.Users)
        {
            Collection<ApiToken>? tokens = candidate.ApiTokens;
            if (tokens == null)
            {
                continue;
            }

            foreach (ApiToken entry in tokens)
            {
                if (!entry.Revoked && string.Equals(entry.TokenHash, hash, StringComparison.Ordinal))
                {
                    user = candidate;
                    return true;
                }
            }
        }

        // Migration fallback: the pre-JF-950 link shape is the bare user id.
        // It resolves ONLY while the user has never minted a random token:
        // the first mint permanently retires the identifier shape for the
        // user (the sticky LinkingTokenUpgraded flag), which is what the
        // config page's "upgrades on the next re-link" note promises, and
        // revoking every stored token afterwards cannot re-arm it (JF-950
        // review: "revoke all" must not silently regress to the
        // identifier-as-credential shape). One documented corner: a second
        // Amazon account still presenting the GUID for the same Jellyfin user
        // must re-link itself after the first one mints.
        if (Guid.TryParse(token, out Guid legacyUserId))
        {
            if (config.GetUserById(legacyUserId) is { LinkingTokenUpgraded: false } legacyUser)
            {
                user = legacyUser;
                return true;
            }

            return false;
        }

        return false;
    }

    /// <summary>
    /// Remove one token entry from the user's list. The caller persists the
    /// configuration; once persisted, the token stops resolving and the next
    /// skill request presenting it gets the unknown-user refusal. The legacy
    /// identifier-shaped token is NOT in the stored list and cannot be
    /// revoked here: fully cutting a link created before the upgrade requires
    /// completing account linking again, which mints a random token that IS
    /// revocable (the config page note says the same).
    /// </summary>
    /// <param name="user">The owning user.</param>
    /// <param name="tokenHash">The stored hash of the token to revoke.</param>
    /// <returns>True when a live entry carried that hash and was removed.</returns>
    internal static bool Revoke(Entities.User user, string tokenHash)
    {
        if (string.IsNullOrWhiteSpace(tokenHash))
        {
            return false;
        }

        lock (WriteLock)
        {
            Collection<ApiToken>? current = user.ApiTokens;
            if (current == null)
            {
                return false;
            }

            for (int i = 0; i < current.Count; i++)
            {
                if (string.Equals(current[i].TokenHash, tokenHash, StringComparison.Ordinal))
                {
                    var next = new List<ApiToken>(current);
                    next.RemoveAt(i);
                    user.ApiTokens = new Collection<ApiToken>(next);
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// The single hash definition: SHA-256 over the UTF-8 token bytes,
    /// hex-encoded. Resolution and storage both go through here so the
    /// compared strings are always the same encoding of the same digest.
    /// </summary>
    /// <param name="token">The plaintext token.</param>
    /// <returns>The hex-encoded SHA-256 digest.</returns>
    private static string HashToken(string token)
        => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));

    /// <summary>
    /// The store's logger, resolved per call: the plugin instance does not
    /// exist while tests construct bare configurations.
    /// </summary>
    /// <returns>An <see cref="ILogger"/> for the store.</returns>
    private static ILogger PruneLogger()
        => (Plugin.Instance?.LoggerFactory ?? NullLoggerFactory.Instance).CreateLogger("Jellyfin.Plugin.AlexaSkill.Alexa.Util.LinkingTokenStore");
}
