using System;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitGeoSuite.Core.Updates;

/// <summary>A signed installer for one Revit year: what the updater downloads and checks.</summary>
public sealed class UpdateOffer
{
    public UpdateOffer(ReleaseVersion version, string installerName, Uri installerUrl, Uri signatureUrl)
    {
        Version = version;
        InstallerName = installerName;
        InstallerUrl = installerUrl;
        SignatureUrl = signatureUrl;
    }

    public ReleaseVersion Version { get; }
    public string InstallerName { get; }
    public Uri InstallerUrl { get; }
    public Uri SignatureUrl { get; }

    /// <summary>The installer the release workflow builds for <paramref name="revitYear"/>, such as 2024 or 2025.5.</summary>
    public static string InstallerNameFor(string revitYear, ReleaseVersion version) =>
        $"KanizuRevit-Setup-{revitYear}-{version}.exe";

    /// <summary>The trusted comment the release workflow signs each installer with.</summary>
    public static string TrustedCommentFor(string installerName, ReleaseVersion version) =>
        $"{installerName} v{version}";
}

public enum UpdateStatus
{
    UpToDate,
    Available,

    /// <summary>Newer, but the user chose "Skip this version" for it.</summary>
    Skipped,

    /// <summary>Newer, but the release has no signed installer for this Revit year.</summary>
    NoInstallerForYear,
}

/// <summary>The body of <c>GET /repos/kanizu-org/kanizu-revit/releases/latest</c>, for one Revit year.</summary>
public sealed class LatestRelease
{
    public const string Repository = "kanizu-org/kanizu-revit";
    public const string ApiUrl = "https://api.github.com/repos/" + Repository + "/releases/latest";
    public const string PageUrl = "https://github.com/" + Repository + "/releases/latest";

    private LatestRelease(ReleaseVersion version, UpdateOffer? offer)
    {
        Version = version;
        Offer = offer;
    }

    public ReleaseVersion Version { get; }

    /// <summary>The installer and its <c>.minisig</c>, or null when the release lacks either for this year.</summary>
    public UpdateOffer? Offer { get; }

    /// <exception cref="FormatException">The body is not a release with a <c>vX.Y.Z</c> tag.</exception>
    public static LatestRelease Parse(string json, string revitYear)
    {
        JObject release;
        try
        {
            release = JObject.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new FormatException("The release is not JSON.", ex);
        }

        string? tag = release.Value<string>("tag_name");
        ReleaseVersion version = ReleaseVersion.Parse(tag) ?? throw new FormatException($"The release tag '{tag}' is not vX.Y.Z.");

        string installerName = UpdateOffer.InstallerNameFor(revitYear, version);
        Uri? installer = AssetUrl(release, installerName);
        Uri? signature = AssetUrl(release, installerName + ".minisig");
        UpdateOffer? offer = installer is null || signature is null
            ? null
            : new UpdateOffer(version, installerName, installer, signature);
        return new LatestRelease(version, offer);
    }

    public UpdateStatus StatusFor(ReleaseVersion current, ReleaseVersion? skipped)
    {
        if (Version <= current)
        {
            return UpdateStatus.UpToDate;
        }

        if (Offer is null)
        {
            return UpdateStatus.NoInstallerForYear;
        }

        return skipped == Version ? UpdateStatus.Skipped : UpdateStatus.Available;
    }

    private static Uri? AssetUrl(JObject release, string name)
    {
        string? url = (release["assets"] as JArray)?
            .OfType<JObject>()
            .Where(asset => asset.Value<string>("name") == name)
            .Select(asset => asset.Value<string>("browser_download_url"))
            .FirstOrDefault();
        return Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps ? uri : null;
    }
}
