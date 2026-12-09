using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Alexa.NET.Management;
using Alexa.NET.Management.Api;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Catalog;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Alexa.ModelDeployment;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Controller.Handler;
using Jellyfin.Plugin.AlexaSkill.Entities;
using Jellyfin.Plugin.AlexaSkill.EntryPoints;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Jellyfin.Plugin.AlexaSkill.Controller;

/// <summary>
/// Controller class for api requests.
/// </summary>
[ApiController]
[Route("alexaskill/api/")]
public class ConfigurationController : ControllerBase
{
    /// <summary>
    /// Uri of the plugin api.
    /// </summary>
    public const string ApiBaseUri = "alexaskill/api/";

    private readonly IUserManager _userManager;
    private readonly ILogger<ConfigurationController> _logger;
    private readonly ModelDeploymentManager _modelDeploymentManager;
    private readonly IInteractionModelRedeployer _redeployer;
    private readonly CatalogLivenessChecker _livenessChecker;
    private readonly ITaskManager _taskManager;
    private LwaAuthorizationRequestHandler lwaAuthorizationRequestHandler;

    /// <summary>
    /// Initializes a new instance of the <see cref="ConfigurationController"/> class.
    /// </summary>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="sessionManager">Instance of the <see cref="ISessionManager"/> interface.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="loggerFactory">Instance of the <see cref="ILogger{RequestController}"/> interface.</param>
    /// <param name="modelDeploymentManager">Instance of the <see cref="ModelDeploymentManager"/> class.</param>
    /// <param name="redeployer">Redeploys interaction models to Amazon when a published-skill setting changes.</param>
    /// <param name="livenessChecker">Owns the stored-catalog map and the JF-967 recovery action.</param>
    /// <param name="taskManager">Jellyfin's scheduled-task queue, used to trigger the catalog sync after a recovery.</param>
    public ConfigurationController(
        IUserManager userManager,
        ISessionManager sessionManager,
        ILibraryManager libraryManager,
        ILoggerFactory loggerFactory,
        ModelDeploymentManager modelDeploymentManager,
        IInteractionModelRedeployer redeployer,
        CatalogLivenessChecker livenessChecker,
        ITaskManager taskManager)
    {
        _userManager = userManager;
        _logger = loggerFactory.CreateLogger<ConfigurationController>();
        _modelDeploymentManager = modelDeploymentManager;
        _redeployer = redeployer;
        _livenessChecker = livenessChecker;
        _taskManager = taskManager;

        lwaAuthorizationRequestHandler = Plugin.Instance!.LwaAuthorizationRequestHandler;
    }

