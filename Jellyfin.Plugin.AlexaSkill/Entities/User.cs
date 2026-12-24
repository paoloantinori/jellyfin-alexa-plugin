#pragma warning disable CS8618

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Lwa;

namespace Jellyfin.Plugin.AlexaSkill.Entities;

/// <summary>
/// Represents a skill user.
/// </summary>
public class User
{
    /// <summary>
    /// Gets or sets Id of the user, equal to the Jellyfin id.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Gets the username of the user, equal to the Jellyfin username.
    /// </summary>
    public string Username
    {
        get
        {
            if (Id == Guid.Empty || Plugin.Instance == null)
            {
                return string.Empty;
            }

            return Plugin.Instance.UserManager.GetUserById(Id)?.Username ?? string.Empty;
        }
    }

    /// <summary>
    /// Gets or sets the token for the Jellyfin API.
    /// </summary>
    [JsonIgnore]
    public string? JellyfinToken { get; set; }

    /// <summary>
    /// True when a usable Jellyfin token is stored. The ONE named form of the token-presence
    /// discriminator (JF-535b): three call sites carried hand-rolled emptiness checks that had
    /// drifted between IsNullOrEmpty and IsNullOrWhiteSpace (User.TryTransitionToReady,
    /// BaseHandler.BuildSessionMissResponse, LiveTvStreamResolver); route new checks through
    /// here. Serialized shapes: System.Text.Json is this entity's payload serializer (the
    /// config API), so the ignore attribute is STJ's; the on-disk XmlSerializer omits get-only
    /// properties on its own.
    /// </summary>
    [JsonIgnore]
    [MemberNotNullWhen(true, nameof(JellyfinToken))]
    public bool HasJellyfinToken => !string.IsNullOrWhiteSpace(JellyfinToken);

    /// <summary>
    /// Gets or sets the device token for accessing SMAPI.
    /// </summary>
    [JsonIgnore]
    public DeviceToken? SmapiDeviceToken { get; set; }

    /// <summary>
    /// Gets or sets the persisted SMAPI refresh token for restart recovery.
    /// </summary>
    public string? SmapiRefreshToken { get; set; }

    /// <summary>
    /// Gets or sets the user skill.
    /// </summary>
    public UserSkill? UserSkill { get; set; }

    /// <summary>
    /// Gets or sets the skill status.
    /// </summary>
    public UserSkillStatus? UserSkillStatus { get; set; }

    /// <summary>
    /// Gets or sets the invocation name.
    /// </summary>
    public string InvocationName { get; set; }

    /// <summary>
    /// Gets or sets the Alexa person ID for voice-based user identification.
    /// When a voice profile is recognized, this maps the speaker to this Jellyfin user.
    /// </summary>
    public string? AlexaPersonId { get; set; }

    /// <summary>
    /// Gets or sets the stored account-linking tokens (JF-950 item 1): each
    /// entry is the SHA-256 hash of a random token handed to Amazon at an
    /// implicit-grant completion. Null or empty on users never linked (or
    /// linked before the upgrade, whose legacy identifier-shaped token is
    /// resolved by the store's fallback instead of living here). Written only
    /// through <c>LinkingTokenStore</c>, which REPLACES the whole collection
    /// (never mutates it in place) so hot-path readers that grabbed the
    /// reference always enumerate one consistent snapshot. XmlSerializer-safe
    /// (a Collection of a plain DTO, not a dictionary).
    /// </summary>
#pragma warning disable CA2227
    public Collection<ApiToken>? ApiTokens { get; set; }
#pragma warning restore CA2227

    /// <summary>
    /// True once this user has issued at least one random linking token
    /// (JF-950 item 1): the legacy bare-GUID identifier shape is permanently
    /// retired for the user from that moment, INCLUDING when every stored
    /// token is later revoked, so revoking all tokens cannot silently regress
    /// the authentication back to the identifier-as-credential shape. Sticky
    /// by design; never cleared. The config page's "upgrades to a random
    /// token on the next re-link" note describes exactly this transition.
    /// </summary>
    public bool LinkingTokenUpgraded { get; set; }

