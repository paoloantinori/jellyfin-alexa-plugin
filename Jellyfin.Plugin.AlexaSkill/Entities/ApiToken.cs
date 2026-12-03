#pragma warning disable CS8618

using System;

namespace Jellyfin.Plugin.AlexaSkill.Entities;

/// <summary>
/// One stored account-linking token (JF-950 item 1): the implicit-grant
/// response hands Amazon a random token, and only this record, keyed by the
/// token's SHA-256 hash, maps it back to the owning user. The PLAINTEXT token
/// exists solely in the redirect fragment Amazon consumes; it is never
/// persisted, logged, or echoed anywhere. XmlSerializer-safe by shape (plain
/// property DTO, no dictionary), mirroring the persisted DTO treatment of the
/// sibling per-user state on <see cref="User"/>.
/// </summary>
public class ApiToken
{
    /// <summary>
    /// Gets or sets the SHA-256 hash of the token, hex-encoded. Storing the
    /// digest keeps the on-disk config (and every copy of it) free of a
    /// reusable credential: the hash cannot be presented back to the skill
    /// endpoint, because resolution hashes the presented value again.
    /// </summary>
    public string TokenHash { get; set; }

    /// <summary>
    /// Gets or sets the UTC mint time, which drives oldest-first pruning at
    /// <c>LinkingTokenStore.MaxTokensPerUser</c> entries and the config page's
    /// row label.
    /// </summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// Gets or sets the last UTC time a request resolved through this token.
    /// Reserved: no code writes it today (deliberately: no persist per request,
    /// per the JF-950 no-write-per-request rule) and the config page does not
    /// render it. If an opportunistic writer ever lands, re-add the display;
    /// until then the field stays serialized null.
    /// </summary>
    public DateTime? LastUsedAt { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this token was revoked. The
    /// revocation endpoint removes the entry outright, so a stored entry is
    /// normally live; the resolver still checks the flag so a future or
    /// hand-edited configuration that sets it gets the intended refusal
    /// instead of a silent accept.
    /// </summary>
    public bool Revoked { get; set; }

    /// <summary>
    /// Gets or sets the human-facing row label ("linked &lt;date&gt;" by default).
    /// </summary>
    public string Label { get; set; }
}
