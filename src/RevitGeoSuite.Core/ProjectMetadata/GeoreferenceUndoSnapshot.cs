using System;
using RevitGeoSuite.Core.Workflow;

namespace RevitGeoSuite.Core.ProjectMetadata;

public sealed class GeoreferenceUndoSnapshot
{
    public DateTime CapturedAtUtc { get; set; }

    public double SiteLatitudeRadians { get; set; }

    public double SiteLongitudeRadians { get; set; }

    public double EastWestFeet { get; set; }

    public double NorthSouthFeet { get; set; }

    public double ElevationFeet { get; set; }

    public double AngleRadians { get; set; }

    public double? SurveyPointXFeet { get; set; }

    public double? SurveyPointYFeet { get; set; }

    public double? SurveyPointZFeet { get; set; }

    public bool? SurveyPointClipped { get; set; }

    public bool? SurveyPointPinned { get; set; }

    public GeoProjectInfo? PreviousGeoInfo { get; set; }

    public GeoreferenceModuleState? PreviousModuleState { get; set; }

    /// <summary>
    /// True when this snapshot explicitly captured whether a <see cref="GeoreferenceModuleState"/>
    /// existed prior to apply. Legacy snapshots deserialize with false so revert does not erase
    /// an existing working Project Base Point when <see cref="PreviousModuleState"/> is null.
    /// </summary>
    public bool HasPreviousModuleStateSnapshot { get; set; }

    /// <summary>
    /// <c>ProjectLocation.UniqueId</c> of the active Revit site when this snapshot was captured (P1-2).
    /// Revert verifies that the active site matches this exact location rather than writing to another site.
    /// </summary>
    public string? ProjectLocationUniqueId { get; set; }

    /// <summary>Display name of the captured <c>ProjectLocation</c> (for diagnostics and mismatch errors).</summary>
    public string? ProjectLocationName { get; set; }

    /// <summary>Optional <c>SiteLocation.UniqueId</c> captured alongside <see cref="ProjectLocationUniqueId"/>.</summary>
    public string? SiteLocationUniqueId { get; set; }

    public string Summary { get; set; } = string.Empty;

    public bool HasSurveyPointPosition()
    {
        return SurveyPointXFeet.HasValue
            && SurveyPointYFeet.HasValue
            && SurveyPointZFeet.HasValue;
    }

    public bool HasProjectLocationIdentity()
    {
        return !string.IsNullOrWhiteSpace(ProjectLocationUniqueId);
    }

    /// <summary>
    /// Verifies that the active Revit <c>ProjectLocation</c> (and optional <c>SiteLocation</c>) matches
    /// the site captured in <paramref name="snapshot"/> before applying a revert (P1-2).
    /// </summary>
    public static void ValidateTargetProjectLocation(
        GeoreferenceUndoSnapshot snapshot,
        string? activeProjectLocationUniqueId,
        string? activeProjectLocationName,
        bool capturedLocationStillExists = true,
        string? activeSiteLocationUniqueId = null)
    {
        if (snapshot is null)
        {
            throw new ArgumentNullException(nameof(snapshot));
        }

        if (string.IsNullOrWhiteSpace(activeProjectLocationUniqueId))
        {
            throw new InvalidOperationException(
                "Cannot revert georeference: the active Revit document does not expose a readable ProjectLocation UniqueId.");
        }

        string activeUid = activeProjectLocationUniqueId!.Trim();
        string activeLabel = string.IsNullOrWhiteSpace(activeProjectLocationName)
            ? activeUid
            : activeProjectLocationName!.Trim();

        if (snapshot.HasProjectLocationIdentity())
        {
            string expectedUid = snapshot.ProjectLocationUniqueId!.Trim();
            string expectedLabel = string.IsNullOrWhiteSpace(snapshot.ProjectLocationName)
                ? expectedUid
                : snapshot.ProjectLocationName!.Trim();

            if (!capturedLocationStillExists)
            {
                throw new InvalidOperationException(
                    $"Cannot revert georeference: the originally modified site '{expectedLabel}' (UniqueId '{expectedUid}') " +
                    "no longer exists in this model. Refusing to write to a different active site.");
            }

            if (!string.Equals(expectedUid, activeUid, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Cannot revert georeference: the active site '{activeLabel}' (UniqueId '{activeUid}') does not match " +
                    $"the site '{expectedLabel}' (UniqueId '{expectedUid}') recorded in the undo snapshot. " +
                    $"Switch back to '{expectedLabel}' before reverting.");
            }
        }
        else if (!string.IsNullOrWhiteSpace(snapshot.ProjectLocationName))
        {
            string expectedName = snapshot.ProjectLocationName!.Trim();
            if (!string.Equals(expectedName, activeProjectLocationName?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Cannot revert georeference: the active site '{activeLabel}' does not match " +
                    $"the site '{expectedName}' recorded in the undo snapshot.");
            }
        }

        if (!string.IsNullOrWhiteSpace(snapshot.SiteLocationUniqueId)
            && !string.IsNullOrWhiteSpace(activeSiteLocationUniqueId)
            && !string.Equals(snapshot.SiteLocationUniqueId!.Trim(), activeSiteLocationUniqueId!.Trim(), StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Cannot revert georeference: the active SiteLocation (UniqueId '{activeSiteLocationUniqueId!.Trim()}') " +
                $"does not match the SiteLocation recorded in the undo snapshot (UniqueId '{snapshot.SiteLocationUniqueId!.Trim()}').");
        }
    }
}