    /// <summary>
    /// Gets or sets the list of Jellyfin library IDs this user allows Alexa to access.
    /// When null or empty, all libraries are accessible (backward compatible default).
    /// Each ID is the GUID of a Jellyfin media folder (library).
    /// </summary>
#pragma warning disable CA2227
    public List<string>? AllowedLibraryIds { get; set; }
#pragma warning restore CA2227

    public FuzzyMatchBehavior FuzzyMatchBehavior { get; set; } = FuzzyMatchBehavior.Confirm;

    public int FuzzyMatchThreshold { get; set; } = 60;

    public int FuzzySuggestionThreshold { get; set; } = 40;

    /// <summary>
    /// Gets or sets the search response mode controlling speed vs recall trade-off.
    /// When null (not explicitly set), the global default is used.
    /// When set at user level, overrides the global default.
    /// </summary>
    public SearchResponseMode? SearchResponseMode { get; set; }

    /// <summary>
    /// Gets or sets the post-play behavior controlling what happens after queue exhaustion.
    /// When null (not explicitly set), the global default is used.
    /// When set at user level, overrides the global default.
    /// </summary>
    public PostPlayBehavior? PostPlayBehavior { get; set; }

    /// <summary>
    /// Gets or sets the cross-media artist suggestion behavior: when a song/album is not
    /// found but a plausible artist is (sub-strict-threshold match), whether to offer it for
    /// confirmation, auto-serve it, or do nothing. When null, the global default is used.
    /// </summary>
    public CrossMediaArtistSuggestion? CrossMediaArtistSuggestion { get; set; }

    /// <summary>
    /// Gets or sets a per-user override for whether the skill speaks the now-playing announce
    /// ("Now playing X") when content is launched. When null (not explicitly set), the global
    /// <see cref="Configuration.PluginConfiguration.DefaultAnnounceNowPlaying"/> default is used.
    /// Resume/restart announces (position/restart info) are not governed by this setting.
    /// Governs video-launch and audiobook fresh-start announces only.
    /// </summary>
    public bool? AnnounceNowPlaying { get; set; }

    /// <summary>
    /// Gets or sets a per-user override for whether the skill speaks the now-playing announce on
    /// MUSIC plays (PlaySong/PlayAlbum/PlayArtistSongs). When null (not explicitly set), the
    /// global <see cref="Configuration.PluginConfiguration.AnnounceAudioPlays"/> default (false)
    /// is used.
    /// </summary>
    public bool? AnnounceAudioPlays { get; set; }

    /// <summary>
    /// Gets or sets a per-user override for whether "play album X" resumes at the first
    /// track not yet finished (the default, normal media behavior) or always starts the
    /// album from track 1. When null (not explicitly set), the global
    /// <see cref="Configuration.PluginConfiguration.DefaultAlbumResumeEnabled"/> default
    /// (true) is used.
    /// </summary>
    public bool? AlbumResumeEnabled { get; set; }

    /// <summary>
    /// Gets or sets a per-user override for whether music (Audio items) plays via VideoApp
    /// (native seek bar, requires ffmpeg video-audio encode) or plain AudioPlayer (raw stream,
    /// zero ffmpeg, instant, no seek bar). When null (not explicitly set), the global
    /// <see cref="Configuration.PluginConfiguration.NativeControlsForAudio"/> default is used.
    /// True forces VideoApp for this user; false forces plain AudioPlayer for this user.
    /// Audiobooks are governed by <see cref="Configuration.PluginConfiguration.NativeControlsForBooks"/>
    /// and are not affected by this setting.
    /// </summary>
    public bool? VideoAppForAudio { get; set; }

