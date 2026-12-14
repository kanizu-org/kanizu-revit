using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RevitGeoSuite.FloorPlanExport.Core.Models;

/// <summary>Why a Revit <c>Room</c> on an exported level was excluded from view collection.</summary>
public enum RoomExclusionReason
{
    UnplacedOrZeroArea = 0,
    RoomsCategoryHidden = 1,
    HiddenInView = 2,
    HiddenByViewFilter = 3,
    PhaseMismatch = 4,
    DesignOptionMismatch = 5,
    WorksetHidden = 6,
    OutsideClipRegion = 7,
    ViewVisibilityOrRange = 8,
    LinkInstanceHidden = 9,
}

/// <summary>Pure-C# snapshot of one room on an exported level used to classify excluded rooms without bypassing view filters.</summary>
public sealed class RoomExclusionCandidate
{
    public RoomExclusionCandidate(
        long elementId,
        string? roomNumber,
        string? roomName,
        bool isShowcase,
        bool isPlaced,
        double areaSquareFeet,
        bool wasCollectedInView,
        bool isRoomsCategoryHidden,
        bool isHiddenPerElement,
        bool isHiddenByViewFilter,
        bool isPhaseVisible,
        bool isDesignOptionVisible,
        bool isWorksetVisible,
        bool isLinkVisible,
        bool isInClipRegion)
    {
        ElementId = elementId;
        RoomNumber = (roomNumber ?? string.Empty).Trim();
        RoomName = (roomName ?? string.Empty).Trim();
        IsShowcase = isShowcase;
        IsPlaced = isPlaced;
        AreaSquareFeet = areaSquareFeet;
        WasCollectedInView = wasCollectedInView;
        IsRoomsCategoryHidden = isRoomsCategoryHidden;
        IsHiddenPerElement = isHiddenPerElement;
        IsHiddenByViewFilter = isHiddenByViewFilter;
        IsPhaseVisible = isPhaseVisible;
        IsDesignOptionVisible = isDesignOptionVisible;
        IsWorksetVisible = isWorksetVisible;
        IsLinkVisible = isLinkVisible;
        IsInClipRegion = isInClipRegion;
    }

    public long ElementId { get; }

    public string RoomNumber { get; }

    public string RoomName { get; }

    public bool IsShowcase { get; }

    public bool IsPlaced { get; }

    public double AreaSquareFeet { get; }

    public bool WasCollectedInView { get; }

    public bool IsRoomsCategoryHidden { get; }

    public bool IsHiddenPerElement { get; }

    public bool IsHiddenByViewFilter { get; }

    public bool IsPhaseVisible { get; }

    public bool IsDesignOptionVisible { get; }

    public bool IsWorksetVisible { get; }

    public bool IsLinkVisible { get; }

    public bool IsInClipRegion { get; }
}

/// <summary>Diagnostic entry for one room excluded from view collection, with its exact exclusion cause.</summary>
public sealed class ExcludedRoomDiagnostic
{
    public ExcludedRoomDiagnostic(
        long elementId,
        string displayLabel,
        RoomExclusionReason reason,
        string? sourceDocumentName = null)
    {
        ElementId = elementId;
        DisplayLabel = string.IsNullOrWhiteSpace(displayLabel)
            ? $"Room #{elementId.ToString(CultureInfo.InvariantCulture)}"
            : displayLabel.Trim();
        Reason = reason;
        SourceDocumentName = string.IsNullOrWhiteSpace(sourceDocumentName) ? null : sourceDocumentName!.Trim();
    }

    public long ElementId { get; }

    public string DisplayLabel { get; }

    public RoomExclusionReason Reason { get; }

    public string? SourceDocumentName { get; }
}

/// <summary>
/// Pure-C# classifier and actionable warning formatter for rooms excluded during view collection.
/// Never alters or bypasses intentional view, clip, phase, design-option, workset, or showcase filters.
/// </summary>
public static class ExcludedRoomAnalyzer
{
    public const int DefaultSampleLimit = 5;

