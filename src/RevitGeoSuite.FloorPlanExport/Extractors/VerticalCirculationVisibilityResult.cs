using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using NetTopologySuite.Geometries;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.Verticals.Attributes;
using RevitGeoSuite.Verticals.Escalators;
using RevitGeoSuite.Verticals.Projection;
using RevitGeoSuite.Verticals.Specs;

namespace RevitGeoSuite.FloorPlanExport.Extractors;

internal enum VerticalCirculationVisibilitySourceKind
{
    ViewGraphics = 0,
    FootprintCutPlane = 1,
    ViewGeometry = 2,
    CutPlaneClip = 3,
    RectangleProjection = 4,
    ConservativeComposite = 5,
    RawGeometry = 6,
    DrawingRule = 7,
    MeshFallback = 8,
    EscalatorEnvelope = 9,
}

internal sealed class VerticalCirculationVisibilityResult
{
    public VerticalCirculationVisibilityResult(
        IReadOnlyList<Polygon2D> visiblePolygons,
        VerticalCirculationVisibilitySourceKind sourceKind,
        double area,
        int evidenceCount,
        int coveredEvidenceCount,
        double evidenceCoverageRatio,
        int candidateCount,
        bool maskApplied,
        string? warning,
        Geometry geometry,
        VerticalCirculationVisibilityEvidence evidence,
        double overCoverageArea,
        ExportPolygon? exportFeature = null,
        StairFloorProjection? stairProjection = null,
        EscalatorFloorProjection? escalatorProjection = null,
        StairSpec? stairSpec = null,
        EscalatorEnvelopeResult? escalatorEnvelope = null,
        VerticalCirculationExportAttributes? exportAttributes = null,
        double? upperBridgeFeet = null)
    {
        VisiblePolygons = visiblePolygons ?? throw new ArgumentNullException(nameof(visiblePolygons));
        if (visiblePolygons.Count == 0)
        {
            throw new ArgumentException("At least one visible polygon is required.", nameof(visiblePolygons));
        }

        Geometry = geometry ?? throw new ArgumentNullException(nameof(geometry));
        Evidence = evidence ?? throw new ArgumentNullException(nameof(evidence));
        SourceKind = sourceKind;
        Area = area;
        EvidenceCount = Math.Max(0, evidenceCount);
        CoveredEvidenceCount = Math.Max(0, coveredEvidenceCount);
        EvidenceCoverageRatio = evidenceCoverageRatio;
        CandidateCount = Math.Max(1, candidateCount);
        MaskApplied = maskApplied;
        Warning = NormalizeWarning(warning);
        OverCoverageArea = Math.Max(0d, overCoverageArea);
        ExportFeature = exportFeature;
        StairProjection = stairProjection;
        EscalatorProjection = escalatorProjection;
        StairSpec = stairSpec;
        EscalatorEnvelope = escalatorEnvelope;
        ExportAttributes = exportAttributes;
        UpperBridgeFeet = upperBridgeFeet;
    }

    public IReadOnlyList<Polygon2D> VisiblePolygons { get; }

    public VerticalCirculationVisibilitySourceKind SourceKind { get; }

    public string Source => SourceKind switch
    {
        VerticalCirculationVisibilitySourceKind.ViewGraphics => "view-graphics",
        VerticalCirculationVisibilitySourceKind.FootprintCutPlane => "footprint-cut-plane",
        VerticalCirculationVisibilitySourceKind.ViewGeometry => "view-geometry",
        VerticalCirculationVisibilitySourceKind.CutPlaneClip => "cut-plane-clip",
        VerticalCirculationVisibilitySourceKind.RectangleProjection => "rectangle-projection",
        VerticalCirculationVisibilitySourceKind.ConservativeComposite => "conservative-composite",
        VerticalCirculationVisibilitySourceKind.RawGeometry => "raw-fallback",
        VerticalCirculationVisibilitySourceKind.DrawingRule => "drawing-rule",
        VerticalCirculationVisibilitySourceKind.MeshFallback => "mesh-fallback",
        VerticalCirculationVisibilitySourceKind.EscalatorEnvelope => "escalator-envelope",
        _ => "unknown",
    };

