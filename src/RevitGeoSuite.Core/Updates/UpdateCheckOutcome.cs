namespace RevitGeoSuite.Core.Updates;

public enum UpdateCheckKind
{
    UpToDate,

    /// <summary>A newer release has a signed installer for this Revit year.</summary>
    Available,

    /// <summary>A checked installer from an earlier session waits in the updates folder.</summary>
    Ready,

    /// <summary>Newer, but the user chose "Skip this version" for it. Only a startup check skips.</summary>
    Skipped,

    NoInstallerForYear,

    /// <summary>GitHub could not be reached or answered with something that is not a release.</summary>
    Failed,
}

/// <summary>What one update check found: the ribbon shows it as a dialog, Settings as a line of text.</summary>
public sealed class UpdateCheckOutcome
{
    private UpdateCheckOutcome(UpdateCheckKind kind, ReleaseVersion current, ReleaseVersion? latest, UpdateOffer? offer, VerifiedInstaller? ready)
    {
        Kind = kind;
        Current = current;
        Latest = latest;
        Offer = offer;
        Ready = ready;
    }

    public UpdateCheckKind Kind { get; }

    public ReleaseVersion Current { get; }

    /// <summary>The newest version found, or null when the check failed.</summary>
    public ReleaseVersion? Latest { get; }

    /// <summary>Set for <see cref="UpdateCheckKind.Available"/>.</summary>
    public UpdateOffer? Offer { get; }

    /// <summary>Set for <see cref="UpdateCheckKind.Ready"/>.</summary>
    public VerifiedInstaller? Ready { get; }

    /// <param name="latest">The release GitHub named latest, or null when it could not be read.</param>
    /// <param name="pending">A checked installer already in the updates folder.</param>
    /// <param name="skipped">The version the user skipped; a manual check passes null.</param>
    public static UpdateCheckOutcome Decide(ReleaseVersion current, LatestRelease? latest, VerifiedInstaller? pending, ReleaseVersion? skipped)
    {
        // A checked installer from an earlier session, which Revit may have closed before running.
        if (pending is not null && (latest is null || latest.Version <= pending.Version))
        {
            return skipped == pending.Version
                ? new UpdateCheckOutcome(UpdateCheckKind.Skipped, current, pending.Version, null, null)
                : new UpdateCheckOutcome(UpdateCheckKind.Ready, current, pending.Version, null, pending);
        }

        if (latest is null)
        {
            return new UpdateCheckOutcome(UpdateCheckKind.Failed, current, null, null, null);
        }

        UpdateCheckKind kind = latest.StatusFor(current, skipped) switch
        {
            UpdateStatus.Available => UpdateCheckKind.Available,
            UpdateStatus.Skipped => UpdateCheckKind.Skipped,
            UpdateStatus.NoInstallerForYear => UpdateCheckKind.NoInstallerForYear,
            _ => UpdateCheckKind.UpToDate,
        };
        return new UpdateCheckOutcome(kind, current, latest.Version, kind == UpdateCheckKind.Available ? latest.Offer : null, null);
    }
}