    public static IReadOnlyList<ExcludedRoomDiagnostic> ClassifyExcludedRooms(
        IEnumerable<RoomExclusionCandidate>? candidatesOnLevel,
        string? sourceDocumentName = null)
    {
        if (candidatesOnLevel is null)
        {
            return Array.Empty<ExcludedRoomDiagnostic>();
        }

        List<ExcludedRoomDiagnostic> diagnostics = new();
        foreach (RoomExclusionCandidate candidate in candidatesOnLevel)
        {
            if (candidate is null || candidate.WasCollectedInView || candidate.IsShowcase)
            {
                continue;
            }

            RoomExclusionReason reason = ClassifyReason(candidate);
            diagnostics.Add(new ExcludedRoomDiagnostic(
                candidate.ElementId,
                BuildDisplayLabel(candidate.RoomNumber, candidate.RoomName, candidate.ElementId),
                reason,
                sourceDocumentName));
        }

        return Array.AsReadOnly(diagnostics.ToArray());
    }

    public static IReadOnlyList<string> FormatWarnings(
        string? viewName,
        string? levelName,
        IReadOnlyList<ExcludedRoomDiagnostic>? excludedRooms,
        int sampleLimit = DefaultSampleLimit)
    {
        if (excludedRooms is null || excludedRooms.Count == 0)
        {
            return Array.Empty<string>();
        }

        int effectiveLimit = Math.Max(1, sampleLimit);
        string safeView = string.IsNullOrWhiteSpace(viewName) ? "(unnamed view)" : viewName!.Trim();
        string safeLevel = string.IsNullOrWhiteSpace(levelName) ? "(unnamed level)" : levelName!.Trim();

        List<string> warnings = new();
        var groups = excludedRooms
            .Where(d => d != null)
            .GroupBy(d => (Source: d.SourceDocumentName ?? string.Empty, d.Reason))
            .OrderBy(g => g.Key.Source, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Key.Reason);

        foreach (var group in groups)
        {
            List<ExcludedRoomDiagnostic> entries = group
                .OrderBy(d => d.DisplayLabel, StringComparer.OrdinalIgnoreCase)
                .ThenBy(d => d.ElementId)
                .ToList();
            string sample = FormatSample(entries, effectiveLimit);
            string sourcePrefix = group.Key.Source.Length > 0
                ? $"linked model '{group.Key.Source}' "
                : string.Empty;
            string roomNoun = entries.Count == 1 ? "room" : "rooms";

            string detail = group.Key.Reason switch
            {
                RoomExclusionReason.UnplacedOrZeroArea =>
                    $"View '{safeView}' (level '{safeLevel}'): excluded {entries.Count} {sourcePrefix}{roomNoun} with zero area (unplaced, not enclosed, or redundant): {sample}. Place rooms inside closed room-bounding boundaries or remove unused rooms.",
                RoomExclusionReason.RoomsCategoryHidden =>
                    $"View '{safeView}' (level '{safeLevel}'): excluded {entries.Count} {sourcePrefix}{roomNoun} because the Rooms category is hidden in this view or its view template: {sample}. Enable Rooms visibility in the view or GIS Export template if those rooms should be exported.",
                RoomExclusionReason.HiddenInView =>
                    $"View '{safeView}' (level '{safeLevel}'): excluded {entries.Count} {sourcePrefix}{roomNoun} hidden per-element in the view (intentional hide preserved): {sample}. Unhide them in the view if they should be exported.",
                RoomExclusionReason.HiddenByViewFilter =>
                    $"View '{safeView}' (level '{safeLevel}'): excluded {entries.Count} {sourcePrefix}{roomNoun} hidden by an active view filter (intentional filter preserved): {sample}. Adjust the view filter if those rooms should be exported.",
                RoomExclusionReason.PhaseMismatch =>
                    $"View '{safeView}' (level '{safeLevel}'): excluded {entries.Count} {sourcePrefix}{roomNoun} due to view phase / phase filter settings (intentional phase filter preserved): {sample}. Check the view's Phase and Phase Filter if those rooms should be exported.",
                RoomExclusionReason.DesignOptionMismatch =>
                    $"View '{safeView}' (level '{safeLevel}'): excluded {entries.Count} {sourcePrefix}{roomNoun} due to design option visibility (intentional design option filter preserved): {sample}. Check the view's Design Option if those rooms should be exported.",
                RoomExclusionReason.WorksetHidden =>
                    $"View '{safeView}' (level '{safeLevel}'): excluded {entries.Count} {sourcePrefix}{roomNoun} because their workset is hidden in the view (intentional workset filter preserved): {sample}. Make the workset visible in the view if those rooms should be exported.",
                RoomExclusionReason.OutsideClipRegion =>
                    $"View '{safeView}' (level '{safeLevel}'): excluded {entries.Count} {sourcePrefix}{roomNoun} outside the active view crop/clip region (intentional crop preserved): {sample}. Expand the crop region if those rooms should be exported.",
                RoomExclusionReason.LinkInstanceHidden =>
                    $"View '{safeView}' (level '{safeLevel}'): excluded {entries.Count} {sourcePrefix}{roomNoun} because the Revit link is hidden in the view (intentional visibility preserved): {sample}. Unhide the link in the view if those rooms should be exported.",
                _ =>
                    $"View '{safeView}' (level '{safeLevel}'): excluded {entries.Count} {sourcePrefix}{roomNoun} not visible in the view (check view range / cut plane / view visibility): {sample}.",
            };

            warnings.Add(detail);
        }

        return Array.AsReadOnly(warnings.ToArray());
    }

