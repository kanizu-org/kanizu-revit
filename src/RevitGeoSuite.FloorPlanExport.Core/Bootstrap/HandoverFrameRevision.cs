using System;
using System.Globalization;
using RevitGeoSuite.Core.Storage;

namespace RevitGeoSuite.FloorPlanExport.Core.Bootstrap;

/// <summary>
/// The placement frame (projected CRS and adopted anchor) v2 handover elements are built in. Facet hashes
/// hold projected coordinates only, so each binding records the frame it was placed under and planning
/// rebuilds an element whose frame is not the one this sync leaves the document in.
/// </summary>
public sealed class HandoverFrameRevision
{
    /// <summary>Recorded on bindings whose placement frame cannot be known, so they never match a real frame.</summary>
    public const string UnknownRevision = "unknown";

    public HandoverFrameRevision(string current, string? previous)
    {
        if (string.IsNullOrWhiteSpace(current))
        {
            throw new ArgumentException("Current frame revision is required.", nameof(current));
        }

        Current = current;
        Previous = string.IsNullOrWhiteSpace(previous) ? null : previous;
    }

    /// <summary>Frame the document is in after this sync.</summary>
    public string Current { get; }

    /// <summary>
    /// Frame the document was in before this sync, which bindings that record no frame were placed under.
    /// Null when the document had no adopted anchor.
    /// </summary>
    public string? Previous { get; }

    public bool ChangesFrame => !string.Equals(Current, Previous, StringComparison.Ordinal);

    /// <summary>
    /// Frame revision for a sync. Mirrors <see cref="KanizuBootstrapSyncPlanner.ResolveNextPersistedBaseline"/>:
    /// an unchanged adopted frame keeps the original adopted anchor, any other action adopts the plan's anchor.
    /// </summary>
    public static HandoverFrameRevision For(BootstrapCoordinateSetupPlan coordinatePlan, AdoptedBootstrapAnchorSnapshot? existingAdoptedAnchor)
    {
        if (coordinatePlan is null)
        {
            throw new ArgumentNullException(nameof(coordinatePlan));
        }

        string? previous = existingAdoptedAnchor is null ? null : Of(existingAdoptedAnchor);
        string current = coordinatePlan.Action == BootstrapCoordinateAction.SkipUnchangedAdoptedFrame && previous is not null
            ? previous
            : Of(
                coordinatePlan.ProjectEpsg,
                coordinatePlan.VerticalDatumEpsg,
                coordinatePlan.NorthReference?.ToString(),
                coordinatePlan.CombinedScaleFactor,
                coordinatePlan.MeridianConvergenceRad,
                coordinatePlan.EastingMeters,
                coordinatePlan.NorthingMeters,
                coordinatePlan.ElevationTpMeters,
                coordinatePlan.TrueNorthAngleDeg);

        // An unchanged georeferenced document without an adopted anchor keeps its frame.
        if (previous is null && coordinatePlan.Action == BootstrapCoordinateAction.SkipUnchangedAdoptedFrame)
        {
            previous = current;
        }

        return new HandoverFrameRevision(current, previous);
    }

    public static string Of(AdoptedBootstrapAnchorSnapshot anchor)
    {
        if (anchor is null)
        {
            throw new ArgumentNullException(nameof(anchor));
        }

        return Of(
            anchor.ProjectEpsg,
            anchor.VerticalDatumEpsg,
            anchor.NorthReference?.ToString(),
            anchor.CombinedScaleFactor,
            anchor.MeridianConvergenceRad,
            anchor.EastingMeters,
            anchor.NorthingMeters,
            anchor.ElevationTpMeters,
            anchor.TrueNorthAngleDeg);
    }

    /// <summary>Frame a binding was placed under: its recorded revision, or <see cref="Previous"/> for a binding written before revisions were recorded.</summary>
    public string RevisionOf(KanizuSyncBindingEntry binding)
    {
        if (binding is null)
        {
            throw new ArgumentNullException(nameof(binding));
        }

        string recorded = (binding.FrameRevision ?? string.Empty).Trim();
        return recorded.Length > 0 ? recorded : Previous ?? UnknownRevision;
    }

    /// <summary>
    /// Before this sync moves the document to <see cref="Current"/>, records the frame every binding without one
    /// was placed under, so an element this sync does not deliver is still rebuilt when a later sync delivers it.
    /// Returns the number of bindings stamped.
    /// </summary>
    public int StampUnrecordedBindings(KanizuSyncBindingStorePayload store)
    {
        if (store is null)
        {
            throw new ArgumentNullException(nameof(store));
        }

        if (!ChangesFrame)
        {
            return 0;
        }

        int stamped = 0;
        foreach (KanizuSyncBindingEntry binding in store.Bindings)
        {
            if (string.IsNullOrWhiteSpace(binding.FrameRevision))
            {
                binding.FrameRevision = Previous ?? UnknownRevision;
                stamped++;
            }
        }

        return stamped;
    }

    private static string Of(
        int projectEpsg,
        int? verticalDatumEpsg,
        string? northReference,
        double? combinedScaleFactor,
        double? meridianConvergenceRad,
        double eastingMeters,
        double northingMeters,
        double elevationTpMeters,
        double trueNorthAngleDeg) =>
        string.Join(
            ";",
            "epsg=" + projectEpsg.ToString(CultureInfo.InvariantCulture),
            "vdatum=" + (verticalDatumEpsg?.ToString(CultureInfo.InvariantCulture) ?? string.Empty),
            "north=" + (northReference ?? string.Empty),
            "csf=" + Number(combinedScaleFactor),
            "conv=" + Number(meridianConvergenceRad),
            "e=" + Number(eastingMeters),
            "n=" + Number(northingMeters),
            "z=" + Number(elevationTpMeters),
            "tn=" + Number(trueNorthAngleDeg));

    private static string Number(double? value) => value?.ToString("R", CultureInfo.InvariantCulture) ?? string.Empty;
}
