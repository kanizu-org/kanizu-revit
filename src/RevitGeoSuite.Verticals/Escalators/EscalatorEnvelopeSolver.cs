using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NetTopologySuite.Geometries;
using RevitGeoSuite.Verticals.Adapters;
using RevitGeoSuite.Verticals.Diagnostics;
using RevitGeoSuite.Verticals.Geometry;
using RevitGeoSuite.Verticals.Mesh;
using RevitGeoSuite.Verticals.Projection;
using RevitGeoSuite.Verticals.Topology;

namespace RevitGeoSuite.Verticals.Escalators;

/// <summary>
/// Pure, Revit-API-free envelope solver for escalators and moving walkways.
/// Filters pit and structural truss triangles, fits an upward-face OBB with interior 16%–84%
/// width measurement (immune to flared end brackets), detects bottom/top comb-plate plateaus
/// (<c>normal.Z &gt; +0.98</c>) for exact Entry/Exit mouths and <c>±0.35 m</c> snap / <c>±0.80 m</c>
/// warn level resolution, partitions footprints cleanly per served floor, suppresses phantom units
/// on skipped express-atrium intermediate floors, and supports optional <c>&lt; 2.0 m</c> open-soffit
/// subtraction in <see cref="StairProjectionProfile.CutPlane"/> mode while preserving
/// <see cref="StairProjectionProfile.ReferenceGdb"/> default parity.
/// </summary>
public static class EscalatorEnvelopeSolver
{
    private const double CombZClusterToleranceMeters = 0.06d;
    private const double CombMaxTriangleZSpanMeters = 0.05d;
    private const double LowSlopeMovingWalkwayMaxTan = 0.268d; // ~15 degrees

