namespace Jellyfin.Plugin.AlexaSkill.Alexa.Apl;

/// <summary>
/// One row of the read-only settings status list (JF-1027 phase 4): a
/// voice-setter's localized display name, its effective state in the locale's
/// on/off wording, and the locale's resolvable phrase that changes it. Text
/// hints only: the document renders them, never sends events (the consult
/// rejected touchable toggles; this row type deliberately carries no id or
/// tap identity).
/// </summary>
internal sealed record SettingsDisplayRow(string Name, string StateText, string ChangeText);
