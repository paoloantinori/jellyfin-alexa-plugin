#nullable enable
using System.Collections.Generic;
using Newtonsoft.Json;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Cast;

/// <summary>
/// The cast picker's session state (JF-1027 phase 5), written by the picker ask
/// and read by the tap leg in <see cref="Handler.Intent.AplUserEventHandler"/>.
/// Serialized as a JSON string into the ONE session attribute (the
/// FindSongSessionData idiom; strings and lists only, never a ValueTuple, the
/// JF-387/DTO rule). It carries exactly what a tap needs and nothing else:
/// the ROW SNAPSHOT (the target names in rendered order, because the tap
/// payload identifies the row only by its 1-based ordinal, and the live admin
/// table may have changed between render and tap; the snapshot is the truth the
/// rendered list showed) and the optional PENDING PLAY contract.
/// </summary>
public class CastPickerSessionData
{
    /// <summary>
    /// Gets or sets the cast target names in rendered order. The tap's ordinal
    /// resolves against THIS list, never against the live configuration.
    /// </summary>
    [JsonProperty("rowNames")]
    public List<string> RowNames { get; set; } = new();

    /// <summary>
    /// Gets or sets the pending play a tap must relaunch on the chosen room;
    /// null on the bare ask (the status-list shape, today's only writer: the
    /// tap then just speaks the selection without launching anything).
    /// </summary>
    [JsonProperty("pending")]
    public PendingPlayRequest? Pending { get; set; }
}

/// <summary>
/// The pending-play contract (JF-1027 phase 5): the play ask that preceded the
/// picker, stored as the intent name plus its slot fills (strings only), so a
/// tap can rebuild the EXACT request the spoken ask would have delivered via
/// <see cref="Util.IntentRequestSynthesis"/> (the JF-624 tap-synthesis
/// contract: RequestId and Locale ride the tap's own) with the chosen room
/// added as the <c>castTarget</c> slot fill, run the REAL play handler, and
/// hand the response to <see cref="CastDispatcher.TryCastAsync"/>: the same
/// launch path a spoken "play X in &lt;room&gt;" takes. The relauncher
/// accepts only the four cast-capable play intents (the ones that declare the
/// castTarget slot); anything else in the attribute is treated as a malformed
/// payload.
/// </summary>
public class PendingPlayRequest
{
    /// <summary>
    /// Gets or sets the intent name of the pending play ask (one of the four
    /// cast-capable play intents).
    /// </summary>
    [JsonProperty("intentName")]
    public string IntentName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the slot fills of the pending play ask, by slot name.
    /// </summary>
    [JsonProperty("slots")]
    public Dictionary<string, string> Slots { get; set; } = new();
}