    private static readonly Dictionary<string, string> DirectionLookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["up"] = "up",
        ["上り"] = "up",
        ["上"] = "up",
        ["down"] = "down",
        ["下り"] = "down",
        ["下"] = "down",
        ["both"] = "both",
        ["bidirectional"] = "both",
        ["両方向"] = "both",
        ["双方向"] = "both",
        ["reversible"] = "both",
    };

    /// <summary>
    /// Normalizes a travel direction string to canonical <c>up</c>, <c>down</c>, or <c>both</c>,
    /// or null when blank or unrecognized.
    /// </summary>
    public static string? NormalizeDirection(string? rawDirection)
    {
        string trimmed = (rawDirection ?? string.Empty).Trim();
        return trimmed.Length > 0 && DirectionLookup.TryGetValue(trimmed, out string? canonical)
            ? canonical
            : null;
    }

    /// <summary>
    /// Solves an escalator or moving walkway directly from raw 3D metric triangles.
    /// </summary>
    public static EscalatorEnvelopeResult SolveFromMesh(
        string elementKey,
        IReadOnlyList<MeshTriangle3D> triangles,
        IReadOnlyList<KnownLevelElevation>? knownLevels = null,
        double? baseLevelElevationHintMeters = null,
        MovingCirculationKind? declaredKind = null,
        string? direction = null,
        IReadOnlyList<VerticalPolygon2D>? upperSlabPolygons = null,
        EscalatorAnalysisOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(elementKey))
        {
            throw new ArgumentException("ElementKey is required.", nameof(elementKey));
        }

        if (triangles is null)
        {
            throw new ArgumentNullException(nameof(triangles));
        }

        EscalatorAnalysisOptions effective = (options ?? EscalatorAnalysisOptions.Default).GetEffective();
        string? normalizedDirection = NormalizeDirection(direction);
        List<VerticalDiagnostic> diagnostics = new List<VerticalDiagnostic>();

        if (triangles.Count == 0)
        {
            diagnostics.Add(new VerticalDiagnostic(
                VerticalDiagnosticSeverity.Error,
                "ESC_NO_TRIANGLES",
                $"Moving circulation element '{elementKey}' supplied no mesh triangles.",
                elementKey));
            return CreateFailedResult(
                elementKey,
                declaredKind ?? MovingCirculationKind.Escalator,
                EscalatorSolverSourceKind.MeshEnvelope,
                normalizedDirection,
                0,
                0,
                0,
                diagnostics);
        }

        if (triangles.Count > effective.MaxTriangleCount)
        {
            diagnostics.Add(new VerticalDiagnostic(
                VerticalDiagnosticSeverity.Warning,
                "ESC_TRIANGLE_BUDGET_EXCEEDED",
                $"Moving circulation element '{elementKey}' supplied {triangles.Count} triangles, exceeding budget ({effective.MaxTriangleCount}).",
                elementKey));
            return CreateFailedResult(
                elementKey,
                declaredKind ?? MovingCirculationKind.Escalator,
                EscalatorSolverSourceKind.MeshEnvelope,
                normalizedDirection,
                triangles.Count,
                0,
                0,
                diagnostics);
        }

        // 1. Filter out pit (< baseLevelZ - 0.15 m), downward/vertical truss faces, and degenerate triangles.
        List<MeshTriangle3D> allUpwardWalkable = new List<MeshTriangle3D>(triangles.Count);
        double? pitCutoffZ = baseLevelElevationHintMeters.HasValue &&
                             !double.IsNaN(baseLevelElevationHintMeters.Value) &&
                             !double.IsInfinity(baseLevelElevationHintMeters.Value)
            ? baseLevelElevationHintMeters.Value - effective.PitBelowBaseLevelToleranceMeters
            : (double?)null;

        int filteredPitCount = 0;
        double minTrussSoffitDelta = double.PositiveInfinity;
        List<MeshTriangle3D> downwardTruss = new List<MeshTriangle3D>();

        for (int i = 0; i < triangles.Count; i++)
        {
            MeshTriangle3D tri = triangles[i];
            if (!tri.IsFinite)
            {
                continue;
            }

            if (tri.Area3D < effective.MinTriangleAreaSquareMeters ||
                tri.AreaXY < effective.MinTriangleAreaSquareMeters)
            {
                continue;
            }

            double nz = tri.Normal.Z;
            if (nz > effective.MinWalkableNormalZ)
            {
                allUpwardWalkable.Add(tri);
            }
            else if (nz < -0.50d)
            {
                downwardTruss.Add(tri);
            }
        }

        // Sanity-check baseLevelElevationHintMeters against unfiltered upward walkable faces:
        // upper-level-hosted ("top-down") escalators can pass their upper floor elevation as the hint,
        // so ignore pitCutoffZ when substantial sloped walkable geometry extends > 1.5 m below it.
        if (pitCutoffZ.HasValue && allUpwardWalkable.Count > 0)
        {
            double totalUpwardArea = 0d;
            double belowArea = 0d;
            double belowMinZ = double.PositiveInfinity;
            double belowMaxZ = double.NegativeInfinity;
            int belowCount = 0;

            for (int i = 0; i < allUpwardWalkable.Count; i++)
            {
                MeshTriangle3D tri = allUpwardWalkable[i];
                double area = tri.AreaXY;
                totalUpwardArea += area;
                if (tri.Centroid.Z < pitCutoffZ.Value || tri.MaxZ < pitCutoffZ.Value)
                {
                    belowCount++;
                    belowArea += area;
                    if (tri.MinZ < belowMinZ) belowMinZ = tri.MinZ;
                    if (tri.MaxZ > belowMaxZ) belowMaxZ = tri.MaxZ;
                }
            }

            bool looksLikeTopDownFlight =
                belowCount > 0 &&
                (pitCutoffZ.Value - belowMinZ) > 1.50d &&
                (belowMaxZ - belowMinZ) >= 1.00d &&
                belowArea >= Math.Max(0.50d, totalUpwardArea * 0.25d);

            if (looksLikeTopDownFlight)
            {
                diagnostics.Add(new VerticalDiagnostic(
                    VerticalDiagnosticSeverity.Info,
                    "ESC_BASE_HINT_IGNORED_TOPDOWN",
                    $"Ignoring base elevation hint ({baseLevelElevationHintMeters!.Value:F2} m) for '{elementKey}' because sloped walkable geometry extends to {belowMinZ:F2} m (upper-level-hosted flight).",
                    elementKey));
                pitCutoffZ = null;
            }
        }

        List<MeshTriangle3D> walkable = new List<MeshTriangle3D>(allUpwardWalkable.Count);
        for (int i = 0; i < allUpwardWalkable.Count; i++)
        {
            MeshTriangle3D tri = allUpwardWalkable[i];
            if (pitCutoffZ.HasValue && (tri.Centroid.Z < pitCutoffZ.Value || tri.MaxZ < pitCutoffZ.Value))
            {
                filteredPitCount++;
                continue;
            }

            walkable.Add(tri);
        }

        if (walkable.Count == 0)
        {
            diagnostics.Add(new VerticalDiagnostic(
                VerticalDiagnosticSeverity.Error,
                "ESC_NO_WALKABLE_FACES",
                $"Moving circulation element '{elementKey}' has no upward walkable faces (normal.Z > {effective.MinWalkableNormalZ:F2}) after pit/truss filtering.",
                elementKey));
            return CreateFailedResult(
                elementKey,
                declaredKind ?? MovingCirculationKind.Escalator,
                EscalatorSolverSourceKind.MeshEnvelope,
                normalizedDirection,
                triangles.Count,
                0,
                filteredPitCount,
                diagnostics);
        }

        // 2. Estimate initial longitudinal axis u0 from walkable elevation gradient (or OBB major axis for flat walkways).
        VerticalPoint2D u0 = EstimateInitialLongitudinalAxis(walkable, effective);
        if (u0.LengthSquared < 0.5d)
        {
            diagnostics.Add(new VerticalDiagnostic(
                VerticalDiagnosticSeverity.Error,
                "ESC_DEGENERATE_FOOTPRINT",
                $"Moving circulation element '{elementKey}' produced a degenerate 2D walkable footprint.",
                elementKey));
            return CreateFailedResult(
                elementKey,
                declaredKind ?? MovingCirculationKind.Escalator,
                EscalatorSolverSourceKind.MeshEnvelope,
                normalizedDirection,
                triangles.Count,
                walkable.Count,
                filteredPitCount,
                diagnostics);
        }

        // 3. Refine longitudinal axis u strictly inside the interior [16%, 84%] longitudinal band
        //    so flared end brackets never skew the OBB orientation.
        VerticalPoint2D uAxis = RefineLongitudinalAxisOnInterior(walkable, u0, effective);
        VerticalPoint2D vAxis = uAxis.PerpendicularLeft().Normalized();

        // Project all walkable triangles to (u, v) to get longitudinal bounds and measure interior [16%, 84%] outer width.
        double walkableMinU = double.PositiveInfinity;
        double walkableMaxU = double.NegativeInfinity;
        for (int i = 0; i < walkable.Count; i++)
        {
            MeshTriangle3D tri = walkable[i];
            UpdateProjectionBounds(tri.A.XY, uAxis, ref walkableMinU, ref walkableMaxU);
            UpdateProjectionBounds(tri.B.XY, uAxis, ref walkableMinU, ref walkableMaxU);
            UpdateProjectionBounds(tri.C.XY, uAxis, ref walkableMinU, ref walkableMaxU);
        }

        double rawLength = walkableMaxU - walkableMinU;
        if (rawLength < 0.15d)
        {
            diagnostics.Add(new VerticalDiagnostic(
                VerticalDiagnosticSeverity.Error,
                "ESC_DEGENERATE_FOOTPRINT",
                $"Moving circulation element '{elementKey}' has degenerate longitudinal extent ({rawLength:F3} m).",
                elementKey));
            return CreateFailedResult(
                elementKey,
                declaredKind ?? MovingCirculationKind.Escalator,
                EscalatorSolverSourceKind.MeshEnvelope,
                normalizedDirection,
                triangles.Count,
                walkable.Count,
                filteredPitCount,
                diagnostics);
        }

        (double vMin, double vMax) = MeasureInteriorWidthBounds(walkable, uAxis, vAxis, walkableMinU, walkableMaxU, effective);
        double widthMeters = vMax - vMin;
        if (widthMeters < 0.15d)
        {
            diagnostics.Add(new VerticalDiagnostic(
                VerticalDiagnosticSeverity.Error,
                "ESC_DEGENERATE_FOOTPRINT",
                $"Moving circulation element '{elementKey}' has degenerate interior width ({widthMeters:F3} m).",
                elementKey));
            return CreateFailedResult(
                elementKey,
                declaredKind ?? MovingCirculationKind.Escalator,
                EscalatorSolverSourceKind.MeshEnvelope,
                normalizedDirection,
                triangles.Count,
                walkable.Count,
                filteredPitCount,
                diagnostics);
        }

        double vCenter = (vMin + vMax) * 0.5d;

        // 4. Identify central walkable tread corridor by triangle centroid (excluding inner/outer
        //    balustrade & handrail caps even on narrow 600 mm-step escalators) and detect bottom/top
        //    comb-plate landing plateaus (normal.Z > +0.98).
        double coreHalfWidth = widthMeters * 0.22d;
        double coreVMin = vCenter - coreHalfWidth;
        double coreVMax = vCenter + coreHalfWidth;

        List<MeshTriangle3D> centralWalkable = new List<MeshTriangle3D>(walkable.Count);
        List<MeshTriangle3D> centralFlat = new List<MeshTriangle3D>();
        List<MeshTriangle3D> centralInclined = new List<MeshTriangle3D>();

        for (int i = 0; i < walkable.Count; i++)
        {
            MeshTriangle3D tri = walkable[i];
            double triCenterV = VerticalPoint2D.Dot(tri.Centroid.XY, vAxis);
            if (Math.Abs(triCenterV - vCenter) > coreHalfWidth)
            {
                continue;
            }

            centralWalkable.Add(tri);
            if (tri.Normal.Z > effective.CombPlateauMinNormalZ && tri.ZSpan <= CombMaxTriangleZSpanMeters)
            {
                centralFlat.Add(tri);
            }
            else
            {
                centralInclined.Add(tri);
            }
        }

        if (centralWalkable.Count == 0)
        {
            centralWalkable = walkable;
            for (int i = 0; i < walkable.Count; i++)
            {
                MeshTriangle3D tri = walkable[i];
                if (tri.Normal.Z > effective.CombPlateauMinNormalZ && tri.ZSpan <= CombMaxTriangleZSpanMeters)
                {
                    centralFlat.Add(tri);
                }
                else
                {
                    centralInclined.Add(tri);
                }
            }
        }

        // Compute central elevation span (immune to elevated side handrail caps).
        double centralMinZ = centralWalkable.Min(t => t.MinZ);
        double centralMaxZ = centralWalkable.Max(t => t.MaxZ);
        double centralMinU = double.PositiveInfinity;
        double centralMaxU = double.NegativeInfinity;
        for (int i = 0; i < centralWalkable.Count; i++)
        {
            GetTriangleAxisBounds(centralWalkable[i], uAxis, out double tuMin, out double tuMax);
            if (tuMin < centralMinU) centralMinU = tuMin;
            if (tuMax > centralMaxU) centralMaxU = tuMax;
        }

        // Ensure +u points from lower central Z to higher central Z on sloped elements.
        double centralZSpan = centralMaxZ - centralMinZ;
        if (centralZSpan >= effective.MovingWalkwayMaxRiseMeters)
        {
            if (ShouldFlipLongitudinalAxis(centralWalkable, uAxis, centralMinU, centralMaxU))
            {
                uAxis = -uAxis;
                vAxis = uAxis.PerpendicularLeft().Normalized();
                (walkableMinU, walkableMaxU) = (-walkableMaxU, -walkableMinU);
                (centralMinU, centralMaxU) = (-centralMaxU, -centralMinU);
                (vMin, vMax) = (-vMax, -vMin);
                vCenter = -vCenter;
                coreVMin = vCenter - coreHalfWidth;
                coreVMax = vCenter + coreHalfWidth;
            }
        }

        bool isFlatMovingWalkway = centralZSpan < effective.MovingWalkwayMaxRiseMeters;
        bool hasBottomComb = false;
        bool hasTopComb = false;
        double rawBaseZ;
        double rawTopZ;
        double uStart = centralMinU;
        double uEnd = centralMaxU;
        double bottomCombLength = 0d;
        double topCombLength = 0d;

        List<FlatCombCluster> combClusters = ClusterFlatCombTriangles(centralFlat, uAxis);

        if (isFlatMovingWalkway)
        {
            rawBaseZ = AreaWeightedMedianZ(centralWalkable);
            rawTopZ = rawBaseZ;
            if (combClusters.Count > 0)
            {
                hasBottomComb = true;
                hasTopComb = true;
                bottomCombLength = Math.Min(0.5d, (uEnd - uStart) * 0.10d);
                topCombLength = bottomCombLength;
            }
        }
        else
        {
            double spanU = Math.Max(0.10d, centralMaxU - centralMinU);
            double maxInclinedZ = centralInclined.Count > 0 ? centralInclined.Max(t => t.MaxZ) : centralMaxZ;
            double minInclinedZ = centralInclined.Count > 0 ? centralInclined.Min(t => t.MinZ) : centralMinZ;

            // Bottom comb plateau: only accept when it actually sits at the terminal lower end
            // (no lower/earlier walkable central geometry continues past it, preventing Step #1
            // from amputating a beveled/slightly sloped lower comb plate).
            FlatCombCluster? bottomComb = combClusters
                .Where(c => c.MinU <= centralMinU + 0.15d &&
                            c.MedianZ <= centralMinZ + 0.10d &&
                            (centralInclined.Count == 0 || c.MedianZ <= minInclinedZ + 0.60d))
                .OrderBy(c => c.MedianZ)
                .ThenByDescending(c => c.TotalAreaXY)
                .FirstOrDefault();

            if (bottomComb != null)
            {
                hasBottomComb = true;
                rawBaseZ = bottomComb.MedianZ;
                uStart = Math.Min(bottomComb.MinU, centralMinU);
                bottomCombLength = Math.Max(0.20d, Math.Min(spanU * 0.30d, bottomComb.MaxU - uStart));
            }
            else
            {
                rawBaseZ = centralMinZ;
                uStart = centralMinU;
            }

            // Top comb plateau: only accept when it sits at the terminal upper end (no higher/further
            // walkable central geometry continues past it, preventing Step #N from amputating a
            // beveled/slightly sloped upper comb plate, while still rejecting floating canopies).
            FlatCombCluster? topComb = combClusters
                .Where(c => c.MaxU >= centralMaxU - 0.15d &&
                            c.MedianZ >= centralMaxZ - 0.10d &&
                            c.MedianZ >= rawBaseZ + effective.MovingWalkwayMaxRiseMeters &&
                            (centralInclined.Count == 0 || c.MedianZ <= maxInclinedZ + 0.50d))
                .OrderByDescending(c => c.MedianZ)
                .ThenByDescending(c => c.TotalAreaXY)
                .FirstOrDefault();

            if (topComb != null)
            {
                hasTopComb = true;
                rawTopZ = topComb.MedianZ;
                uEnd = Math.Max(topComb.MaxU, centralMaxU);
                topCombLength = Math.Max(0.20d, Math.Min(spanU * 0.30d, uEnd - topComb.MinU));
            }
            else
            {
                rawTopZ = centralMaxZ;
                uEnd = centralMaxU;
            }

            if (uEnd <= uStart + 0.25d)
            {
                uStart = walkableMinU;
                uEnd = walkableMaxU;
            }

            if (rawTopZ - rawBaseZ < effective.MovingWalkwayMaxRiseMeters)
            {
                isFlatMovingWalkway = true;
                rawBaseZ = AreaWeightedMedianZ(centralWalkable);
                rawTopZ = rawBaseZ;
            }
        }

        // Estimate physical truss depth from downward soffit faces (when present in the inclined interior).
        double trussDepth = effective.DefaultTrussDepth;
        if (!isFlatMovingWalkway && downwardTruss.Count > 0)
        {
            double midStart = uStart + ((uEnd - uStart) * 0.25d);
            double midEnd = uStart + ((uEnd - uStart) * 0.75d);
            List<double> soffitDeltas = new List<double>();
            double rise = rawTopZ - rawBaseZ;
            double inclineStart = uStart + bottomCombLength;
            double inclineEnd = Math.Max(inclineStart + 0.10d, uEnd - topCombLength);

            for (int i = 0; i < downwardTruss.Count; i++)
            {
                MeshTriangle3D dt = downwardTruss[i];
                double cu = VerticalPoint2D.Dot(dt.Centroid.XY, uAxis);
                double cv = VerticalPoint2D.Dot(dt.Centroid.XY, vAxis);
                if (cu < midStart || cu > midEnd || cv < coreVMin || cv > coreVMax)
                {
                    continue;
                }

                double treadZ = EvaluateWalkableZ(cu, rawBaseZ, rawTopZ, inclineStart, inclineEnd);
                double delta = treadZ - dt.Centroid.Z;
                if (delta >= 0.20d && delta <= 2.20d)
                {
                    soffitDeltas.Add(delta);
                    if (delta < minTrussSoffitDelta)
                    {
                        minTrussSoffitDelta = delta;
                    }
                }
            }

            if (soffitDeltas.Count > 0)
            {
                trussDepth = Median(soffitDeltas);
            }
        }

        double lengthMeters = uEnd - uStart;
        double uCenter = (uStart + uEnd) * 0.5d;
        VerticalPoint2D obbCenter = (uAxis * uCenter) + (vAxis * vCenter);

        MovingCirculationKind resolvedKind = ResolveKind(declaredKind, isFlatMovingWalkway, rawTopZ - rawBaseZ, lengthMeters);

        return FinalizeEnvelope(
            elementKey: elementKey,
            resolvedKind: resolvedKind,
            isFlatMovingWalkway: isFlatMovingWalkway,
            sourceKind: EscalatorSolverSourceKind.MeshEnvelope,
            normalizedDirection: normalizedDirection,
            obbCenter: obbCenter,
            uAxis: uAxis,
            vAxis: vAxis,
            uStart: uStart,
            uEnd: uEnd,
            vMin: vMin,
            vMax: vMax,
            rawBaseZ: rawBaseZ,
            rawTopZ: rawTopZ,
            bottomCombLength: bottomCombLength,
            topCombLength: topCombLength,
            trussDepthMeters: trussDepth,
            hasDetectedBottomComb: hasBottomComb,
            hasDetectedTopComb: hasTopComb,
            knownLevels: knownLevels,
            upperSlabPolygons: upperSlabPolygons,
            effective: effective,
            totalTriangleCount: triangles.Count,
            walkableTriangleCount: walkable.Count,
            filteredPitTriangleCount: filteredPitCount,
            diagnostics: diagnostics);
    }

    /// <summary>
    /// Fast-path solver from a Starter Kit <c>K_Footprint</c> or matched <c>escalator-profiles.json</c>
    /// envelope specification, reusing the exact same level snapping, express-atrium suppression,
    /// floor partitioning, upper-slab cutoff, comb-plateau mouth generation, and <c>CutPlane</c>
    /// open-soffit subtraction logic as <see cref="SolveFromMesh"/>.
    /// </summary>
    public static EscalatorEnvelopeResult SolveFromEnvelopeSpec(
        EscalatorEnvelopeSpec spec,
        IReadOnlyList<KnownLevelElevation>? knownLevels = null,
        IReadOnlyList<VerticalPolygon2D>? upperSlabPolygons = null,
        EscalatorAnalysisOptions? options = null)
    {
        if (spec is null)
        {
            throw new ArgumentNullException(nameof(spec));
        }

        EscalatorAnalysisOptions effective = (options ?? EscalatorAnalysisOptions.Default).GetEffective();
        string? normalizedDirection = NormalizeDirection(spec.Direction);
        List<VerticalDiagnostic> diagnostics = new List<VerticalDiagnostic>();

        VerticalPoint2D uAxis = spec.LongitudinalAxis.Normalized();
        VerticalPoint2D vAxis = uAxis.PerpendicularLeft().Normalized();
        double rawBaseZ = Math.Min(spec.BaseElevationMeters, spec.TopElevationMeters);
        double rawTopZ = Math.Max(spec.BaseElevationMeters, spec.TopElevationMeters);
        if (spec.TopElevationMeters < spec.BaseElevationMeters - 1e-6d)
        {
            uAxis = -uAxis;
            vAxis = uAxis.PerpendicularLeft().Normalized();
        }

        double uCenter = VerticalPoint2D.Dot(spec.Center, uAxis);
        double vCenter = VerticalPoint2D.Dot(spec.Center, vAxis);
        double halfL = spec.LengthMeters * 0.5d;
        double halfW = spec.WidthMeters * 0.5d;

        bool isFlatMovingWalkway = (rawTopZ - rawBaseZ) < effective.MovingWalkwayMaxRiseMeters;
        MovingCirculationKind resolvedKind = isFlatMovingWalkway
            ? MovingCirculationKind.MovingWalkway
            : spec.Kind;

        return FinalizeEnvelope(
            elementKey: spec.ElementKey,
            resolvedKind: resolvedKind,
            isFlatMovingWalkway: isFlatMovingWalkway,
            sourceKind: spec.SourceKind,
            normalizedDirection: normalizedDirection,
            obbCenter: spec.Center,
            uAxis: uAxis,
            vAxis: vAxis,
            uStart: uCenter - halfL,
            uEnd: uCenter + halfL,
            vMin: vCenter - halfW,
            vMax: vCenter + halfW,
            rawBaseZ: rawBaseZ,
            rawTopZ: isFlatMovingWalkway ? rawBaseZ : rawTopZ,
            bottomCombLength: Math.Min(spec.BottomCombLengthMeters, spec.LengthMeters * 0.30d),
            topCombLength: Math.Min(spec.TopCombLengthMeters, spec.LengthMeters * 0.30d),
            trussDepthMeters: spec.TrussDepthMeters,
            hasDetectedBottomComb: true,
            hasDetectedTopComb: true,
            knownLevels: knownLevels,
            upperSlabPolygons: upperSlabPolygons,
            effective: effective,
            totalTriangleCount: 0,
            walkableTriangleCount: 0,
            filteredPitTriangleCount: 0,
            diagnostics: diagnostics);
    }

    /// <summary>
    /// Subtracts the <c>&lt; 2.0 m</c> low-headroom under-escalator soffit footprint (when present on
    /// <paramref name="floorProjection"/> in <see cref="StairProjectionProfile.CutPlane"/> mode)
    /// from a lower-floor walkable concourse polygon.
    /// </summary>
    public static IReadOnlyList<VerticalPolygon2D> SubtractLowHeadroomSoffit(
        VerticalPolygon2D concoursePolygon,
        EscalatorFloorProjection floorProjection,
        double minimumSliverAreaSquareMeters = EscalatorAnalysisOptions.DefaultMinimumSliverAreaSquareMeters)
    {
        if (concoursePolygon is null)
        {
            throw new ArgumentNullException(nameof(concoursePolygon));
        }

        if (floorProjection is null)
        {
            throw new ArgumentNullException(nameof(floorProjection));
        }

        if (floorProjection.LowHeadroomSoffitFootprint is null)
        {
            return new[] { concoursePolygon };
        }

        NetTopologySuite.Geometries.Geometry? concourseGeom = NtsGeometryHelper.ToNtsGeometry(concoursePolygon);
        NetTopologySuite.Geometries.Geometry? soffitGeom = NtsGeometryHelper.ToNtsGeometry(floorProjection.LowHeadroomSoffitFootprint);
        if (concourseGeom is null || soffitGeom is null)
        {
            return new[] { concoursePolygon };
        }

        NetTopologySuite.Geometries.Geometry? trimmed = NtsGeometryHelper.SafeDifference(concourseGeom, soffitGeom);
        if (trimmed is null || trimmed.IsEmpty)
        {
            return Array.Empty<VerticalPolygon2D>();
        }

        return NtsGeometryHelper.ExtractPolygons(trimmed, minimumSliverAreaSquareMeters);
    }

    private static EscalatorEnvelopeResult FinalizeEnvelope(
        string elementKey,
        MovingCirculationKind resolvedKind,
        bool isFlatMovingWalkway,
        EscalatorSolverSourceKind sourceKind,
        string? normalizedDirection,
        VerticalPoint2D obbCenter,
        VerticalPoint2D uAxis,
        VerticalPoint2D vAxis,
        double uStart,
        double uEnd,
        double vMin,
        double vMax,
        double rawBaseZ,
        double rawTopZ,
        double bottomCombLength,
        double topCombLength,
        double trussDepthMeters,
        bool hasDetectedBottomComb,
        bool hasDetectedTopComb,
        IReadOnlyList<KnownLevelElevation>? knownLevels,
        IReadOnlyList<VerticalPolygon2D>? upperSlabPolygons,
        EscalatorAnalysisOptions effective,
        int totalTriangleCount,
        int walkableTriangleCount,
        int filteredPitTriangleCount,
        List<VerticalDiagnostic> diagnostics)
    {
        double lengthMeters = uEnd - uStart;
        double widthMeters = vMax - vMin;
        VerticalPolygon2D fullPolygon = BuildAxisAlignedRect(uAxis, vAxis, uStart, uEnd, vMin, vMax);
        EscalatorObb2D obb = new EscalatorObb2D(obbCenter, uAxis, lengthMeters, widthMeters, fullPolygon);

        // 5. Snap base and top comb elevations to canonical levels (±0.35 m snap, warn up to ±0.80 m).
        (string baseLevelId, double resolvedBaseZ, EscalatorLevelSnapStatus baseSnap) = SnapLevel(
            elementKey,
            "base",
            rawBaseZ,
            knownLevels,
            minAllowedLevelElevationMeters: null,
            effective,
            diagnostics);

        string topLevelId;
        double resolvedTopZ;
        EscalatorLevelSnapStatus topSnap;

        if (isFlatMovingWalkway)
        {
            topLevelId = baseLevelId;
            resolvedTopZ = resolvedBaseZ;
            topSnap = baseSnap;
        }
        else
        {
            (topLevelId, resolvedTopZ, topSnap) = SnapLevel(
                elementKey,
                "top",
                rawTopZ,
                knownLevels,
                minAllowedLevelElevationMeters: resolvedBaseZ + effective.MovingWalkwayMaxRiseMeters,
                effective,
                diagnostics);

            if (string.Equals(baseLevelId, topLevelId, StringComparison.Ordinal))
            {
                topLevelId = FormatUnresolvedLevelId("top", resolvedTopZ);
                topSnap = EscalatorLevelSnapStatus.Unresolved;
            }
        }

        // Express-atrium suppression: find any known intermediate floors strictly between base and top.
        List<string> suppressedIntermediateLevels = new List<string>();
        if (!isFlatMovingWalkway && knownLevels != null && knownLevels.Count > 0)
        {
            double lowGuard = resolvedBaseZ + effective.LevelSnapToleranceMeters;
            double highGuard = resolvedTopZ - effective.LevelSnapToleranceMeters;
            for (int i = 0; i < knownLevels.Count; i++)
            {
                KnownLevelElevation lvl = knownLevels[i];
                if (string.Equals(lvl.LevelId, baseLevelId, StringComparison.Ordinal) ||
                    string.Equals(lvl.LevelId, topLevelId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (lvl.ElevationMeters > lowGuard && lvl.ElevationMeters < highGuard)
                {
                    suppressedIntermediateLevels.Add(lvl.LevelId);
                }
            }

            if (suppressedIntermediateLevels.Count > 0)
            {
                diagnostics.Add(new VerticalDiagnostic(
                    VerticalDiagnosticSeverity.Info,
                    "ESCALATOR_EXPRESS_SKIPPED_LEVELS",
                    $"Express moving circulation '{elementKey}' ({baseLevelId} -> {topLevelId}) suppressed phantom emission on intermediate floor(s): {string.Join(", ", suppressedIntermediateLevels)}.",
                    elementKey));
            }
        }

        // 6. Build exact Entry/Exit comb-plateau mouth segments and partitioned floor projections.
        VerticalSegment2D entrySeg = StairExportFeaturePlanner.CanonicalizeSegment(
            new VerticalSegment2D(
                (uAxis * uStart) + (vAxis * vMin),
                (uAxis * uStart) + (vAxis * vMax)));
        VerticalSegment2D exitSeg = StairExportFeaturePlanner.CanonicalizeSegment(
            new VerticalSegment2D(
                (uAxis * uEnd) + (vAxis * vMin),
                (uAxis * uEnd) + (vAxis * vMax)));

        MouthSegment entryMouth = new MouthSegment(
            runId: $"{elementKey}:entry",
            segment: entrySeg,
            directionUnit: uAxis,
            elevationMeters: resolvedBaseZ,
            role: MouthRole.Entry);

        MouthSegment exitMouth = new MouthSegment(
            runId: $"{elementKey}:exit",
            segment: exitSeg,
            directionUnit: uAxis,
            elevationMeters: resolvedTopZ,
            role: MouthRole.Exit);

        List<EscalatorFloorProjection> floorProjections = new List<EscalatorFloorProjection>(2);

        if (isFlatMovingWalkway)
        {
            floorProjections.Add(new EscalatorFloorProjection(
                levelId: baseLevelId,
                levelElevationMeters: resolvedBaseZ,
                isLowerFloor: true,
                isUpperFloor: false,
                isSingleFloorMovingWalkway: true,
                profile: effective.ProjectionProfile,
                footprint: fullPolygon,
                mouths: new[] { entryMouth, exitMouth },
                breakLine: null,
                lowHeadroomSoffitFootprint: null,
                direction: normalizedDirection,
                toLevelId: null,
                diagnostics: diagnostics.ToArray()));
        }
        else
        {
            double inclineStart = uStart + Math.Min(bottomCombLength, lengthMeters * 0.30d);
            double inclineEnd = Math.Max(inclineStart + 0.05d, uEnd - Math.Min(topCombLength, lengthMeters * 0.30d));
            double uSplit;
            VerticalSegment2D? breakLine = null;
            VerticalPolygon2D? lowHeadroomSoffit = null;

            if (effective.ProjectionProfile == StairProjectionProfile.CutPlane)
            {
                double cutZ = resolvedBaseZ + effective.CutHeightMeters;
                double rawCutU = SolveStationForWalkableZ(cutZ, resolvedBaseZ, resolvedTopZ, inclineStart, inclineEnd);
                uSplit = Clamp(rawCutU, uStart + (lengthMeters * 0.15d), uEnd - (lengthMeters * 0.15d));

                breakLine = StairExportFeaturePlanner.CanonicalizeSegment(
                    new VerticalSegment2D(
                        (uAxis * uSplit) + (vAxis * vMin),
                        (uAxis * uSplit) + (vAxis * vMax)));

                if (effective.SubtractOpenSoffitInCutPlane)
                {
                    // Walkable elevation where underside soffit clearance reaches OpenSoffitClearanceMeters (default 2.0 m):
                    // z_soffit(u) - baseZ = OpenSoffitClearanceMeters => z_walkable(u) = baseZ + OpenSoffitClearanceMeters + trussDepth
                    double targetWalkableZ = resolvedBaseZ + effective.OpenSoffitClearanceMeters + trussDepthMeters;
                    double uSoffitClear = targetWalkableZ >= resolvedTopZ
                        ? uEnd
                        : SolveStationForWalkableZ(targetWalkableZ, resolvedBaseZ, resolvedTopZ, inclineStart, inclineEnd);
                    uSoffitClear = Clamp(uSoffitClear, uStart, uEnd);

                    if (uSoffitClear > uSplit + 0.05d)
                    {
                        lowHeadroomSoffit = BuildAxisAlignedRect(uAxis, vAxis, uSplit, uSoffitClear, vMin, vMax);
                    }
                }
            }
            else
            {
                // ReferenceGdb default parity: clean non-overlapping 50/50 partition (no full-rectangle duplication).
                uSplit = (uStart + uEnd) * 0.5d;
            }

            VerticalPolygon2D lowerRaw = BuildAxisAlignedRect(uAxis, vAxis, uStart, uSplit, vMin, vMax);
            VerticalPolygon2D lowerFootprint = ApplyUpperSlabCutoff(
                elementKey,
                lowerRaw,
                entryMouth.Midpoint,
                upperSlabPolygons,
                effective.MinimumSliverAreaSquareMeters,
                diagnostics);
            VerticalPolygon2D upperFootprint = BuildAxisAlignedRect(uAxis, vAxis, uSplit, uEnd, vMin, vMax);

            string? lowerToLevel = topSnap == EscalatorLevelSnapStatus.Unresolved ? null : topLevelId;
            string? upperToLevel = baseSnap == EscalatorLevelSnapStatus.Unresolved ? null : baseLevelId;

            floorProjections.Add(new EscalatorFloorProjection(
                levelId: baseLevelId,
                levelElevationMeters: resolvedBaseZ,
                isLowerFloor: true,
                isUpperFloor: false,
                isSingleFloorMovingWalkway: false,
                profile: effective.ProjectionProfile,
                footprint: lowerFootprint,
                mouths: new[] { entryMouth },
                breakLine: breakLine,
                lowHeadroomSoffitFootprint: lowHeadroomSoffit,
                direction: normalizedDirection,
                toLevelId: lowerToLevel,
                diagnostics: diagnostics.ToArray()));

            floorProjections.Add(new EscalatorFloorProjection(
                levelId: topLevelId,
                levelElevationMeters: resolvedTopZ,
                isLowerFloor: false,
                isUpperFloor: true,
                isSingleFloorMovingWalkway: false,
                profile: effective.ProjectionProfile,
                footprint: upperFootprint,
                mouths: new[] { exitMouth },
                breakLine: breakLine,
                lowHeadroomSoffitFootprint: null,
                direction: normalizedDirection,
                toLevelId: upperToLevel,
                diagnostics: diagnostics.ToArray()));
        }

        return new EscalatorEnvelopeResult(
            elementKey: elementKey,
            kind: resolvedKind,
            isFlatMovingWalkway: isFlatMovingWalkway,
            sourceKind: sourceKind,
            direction: normalizedDirection,
            obb: obb,
            baseElevationMeters: resolvedBaseZ,
            topElevationMeters: resolvedTopZ,
            baseLevelId: baseSnap == EscalatorLevelSnapStatus.Unresolved ? null : baseLevelId,
            topLevelId: topSnap == EscalatorLevelSnapStatus.Unresolved ? null : topLevelId,
            baseSnapStatus: baseSnap,
            topSnapStatus: topSnap,
            hasDetectedBottomComb: hasDetectedBottomComb,
            hasDetectedTopComb: hasDetectedTopComb,
            suppressedIntermediateLevelIds: suppressedIntermediateLevels,
            floorProjections: floorProjections,
            totalTriangleCount: totalTriangleCount,
            walkableTriangleCount: walkableTriangleCount,
            filteredPitTriangleCount: filteredPitTriangleCount,
            diagnostics: diagnostics);
    }

    private static VerticalPolygon2D ApplyUpperSlabCutoff(
        string elementKey,
        VerticalPolygon2D lowerFootprint,
        VerticalPoint2D lowerMouthCenter,
        IReadOnlyList<VerticalPolygon2D>? upperSlabPolygons,
        double minimumSliverArea,
        List<VerticalDiagnostic> diagnostics)
    {
        if (upperSlabPolygons is null || upperSlabPolygons.Count == 0)
        {
            return lowerFootprint;
        }

        NetTopologySuite.Geometries.Geometry? lowerGeom = NtsGeometryHelper.ToNtsGeometry(lowerFootprint);
        if (lowerGeom is null || lowerGeom.IsEmpty)
        {
            return lowerFootprint;
        }

        List<NetTopologySuite.Geometries.Geometry> slabGeoms = new List<NetTopologySuite.Geometries.Geometry>(upperSlabPolygons.Count);
        for (int i = 0; i < upperSlabPolygons.Count; i++)
        {
            NetTopologySuite.Geometries.Geometry? g = NtsGeometryHelper.ToNtsGeometry(upperSlabPolygons[i]);
            if (g != null && !g.IsEmpty)
            {
                slabGeoms.Add(g);
            }
        }

        NetTopologySuite.Geometries.Geometry? slabUnion = NtsGeometryHelper.SafeUnion(slabGeoms);
        if (slabUnion is null || slabUnion.IsEmpty)
        {
            return lowerFootprint;
        }

        NetTopologySuite.Geometries.Geometry? diff = NtsGeometryHelper.SafeDifference(lowerGeom, slabUnion);
        if (diff is null || diff.IsEmpty)
        {
            diagnostics.Add(new VerticalDiagnostic(
                VerticalDiagnosticSeverity.Warning,
                "ESCALATOR_UPPER_SLAB_FULL_OCCLUSION",
                $"Upper slab covered the entire lower footprint of moving circulation '{elementKey}'; keeping unclipped lower footprint.",
                elementKey));
            return lowerFootprint;
        }

        List<VerticalPolygon2D> pieces = NtsGeometryHelper.ExtractPolygons(diff, minimumSliverArea);
        if (pieces.Count == 0)
        {
            diagnostics.Add(new VerticalDiagnostic(
                VerticalDiagnosticSeverity.Warning,
                "ESCALATOR_UPPER_SLAB_FULL_OCCLUSION",
                $"Upper slab cutoff reduced lower footprint of moving circulation '{elementKey}' below minimum area; keeping unclipped lower footprint.",
                elementKey));
            return lowerFootprint;
        }

        if (pieces.Count == 1)
        {
            return pieces[0];
        }

        // Keep the piece nearest the lower entry comb mouth (tie-breaking by largest area).
        Point mouthPt = NtsGeometryHelper.Factory.CreatePoint(new Coordinate(lowerMouthCenter.X, lowerMouthCenter.Y));
        VerticalPolygon2D best = pieces[0];
        double bestDist = double.PositiveInfinity;
        for (int i = 0; i < pieces.Count; i++)
        {
            NetTopologySuite.Geometries.Geometry? pg = NtsGeometryHelper.ToNtsGeometry(pieces[i]);
            double dist = pg != null ? pg.Distance(mouthPt) : double.PositiveInfinity;
            if (dist < bestDist - 1e-4d || (Math.Abs(dist - bestDist) <= 1e-4d && pieces[i].AreaSquareMeters > best.AreaSquareMeters))
            {
                bestDist = dist;
                best = pieces[i];
            }
        }

        return best;
    }

    private static (string LevelId, double ElevationMeters, EscalatorLevelSnapStatus Status) SnapLevel(
        string elementKey,
        string endLabel,
        double rawElevationMeters,
        IReadOnlyList<KnownLevelElevation>? knownLevels,
        double? minAllowedLevelElevationMeters,
        EscalatorAnalysisOptions effective,
        List<VerticalDiagnostic> diagnostics)
    {
        if (knownLevels is null || knownLevels.Count == 0)
        {
            return (FormatUnresolvedLevelId(endLabel, rawElevationMeters), rawElevationMeters, EscalatorLevelSnapStatus.Unresolved);
        }

        KnownLevelElevation? best = null;
        double bestDiff = double.PositiveInfinity;
        for (int i = 0; i < knownLevels.Count; i++)
        {
            KnownLevelElevation candidate = knownLevels[i];
            if (minAllowedLevelElevationMeters.HasValue &&
                candidate.ElevationMeters < minAllowedLevelElevationMeters.Value - 1e-6d)
            {
                continue;
            }

            double diff = Math.Abs(candidate.ElevationMeters - rawElevationMeters);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = candidate;
            }
        }

        if (!best.HasValue)
        {
            diagnostics.Add(new VerticalDiagnostic(
                VerticalDiagnosticSeverity.Warning,
                "ESCALATOR_LEVEL_UNRESOLVED",
                $"Moving circulation '{elementKey}' {endLabel} elevation ({rawElevationMeters:F2} m) matched no canonical level.",
                elementKey));
            return (FormatUnresolvedLevelId(endLabel, rawElevationMeters), rawElevationMeters, EscalatorLevelSnapStatus.Unresolved);
        }

        if (bestDiff <= effective.LevelSnapToleranceMeters + 1e-9d)
        {
            return (best.Value.LevelId, best.Value.ElevationMeters, EscalatorLevelSnapStatus.Snapped);
        }

        if (bestDiff <= effective.LevelWarnToleranceMeters + 1e-9d)
        {
            diagnostics.Add(new VerticalDiagnostic(
                VerticalDiagnosticSeverity.Warning,
                "ESCALATOR_LEVEL_SNAP_WARN",
                $"Moving circulation '{elementKey}' {endLabel} elevation ({rawElevationMeters:F2} m) snapped to level '{best.Value.LevelId}' ({best.Value.ElevationMeters:F2} m) with delta {bestDiff:F2} m (> {effective.LevelSnapToleranceMeters:F2} m, <= {effective.LevelWarnToleranceMeters:F2} m).",
                elementKey));
            return (best.Value.LevelId, best.Value.ElevationMeters, EscalatorLevelSnapStatus.SnappedWithWarning);
        }

        diagnostics.Add(new VerticalDiagnostic(
            VerticalDiagnosticSeverity.Warning,
            "ESCALATOR_LEVEL_UNRESOLVED",
            $"Moving circulation '{elementKey}' {endLabel} elevation ({rawElevationMeters:F2} m) is {bestDiff:F2} m from nearest level '{best.Value.LevelId}' ({best.Value.ElevationMeters:F2} m), exceeding ±{effective.LevelWarnToleranceMeters:F2} m.",
            elementKey));
        return (FormatUnresolvedLevelId(endLabel, rawElevationMeters), rawElevationMeters, EscalatorLevelSnapStatus.Unresolved);
    }

    private static string FormatUnresolvedLevelId(string prefix, double elevationMeters)
    {
        return string.Concat("esc-", prefix, "-", elevationMeters.ToString("F2", CultureInfo.InvariantCulture));
    }

    private static MovingCirculationKind ResolveKind(
        MovingCirculationKind? declaredKind,
        bool isFlatMovingWalkway,
        double riseMeters,
        double lengthMeters)
    {
        if (isFlatMovingWalkway)
        {
            return MovingCirculationKind.MovingWalkway;
        }

        if (declaredKind.HasValue)
        {
            return declaredKind.Value;
        }

        double slope = riseMeters / Math.Max(0.10d, lengthMeters);
        return slope < LowSlopeMovingWalkwayMaxTan
            ? MovingCirculationKind.MovingWalkway
            : MovingCirculationKind.Escalator;
    }

    private static VerticalPoint2D EstimateInitialLongitudinalAxis(
        List<MeshTriangle3D> walkable,
        EscalatorAnalysisOptions effective)
    {
        double minZ = walkable.Min(t => t.Centroid.Z);
        double maxZ = walkable.Max(t => t.Centroid.Z);
        double zSpan = maxZ - minZ;

        if (zSpan >= effective.MovingWalkwayMaxRiseMeters)
        {
            double lowCut = minZ + (zSpan * 0.25d);
            double highCut = maxZ - (zSpan * 0.25d);

            double lowW = 0d, lowX = 0d, lowY = 0d;
            double highW = 0d, highX = 0d, highY = 0d;
            for (int i = 0; i < walkable.Count; i++)
            {
                MeshTriangle3D tri = walkable[i];
                double cz = tri.Centroid.Z;
                double w = tri.AreaXY;
                if (cz <= lowCut)
                {
                    lowW += w;
                    lowX += tri.Centroid.X * w;
                    lowY += tri.Centroid.Y * w;
                }

                if (cz >= highCut)
                {
                    highW += w;
                    highX += tri.Centroid.X * w;
                    highY += tri.Centroid.Y * w;
                }
            }

            if (lowW > 1e-6d && highW > 1e-6d)
            {
                VerticalPoint2D lowPt = new VerticalPoint2D(lowX / lowW, lowY / lowW);
                VerticalPoint2D highPt = new VerticalPoint2D(highX / highW, highY / highW);
                VerticalPoint2D delta = highPt - lowPt;
                if (delta.Length >= 0.25d)
                {
                    return delta.Normalized();
                }
            }
        }

        // Flat moving walkway or vertical fallback: minimum-area bounding box major axis on walkable vertices.
        List<VerticalPoint2D> pts = new List<VerticalPoint2D>(walkable.Count * 3);
        for (int i = 0; i < walkable.Count; i++)
        {
            pts.Add(walkable[i].A.XY);
            pts.Add(walkable[i].B.XY);
            pts.Add(walkable[i].C.XY);
        }

        if (TryComputeMinAreaBoxMajorAxis(pts, out VerticalPoint2D majorAxis))
        {
            return CanonicalizeFlatAxis(majorAxis);
        }

        return default;
    }

    private static VerticalPoint2D RefineLongitudinalAxisOnInterior(
        List<MeshTriangle3D> walkable,
        VerticalPoint2D initialAxis,
        EscalatorAnalysisOptions effective)
    {
        VerticalPoint2D u0 = initialAxis.Normalized();
        VerticalPoint2D v0 = u0.PerpendicularLeft().Normalized();

        double minU = double.PositiveInfinity;
        double maxU = double.NegativeInfinity;
        for (int i = 0; i < walkable.Count; i++)
        {
            UpdateProjectionBounds(walkable[i].A.XY, u0, ref minU, ref maxU);
            UpdateProjectionBounds(walkable[i].B.XY, u0, ref minU, ref maxU);
            UpdateProjectionBounds(walkable[i].C.XY, u0, ref minU, ref maxU);
        }

        double len0 = maxU - minU;
        if (len0 < 0.20d)
        {
            return u0;
        }

        double bandStart = minU + (len0 * effective.InteriorWidthStartFraction);
        double bandEnd = minU + (len0 * effective.InteriorWidthEndFraction);

        List<VerticalPoint2D> interiorWorldPts = new List<VerticalPoint2D>(walkable.Count * 4);
        for (int i = 0; i < walkable.Count; i++)
        {
            MeshTriangle3D tri = walkable[i];
            List<VerticalPoint2D> uvPoly = new List<VerticalPoint2D>(6)
            {
                new VerticalPoint2D(VerticalPoint2D.Dot(tri.A.XY, u0), VerticalPoint2D.Dot(tri.A.XY, v0)),
                new VerticalPoint2D(VerticalPoint2D.Dot(tri.B.XY, u0), VerticalPoint2D.Dot(tri.B.XY, v0)),
                new VerticalPoint2D(VerticalPoint2D.Dot(tri.C.XY, u0), VerticalPoint2D.Dot(tri.C.XY, v0)),
            };

            List<VerticalPoint2D> clipped = ClipConvexPolygonToXBand(uvPoly, bandStart, bandEnd);
            for (int j = 0; j < clipped.Count; j++)
            {
                VerticalPoint2D uv = clipped[j];
                interiorWorldPts.Add((u0 * uv.X) + (v0 * uv.Y));
            }
        }

        if (interiorWorldPts.Count >= 3 && TryComputeMinAreaBoxMajorAxis(interiorWorldPts, out VerticalPoint2D refined))
        {
            double alignment = VerticalPoint2D.Dot(refined, u0);
            if (Math.Abs(alignment) >= 0.70d)
            {
                return alignment >= 0d ? refined.Normalized() : (-refined).Normalized();
            }

            // If interior band is wider than it is long (very short escalator), the minor axis of the interior box aligns with u0.
            VerticalPoint2D perp = refined.PerpendicularLeft().Normalized();
            double perpAlign = VerticalPoint2D.Dot(perp, u0);
            if (Math.Abs(perpAlign) >= 0.70d)
            {
                return perpAlign >= 0d ? perp : -perp;
            }
        }

        return u0;
    }

    private static (double VMin, double VMax) MeasureInteriorWidthBounds(
        List<MeshTriangle3D> walkable,
        VerticalPoint2D uAxis,
        VerticalPoint2D vAxis,
        double uMin,
        double uMax,
        EscalatorAnalysisOptions effective)
    {
        double length = uMax - uMin;
        double startU = uMin + (length * effective.InteriorWidthStartFraction);
        double endU = uMin + (length * effective.InteriorWidthEndFraction);
        int binCount = effective.InteriorWidthBinCount;

        // Pre-project triangle vertices into (u, v) once for fast cross-section sampling.
        (double U0, double V0, double U1, double V1, double U2, double V2, double MinU, double MaxU)[] projected =
            new (double, double, double, double, double, double, double, double)[walkable.Count];
        for (int i = 0; i < walkable.Count; i++)
        {
            MeshTriangle3D tri = walkable[i];
            double tu0 = VerticalPoint2D.Dot(tri.A.XY, uAxis);
            double tv0 = VerticalPoint2D.Dot(tri.A.XY, vAxis);
            double tu1 = VerticalPoint2D.Dot(tri.B.XY, uAxis);
            double tv1 = VerticalPoint2D.Dot(tri.B.XY, vAxis);
            double tu2 = VerticalPoint2D.Dot(tri.C.XY, uAxis);
            double tv2 = VerticalPoint2D.Dot(tri.C.XY, vAxis);
            double tMinU = Math.Min(tu0, Math.Min(tu1, tu2));
            double tMaxU = Math.Max(tu0, Math.Max(tu1, tu2));
            projected[i] = (tu0, tv0, tu1, tv1, tu2, tv2, tMinU, tMaxU);
        }

        List<double> binVMins = new List<double>(binCount);
        List<double> binVMaxs = new List<double>(binCount);

        for (int k = 0; k < binCount; k++)
        {
            double frac = binCount == 1 ? 0.5d : (double)k / (binCount - 1);
            double s = startU + ((endU - startU) * frac);

            double sVMin = double.PositiveInfinity;
            double sVMax = double.NegativeInfinity;
            bool hit = false;

            for (int i = 0; i < projected.Length; i++)
            {
                var p = projected[i];
                if (s < p.MinU - 1e-7d || s > p.MaxU + 1e-7d)
                {
                    continue;
                }

                IntersectEdgeAtU(p.U0, p.V0, p.U1, p.V1, s, ref sVMin, ref sVMax, ref hit);
                IntersectEdgeAtU(p.U1, p.V1, p.U2, p.V2, s, ref sVMin, ref sVMax, ref hit);
                IntersectEdgeAtU(p.U2, p.V2, p.U0, p.V0, s, ref sVMin, ref sVMax, ref hit);
            }

            if (hit && sVMax > sVMin + 1e-4d)
            {
                binVMins.Add(sVMin);
                binVMaxs.Add(sVMax);
            }
        }

        if (binVMins.Count > 0)
        {
            return (Median(binVMins), Median(binVMaxs));
        }

        // Fallback when no interior cross-section was populated.
        double fallbackMin = double.PositiveInfinity;
        double fallbackMax = double.NegativeInfinity;
        for (int i = 0; i < projected.Length; i++)
        {
            var p = projected[i];
            fallbackMin = Math.Min(fallbackMin, Math.Min(p.V0, Math.Min(p.V1, p.V2)));
            fallbackMax = Math.Max(fallbackMax, Math.Max(p.V0, Math.Max(p.V1, p.V2)));
        }

        return (fallbackMin, fallbackMax);
    }

    private static void IntersectEdgeAtU(
        double u0,
        double v0,
        double u1,
        double v1,
        double targetU,
        ref double vMin,
        ref double vMax,
        ref bool hit)
    {
        const double eps = 1e-7d;
        double du = u1 - u0;
        if (Math.Abs(du) <= eps)
        {
            if (Math.Abs(targetU - u0) <= eps)
            {
                if (v0 < vMin) vMin = v0;
                if (v0 > vMax) vMax = v0;
                if (v1 < vMin) vMin = v1;
                if (v1 > vMax) vMax = v1;
                hit = true;
            }

            return;
        }

        if ((targetU < Math.Min(u0, u1) - eps) || (targetU > Math.Max(u0, u1) + eps))
        {
            return;
        }

        double t = Clamp((targetU - u0) / du, 0d, 1d);
        double v = v0 + ((v1 - v0) * t);
        if (v < vMin) vMin = v;
        if (v > vMax) vMax = v;
        hit = true;
    }

    private static bool ShouldFlipLongitudinalAxis(
        List<MeshTriangle3D> centralWalkable,
        VerticalPoint2D uAxis,
        double minU,
        double maxU)
    {
        double midU = (minU + maxU) * 0.5d;
        double lowEndW = 0d, lowEndZ = 0d;
        double highEndW = 0d, highEndZ = 0d;

        for (int i = 0; i < centralWalkable.Count; i++)
        {
            MeshTriangle3D tri = centralWalkable[i];
            double cu = VerticalPoint2D.Dot(tri.Centroid.XY, uAxis);
            double w = tri.AreaXY;
            if (cu < midU)
            {
                lowEndW += w;
                lowEndZ += tri.Centroid.Z * w;
            }
            else
            {
                highEndW += w;
                highEndZ += tri.Centroid.Z * w;
            }
        }

        if (lowEndW <= 1e-9d || highEndW <= 1e-9d)
        {
            return false;
        }

        return (lowEndZ / lowEndW) > (highEndZ / highEndW);
    }

    private static List<FlatCombCluster> ClusterFlatCombTriangles(
        List<MeshTriangle3D> flatTriangles,
        VerticalPoint2D uAxis)
    {
        List<FlatCombCluster> clusters = new List<FlatCombCluster>();
        if (flatTriangles.Count == 0)
        {
            return clusters;
        }

        List<MeshTriangle3D> sorted = flatTriangles
            .OrderBy(t => t.Centroid.Z)
            .ThenBy(t => VerticalPoint2D.Dot(t.Centroid.XY, uAxis))
            .ToList();

        List<MeshTriangle3D> current = new List<MeshTriangle3D> { sorted[0] };
        double anchorZ = sorted[0].Centroid.Z;

        for (int i = 1; i < sorted.Count; i++)
        {
            double z = sorted[i].Centroid.Z;
            if (Math.Abs(z - anchorZ) <= CombZClusterToleranceMeters)
            {
                current.Add(sorted[i]);
            }
            else
            {
                AddCombClusterIfValid(current, uAxis, clusters);
                current = new List<MeshTriangle3D> { sorted[i] };
                anchorZ = z;
            }
        }

        AddCombClusterIfValid(current, uAxis, clusters);
        return clusters;
    }

    private static void AddCombClusterIfValid(
        List<MeshTriangle3D> band,
        VerticalPoint2D uAxis,
        List<FlatCombCluster> output)
    {
        double totalArea = 0d;
        double minU = double.PositiveInfinity;
        double maxU = double.NegativeInfinity;

        for (int i = 0; i < band.Count; i++)
        {
            MeshTriangle3D tri = band[i];
            totalArea += tri.AreaXY;
            GetTriangleAxisBounds(tri, uAxis, out double tuMin, out double tuMax);
            if (tuMin < minU) minU = tuMin;
            if (tuMax > maxU) maxU = tuMax;
        }

        if (totalArea < 0.02d)
        {
            return;
        }

        output.Add(new FlatCombCluster(
            medianZ: AreaWeightedMedianZ(band),
            totalAreaXY: totalArea,
            minU: minU,
            maxU: maxU));
    }

    private static double AreaWeightedMedianZ(List<MeshTriangle3D> triangles)
    {
        if (triangles.Count == 0)
        {
            return 0d;
        }

        List<(double Z, double Weight)> items = new List<(double, double)>(triangles.Count);
        double totalWeight = 0d;
        for (int i = 0; i < triangles.Count; i++)
        {
            double w = Math.Max(1e-6d, triangles[i].AreaXY);
            items.Add((triangles[i].Centroid.Z, w));
            totalWeight += w;
        }

        items.Sort((a, b) => a.Z.CompareTo(b.Z));
        double half = totalWeight * 0.5d;
        double acc = 0d;
        for (int i = 0; i < items.Count; i++)
        {
            acc += items[i].Weight;
            if (acc >= half)
            {
                return items[i].Z;
            }
        }

        return items[items.Count - 1].Z;
    }

    private static double EvaluateWalkableZ(
        double u,
        double baseZ,
        double topZ,
        double inclineStart,
        double inclineEnd)
    {
        if (u <= inclineStart)
        {
            return baseZ;
        }

        if (u >= inclineEnd || inclineEnd <= inclineStart + 1e-6d)
        {
            return topZ;
        }

        double t = (u - inclineStart) / (inclineEnd - inclineStart);
        return baseZ + ((topZ - baseZ) * t);
    }

    private static double SolveStationForWalkableZ(
        double targetZ,
        double baseZ,
        double topZ,
        double inclineStart,
        double inclineEnd)
    {
        if (topZ <= baseZ + 1e-6d || targetZ <= baseZ)
        {
            return inclineStart;
        }

        if (targetZ >= topZ)
        {
            return inclineEnd;
        }

        double t = (targetZ - baseZ) / (topZ - baseZ);
        return inclineStart + ((inclineEnd - inclineStart) * t);
    }

    private static VerticalPolygon2D BuildAxisAlignedRect(
        VerticalPoint2D uAxis,
        VerticalPoint2D vAxis,
        double uMin,
        double uMax,
        double vMin,
        double vMax)
    {
        VerticalPoint2D p0 = (uAxis * uMin) + (vAxis * vMin);
        VerticalPoint2D p1 = (uAxis * uMax) + (vAxis * vMin);
        VerticalPoint2D p2 = (uAxis * uMax) + (vAxis * vMax);
        VerticalPoint2D p3 = (uAxis * uMin) + (vAxis * vMax);
        return new VerticalPolygon2D(new[] { p0, p1, p2, p3, p0 });
    }

    private static bool TryComputeMinAreaBoxMajorAxis(
        IReadOnlyList<VerticalPoint2D> points,
        out VerticalPoint2D majorAxis)
    {
        majorAxis = default;
        if (points is null || points.Count < 3)
        {
            return false;
        }

        Coordinate[] coords = new Coordinate[points.Count];
        for (int i = 0; i < points.Count; i++)
        {
            coords[i] = new Coordinate(points[i].X, points[i].Y);
        }

        NetTopologySuite.Geometries.Geometry hull = NtsGeometryHelper.Factory.CreateMultiPointFromCoords(coords).ConvexHull();
        if (hull is not Polygon hullPoly || hullPoly.ExteriorRing.NumPoints < 4)
        {
            return false;
        }

        LineString ring = hullPoly.ExteriorRing;
        int n = ring.NumPoints - 1;
        double minArea = double.PositiveInfinity;
        double bestCos = 1d;
        double bestSin = 0d;
        double bestProjRange = 0d;
        double bestPerpRange = 0d;

        for (int i = 0; i < n; i++)
        {
            Coordinate a = ring.GetCoordinateN(i);
            Coordinate b = ring.GetCoordinateN((i + 1) % n);
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            double len = Math.Sqrt((dx * dx) + (dy * dy));
            if (len < 1e-10d)
            {
                continue;
            }

            double cosA = dx / len;
            double sinA = dy / len;
            double projMin = double.PositiveInfinity;
            double projMax = double.NegativeInfinity;
            double perpMin = double.PositiveInfinity;
            double perpMax = double.NegativeInfinity;

            for (int j = 0; j < n; j++)
            {
                Coordinate p = ring.GetCoordinateN(j);
                double proj = (p.X * cosA) + (p.Y * sinA);
                double perp = (-p.X * sinA) + (p.Y * cosA);
                if (proj < projMin) projMin = proj;
                if (proj > projMax) projMax = proj;
                if (perp < perpMin) perpMin = perp;
                if (perp > perpMax) perpMax = perp;
            }

            double projRange = projMax - projMin;
            double perpRange = perpMax - perpMin;
            double area = projRange * perpRange;
            if (area < minArea)
            {
                minArea = area;
                bestCos = cosA;
                bestSin = sinA;
                bestProjRange = projRange;
                bestPerpRange = perpRange;
            }
        }

        if (double.IsInfinity(minArea))
        {
            return false;
        }

        majorAxis = bestProjRange >= bestPerpRange
            ? new VerticalPoint2D(bestCos, bestSin).Normalized()
            : new VerticalPoint2D(-bestSin, bestCos).Normalized();
        return majorAxis.LengthSquared >= 0.5d;
    }

    private static List<VerticalPoint2D> ClipConvexPolygonToXBand(
        List<VerticalPoint2D> polygon,
        double xMin,
        double xMax)
    {
        List<VerticalPoint2D> step1 = ClipPolygonByXHalfPlane(polygon, xMin, keepGreater: true);
        if (step1.Count < 3)
        {
            return new List<VerticalPoint2D>();
        }

        return ClipPolygonByXHalfPlane(step1, xMax, keepGreater: false);
    }

    private static List<VerticalPoint2D> ClipPolygonByXHalfPlane(
        List<VerticalPoint2D> input,
        double xPlane,
        bool keepGreater)
    {
        List<VerticalPoint2D> output = new List<VerticalPoint2D>(input.Count + 2);
        int n = input.Count;
        for (int i = 0; i < n; i++)
        {
            VerticalPoint2D curr = input[i];
            VerticalPoint2D next = input[(i + 1) % n];
            bool currIn = keepGreater ? curr.X >= xPlane - 1e-9d : curr.X <= xPlane + 1e-9d;
            bool nextIn = keepGreater ? next.X >= xPlane - 1e-9d : next.X <= xPlane + 1e-9d;

            if (currIn)
            {
                output.Add(curr);
                if (!nextIn)
                {
                    output.Add(InterpolateAtX(curr, next, xPlane));
                }
            }
            else if (nextIn)
            {
                output.Add(InterpolateAtX(curr, next, xPlane));
            }
        }

        return output;
    }

    private static VerticalPoint2D InterpolateAtX(VerticalPoint2D a, VerticalPoint2D b, double xPlane)
    {
        double dx = b.X - a.X;
        if (Math.Abs(dx) < 1e-12d)
        {
            return new VerticalPoint2D(xPlane, a.Y);
        }

        double t = Clamp((xPlane - a.X) / dx, 0d, 1d);
        return new VerticalPoint2D(xPlane, a.Y + ((b.Y - a.Y) * t));
    }

    private static VerticalPoint2D CanonicalizeFlatAxis(VerticalPoint2D axis)
    {
        VerticalPoint2D u = axis.Normalized();
        if (u.X < -1e-6d || (Math.Abs(u.X) <= 1e-6d && u.Y < 0d))
        {
            return -u;
        }

        return u;
    }

    private static void UpdateProjectionBounds(
        VerticalPoint2D pt,
        VerticalPoint2D axis,
        ref double min,
        ref double max)
    {
        double p = VerticalPoint2D.Dot(pt, axis);
        if (p < min) min = p;
        if (p > max) max = p;
    }

    private static void GetTriangleAxisBounds(
        MeshTriangle3D tri,
        VerticalPoint2D axis,
        out double min,
        out double max)
    {
        double p0 = VerticalPoint2D.Dot(tri.A.XY, axis);
        double p1 = VerticalPoint2D.Dot(tri.B.XY, axis);
        double p2 = VerticalPoint2D.Dot(tri.C.XY, axis);
        min = Math.Min(p0, Math.Min(p1, p2));
        max = Math.Max(p0, Math.Max(p1, p2));
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        int n = values.Count;
        return (n & 1) == 1
            ? values[n / 2]
            : 0.5d * (values[(n / 2) - 1] + values[n / 2]);
    }

    private static double Clamp(double value, double min, double max)
    {
        if (value < min) return min;
        return value > max ? max : value;
    }

    private static EscalatorEnvelopeResult CreateFailedResult(
        string elementKey,
        MovingCirculationKind kind,
        EscalatorSolverSourceKind sourceKind,
        string? direction,
        int totalTriangles,
        int walkableTriangles,
        int filteredPitTriangles,
        List<VerticalDiagnostic> diagnostics)
    {
        return new EscalatorEnvelopeResult(
            elementKey: elementKey,
            kind: kind,
            isFlatMovingWalkway: false,
            sourceKind: sourceKind,
            direction: direction,
            obb: null,
            baseElevationMeters: 0d,
            topElevationMeters: 0d,
            baseLevelId: null,
            topLevelId: null,
            baseSnapStatus: EscalatorLevelSnapStatus.Unresolved,
            topSnapStatus: EscalatorLevelSnapStatus.Unresolved,
            hasDetectedBottomComb: false,
            hasDetectedTopComb: false,
            suppressedIntermediateLevelIds: Array.Empty<string>(),
            floorProjections: Array.Empty<EscalatorFloorProjection>(),
            totalTriangleCount: totalTriangles,
            walkableTriangleCount: walkableTriangles,
            filteredPitTriangleCount: filteredPitTriangles,
            diagnostics: diagnostics);
    }

    private sealed class FlatCombCluster
    {
        public FlatCombCluster(double medianZ, double totalAreaXY, double minU, double maxU)
        {
            MedianZ = medianZ;
            TotalAreaXY = totalAreaXY;
            MinU = minU;
            MaxU = maxU;
        }

        public double MedianZ { get; }

        public double TotalAreaXY { get; }

        public double MinU { get; }

        public double MaxU { get; }
    }
}
