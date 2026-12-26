namespace Bortle.Capture;

/// <summary>
/// The plugin's status line in NINA's options, in plain words. Lives here
/// rather than in the plugin so it can be tested without NINA.
/// </summary>
public static class StatusText
{
    public const string KeyMissing = "Schlüssel fehlt in diesem NINA-Profil";
    public const string KeyRejected = "Schlüssel abgewiesen (401) – im aktiven Profil prüfen";

    public static string Describe(UploaderStatus s)
    {
        var state = s.State switch
        {
            UploaderState.Idle => "Alles übertragen",
            UploaderState.Sending => "Überträgt",
            UploaderState.Retrying => "Neuer Versuch gleich",
            UploaderState.Paused => "Angehalten",
            _ => "Gestoppt",
        };
        var line = $"{state} · {s.Waiting} in der Warteschlange";
        if (s.LastSent is { } at) line += $" · zuletzt {at.ToLocalTime():HH:mm:ss}";
        var detail = s.Problem switch
        {
            // The settings are per NINA profile: say so, because the key being
            // "gone" after a profile switch is the usual cause.
            UploadProblem.KeyMissing => $"{KeyMissing} (Optionen → Plugins → Bortle). Neuer Versuch in 30 s.",
            UploadProblem.KeyRejected => $"{KeyRejected}. Neuer Versuch in 30 s.",
            UploadProblem.Quota => $"Speicher des Kontos voll: {s.Message}",
            UploadProblem.Disabled => "Übertragung in diesem Profil ausgeschaltet – die Warteschlange wartet.",
            UploadProblem.Busy => "Eine andere N.I.N.A.-Instanz überträgt diese Warteschlange.",
            UploadProblem.ServerAddress =>
                "Serveradresse leitet um – die Adresse mit https:// eintragen. Neuer Versuch in 30 s.",
            _ => s.Message,
        };
        if (!string.IsNullOrEmpty(s.Aside))
        {
            var aside = $"Zurückgestellt, wird weiter versucht: {s.Aside}";
            detail = string.IsNullOrEmpty(detail) ? aside : $"{detail}\n{aside}";
        }
        if (s.Legacy > 0)
        {
            var legacy = $"{s.Legacy} Einträge einer älteren Plugin-Version werden nicht übertragen "
                + "(%LOCALAPPDATA%\\NINA\\Bortle\\queue): sie wissen nicht, zu welchem Profil sie gehören";
            detail = string.IsNullOrEmpty(detail) ? legacy : $"{detail}\n{legacy}";
        }
        if (s.Elsewhere > 0)
        {
            // never sent with this profile's key: they wait for their own
            var other = $"{s.Elsewhere} warten auf ein anderes Profil oder einen anderen Schlüssel";
            detail = string.IsNullOrEmpty(detail) ? other : $"{detail}\n{other}";
        }
        return string.IsNullOrEmpty(detail) ? line : $"{line}\n{detail}";
    }
}

/// <summary>
/// Warn once when the server refuses the key, not on every 30 s retry; warn
/// again only after something was sent in between. (Every retry publishes
/// "Sending" first, so that alone is no sign the key works.)
/// </summary>
public sealed class KeyWarning
{
    private bool _warned;
    private DateTimeOffset? _lastSent;

    /// <summary>True when this status should raise NINA's notification now.</summary>
    public bool ShouldWarn(UploaderStatus s)
    {
        if (s.LastSent != _lastSent)
        {
            _lastSent = s.LastSent;
            _warned = false;
        }
        if (s.Problem != UploadProblem.KeyRejected || _warned)
        {
            return false;
        }
        _warned = true;
        return true;
    }
}