    public double Area { get; }

    public int EvidenceCount { get; }

    public int CoveredEvidenceCount { get; }

    public double EvidenceCoverageRatio { get; }

    public int CandidateCount { get; }

    public bool MaskApplied { get; }

    public string? Warning { get; }

    public ExportPolygon? ExportFeature { get; }

    public StairFloorProjection? StairProjection { get; }

    public EscalatorFloorProjection? EscalatorProjection { get; }

    public StairSpec? StairSpec { get; }

    public EscalatorEnvelopeResult? EscalatorEnvelope { get; }

    public VerticalCirculationExportAttributes? ExportAttributes { get; }

    public double? UpperBridgeFeet { get; }

    internal Geometry Geometry { get; }

    internal VerticalCirculationVisibilityEvidence Evidence { get; }

    internal double OverCoverageArea { get; }

    internal bool HasEvidence => Evidence.HasEvidence;

    public VerticalCirculationVisibilityResult WithExportFeature(
        ExportPolygon exportFeature,
        VerticalCirculationExportAttributes? exportAttributes = null,
        double? upperBridgeFeet = null)
    {
        return new VerticalCirculationVisibilityResult(
            VisiblePolygons,
            SourceKind,
            Area,
            EvidenceCount,
            CoveredEvidenceCount,
            EvidenceCoverageRatio,
            CandidateCount,
            MaskApplied,
            Warning,
            Geometry,
            Evidence,
            OverCoverageArea,
            exportFeature,
            StairProjection,
            EscalatorProjection,
            StairSpec,
            EscalatorEnvelope,
            exportAttributes ?? ExportAttributes,
            upperBridgeFeet ?? UpperBridgeFeet);
    }

    public VerticalCirculationVisibilityResult WithClippedPolygons(
        IReadOnlyList<Polygon2D> visiblePolygons,
        Geometry geometry)
    {
        if (visiblePolygons == null || visiblePolygons.Count == 0 || geometry == null || geometry.IsEmpty)
        {
            return this;
        }

        return new VerticalCirculationVisibilityResult(
            visiblePolygons,
            SourceKind,
            geometry.Area,
            EvidenceCount,
            CoveredEvidenceCount,
            EvidenceCoverageRatio,
            CandidateCount,
            MaskApplied,
            Warning,
            geometry,
            Evidence,
            OverCoverageArea,
            ExportFeature,
            StairProjection,
            EscalatorProjection,
            StairSpec,
            EscalatorEnvelope,
            ExportAttributes,
            UpperBridgeFeet);
    }

    public VerticalCirculationVisibilityResult WithMaskApplied(
        IReadOnlyList<Polygon2D> visiblePolygons,
        Geometry geometry,
        double area,
        int coveredEvidenceCount,
        double evidenceCoverageRatio,
        double overCoverageArea,
        string? warning)
    {
        return new VerticalCirculationVisibilityResult(
            visiblePolygons,
            SourceKind,
            area,
            EvidenceCount,
            coveredEvidenceCount,
            evidenceCoverageRatio,
            CandidateCount,
            maskApplied: true,
            CombineWarnings(Warning, warning),
            geometry,
            Evidence,
            overCoverageArea,
            ExportFeature,
            StairProjection,
            EscalatorProjection,
            StairSpec,
            EscalatorEnvelope,
            ExportAttributes,
            UpperBridgeFeet);
    }

    public VerticalCirculationVisibilityResult WithWarning(string warning)
    {
        return new VerticalCirculationVisibilityResult(
            VisiblePolygons,
            SourceKind,
            Area,
            EvidenceCount,
            CoveredEvidenceCount,
            EvidenceCoverageRatio,
            CandidateCount,
            MaskApplied,
            CombineWarnings(Warning, warning),
            Geometry,
            Evidence,
            OverCoverageArea,
            ExportFeature,
            StairProjection,
            EscalatorProjection,
            StairSpec,
            EscalatorEnvelope,
            ExportAttributes,
            UpperBridgeFeet);
    }