    /// <summary>
    /// Gets or sets the user's standing podcast playback rate in per-mille form
    /// (JF-636: 750/1000/1250/1500/1750/2000, i.e. 0.75x..2.0x in 0.25x steps).
    /// Applied when a podcast play launches (fresh plays start at this rate)
    /// and updated whenever a speed request names or cycles a rate. CROSS-MEDIUM
    /// BY DESIGN: the ONE rate preference is the last rate the user asked for
    /// explicitly, whatever medium it was spoken over (a "faster" during a song
    /// sets the podcast rate too; no reliable discriminator exists between
    /// album-shape podcast episodes and music tracks, and guessing wrong on
    /// music is the worse failure). Null (not explicitly set) plays at normal
    /// speed; the AudioPlayer path only, since the atempo stream is an
    /// AudioPlayer re-launch (a VideoApp-routed medium refuses the change
    /// honestly instead).
    /// </summary>
    public int? PodcastSpeedPerMille { get; set; }

    /// <summary>
    /// Gets or sets a per-user override enabling diagnostic interaction logging (JF-393):
    /// one greppable "[diag]" log line per Alexa request and playback event, with elapsed
    /// times since playback start, to troubleshoot intermittent routing issues (JF-392
    /// 'alexa stop') and support remote debugging for other users. When null (not
    /// explicitly set), the global
    /// <see cref="Configuration.PluginConfiguration.DefaultDiagnosticInteractionLogging"/>
    /// default (false) is used.
    /// </summary>
    public bool? DiagnosticInteractionLogging { get; set; }

    /// <summary>
    /// Gets or sets a per-user default cast target NAME (JF-1014): the name of a
    /// <see cref="Configuration.PluginConfiguration.CastTargets"/> row this user's
    /// requests cast to when the requesting device carries no explicit
    /// CastTargetBindings row (the device row always outranks it). Null or empty (not
    /// explicitly set) falls to the global
    /// <see cref="Configuration.PluginConfiguration.DefaultCastTarget"/>; a name
    /// matching no configured target resolves to NO cast at all, never a different
    /// speaker. XmlSerializer-safe: a plain nullable string.
    /// </summary>
    public string? DefaultCastTarget { get; set; }

    /// <summary>
    /// Gets or sets the user's episode auto-advance policy when the finishing
    /// item is the LATEST episode of a dated series (JF-1017, see
    /// <see cref="Configuration.PodcastEpisodeAdvance"/> for the three values).
    /// When null (not explicitly set, i.e. every existing user) the
    /// <see cref="Configuration.PodcastEpisodeAdvance.SilenceAfterLatest"/>
    /// default applies. Set by voice through PodcastAdvanceIntent; a mid-series
    /// (non-latest) finish is governed by no value of this setting and keeps
    /// the resolver's current behavior.
    /// </summary>
    public PodcastEpisodeAdvance? PodcastEpisodeAdvance { get; set; }

    /// <summary>
    /// Transitions skill status from AccountLinkPending to Ready if the user
    /// has completed account linking (a usable JellyfinToken is stored).
    /// </summary>
    /// <returns>True if the status was transitioned, false otherwise.</returns>
    public bool TryTransitionToReady()
    {
        if (UserSkill == null || UserSkill.UserSkillStatus != global::Jellyfin.Plugin.AlexaSkill.Entities.UserSkillStatus.AccountLinkPending)
        {
            return false;
        }

        if (!HasJellyfinToken)
        {
            return false;
        }

        UserSkill.UserSkillStatus = global::Jellyfin.Plugin.AlexaSkill.Entities.UserSkillStatus.Ready;
        return true;
    }