    /// <summary>
    /// Update the specified user skill.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="json">The json request body.</param>
    /// <returns>A <see cref="ActionResult"/>.</returns>
    [HttpPatch("user-skills/{userId}")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult> UpdateUserSkill([FromRoute] string userId, [FromBody] dynamic json)
    {
        if (!TryResolvePluginUser(userId, out var pluginUser, out var error, autoProvision: true))
        {
            return error!;
        }

        JObject req = JObject.Parse(json.ToString());
        bool updated = false;
        bool invocationNameChanged = false;

        // Handle InvocationName (requires UserSkill to exist)
// JF-1015 review P3: validate the DefaultCastTarget payload BEFORE any leg
        // mutates the shared config (a 400 after mutations leaves un-persisted
        // in-memory state that the next successful save commits incidentally).
        if (req.TryGetValue("DefaultCastTarget", out var dctToken))
        {
            if (dctToken.Type == JTokenType.String)
            {
                string dctValue = dctToken.Value<string>()!.Trim();
                if (dctValue.Length > 0
                    && PluginConfiguration.FindCastTargetByName(Plugin.Instance!.Configuration.CastTargets, dctValue) == null)
                {
                    return new JsonResult(new { error = $"Default cast target '{dctValue}' matches no configured cast target (alexaskill/api/user-skills/{userId})" }) { StatusCode = 400 };
                }
            }
        }

                if (req.TryGetValue("InvocationName", out var invocationToken)
            && invocationToken.Type == JTokenType.String)
        {
            string invocationName = invocationToken.Value<string>()!;
            if (!IsValidInvocationName(invocationName))
            {
                return new JsonResult(new { error = "Invalid invocation name" }) { StatusCode = 400 };
            }

            if (pluginUser!.UserSkill == null)
            {
                return new JsonResult(new { error = "User has no skill" }) { StatusCode = 404 };
            }

            invocationNameChanged = !string.Equals(
                pluginUser.UserSkill.InvocationName, invocationName, StringComparison.Ordinal);
            pluginUser.UserSkill.InvocationName = invocationName;
            updated = true;
        }

        // Handle AllowedLibraryIds (can be updated regardless of UserSkill)
        if (req.TryGetValue("AllowedLibraryIds", out var libraryIdsToken))
        {
            if (libraryIdsToken.Type == JTokenType.Array)
            {
                var ids = libraryIdsToken.ToObject<List<string>>();
                pluginUser!.AllowedLibraryIds = ids?.Count > 0 ? ids : null;
                LibraryFilter.InvalidateCache();
                updated = true;
            }
        }

        // Handle FuzzyMatchBehavior (string enum)
        if (req.TryGetValue("FuzzyMatchBehavior", out var behaviorToken)
            && behaviorToken.Type == JTokenType.String)
        {
            if (Enum.TryParse<Configuration.FuzzyMatchBehavior>(behaviorToken.Value<string>(), ignoreCase: true, out var behavior))
            {
                pluginUser!.FuzzyMatchBehavior = behavior;
                updated = true;
            }
        }

        // Handle FuzzyMatchThreshold (integer, 0-100)
        if (req.TryGetValue("FuzzyMatchThreshold", out var thresholdToken)
            && thresholdToken.Type == JTokenType.Integer)
        {
            int val = thresholdToken.Value<int>();
            if (val < 0 || val > 100)
            {
                return new JsonResult(new { error = "FuzzyMatchThreshold must be between 0 and 100" }) { StatusCode = 400 };
            }

            pluginUser!.FuzzyMatchThreshold = val;
            updated = true;
        }

        // Handle FuzzySuggestionThreshold (integer, 0-100)
        if (req.TryGetValue("FuzzySuggestionThreshold", out var suggestionToken)
            && suggestionToken.Type == JTokenType.Integer)
        {
            int val = suggestionToken.Value<int>();
            if (val < 0 || val > 100)
            {
                return new JsonResult(new { error = "FuzzySuggestionThreshold must be between 0 and 100" }) { StatusCode = 400 };
            }

            pluginUser!.FuzzySuggestionThreshold = val;
            updated = true;
        }

        // Handle AnnouncePositionOnResume (boolean)
        if (req.TryGetValue("AnnouncePositionOnResume", out var announceToken)
            && announceToken.Type == JTokenType.Boolean)
        {
            pluginUser!.AnnouncePositionOnResume = announceToken.Value<bool>();
            updated = true;
        }

        // Handle CatalogSongSyncEnabled (boolean, JF-946): the per-user
        // privacy opt-in for the song-title catalog. A null/absent key leaves
        // the flag untouched.
        if (req.TryGetValue("CatalogSongSyncEnabled", out var songSyncToken)
            && songSyncToken.Type == JTokenType.Boolean)
        {
            pluginUser!.CatalogSongSyncEnabled = songSyncToken.Value<bool>();
            updated = true;
        }

        // Handle CatalogSongSynonymsEnabled (boolean, JF-951): the per-user
        // opt-in to phonetic song-title synonyms in the synced catalog. Same
        // null/absent-leaves-untouched rule; only meaningful while
        // CatalogSongSyncEnabled is on.
        if (req.TryGetValue("CatalogSongSynonymsEnabled", out var songSynonymsToken)
            && songSynonymsToken.Type == JTokenType.Boolean)
        {
            pluginUser!.CatalogSongSynonymsEnabled = songSynonymsToken.Value<bool>();
            updated = true;
        }

        // Handle LastCatalogSync reset (explicit null, JF-946 verification
        // seam): clears the throttle timestamp so the next scheduled catalog
        // sync runs immediately instead of waiting out the interval.
        if (req.TryGetValue("LastCatalogSync", out var lastSyncToken)
            && lastSyncToken.Type == JTokenType.Null)
        {
            pluginUser!.LastCatalogSync = null;
            updated = true;
        }

        // Handle SearchResponseMode (string enum: "Thorough", "Fast", or null for global default)
        if (req.TryGetValue("SearchResponseMode", out var modeToken))
        {
            if (modeToken.Type == JTokenType.String
                && Enum.TryParse<Configuration.SearchResponseMode>(modeToken.Value<string>(), ignoreCase: true, out var mode))
            {
                pluginUser!.SearchResponseMode = mode;
                updated = true;
            }
            else if (modeToken.Type == JTokenType.Null)
            {
                pluginUser!.SearchResponseMode = null;
                updated = true;
            }
        }

        // Handle PostPlayBehavior (string enum: "Stop", "AutoPlay", "Ask", or null for global default)
        if (req.TryGetValue("PostPlayBehavior", out var ppbToken))
        {
            if (ppbToken.Type == JTokenType.String
                && Enum.TryParse<Configuration.PostPlayBehavior>(ppbToken.Value<string>(), ignoreCase: true, out var ppb))
            {
                pluginUser!.PostPlayBehavior = ppb;
                updated = true;
            }
            else if (ppbToken.Type == JTokenType.Null)
            {
                pluginUser!.PostPlayBehavior = null;
                updated = true;
            }
        }

        // Handle VideoAppForAudio (boolean, or null to inherit the global NativeControlsForAudio default)
        if (req.TryGetValue("VideoAppForAudio", out var vaaToken))
        {
            if (vaaToken.Type == JTokenType.Boolean)
            {
                pluginUser!.VideoAppForAudio = vaaToken.Value<bool>();
                updated = true;
            }
            else if (vaaToken.Type == JTokenType.Null)
            {
                pluginUser!.VideoAppForAudio = null;
                updated = true;
            }
        }

        // Handle PodcastSpeedPerMille (JF-636: one of the six served 0.25x steps in
        // per-mille form, or null to clear the standing preference back to normal).
        if (req.TryGetValue("PodcastSpeedPerMille", out var speedToken))
        {
            if (speedToken.Type == JTokenType.Integer)
            {
                int speedVal = speedToken.Value<int>();
                if (!Alexa.Util.PlaybackSpeed.IsValidPerMille(speedVal))
                {
                    return new JsonResult(new { error = "PodcastSpeedPerMille must be one of " + string.Join(", ", Alexa.Util.PlaybackSpeed.RatesPerMille) }) { StatusCode = 400 };
                }

                pluginUser!.PodcastSpeedPerMille = speedVal;
                updated = true;
            }
            else if (speedToken.Type == JTokenType.Null)
            {
                pluginUser!.PodcastSpeedPerMille = null;
                updated = true;
            }
        }

        // Handle AnnounceNowPlaying (boolean, or null to inherit the global DefaultAnnounceNowPlaying)
        if (req.TryGetValue("AnnounceNowPlaying", out var anpToken))
        {
            if (anpToken.Type == JTokenType.Boolean)
            {
                pluginUser!.AnnounceNowPlaying = anpToken.Value<bool>();
                updated = true;
            }
            else if (anpToken.Type == JTokenType.Null)
            {
                pluginUser!.AnnounceNowPlaying = null;
                updated = true;
            }
        }

        // Handle AnnounceAudioPlays (music-play announce opt-in; boolean or null to inherit)
        if (req.TryGetValue("AnnounceAudioPlays", out var aapToken))
        {
            if (aapToken.Type == JTokenType.Boolean)
            {
                pluginUser!.AnnounceAudioPlays = aapToken.Value<bool>();
                updated = true;
            }
            else if (aapToken.Type == JTokenType.Null)
            {
                pluginUser!.AnnounceAudioPlays = null;
                updated = true;
            }
        }

        // Handle AlbumResumeEnabled (JF-923.1: album replay resume; boolean or null to inherit)
        if (req.TryGetValue("AlbumResumeEnabled", out var albumResumeUserToken))
        {
            if (albumResumeUserToken.Type == JTokenType.Boolean)
            {
                pluginUser!.AlbumResumeEnabled = albumResumeUserToken.Value<bool>();
                updated = true;
            }
            else if (albumResumeUserToken.Type == JTokenType.Null)
            {
                pluginUser!.AlbumResumeEnabled = null;
                updated = true;
            }
        }

        // Handle DiagnosticInteractionLogging (JF-393 per-user diag logging; boolean or null to inherit)
        if (req.TryGetValue("DiagnosticInteractionLogging", out var dilToken))
        {
            if (dilToken.Type == JTokenType.Boolean)
            {
                pluginUser!.DiagnosticInteractionLogging = dilToken.Value<bool>();
                updated = true;
            }
            else if (dilToken.Type == JTokenType.Null)
            {
                pluginUser!.DiagnosticInteractionLogging = null;
                updated = true;
            }
        }

        // Handle DefaultCastTarget (JF-1015: the setter surface for the resolver's
        // per-user named-target tier; string or null). An empty string or null clears
        // the override so this user falls back to the global DefaultCastTarget. The
        // VALIDATION ran before any mutating block (the pre-amble at the route head,
        // the review P3 hoist: this leg's 400 must not leave earlier legs' in-memory
        // mutations alive); only the assignment lives here. The name is checked
        // against the STORED CastTargets: this route never touches the target list
        // itself, so no payload-scope parse like the global block's is needed here.
        if (req.TryGetValue("DefaultCastTarget", out var userCastTargetToken))
        {
            if (userCastTargetToken.Type == JTokenType.Null
                || (userCastTargetToken.Type == JTokenType.String
                    && string.IsNullOrWhiteSpace(userCastTargetToken.Value<string>())))
            {
                pluginUser!.DefaultCastTarget = null;
                updated = true;
            }
            else if (userCastTargetToken.Type == JTokenType.String)
            {
                pluginUser!.DefaultCastTarget = userCastTargetToken.Value<string>()!.Trim();
                updated = true;
            }
        }

        if (!updated)
        {
            return new JsonResult(new { error = "No valid fields to update" }) { StatusCode = 400 };
        }

        Plugin.Instance!.Configuration.PersistUnderLedgerLock();

        // JF-297: an invocation-name change must reach Amazon. Rebuild and redeploy the
        // interaction models for the user's existing skill. Skipped when the name did not
        // actually change or when the user has no live skill yet (nothing to deploy).
        object? redeployInfo = null;
        if (invocationNameChanged
            && !string.IsNullOrEmpty(pluginUser!.UserSkill?.SkillId)
            && pluginUser.SmapiDeviceToken != null)
        {
            try
            {
                // The invocation name applies to ALL locales (a custom name is pushed to
                // every locale's model), so this redeploy must NOT be scoped to the
                // configured locale — otherwise only one locale picks up the new name and
                // the other 16 keep the old one (regression of #9). localeFilter stays null.
                ModelRedeployResult redeployResult = await _redeployer.RedeployAsync(
                    pluginUser,
                    pluginUser.UserSkill!.InvocationName,
                    CancellationToken.None).ConfigureAwait(false);

                var config = Plugin.Instance!.Configuration;
                config.LastModelDeployTime = DateTime.UtcNow;
                config.LastModelDeployStatus = redeployResult.Status;
                Plugin.Instance!.Configuration.PersistUnderLedgerLock();

                redeployInfo = new
                {
                    success = redeployResult.Success,
                    status = redeployResult.Status,
                    localeCount = redeployResult.LocaleCount,
                    succeededCount = redeployResult.SucceededCount,
                    failedCount = redeployResult.Locales.Count(r => !r.Value.Success)
                };
            }
            catch (Exception ex)
            {
                // The local invocation name was already updated and saved; do not fail the
                // whole request if the Amazon-side redeploy errors. The change can be retried.
                _logger.LogError(ex, "Failed to redeploy interaction models after invocation-name change for user {UserId}", userId);
                redeployInfo = new { success = false, status = "error", error = ex.Message };
            }
        }

        return new JsonResult(new { user = pluginUser, redeploy = redeployInfo });
    }

    /// <summary>
    /// Create a new user skill.
    /// </summary>
    /// <param name="json">The json request body.</param>
    /// <returns>A <see cref="ActionResult"/>.</returns>
    [HttpPost("user-skills")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult CreateNewUserSkill([FromBody] dynamic json)
    {
        Dictionary<string, string> req = JsonConvert.DeserializeObject<Dictionary<string, string>>(json.ToString());
        if (!req.TryGetValue("Username", out var username) || username.Length == 0)
        {
            return new JsonResult(new { error = "Invalid username" }) { StatusCode = 400 };
        }

        if (!req.TryGetValue("InvocationName", out var invocationName)
            || !IsValidInvocationName(invocationName))
        {
            return new JsonResult(new { error = "Invalid invocation name" }) { StatusCode = 400 };
        }

        Jellyfin.Database.Implementations.Entities.User? jellyfinUser = _userManager.GetUserByName(username);
        if (jellyfinUser == null)
        {
            return new JsonResult(new { error = "Could not find jellyfin user" }) { StatusCode = 404 };
        }

        UserSkill userSkill = new UserSkill
        {
            InvocationName = invocationName,
            UserSkillStatus = UserSkillStatus.LwaAuthPending
        };

        User user = new User
        {
            Id = jellyfinUser.Id,
            UserSkill = userSkill
        };

        try
        {
            Plugin.Instance!.Configuration.AddUser(user);
        }
        catch (ArgumentException)
        {
            return new JsonResult(new { error = "User skill already exists" }) { StatusCode = 400 };
        }

        Plugin.Instance!.Configuration.PersistUnderLedgerLock();

        return new JsonResult(user);
    }

    /// <summary>
    /// Delete the specified user skill.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <returns>A <see cref="ActionResult"/>.</returns>
    [HttpDelete("user-skills/{userId}")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult> DeleteUserSkill([FromRoute] string userId)
    {
        if (!TryResolvePluginUser(userId, out var pluginUser, out var error))
        {
            return error!;
        }

        string? skillId = pluginUser!.UserSkill?.SkillId;
        Plugin.Instance!.Configuration.DeleteUser(pluginUser.Id);
        Plugin.Instance!.Configuration.PersistUnderLedgerLock();

        if (!string.IsNullOrEmpty(skillId))
        {
            bool otherUsersWithSameSkill = Plugin.Instance!.Configuration.Users.Any(u =>
                u.UserSkill?.SkillId == skillId);

            if (!otherUsersWithSameSkill)
            {
                await TryDeleteCloudSkillAsync(pluginUser, skillId).ConfigureAwait(false);
            }
        }

        return new OkResult();
    }

    private async Task TryDeleteCloudSkillAsync(Jellyfin.Plugin.AlexaSkill.Entities.User user, string skillId)
    {
        try
        {
            var smapi = user.SmapiManagement;
            if (smapi == null)
            {
                _logger.LogWarning("Cannot delete skill {SkillId} from cloud: no SMAPI management for user {UserId}", skillId, user.Id);
                return;
            }

            await smapi.DeleteSkillAsync(skillId).ConfigureAwait(false);
            _logger.LogInformation("Deleted cloud skill {SkillId} (last user removed)", skillId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete cloud skill {SkillId}. User was removed locally but skill still exists in the cloud.", skillId);
        }
    }

    /// <summary>
    /// Get a new lwa authorization url.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <returns>A <see cref="ActionResult"/>.</returns>
    [HttpPut("user-skills/{userId}/authorization")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult GetUserSkillAuthorisation([FromRoute] string userId)
    {
        if (!TryResolvePluginUser(userId, out var pluginUser, out var error))
        {
            return error!;
        }

        if (pluginUser!.UserSkill == null)
        {
            return new JsonResult(new { error = "User has no skill" }) { StatusCode = 404 };
        }

        return new JsonResult(
            new
            {
                verificationUrl = LWAController.ApiBaseUri
                    + "?token="
                    + HttpUtility.UrlEncode(lwaAuthorizationRequestHandler.GetNewLwaAuthorizationRequest(pluginUser.Id))
            })
        {
            StatusCode = 200
        };
    }

    /// <summary>
    /// Revoke one account-linking token (JF-950 item 1). The stored entry is
    /// removed and persisted; the token stops resolving immediately, and the
    /// next skill request presenting it gets the unknown-user refusal. The
    /// legacy identifier-shaped token (the bare user GUID of a link created
    /// before random tokens) is not in the stored list and cannot be revoked
    /// here: fully cutting such a link requires completing account linking
    /// again, which mints a random token that is revocable.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="tokenHash">The stored hash of the token to revoke.</param>
    /// <returns>A <see cref="ActionResult"/>.</returns>
    [HttpDelete("user-skills/{userId}/linking-tokens/{tokenHash}")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult RevokeLinkingToken([FromRoute] string userId, [FromRoute] string tokenHash)
    {
        if (!TryResolvePluginUser(userId, out var pluginUser, out var error))
        {
            return error!;
        }

        if (!LinkingTokenStore.Revoke(pluginUser!, tokenHash))
        {
            return new JsonResult(new { error = "Linking token not found" }) { StatusCode = 404 };
        }

        Plugin.Instance!.Configuration.PersistUnderLedgerLock();
        _logger.LogInformation("Revoked linking token for user {UserId}", pluginUser!.Id);

        return new OkResult();
    }

    /// <summary>
    /// Update general (non-user) configuration fields on the live config object.
    /// Preserves Users collection and all [JsonIgnore] properties (SmapiDeviceToken, JellyfinToken).
    /// </summary>
    /// <param name="json">JSON with config fields to update.</param>
    /// <returns>Success result.</returns>
    [HttpPatch("config")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult UpdateGeneralConfig([FromBody] dynamic json)
    {
        JObject req = JObject.Parse(json.ToString());
        var config = Plugin.Instance!.Configuration;
        bool updated = false;

        // JF-1014 named cast targets: ALL checks run BEFORE any other block mutates the
        // live config (the review A1 fix: a rejected payload must leave the live state
        // alone at PAYLOAD scope, not just for these two fields; the older blocks'
        // own partial-mutation shape is out of scope here and unchanged). CastTargets is an array of {name, host,
        // targetKind?, label?}; entries without a usable name+host pair are skipped
        // (the same defensive shape as the bindings block above), but scheme-bearing
        // hosts and DUPLICATE NAMES are rejected with a 400 (the name is the
        // reference key the default tiers resolve against, so two rows cannot share
        // one). DefaultCastTarget names one of the targets: empty means no default
        // and is always allowed, a non-empty name matching no target is a 400. The
        // name check runs against the PARSED list when both fields ride the same
        // PATCH, and both land atomically (the config object is touched only after
        // every check passed, so a rejected payload leaves the live state alone).
        Collection<CastTargetDefinition> effectiveCastTargets = config.CastTargets;
        if (req.TryGetValue("CastTargets", out var castTargetsToken) && castTargetsToken.Type == JTokenType.Array)
        {
            var parsedCastTargets = new Collection<CastTargetDefinition>();
            foreach (JToken entry in castTargetsToken)
            {
                if (entry.Type != JTokenType.Object)
                {
                    continue;
                }

                string targetName = (entry.Value<string>("name") ?? entry.Value<string>("Name") ?? string.Empty).Trim();
                string targetHost = (entry.Value<string>("host") ?? entry.Value<string>("Host") ?? string.Empty).Trim();
                if (targetName.Length == 0 || targetHost.Length == 0)
                {
                    continue;
                }

                // The ONE scheme definition lives on the target (the save-time rule and
                // the dial-time rule cannot drift), the same call the bindings use.
                if (Alexa.Cast.SonosCastTarget.IsSchemeBearingHost(targetHost))
                {
                    return new JsonResult(new { error = $"Cast target host '{targetHost}' must be a bare host (IP, name, host:port, or [ipv6]:port), not a URL" }) { StatusCode = 400 };
                }

                if (PluginConfiguration.FindCastTargetByName(parsedCastTargets, targetName) != null)
                {
                    return new JsonResult(new { error = $"Duplicate cast target name '{targetName}'" }) { StatusCode = 400 };
                }

                // A typo'd kind would save cleanly and then silently never cast (no
                // registered ICastTarget Matches it), so the known kinds are enforced
                // here (review N3).
                string targetKind = (entry.Value<string>("targetKind") ?? entry.Value<string>("TargetKind") ?? string.Empty).Trim();
                if (targetKind.Length > 0
                    && !string.Equals(targetKind, Alexa.Cast.SonosCastTarget.TargetKindSonos, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(targetKind, Alexa.Cast.ChromecastCastTarget.TargetKindChromecast, StringComparison.OrdinalIgnoreCase))
                {
                    return new JsonResult(new { error = $"Cast target '{targetName}' has unknown kind '{targetKind}' (sonos or chromecast)" }) { StatusCode = 400 };
                }

                parsedCastTargets.Add(new CastTargetDefinition
                {
                    Name = targetName,
                    Host = targetHost,
                    Label = (entry.Value<string>("label") ?? entry.Value<string>("Label") ?? string.Empty).Trim(),
                    TargetKind = targetKind,
                });
            }

            effectiveCastTargets = parsedCastTargets;
        }

        // The stored defaults are validated against the EFFECTIVE list (the payload's
        // when CastTargets rides the PATCH, else the stored one) even when
        // DefaultCastTarget is absent: a CastTargets-only PATCH that removes a
        // referenced name must 400, not save a stranded reference (review N5 + the
        // JF-1015 review's A2: per-user overrides reference the same names, and the
        // resolver is TERMINAL at an unknown user-tier name, so a stranded user
        // override silently stops that user casting instead of falling back).
        if (req.ContainsKey("CastTargets"))
        {
            if (config.DefaultCastTarget.Trim().Length > 0
                && PluginConfiguration.FindCastTargetByName(effectiveCastTargets, config.DefaultCastTarget.Trim()) == null)
            {
                return new JsonResult(new { error = $"The stored default cast target '{config.DefaultCastTarget.Trim()}' matches no cast target in the payload" }) { StatusCode = 400 };
            }

            var strandedUsers = new List<string>();
            foreach (User u in config.Users)
            {
                string name = (u.DefaultCastTarget ?? string.Empty).Trim();
                if (name.Length > 0 && PluginConfiguration.FindCastTargetByName(effectiveCastTargets, name) == null)
                {
                    strandedUsers.Add(u.Username);
                }
            }

            if (strandedUsers.Count > 0)
            {
                return new JsonResult(new { error = $"The payload drops a cast target still used as the default of user(s) {string.Join(", ", strandedUsers)}" }) { StatusCode = 400 };
            }
        }

        if (req.TryGetValue("DefaultCastTarget", out var defaultCastTargetToken) && defaultCastTargetToken.Type == JTokenType.String)
        {
            string defaultCastTarget = (defaultCastTargetToken.Value<string>() ?? string.Empty).Trim();
            if (defaultCastTarget.Length > 0 && PluginConfiguration.FindCastTargetByName(effectiveCastTargets, defaultCastTarget) == null)
            {
                return new JsonResult(new { error = $"Default cast target '{defaultCastTarget}' matches no configured cast target" }) { StatusCode = 400 };
            }

            // Deferred with the CastTargets parse above so both fields land atomically.
            config.DefaultCastTarget = defaultCastTarget;
            updated = true;
        }

        if (!ReferenceEquals(effectiveCastTargets, config.CastTargets))
        {
            config.CastTargets = effectiveCastTargets;
            updated = true;
        }

        if (req.TryGetValue("ServerAddress", out var serverToken) && serverToken.Type == JTokenType.String)
        {
            config.ServerAddress = serverToken.Value<string>()!;
            updated = true;
        }

        if (req.TryGetValue("SslCertType", out var sslToken) && sslToken.Type == JTokenType.String)
        {
            if (Enum.TryParse<SslCertificateType>(sslToken.Value<string>(), ignoreCase: true, out var ssl))
            {
                config.SslCertType = ssl;
                updated = true;
            }
        }

        if (req.TryGetValue("LwaClientId", out var clientIdToken) && clientIdToken.Type == JTokenType.String)
        {
            config.LwaClientId = clientIdToken.Value<string>()!;
            updated = true;
        }

        if (req.TryGetValue("LwaClientSecret", out var clientSecretToken) && clientSecretToken.Type == JTokenType.String)
        {
            config.LwaClientSecret = clientSecretToken.Value<string>()!;
            updated = true;
        }

        if (req.TryGetValue("RadioModeEnabled", out var radioToken) && radioToken.Type == JTokenType.Boolean)
        { config.RadioModeEnabled = radioToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("PodcastsEnabled", out var podcastsToken) && podcastsToken.Type == JTokenType.Boolean)
        { config.PodcastsEnabled = podcastsToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("LiveTvEnabled", out var liveTvToken) && liveTvToken.Type == JTokenType.Boolean)
        { config.LiveTvEnabled = liveTvToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("SleepTimerEnabled", out var sleepToken) && sleepToken.Type == JTokenType.Boolean)
        { config.SleepTimerEnabled = sleepToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("QueueManagementEnabled", out var queueToken) && queueToken.Type == JTokenType.Boolean)
        { config.QueueManagementEnabled = queueToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("BrowseLibraryEnabled", out var browseToken) && browseToken.Type == JTokenType.Boolean)
        { config.BrowseLibraryEnabled = browseToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("RecommendationsEnabled", out var recToken) && recToken.Type == JTokenType.Boolean)
        { config.RecommendationsEnabled = recToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("AplVisualsEnabled", out var aplToken) && aplToken.Type == JTokenType.Boolean)
        { config.AplVisualsEnabled = aplToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("AplEnhancedScreens", out var aplEnhancedToken) && aplEnhancedToken.Type == JTokenType.Boolean)
        { config.AplEnhancedScreens = aplEnhancedToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("VideoPlaybackEnabled", out var videoToken) && videoToken.Type == JTokenType.Boolean)
        { config.VideoPlaybackEnabled = videoToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("MusicEnabled", out var musicToken) && musicToken.Type == JTokenType.Boolean)
        { config.MusicEnabled = musicToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("VideosEnabled", out var videosToken) && videosToken.Type == JTokenType.Boolean)
        { config.VideosEnabled = videosToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("BooksEnabled", out var booksToken) && booksToken.Type == JTokenType.Boolean)
        { config.BooksEnabled = booksToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("SimulatorEnabled", out var simToken) && simToken.Type == JTokenType.Boolean)
        { config.SimulatorEnabled = simToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("ResumeOfferEnabled", out var resumeOfferToken) && resumeOfferToken.Type == JTokenType.Boolean)
        { config.ResumeOfferEnabled = resumeOfferToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("ResumeAnnounceTitle", out var resumeAnnounceToken) && resumeAnnounceToken.Type == JTokenType.Boolean)
        { config.ResumeAnnounceTitle = resumeAnnounceToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("DefaultAnnounceNowPlaying", out var defaultAnnounceToken) && defaultAnnounceToken.Type == JTokenType.Boolean)
        { config.DefaultAnnounceNowPlaying = defaultAnnounceToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("AnnounceAudioPlays", out var announceAudioToken) && announceAudioToken.Type == JTokenType.Boolean)
        { config.AnnounceAudioPlays = announceAudioToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("DefaultAlbumResumeEnabled", out var albumResumeToken) && albumResumeToken.Type == JTokenType.Boolean)
        { config.DefaultAlbumResumeEnabled = albumResumeToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("AnnounceCrossMediaSubstitution", out var announceCrossMediaToken) && announceCrossMediaToken.Type == JTokenType.Boolean)
        { config.AnnounceCrossMediaSubstitution = announceCrossMediaToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("DefaultDiagnosticInteractionLogging", out var diagLoggingToken) && diagLoggingToken.Type == JTokenType.Boolean)
        { config.DefaultDiagnosticInteractionLogging = diagLoggingToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("CatalogSyncLocales", out var catalogSyncToken) && catalogSyncToken.Type == JTokenType.String)
        { config.CatalogSyncLocales = catalogSyncToken.Value<string>() ?? string.Empty; updated = true; }

        if (req.TryGetValue("AsrCompoundWordFixEnabled", out var asrToken) && asrToken.Type == JTokenType.Boolean)
        { config.AsrCompoundWordFixEnabled = asrToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("PreEnqueueOnStart", out var preEnqueueToken) && preEnqueueToken.Type == JTokenType.Boolean)
        { config.PreEnqueueOnStart = preEnqueueToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("SeekEnabled", out var seekToken) && seekToken.Type == JTokenType.Boolean)
        { config.SeekEnabled = seekToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("PauseAnnouncePosition", out var pauseAnnounceToken) && pauseAnnounceToken.Type == JTokenType.Boolean)
        { config.PauseAnnouncePosition = pauseAnnounceToken.Value<bool>(); updated = true; }

        // JF-482 experiment: pause response keeps the session open (live toggle, no redeploy).
        if (req.TryGetValue("PauseKeepsSession", out var pauseKeepsToken) && pauseKeepsToken.Type == JTokenType.Boolean)
        { config.PauseKeepsSession = pauseKeepsToken.Value<bool>(); updated = true; }

        // JF-994 phase 2: capability hint appended to miss Tells (live toggle, no redeploy).
        if (req.TryGetValue("MissCapabilityHints", out var missHintsToken) && missHintsToken.Type == JTokenType.Boolean)
        { config.MissCapabilityHints = missHintsToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("NativeControlsForAudio", out var nativeControlsToken) && nativeControlsToken.Type == JTokenType.Boolean)
        { config.NativeControlsForAudio = nativeControlsToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("NativeControlsForBooks", out var nativeBooksToken) && nativeBooksToken.Type == JTokenType.Boolean)
        { config.NativeControlsForBooks = nativeBooksToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("InitialFetchSize", out var fetchToken) && fetchToken.Type == JTokenType.Integer)
        { config.InitialFetchSize = fetchToken.Value<int>(); updated = true; }

        if (req.TryGetValue("ContinuationBatchSize", out var batchToken) && batchToken.Type == JTokenType.Integer)
        { config.ContinuationBatchSize = batchToken.Value<int>(); updated = true; }

        if (req.TryGetValue("PrefetchThreshold", out var prefetchToken) && prefetchToken.Type == JTokenType.Integer)
        { config.PrefetchThreshold = prefetchToken.Value<int>(); updated = true; }

        if (req.TryGetValue("MaxSearchResults", out var searchToken) && searchToken.Type == JTokenType.Integer)
        { config.MaxSearchResults = searchToken.Value<int>(); updated = true; }

        if (req.TryGetValue("MaxBrowseResults", out var browseResultsToken) && browseResultsToken.Type == JTokenType.Integer)
        { config.MaxBrowseResults = browseResultsToken.Value<int>(); updated = true; }

        if (req.TryGetValue("MaxRecentlyAddedResults", out var recentToken) && recentToken.Type == JTokenType.Integer)
        { config.MaxRecentlyAddedResults = recentToken.Value<int>(); updated = true; }

        if (req.TryGetValue("MaxRecommendationResults", out var maxRecToken) && maxRecToken.Type == JTokenType.Integer)
        { config.MaxRecommendationResults = maxRecToken.Value<int>(); updated = true; }

        if (req.TryGetValue("VideoAudioCacheSizeMB", out var cacheSizeToken) && cacheSizeToken.Type == JTokenType.Integer)
        {
            int val = cacheSizeToken.Value<int>();
            if (val < 256 || val > 16384)
            {
                return new JsonResult(new { error = "VideoAudioCacheSizeMB must be between 256 and 16384" }) { StatusCode = 400 };
            }

            config.VideoAudioCacheSizeMB = val;
            updated = true;
        }

        if (req.TryGetValue("CustomModelEnabled", out var customEnabledToken) && customEnabledToken.Type == JTokenType.Boolean)
        { config.CustomModelEnabled = customEnabledToken.Value<bool>(); updated = true; }

        // JF-966: the catalog liveness check's auto-heal arm (default off).
        if (req.TryGetValue("CatalogAutoHealDeadIds", out var autoHealToken) && autoHealToken.Type == JTokenType.Boolean)
        { config.CatalogAutoHealDeadIds = autoHealToken.Value<bool>(); updated = true; }

        if (req.TryGetValue("CustomModelUrl", out var customUrlToken) && customUrlToken.Type == JTokenType.String)
        {
            config.CustomModelUrl = customUrlToken.Value<string>();
            updated = true;
        }

        if (req.TryGetValue("CustomModelLocale", out var customLocaleToken) && customLocaleToken.Type == JTokenType.String)
        {
            config.CustomModelLocale = customLocaleToken.Value<string>() ?? "en-US";
            updated = true;
        }

        // JF-355: admin mood→genre overrides. Array of {mood, genres}. A subsequent
        // "Rebuild models" pushes the mood words into the Mood slot type so the NLU
        // fills the slot one-shot. The handler resolves them regardless of redeploy.
        if (req.TryGetValue("MoodGenreOverrides", out var overridesToken) && overridesToken.Type == JTokenType.Array)
        {
            var parsed = new Collection<MoodGenreOverride>();
            foreach (JToken entry in overridesToken)
            {
                // Skip non-object elements (scalar/array tokens) — Value<string>(key)
                // would throw on them and 500 the whole config save.
                if (entry.Type != JTokenType.Object)
                {
                    continue;
                }

                string mood = entry.Value<string>("Mood")?.Trim() ?? string.Empty;
                string genres = entry.Value<string>("Genres")?.Trim() ?? string.Empty;
                if (mood.Length == 0 || mood.Length > SlotValueHelper.MaxSlotValueLength)
                {
                    // Skip blank or over-limit moods (Alexa slot-value hard limit).
                    continue;
                }

                parsed.Add(new MoodGenreOverride(mood, genres));
            }

            config.MoodGenreOverrides = parsed;
            updated = true;
        }

        // JF-327 per-device library bindings. Array of {deviceId, libraryId,
        // libraryName?, deviceName?}; entries without a usable deviceId+libraryId
        // pair are skipped (same defensive shape as the mood block above).
        if (req.TryGetValue("DeviceLibraryBindings", out var bindingsToken) && bindingsToken.Type == JTokenType.Array)
        {
            var parsedBindings = new Collection<DeviceLibraryBinding>();
            foreach (JToken entry in bindingsToken)
            {
                if (entry.Type != JTokenType.Object)
                {
                    continue;
                }

                string deviceId = (entry.Value<string>("deviceId") ?? entry.Value<string>("DeviceId") ?? string.Empty).Trim();
                string libraryId = (entry.Value<string>("libraryId") ?? entry.Value<string>("LibraryId") ?? string.Empty).Trim();
                if (deviceId.Length == 0 || !Guid.TryParse(libraryId, out _))
                {
                    continue;
                }

                parsedBindings.Add(new DeviceLibraryBinding
                {
                    DeviceId = deviceId,
                    LibraryId = libraryId,
                    LibraryName = (entry.Value<string>("libraryName") ?? entry.Value<string>("LibraryName") ?? string.Empty).Trim(),
                    DeviceName = (entry.Value<string>("deviceName") ?? entry.Value<string>("DeviceName") ?? string.Empty).Trim(),
                });
            }

            config.DeviceLibraryBindings = parsedBindings;
            updated = true;
        }

        // JF-923.5 cast tier A. CastEnabled is a plain bool toggle (default OFF;
        // EXPERIMENTAL until a recorded Sonos device test). CastTargetBindings is an
        // array of {deviceId, host, label?, targetKind?}; entries without a usable
        // deviceId+host pair are skipped (the same defensive shape as the library
        // bindings block above). JF-1014: named targets + the default tier exist, so an unlisted device casts when a default resolves; with no default it keeps the Echo AudioPlayer path.
        if (req.TryGetValue("CastEnabled", out var castEnabledToken) && castEnabledToken.Type == JTokenType.Boolean)
        {
            config.CastEnabled = castEnabledToken.Value<bool>();
            updated = true;
        }

        if (req.TryGetValue("CastTargetBindings", out var castBindingsToken) && castBindingsToken.Type == JTokenType.Array)
        {
            var parsedCastBindings = new Collection<CastTargetBinding>();
            foreach (JToken entry in castBindingsToken)
            {
                if (entry.Type != JTokenType.Object)
                {
                    continue;
                }

                string castDeviceId = (entry.Value<string>("deviceId") ?? entry.Value<string>("DeviceId") ?? string.Empty).Trim();
                string castHost = (entry.Value<string>("host") ?? entry.Value<string>("Host") ?? string.Empty).Trim();
                if (castDeviceId.Length == 0 || castHost.Length == 0)
                {
                    continue;
                }

                // A scheme-bearing host would build a malformed endpoint base on every
                // cast; reject it at save time with the expected shape instead (bare
                // and bracketed IPv6 are both accepted). The ONE scheme definition
                // lives on the target (SonosCastTarget.IsSchemeBearingHost) so the
                // save-time rule and the dial-time rule cannot drift.
                if (Alexa.Cast.SonosCastTarget.IsSchemeBearingHost(castHost))
                {
                    return new JsonResult(new { error = $"Cast host '{castHost}' must be a bare host (IP, name, host:port, or [ipv6]:port), not a URL" }) { StatusCode = 400 };
                }

                parsedCastBindings.Add(new CastTargetBinding
                {
                    DeviceId = castDeviceId,
                    Host = castHost,
                    Label = (entry.Value<string>("label") ?? entry.Value<string>("Label") ?? string.Empty).Trim(),
                    TargetKind = (entry.Value<string>("targetKind") ?? entry.Value<string>("TargetKind") ?? string.Empty).Trim(),
                });
            }

            config.CastTargetBindings = parsedCastBindings;
            updated = true;
        }

        // Handle DefaultSearchResponseMode (string enum: "Thorough" or "Fast")
        if (req.TryGetValue("DefaultSearchResponseMode", out var defaultModeToken)
            && defaultModeToken.Type == JTokenType.String)
        {
            if (Enum.TryParse<SearchResponseMode>(defaultModeToken.Value<string>(), ignoreCase: true, out var defaultMode))
            {
                config.DefaultSearchResponseMode = defaultMode;
                updated = true;
            }
        }

        // Handle DefaultCrossMediaArtistSuggestion (string enum: "Off"/"Confirm"/"AutoServe")
        if (req.TryGetValue("DefaultCrossMediaArtistSuggestion", out var crossMediaToken)
            && crossMediaToken.Type == JTokenType.String)
        {
            if (Enum.TryParse<CrossMediaArtistSuggestion>(crossMediaToken.Value<string>(), ignoreCase: true, out var crossMedia))
            {
                config.DefaultCrossMediaArtistSuggestion = crossMedia;
                updated = true;
            }
        }

        if (!updated)
        {
            return new JsonResult(new { error = "No valid fields to update" }) { StatusCode = 400 };
        }

        var errors = config.Validate();
        if (errors.Count > 0)
        {
            return new JsonResult(new { error = string.Join("; ", errors) }) { StatusCode = 400 };
        }

        Plugin.Instance!.Configuration.PersistUnderLedgerLock();
        return new OkResult();
    }

    /// <summary>
    /// Test connectivity to a Jellyfin server URL.
    /// </summary>
    /// <param name="address">The server address to test. Falls back to saved config if empty.</param>
    /// <returns>A JSON object with connection test results.</returns>
    [HttpGet("test-connection")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult> TestConnection([FromQuery] string? address = null)
    {
        address = address?.Trim() ?? Plugin.Instance!.Configuration.ServerAddress?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(address))
        {
            return new JsonResult(new { success = false, error = "No server address configured" });
        }

        if (!Uri.TryCreate(address, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new JsonResult(new { success = false, error = "Invalid URL (must be HTTP or HTTPS)" });
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            HttpResponseMessage response = await Plugin.HttpClient
                .GetAsync(uri.AbsoluteUri.TrimEnd('/') + "/System/Info/Public", cts.Token)
                .ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                return new JsonResult(new
                {
                    success = true,
                    status = (int)response.StatusCode,
                    scheme = uri.Scheme,
                    host = uri.Host,
                    port = uri.Port
                });
            }

            return new JsonResult(new
            {
                success = false,
                error = $"Server returned HTTP {(int)response.StatusCode} ({response.StatusCode})",
                status = (int)response.StatusCode
            });
        }
        catch (HttpRequestException ex)
        {
            return new JsonResult(new
            {
                success = false,
                error = ex.InnerException?.Message ?? ex.Message
            });
        }
        catch (OperationCanceledException)
        {
            return new JsonResult(new { success = false, error = "Connection timed out (10s)" });
        }
    }

    /// <summary>
    /// Deploys a custom interaction model from a URL to SMAPI.
    /// </summary>
    /// <param name="json">JSON with userId, optional url, and optional locale.</param>
    /// <returns>A JSON object with the deployment result.</returns>
    [HttpPost("custom-model/deploy")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult> DeployCustomModel([FromBody] dynamic json)
    {
        JObject req = JObject.Parse(json.ToString());

        if (!TryResolveModelDeploymentContext(req, out var pluginUser, out var skillId, out var locale, out var error))
        {
            return error!;
        }

        var config = Plugin.Instance!.Configuration;
        string url = req.TryGetValue("url", out var urlToken) && urlToken.Type == JTokenType.String
            ? urlToken.Value<string>()!
            : config.CustomModelUrl ?? string.Empty;

        if (string.IsNullOrWhiteSpace(url))
        {
            return new JsonResult(new { error = "No model URL provided and CustomModelUrl is not configured" }) { StatusCode = 400 };
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            string modelJson = await _modelDeploymentManager.FetchModelJsonAsync(url, cts.Token).ConfigureAwait(false);

            var validationResult = _modelDeploymentManager.ValidateModelJson(modelJson);
            if (!validationResult.IsValid)
            {
                return new JsonResult(new { error = $"Invalid model: {validationResult.ErrorMessage}" }) { StatusCode = 400 };
            }

            var result = await _modelDeploymentManager.DeployCustomModelAsync(
                modelJson, locale!, pluginUser!, skillId!, cts.Token).ConfigureAwait(false);

            config.LastModelDeployTime = DateTime.UtcNow;
            config.LastModelDeployStatus = result.Success ? $"deployed ({result.BuildStatus})" : $"failed: {result.Message}";
            Plugin.Instance!.Configuration.PersistUnderLedgerLock();

            if (!result.Success)
            {
                return new JsonResult(new { error = result.Message, buildStatus = result.BuildStatus }) { StatusCode = 500 };
            }

            return new JsonResult(new
            {
                success = true,
                message = result.Message,
                buildStatus = result.BuildStatus,
                invocationName = validationResult.InvocationName,
                intentCount = validationResult.IntentCount,
                locale = locale!
            });
        }
        catch (ArgumentException ex)
        {
            return new JsonResult(new { error = ex.Message }) { StatusCode = 400 };
        }
        catch (TimeoutException)
        {
            config.LastModelDeployTime = DateTime.UtcNow;
            config.LastModelDeployStatus = "timed out";
            Plugin.Instance!.Configuration.PersistUnderLedgerLock();
            return new JsonResult(new { error = "Deployment timed out" }) { StatusCode = 504 };
        }
        catch (HttpRequestException ex)
        {
            return new JsonResult(new { error = $"Failed to fetch model: {ex.Message}" }) { StatusCode = 502 };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error during custom model deployment");
            return new JsonResult(new { error = $"Internal error: {ex.Message}" }) { StatusCode = 500 };
        }
    }

    /// <summary>
    /// Restores the default (embedded) interaction model for a locale via SMAPI.
    /// </summary>
    /// <param name="json">JSON with userId and optional locale.</param>
    /// <returns>A JSON object with the deployment result.</returns>
    [HttpPost("custom-model/restore")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult> RestoreDefaultModel([FromBody] dynamic json)
    {
        JObject req = JObject.Parse(json.ToString());

        if (!TryResolveModelDeploymentContext(req, out var pluginUser, out var skillId, out var locale, out var error))
        {
            return error!;
        }

        var config = Plugin.Instance!.Configuration;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            var result = await _modelDeploymentManager.RestoreDefaultModelAsync(
                locale!, pluginUser!, skillId!, cts.Token).ConfigureAwait(false);

            config.LastModelDeployTime = DateTime.UtcNow;
            config.LastModelDeployStatus = result.Success ? "restored" : $"restore failed: {result.Message}";
            Plugin.Instance!.Configuration.PersistUnderLedgerLock();

            if (!result.Success)
            {
                return new JsonResult(new { error = result.Message }) { StatusCode = 500 };
            }

            return new JsonResult(new
            {
                success = true,
                message = "Default model restored",
                buildStatus = result.BuildStatus,
                locale = locale!
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error during default model restore");
            return new JsonResult(new { error = $"Internal error: {ex.Message}" }) { StatusCode = 500 };
        }
    }

    [HttpPost("custom-model/rebuild")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult> RebuildModels([FromBody] dynamic json)
    {
        JObject req = JObject.Parse(json.ToString());

        if (!TryResolveSmapiUser(req, out var pluginUser, out var skillId, out var userError))
        {
            return userError!;
        }

        if (Plugin.Instance!.ManifestSkill == null)
        {
            return new JsonResult(new { error = "Plugin manifest not loaded. Restart Jellyfin first." }) { StatusCode = 503 };
        }

        string? localeFilter = ResolveRebuildLocaleFilter(
            req.Value<string>("locale"),
            Plugin.Instance!.Configuration.CustomModelLocale);

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));

            // JF-846: the model PUT loop below is a maintenance window (the
            // pipeline's SkillUpdatingPrefix reads it); the using closes it on
            // every exit path of the rebuild.
            using var maintenanceScope = SkillMaintenanceScope.Open(
                $"custom-model rebuild ({localeFilter ?? "all locales"})",
                _logger);

            var result = await _redeployer.RedeployAsync(
                pluginUser!,
                pluginUser!.UserSkill!.InvocationName,
                cts.Token,
                localeFilter).ConfigureAwait(false);

            var config = Plugin.Instance.Configuration;
            config.LastModelDeployTime = DateTime.UtcNow;
            config.LastModelDeployStatus = result.Status;
            Plugin.Instance!.Configuration.PersistUnderLedgerLock();

            return new JsonResult(new
            {
                success = result.Success,
                message = $"Rebuilt {result.LocaleCount} locale(s) — {result.SucceededCount} succeeded, {result.Locales.Count(r => !r.Value.Success)} failed",
                locales = result.Locales.ToDictionary(r => r.Key, r => new { success = r.Value.Success, status = r.Value.Status, error = r.Value.Error }),
                updateFailures = result.UpdateFailures
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error during model rebuild");
            return new JsonResult(new { error = $"Internal error: {ex.Message}" }) { StatusCode = 500 };
        }
    }

    /// <summary>
    /// Resolves the locale filter for a rebuild request. The locale normally names the
    /// single locale to rebuild (the UI dropdown value); an absent or blank locale falls
    /// back to the saved CustomModelLocale, preserving the pre-JF-348 contract used by
    /// callers that send no locale. The literal "*" (JF-348, sent by the "Rebuild All
    /// Locales" button) maps to a null filter, which the redeployer and
    /// BuildSkillInteractionModels treat as "every embedded locale model".
    /// </summary>
    /// <param name="requestedLocale">The locale string from the request body (may be null).</param>
    /// <param name="fallbackLocale">CustomModelLocale, used when the request sends no locale.</param>
    /// <returns>The locale filter for the redeployer, or null to rebuild all locales.</returns>
    internal static string? ResolveRebuildLocaleFilter(string? requestedLocale, string? fallbackLocale)
    {
        if (string.Equals(requestedLocale, "*", StringComparison.Ordinal))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(requestedLocale))
        {
            // A blank fallback is normalized to null so "null = all locales" stays the
            // single representation; the redeployer treats null and blank identically.
            return string.IsNullOrWhiteSpace(fallbackLocale) ? null : fallbackLocale;
        }

        return requestedLocale;
    }

    /// <summary>
    /// Recreates the user's SMAPI interaction-model catalogs (JF-967, the
    /// 2026-11-25 catalog-deletion incident's one-click recovery). Nulls all
    /// six stored catalog ids, clears LastCatalogSync (the force-next-sync
    /// null), writes the recovery audit into the locale ledger and strips the
    /// dead-catalog caveat, all in one locked persist, then queues
    /// CatalogSyncTask so the recreate runs on the next pass. Idempotent: a
    /// user with nothing to clear still succeeds and reports nothingCleared.
    /// </summary>
    /// <param name="json">JSON with userId.</param>
    /// <returns>A JSON object describing what was cleared and whether the sync was queued.</returns>
    [HttpPost("catalog/recreate")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult RecreateCatalogs([FromBody] dynamic json)
    {
        JObject req = JObject.Parse(json.ToString());

        if (!req.TryGetValue("userId", out var userIdToken) || string.IsNullOrWhiteSpace(userIdToken.Value<string>()))
        {
            return new JsonResult(new { error = "userId is required" }) { StatusCode = 400 };
        }

        if (!TryResolvePluginUser(userIdToken.Value<string>()!, out var pluginUser, out var error))
        {
            return error!;
        }

        CatalogLivenessChecker.CatalogRecoveryOutcome outcome;
        try
        {
            outcome = _livenessChecker.RecreateStoredCatalogs(pluginUser!);
        }
        catch (InvalidOperationException ex)
        {
            // The engine's mapped persist failure (JF-967 code review round 2):
            // the recovery mutated memory but could not save; report it as a
            // JSON 500 with the engine's guidance instead of a raw error page.
            return new JsonResult(new { error = ex.Message }) { StatusCode = 500 };
        }

        // ITaskManager decision (JF-967): MediaBrowser.Model.Tasks.ITaskManager
        // ships in the Jellyfin.Model package both Condition'd references carry
        // (verified by reflection against the 10.11.8 and 12.0.0 assemblies),
        // with QueueScheduledTask<T>, the same queue the dashboard's Run button
        // uses. Jellyfin registers plugin IScheduledTask singletons with it, so
        // the CatalogSyncTask singleton from Registrator is queueable by type
        // from here. QueueScheduledTask, NOT QueueIfNotRunning: the click must
        // GUARANTEE a pass AFTER the ids were nulled, so a sync already in
        // flight does not swallow the recovery; the queued pass runs when the
        // in-flight one completes (enqueue-while-running confirmed against the
        // v10.11.8 source). DEGRADATION DETECTION (code review round 2): the
        // unregistered-task path in Jellyfin's TaskManager LOGS an error and
        // returns WITHOUT throwing, so a catch alone cannot see it; the
        // registered-task enumerable is the checkable surface, checked BEFORE
        // the queue call, and both the not-registered shape and a genuine
        // throw land in the same reported next-scheduled-pass fallback.
        bool syncQueued = false;
        bool taskRegistered = _taskManager.ScheduledTasks?.Any(t => t.ScheduledTask is CatalogSyncTask) == true;
        if (taskRegistered)
        {
            try
            {
                _taskManager.QueueScheduledTask<CatalogSyncTask>();
                syncQueued = true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Failed to queue the catalog sync task after the catalog recovery for user {UserId} (JF-967); the next scheduled pass (startup trigger or weekly interval) recreates the catalogs instead",
                    pluginUser!.Id);
            }
        }
        else
        {
            _logger.LogWarning(
                "CatalogSyncTask is not registered with Jellyfin's task manager (mid-startup or a registration failure); the catalog recovery for user {UserId} was NOT queued and the next scheduled pass (a restart's startup trigger or the weekly interval) recreates the catalogs instead (JF-967)",
                pluginUser!.Id);
        }

        // JF-967 code review: the queued sync only helps a user the task will
        // not skip. The REPORTING aggregate lives on the sync engine
        // (LibrarySyncService.CanSyncUser, the JF-967 simplify round): it
        // unions every per-user skip the pipeline applies (credentials at the
        // task loop and service entry, the vendor-id gate after entry), so
        // this honesty report cannot drift from the gates it reports about
        // (the hand copy omitted the vendor term).
        bool userSyncable = LibrarySyncService.CanSyncUser(pluginUser!);
        if (!userSyncable)
        {
            _logger.LogWarning(
                "Catalog recovery for user {UserId}: the user lacks SMAPI credentials, a skill id or a vendor id, so every catalog sync pass skips them; the nulled ids stay cleared and the first sync after Alexa authorization recreates the catalogs (JF-967)",
                pluginUser!.Id);
        }

        // JF-967 code review: the ledger caveat strip is global while this
        // endpoint heals ONE user, so a multi-user household must be told the
        // other linked users still carry their (possibly dead) stored ids.
        // The count is ENGINE-OWNED (part of the recovery outcome) since the
        // simplify round, so every caller of the recovery reports the same
        // fact instead of each re-scanning Configuration.Users.
        int otherUsersWithStoredIds = outcome.OtherUsersWithStoredIds;
        if (otherUsersWithStoredIds > 0)
        {
            _logger.LogWarning(
                "Catalog recovery for user {UserId}: {OtherCount} other configured user(s) still carry stored catalog ids; the config-page button targets the first configured user only, so repeat the recovery for them (the endpoint accepts their userId) (JF-967)",
                pluginUser!.Id,
                otherUsersWithStoredIds);
        }

        // The queue state is reported in every arm (code review round 2): the
        // unsyncable arm no longer asserts a queue that may not have happened.
        string syncClause = !userSyncable
            ? "every catalog sync pass will SKIP this user until Alexa authorization is completed (no SMAPI credentials, skill id or vendor id); the first sync after linking recreates the catalogs"
            : syncQueued
                ? "the catalog sync task was queued and its next pass recreates the catalogs"
                : "the catalog sync task could NOT be queued; the next scheduled pass (a restart's startup trigger or the weekly interval) recreates the catalogs instead";
        string othersClause = otherUsersWithStoredIds > 0
            ? $" Note: {otherUsersWithStoredIds} other configured user(s) still carry stored catalog ids; repeat the recovery with their userId."
            : string.Empty;
        var changes = new List<string>(3);
        if (outcome.NulledIds.Count > 0)
        {
            changes.Add($"nulled {outcome.NulledIds.Count} stored catalog id(s)");
        }

        if (outcome.LastCatalogSyncCleared)
        {
            changes.Add("cleared the last-sync timestamp");
        }

        if (outcome.CaveatRowsCleared > 0)
        {
            changes.Add($"stripped the dead-catalog caveat from {outcome.CaveatRowsCleared} ledger row(s)");
        }

        string message = outcome.AnythingCleared
            ? $"{string.Join(", ", changes)}; {syncClause}.{othersClause}"
            : $"Nothing to clear: this user has no stored catalog ids, no last-sync timestamp and no dead-catalog caveat. {syncClause}.{othersClause}";

        return new JsonResult(new
        {
            success = true,
            nulledCatalogIds = outcome.NulledIds,
            lastCatalogSyncCleared = outcome.LastCatalogSyncCleared,
            ledgerRowsClearedOfDeadCaveat = outcome.CaveatRowsCleared,
            nothingCleared = !outcome.AnythingCleared,
            syncQueued,
            userSyncable,
            otherUsersWithStoredIds,
            message
        });
    }

    /// <summary>
    /// The Alexa devices seen since the server started (most recent first), backing the
    /// device picker in the Device Library Bindings editor on the config page (JF-923.2,
    /// the fork #43 RecentAlexaDevices port).
    /// </summary>
    /// <returns>The device list.</returns>
    [HttpGet("recent-devices")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult GetRecentDevices()
    {
        return new JsonResult(Alexa.Playback.RecentAlexaDevices.Snapshot().Select(d => new
        {
            deviceId = d.DeviceId,
            firstSeenUtc = d.FirstSeenUtc,
            lastSeenUtc = d.LastSeenUtc,
            lastRequest = d.LastRequest,
            hasDisplay = d.HasDisplay,
        }).ToList());
    }

    /// <summary>
    /// Gets the current custom model deployment configuration and status.
    /// </summary>
    /// <returns>A JSON object with the custom model config values.</returns>
    [HttpGet("custom-model/status")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult GetCustomModelStatus()
    {
        var config = Plugin.Instance!.Configuration;
        return new JsonResult(new
        {
            customModelUrl = config.CustomModelUrl,
            customModelLocale = config.CustomModelLocale,
            customModelEnabled = config.CustomModelEnabled,
            lastModelDeployTime = config.LastModelDeployTime,
            lastModelDeployStatus = config.LastModelDeployStatus,
            // JF-724: the locked snapshot (rationale on the ledger's lock doc
            // in PluginConfiguration); additive JSON: observedSkillId is the
            // ledger-forensics attribution of which skill's observation wrote
            // the row (null on sync-authored and pre-JF-724 rows).
            localeModelStatuses = config.GetLocaleModelStatusSnapshot()
                .ToDictionary(e => e.Locale, e =>
                {
                    var s = e.ToStatus();
                    return new
                    {
                        status = s.Status,
                        lastUpdated = s.LastUpdated,
                        error = s.Error,
                        // JF-721: the rendered structured caveat shown beside the
                        // free-text error; null when the row carries no caveat bits
                        // (pre-JF-721 rows render their legacy Error text alone).
                        caveat = s.CaveatText,
                        source = s.Source,
                        // JF-724: see the snapshot comment above.
                        observedSkillId = s.ObservedSkillId,
                    };
                })
        });
    }

    /// <summary>
    /// Validates the invocation name. An empty/whitespace value is valid — it means
    /// "use locale defaults" (it-IT → "mia collezione", other locales → "jellyfin player";
    /// the effective name deployed to Amazon is always a valid 2+ word default). A
    /// non-empty value must still be at least two words (Amazon's requirement).
    /// </summary>
    private static bool IsValidInvocationName(string name)
    {
        string trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return true;
        }

        return trimmed.Contains(' ', StringComparison.Ordinal);
    }

    /// <summary>
    /// Resolves userId to a plugin user with valid SMAPI credentials and skill ID.
    /// Shared by model deployment endpoints and RebuildModels.
    /// </summary>
    private bool TryResolveSmapiUser(
        JObject body,
        out Jellyfin.Plugin.AlexaSkill.Entities.User? pluginUser,
        out string? skillId,
        out ActionResult? error)
    {
        pluginUser = null;
        skillId = null;
        error = null;

        if (!body.TryGetValue("userId", out var userIdToken) || string.IsNullOrWhiteSpace(userIdToken.Value<string>()))
        {
            error = new JsonResult(new { error = "userId is required" }) { StatusCode = 400 };
            return false;
        }

        if (!TryResolvePluginUser(userIdToken.Value<string>()!, out pluginUser, out error))
        {
            return false;
        }

        if (pluginUser!.SmapiDeviceToken == null)
        {
            error = new JsonResult(new { error = "User has no SMAPI device token. Complete Alexa authorization first." }) { StatusCode = 400 };
            return false;
        }

        if (pluginUser.UserSkill == null || string.IsNullOrEmpty(pluginUser.UserSkill.SkillId))
        {
            error = new JsonResult(new { error = "User has no skill ID. Complete skill creation first." }) { StatusCode = 400 };
            return false;
        }

        skillId = pluginUser.UserSkill.SkillId;
        return true;
    }

    /// <summary>
    /// Resolves and validates the common context needed by model deployment endpoints.
    /// Extracts userId from the request body, resolves the plugin user, and validates
    /// that the user has SMAPI credentials and a skill ID. Also resolves the locale.
    /// </summary>
    private bool TryResolveModelDeploymentContext(
        JObject body,
        out Jellyfin.Plugin.AlexaSkill.Entities.User? pluginUser,
        out string? skillId,
        out string? locale,
        out ActionResult? error)
    {
        locale = null;

        if (!TryResolveSmapiUser(body, out pluginUser, out skillId, out error))
        {
            return false;
        }

        var config = Plugin.Instance!.Configuration;
        locale = body.TryGetValue("locale", out var localeToken) && localeToken.Type == JTokenType.String
            ? localeToken.Value<string>()!
            : config.CustomModelLocale;

        if (string.IsNullOrWhiteSpace(locale))
        {
            error = new JsonResult(new { error = "No locale provided and CustomModelLocale is not configured" }) { StatusCode = 400 };
            return false;
        }

        return true;
    }

    private bool TryResolvePluginUser(string userId, out Jellyfin.Plugin.AlexaSkill.Entities.User? pluginUser, out ActionResult? error, bool autoProvision = false)
    {
        pluginUser = null;
        error = null;

        if (!Guid.TryParse(userId, out Guid userIdGuid))
        {
            error = new JsonResult(new { error = "Invalid user id format" }) { StatusCode = 400 };
            return false;
        }

        pluginUser = Plugin.Instance!.Configuration.GetUserById(userIdGuid);
        if (pluginUser == null)
        {
            if (!autoProvision)
            {
                error = new JsonResult(new { error = "Could not find user" }) { StatusCode = 404 };
                return false;
            }

            // Validate the GUID corresponds to a real Jellyfin user
            var jellyfinUser = _userManager.GetUserById(userIdGuid);
            if (jellyfinUser == null)
            {
                error = new JsonResult(new { error = "Could not find Jellyfin user" }) { StatusCode = 404 };
                return false;
            }

            // Auto-provision a new plugin user with default settings
            pluginUser = new Jellyfin.Plugin.AlexaSkill.Entities.User
            {
                Id = userIdGuid,
            };

            try
            {
                Plugin.Instance.Configuration.AddUser(pluginUser);
            }
            catch (ArgumentException)
            {
                // Race condition: user was added between GetUserById and AddUser.
                // Re-resolve and continue.
                pluginUser = Plugin.Instance.Configuration.GetUserById(userIdGuid);
                if (pluginUser == null)
                {
                    error = new JsonResult(new { error = "Could not find user" }) { StatusCode = 404 };
                    return false;
                }
            }

            Plugin.Instance.Configuration.PersistUnderLedgerLock();
            _logger.LogInformation("Auto-provisioned plugin user for Jellyfin user {UserId}", userIdGuid);
        }

        return true;
    }
}