    public IReadOnlyDictionary<string, object?> BuildDebugAttributes()
    {
        Dictionary<string, object?> attributes = new(StringComparer.Ordinal)
        {
            ["stair_visibility_source"] = Source,
            ["stair_visibility_evidence_count"] = EvidenceCount,
            ["stair_visibility_candidate_count"] = CandidateCount,
            ["stair_visibility_mask_applied"] = MaskApplied,
            ["stair_visibility_warning"] = Warning,
        };

        return attributes;
    }

    private static string? NormalizeWarning(string? warning)
    {
        string trimmed = warning?.Trim() ?? string.Empty;
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static string? CombineWarnings(string? first, string? second)
    {
        string? normalizedFirst = NormalizeWarning(first);
        string? normalizedSecond = NormalizeWarning(second);
        if (normalizedFirst == null)
        {
            return normalizedSecond;
        }

        if (normalizedSecond == null)
        {
            return normalizedFirst;
        }

        return string.Equals(normalizedFirst, normalizedSecond, StringComparison.Ordinal)
            ? normalizedFirst
            : $"{normalizedFirst} {normalizedSecond}";
    }
}

internal sealed class VerticalCirculationVisibilityEvidence
{
    public static VerticalCirculationVisibilityEvidence Empty { get; } = new(
        Array.Empty<Geometry>(),
        totalLength: 0d,
        bufferedGeometry: null);

    public VerticalCirculationVisibilityEvidence(
        IReadOnlyList<Geometry> lines,
        double totalLength,
        Geometry? bufferedGeometry)
    {
        Lines = lines ?? throw new ArgumentNullException(nameof(lines));
        TotalLength = Math.Max(0d, totalLength);
        BufferedGeometry = bufferedGeometry;
    }

    public IReadOnlyList<Geometry> Lines { get; }

    public double TotalLength { get; }

    public Geometry? BufferedGeometry { get; }

    public bool HasEvidence => Lines.Count > 0 && TotalLength > 1e-9d;
}

internal sealed class StairStoreyVisibilityResult
{
    public StairStoreyVisibilityResult(
        VerticalCirculationVisibilityResult visibility,
        MultistoryStairStorey? multistoryStorey = null,
        StairFloorSide? floorSide = null)
    {
        Visibility = visibility ?? throw new ArgumentNullException(nameof(visibility));
        MultistoryStorey = multistoryStorey;
        FloorSide = floorSide;
    }

    public VerticalCirculationVisibilityResult Visibility { get; }

    public MultistoryStairStorey? MultistoryStorey { get; }

    public StairFloorSide? FloorSide { get; }
}

internal sealed class NonParametricStairVisibilityResult
{
    public NonParametricStairVisibilityResult(
        Element sourceElement,
        VerticalCirculationVisibilityResult visibility,
        double minElevationMeters,
        double maxElevationMeters)
    {
        SourceElement = sourceElement ?? throw new ArgumentNullException(nameof(sourceElement));
        Visibility = visibility ?? throw new ArgumentNullException(nameof(visibility));
        MinElevationMeters = minElevationMeters;
        MaxElevationMeters = maxElevationMeters;
    }

    public Element SourceElement { get; }

    public VerticalCirculationVisibilityResult Visibility { get; }

    public double MinElevationMeters { get; }

    public double MaxElevationMeters { get; }
}

internal sealed class EscalatorVisibilityResult
{
    public EscalatorVisibilityResult(
        FamilyInstance sourceElement,
        VerticalCirculationVisibilityResult visibility,
        EscalatorEnvelopeResult envelope,
        EscalatorFloorProjection floorProjection)
    {
        SourceElement = sourceElement ?? throw new ArgumentNullException(nameof(sourceElement));
        Visibility = visibility ?? throw new ArgumentNullException(nameof(visibility));
        Envelope = envelope ?? throw new ArgumentNullException(nameof(envelope));
        FloorProjection = floorProjection ?? throw new ArgumentNullException(nameof(floorProjection));
    }

    public FamilyInstance SourceElement { get; }

    public VerticalCirculationVisibilityResult Visibility { get; }

    public EscalatorEnvelopeResult Envelope { get; }

    public EscalatorFloorProjection FloorProjection { get; }
}