    /// <summary>
    /// Gets or sets a value indicating whether the user has opted into proactive event notifications.
    /// Set to true when the skill receives a <c>ProactiveSubscriptionChangedRequest</c>
    /// indicating the user subscribed via the Alexa app.
    /// </summary>
    public bool ProactiveEventsEnabled { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the user wants a voice announcement
    /// of their position when resuming playback or starting an audiobook.
    /// </summary>
    public bool AnnouncePositionOnResume { get; set; }

    /// <summary>
    /// Gets or sets the SMAPI vendor ID for the developer account.
    /// Fetched from the Alexa Vendors API during startup and persisted.
    /// </summary>
    public string? VendorId { get; set; }

    /// <summary>
    /// Gets or sets the SMAPI catalog ID for the user's artist library.
    /// Null if catalog has not been created yet.
    /// </summary>
    public string? ArtistCatalogId { get; set; }

    /// <summary>
    /// Gets or sets the SMAPI catalog ID for the user's album library.
    /// Null if catalog has not been created yet.
    /// </summary>
    public string? AlbumCatalogId { get; set; }

    /// <summary>
    /// Gets or sets the SMAPI catalog ID for the user's TV series library.
    /// Null if catalog has not been created yet.
    /// </summary>
    public string? SeriesCatalogId { get; set; }

    /// <summary>
    /// Gets or sets the SMAPI catalog ID for the user's audiobook library.
    /// Null if catalog has not been created yet. JF-823: a plain string
    /// property, the XmlSerializer-safe DTO treatment the other three stored
    /// catalog ids use.
    /// </summary>
    public string? AudiobookCatalogId { get; set; }

    /// <summary>
    /// Gets or sets the SMAPI catalog ID for the user's movie library (JF-874).
    /// Null if catalog has not been created yet; the same XmlSerializer-safe DTO
    /// treatment as the sibling stored catalog ids.
    /// </summary>
    public string? MovieCatalogId { get; set; }

    /// <summary>
    /// Gets or sets the SMAPI catalog ID for the user's song-title catalog
    /// (JF-946). Null if catalog has not been created yet; the same
    /// XmlSerializer-safe DTO treatment as the sibling stored catalog ids.
    /// </summary>
    public string? SongCatalogId { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the user's song titles are
    /// synced to Amazon's catalog (JF-946). DEFAULT OFF for 1.1.2.0
    /// (maintainer decision, 2026-11-23 evening: the final full-suite pass
    /// showed systematic regressions in es/fr wrapper families under the
    /// live catalog state plus a bare-phrase/title collision class, so the
    /// catalog ships opt-in until the wrapper stabilization lands; the plan
    /// is default ON from the release after that). The initializer makes the
    /// default hold for configs persisted before this field existed
    /// (XmlSerializer only overwrites elements present in the file, and the
    /// compiler default for bool is already false).
    /// </summary>
    public bool CatalogSongSyncEnabled { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the user's song-title catalog
    /// carries per-locale PHONETIC synonyms (JF-951). DEFAULT FALSE = the
    /// shipped values-only policy (the 2026-11-23 live finding: 9,458 titles
    /// with phonetic synonyms exceeded Amazon's 1.5MB effective per-model cap,
    /// so synonyms are an explicit per-user choice, not a default). Only
    /// meaningful while <see cref="CatalogSongSyncEnabled"/> is on. When the
    /// resulting effective model size would exceed the pre-flight guard
    /// threshold (CatalogManager.ModelSizeSafetyThresholdBytes), the locale's
    /// model PUT is skipped locally and the skipped locale surfaces in the
    /// sync's SyncResult instead of failing on Amazon's servers.
    /// The initializer-free bool keeps the default for configs persisted before
    /// this field existed (XmlSerializer only overwrites elements present in
    /// the file, and the compiler default for bool is already false).
    /// </summary>
    public bool CatalogSongSynonymsEnabled { get; set; }

    /// <summary>
    /// Gets or sets the timestamp of the last successful catalog sync.
    /// </summary>
    public DateTime? LastCatalogSync { get; set; }

    /// <summary>
    /// Gets the smapi Smapi Management object for this user.
    /// </summary>
    [JsonIgnore]
    public SmapiManagement? SmapiManagement
    {
        get
        {
            // JF-366: tests inject a fake SmapiManagement subclass (the SMAPI methods are
            // virtual) to exercise RedeployAsync's poll-and-report logic without network.
            if (this._smapiManagementOverride is not null)
            {
                return this._smapiManagementOverride;
            }

            if (this.SmapiDeviceToken == null)
            {
                return null;
            }

            return new SmapiManagement(this.SmapiDeviceToken, Plugin.Instance!.LoggerFactory);
        }
    }

    private SmapiManagement? _smapiManagementOverride;

    /// <summary>
    /// Inject a SmapiManagement instance (test seam for JF-366). Production code never
    /// calls this; the getter computes a real instance unless this is set.
    /// </summary>
    internal void SetSmapiManagementForTest(SmapiManagement? instance) => this._smapiManagementOverride = instance;
}