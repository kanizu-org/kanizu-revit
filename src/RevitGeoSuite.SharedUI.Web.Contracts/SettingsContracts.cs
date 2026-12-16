namespace RevitGeoSuite.SharedUI.Web.Contracts;

/// <summary>Payload of <c>updates.check</c>, Settings' Check now.</summary>
[TsExport]
public sealed class UpdatesCheckRequest { }

/// <summary>What <c>updates.check</c> found. An update to install is offered in Revit's own update dialog.</summary>
[TsExport]
public sealed class UpdatesCheckResponse
{
    public const string UpToDate = "upToDate";
    public const string Available = "available";
    public const string Ready = "ready";
    public const string Pending = "pending";
    public const string NoInstallerForYear = "noInstallerForYear";
    public const string Failed = "failed";
    public const string Busy = "busy";
    public const string DevBuild = "devBuild";
    public const string NoReleaseKey = "noReleaseKey";

    /// <summary>
    /// "upToDate", "available" (a newer signed installer), "ready" (a checked installer is already downloaded),
    /// "pending" (one installs when Revit closes), "noInstallerForYear", "failed" (GitHub could not be reached),
    /// "busy" (a check or download already runs), "devBuild" or "noReleaseKey" (this build cannot update itself).
    /// </summary>
    public string Status { get; set; } = Failed;

    /// <summary>The running Kanizu Revit version; empty for a development build.</summary>
    public string CurrentVersion { get; set; } = string.Empty;

    /// <summary>The newest version found; empty when none was read.</summary>
    public string LatestVersion { get; set; } = string.Empty;

    public string RevitYear { get; set; } = string.Empty;

    /// <summary>The releases page, for downloading an installer by hand.</summary>
    public string ReleasesUrl { get; set; } = string.Empty;
}

/// <summary>Payload of <c>cesiumIon.token.get</c> and <c>cesiumIon.token.clear</c>.</summary>
[TsExport]
public sealed class CesiumIonTokenRequest { }

/// <summary>Payload of <c>cesiumIon.token.set</c>. The token goes to the host once and is never sent back.</summary>
[TsExport]
public sealed class CesiumIonTokenSetRequest
{
    public string Token { get; set; } = string.Empty;

    /// <summary>
    /// Save only when no token is saved, as one step on the host. Moving a token an older build left in the page uses
    /// it, so that token never replaces one the user saved since. The answer says a token is saved either way.
    /// </summary>
    public bool IfAbsent { get; set; }
}

/// <summary>Whether the host holds a Cesium ion token for this Windows user. Never the token itself.</summary>
[TsExport]
public sealed class CesiumIonTokenStatus
{
    public const string InvalidCode = "ION_TOKEN_INVALID";
    public const string UnavailableCode = "ION_TOKEN_UNAVAILABLE";

    public bool HasToken { get; set; }
}

/// <summary>Payload of <c>revitTheme.get</c>.</summary>
[TsExport]
public sealed class RevitThemeRequest { }

/// <summary>
/// Revit's own light or dark UI theme, which Settings' Match Revit follows. Answer of <c>revitTheme.get</c> and
/// payload of the <c>revitTheme.changed</c> event.
/// </summary>
[TsExport]
public sealed class RevitTheme
{
    public const string Light = "light";
    public const string Dark = "dark";
    public const string Unknown = "unknown";

    /// <summary>"light", "dark", or "unknown" when this Revit cannot report its theme. The page shows light for unknown.</summary>
    public string Theme { get; set; } = Unknown;
}