    public static string BuildDisplayLabel(string? roomNumber, string? roomName, long elementId)
    {
        string num = (roomNumber ?? string.Empty).Trim();
        string name = (roomName ?? string.Empty).Trim();
        string idSuffix = $"(#{elementId.ToString(CultureInfo.InvariantCulture)})";

        if (num.Length > 0 && name.Length > 0)
        {
            return $"{num} {name} {idSuffix}";
        }

        if (name.Length > 0)
        {
            return $"{name} {idSuffix}";
        }

        if (num.Length > 0)
        {
            return $"Room {num} {idSuffix}";
        }

        return $"Room {idSuffix}";
    }

    private static RoomExclusionReason ClassifyReason(RoomExclusionCandidate c)
    {
        if (!c.IsPlaced || double.IsNaN(c.AreaSquareFeet) || double.IsInfinity(c.AreaSquareFeet) || c.AreaSquareFeet <= 0d)
        {
            return RoomExclusionReason.UnplacedOrZeroArea;
        }

        if (!c.IsLinkVisible)
        {
            return RoomExclusionReason.LinkInstanceHidden;
        }

        if (c.IsRoomsCategoryHidden)
        {
            return RoomExclusionReason.RoomsCategoryHidden;
        }

        if (c.IsHiddenPerElement)
        {
            return RoomExclusionReason.HiddenInView;
        }

        if (c.IsHiddenByViewFilter)
        {
            return RoomExclusionReason.HiddenByViewFilter;
        }

        if (!c.IsPhaseVisible)
        {
            return RoomExclusionReason.PhaseMismatch;
        }

        if (!c.IsDesignOptionVisible)
        {
            return RoomExclusionReason.DesignOptionMismatch;
        }

        if (!c.IsWorksetVisible)
        {
            return RoomExclusionReason.WorksetHidden;
        }

        if (!c.IsInClipRegion)
        {
            return RoomExclusionReason.OutsideClipRegion;
        }

        return RoomExclusionReason.ViewVisibilityOrRange;
    }

    private static string FormatSample(IReadOnlyList<ExcludedRoomDiagnostic> entries, int sampleLimit)
    {
        string joined = string.Join(", ", entries.Take(sampleLimit).Select(e => e.DisplayLabel));
        int remaining = entries.Count - sampleLimit;
        return remaining > 0 ? $"{joined}, +{remaining} more" : joined;
    }
}
