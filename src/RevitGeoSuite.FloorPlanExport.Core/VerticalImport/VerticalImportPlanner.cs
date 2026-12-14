using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using NetTopologySuite.Geometries;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.FloorPlanExport.Core.UnitFloors;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;
using NtsPolygon = NetTopologySuite.Geometries.Polygon;

namespace RevitGeoSuite.FloorPlanExport.Core.VerticalImport;

/// <summary>
/// Pure-C#, Revit-API-free planner converting Kanizu's <c>kanizu.vertical-circulation</c> v1 handover
/// document into deterministic plans for native Revit stairs, Starter Kit escalators/moving walkways,
/// elevator shafts, and stairwell slab void cutouts.
/// </summary>
public static class VerticalImportPlanner
{
    public const double DefaultMovingWalkwayHeightMeters = 1.10d;
    public const double DefaultEscalatorFallbackRiseMeters = 4.20d;
    public const double DefaultElevatorMinHeightMeters = 2.60d;

    private static readonly GeometryFactory GeometryFactory = new();

    public static VerticalImportPlan Plan(
        VerticalCirculationDocument document,
        IReadOnlyList<VerticalImportTargetLevel> targetLevels,
        VerticalImportReferenceFrame? referenceFrame = null,
        VerticalImportPlanOptions? options = null,
        VerticalImportLinkFile? existingLinkFile = null,
        Func<double, double, (double X, double Y)>? customWgs84ToProject = null)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        if (targetLevels is null)
        {
            throw new ArgumentNullException(nameof(targetLevels));
        }

        VerticalImportPlanOptions effectiveOptions = options ?? new VerticalImportPlanOptions();
        VerticalImportReferenceFrame effectiveFrame = referenceFrame ?? VerticalImportReferenceFrame.LocalIdentity();
        VerticalImportCoordinateProjector projector = new(document.OriginWgs84, effectiveFrame, customWgs84ToProject);

        List<VerticalImportWarning> allWarnings = new();
        if (!string.IsNullOrWhiteSpace(projector.ReprojectionWarning))
        {
            allWarnings.Add(new VerticalImportWarning(
                "VI-CRS-001",
                "verticalImport.warn.reprojectionFallback",
                string.Empty,
                VerticalImportWarningSeverity.Warning,
                projector.ReprojectionWarning!));
        }

        IReadOnlyList<VerticalImportLevelMatch> levelMatches = VerticalImportLevelMatcher.MatchLevels(
            document.Levels,
            targetLevels,
            effectiveOptions.LevelOverridesByKanizuId,
            effectiveOptions.LevelElevationToleranceMeters);

        Dictionary<string, VerticalImportLevelMatch> matchByKanizuId = new(StringComparer.Ordinal);
        foreach (VerticalImportLevelMatch match in levelMatches)
        {
            if (!matchByKanizuId.ContainsKey(match.KanizuLevel.LevelId))
            {
                matchByKanizuId[match.KanizuLevel.LevelId] = match;
            }

            if (!match.IsMatched)
            {
                allWarnings.Add(new VerticalImportWarning(
                    "VI-LVL-001",
                    "verticalImport.warn.levelUnmatched",
                    match.KanizuLevel.LevelId,
                    VerticalImportWarningSeverity.Warning,
                    $"Kanizu level '{match.KanizuLevel.Name}' ({match.KanizuLevel.LevelId}) could not be matched to any Revit level."));
            }
            else if (Math.Abs(match.ElevationDeltaMeters) > effectiveOptions.LevelElevationToleranceMeters)
            {
                allWarnings.Add(new VerticalImportWarning(
                    "VI-LVL-002",
                    "verticalImport.warn.levelElevationMismatch",
                    match.KanizuLevel.LevelId,
                    VerticalImportWarningSeverity.Warning,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Kanizu level '{0}' matched Revit level '{1}' with an elevation delta of {2:+0.00;-0.00;0.00} m.",
                        match.KanizuLevel.Name,
                        match.TargetLevel!.Name,
                        match.ElevationDeltaMeters)));
            }
        }

        Dictionary<string, VerticalImportLinkElement> existingById = existingLinkFile != null
            ? existingLinkFile.IndexByCanonicalId()
            : new Dictionary<string, VerticalImportLinkElement>(StringComparer.Ordinal);

        List<StairPlan> stairs = new();
        List<EscalatorPlacementPlan> escalators = new();
        List<EscalatorPlacementPlan> movingWalkways = new();
        List<ElevatorShaftPlan> elevators = new();
        List<StairwellVoidPlan> voids = new();

        foreach (VerticalCirculationFlight flight in document.Flights)
        {
            switch (flight.Recipe)
            {
                case VerticalFlightRecipe.Stairs:
                    stairs.Add(PlanStair(flight, matchByKanizuId, projector, effectiveOptions, existingById, allWarnings));
                    break;
                case VerticalFlightRecipe.Escalator:
                    escalators.Add(PlanEscalatorOrWalkway(flight, isMovingWalkway: false, matchByKanizuId, projector, effectiveOptions, existingById, allWarnings));
                    break;
                case VerticalFlightRecipe.MovingWalkway:
                    movingWalkways.Add(PlanEscalatorOrWalkway(flight, isMovingWalkway: true, matchByKanizuId, projector, effectiveOptions, existingById, allWarnings));
                    break;
            }
        }

        foreach (VerticalCirculationShaft shaft in document.Shafts)
        {
            elevators.Add(PlanElevator(shaft, matchByKanizuId, targetLevels, projector, effectiveOptions, existingById, allWarnings));
        }

        foreach (VerticalCirculationVoid voidOpening in document.VoidedOpenings)
        {
            voids.Add(PlanVoid(voidOpening, matchByKanizuId, projector, effectiveOptions, existingLinkFile, allWarnings));
        }

        return new VerticalImportPlan(
            document.StationName,
            document.Schema,
            document.SchemaVersion,
            effectiveFrame.ProjectEpsg,
            levelMatches,
            Array.AsReadOnly(stairs.ToArray()),
            Array.AsReadOnly(escalators.ToArray()),
            Array.AsReadOnly(movingWalkways.ToArray()),
            Array.AsReadOnly(elevators.ToArray()),
            Array.AsReadOnly(voids.ToArray()),
            Array.AsReadOnly(allWarnings.ToArray()));
    }

    private static StairPlan PlanStair(
        VerticalCirculationFlight flight,
        Dictionary<string, VerticalImportLevelMatch> matchByKanizuId,
        VerticalImportCoordinateProjector projector,
        VerticalImportPlanOptions options,
        Dictionary<string, VerticalImportLinkElement> existingById,
        List<VerticalImportWarning> globalWarnings)
    {
        List<string> warningKeys = new();
        List<string> warnings = new();

        void AddWarn(string code, string key, VerticalImportWarningSeverity severity, string message)
        {
            warningKeys.Add(key);
            warnings.Add(message);
            globalWarnings.Add(new VerticalImportWarning(code, key, flight.Id, severity, message));
        }

        VerticalImportRing? outlineRing = BuildCleanedRing(
            projector.ProjectRing(flight.OutlineRingXy, flight.OutlineRingWgs84),
            projector,
            options.MinSegmentMeters);
        if (outlineRing is null || !outlineRing.IsValid)
        {
            outlineRing = BuildObbRing(flight.Obb, projector, options.MinSegmentMeters);
        }

        string normalizedDirection = NormalizeDirection(flight.Direction);
        double widthM = flight.Obb.TotalWidthMeters;
        double lengthM = flight.Obb.TotalLengthMeters;

        matchByKanizuId.TryGetValue(flight.LowerLevelId, out VerticalImportLevelMatch? lowerMatch);
        VerticalImportLevelMatch? upperMatch = null;
        if (!string.IsNullOrWhiteSpace(flight.UpperLevelId))
        {
            matchByKanizuId.TryGetValue(flight.UpperLevelId!, out upperMatch);
        }

        // For top_down_stub, lower_level_id is the top-floor host level at z1_m.
        VerticalImportLevelMatch? baseLevelMatch = flight.TopDownStub ? null : lowerMatch;
        VerticalImportLevelMatch? topLevelMatch = flight.TopDownStub ? lowerMatch : upperMatch;

        double sourceRiseM = Math.Max(0.0d, flight.Z1Meters - flight.Z0Meters);
        double baseElevM;
        double topElevM;
        double baseElevFt;
        double topElevFt;

        if (flight.TopDownStub)
        {
            if (topLevelMatch != null && topLevelMatch.IsMatched)
            {
                topElevM = topLevelMatch.TargetLevel!.ElevationMeters;
                topElevFt = topLevelMatch.TargetLevel!.ElevationFeet;
                baseElevM = topElevM - sourceRiseM;
                baseElevFt = topElevFt - (sourceRiseM * VerticalImportReferenceFrame.MetersToFeet);
            }
            else
            {
                topElevM = flight.Z1Meters;
                baseElevM = topElevM - sourceRiseM;
                topElevFt = projector.ToLocalElevationFeet(topElevM);
                baseElevFt = topElevFt - (sourceRiseM * VerticalImportReferenceFrame.MetersToFeet);
            }
        }
        else if (baseLevelMatch != null && baseLevelMatch.IsMatched &&
                 topLevelMatch != null && topLevelMatch.IsMatched)
        {
            baseElevM = baseLevelMatch.TargetLevel!.ElevationMeters;
            topElevM = topLevelMatch.TargetLevel!.ElevationMeters;
            baseElevFt = baseLevelMatch.TargetLevel!.ElevationFeet;
            topElevFt = topLevelMatch.TargetLevel!.ElevationFeet;
        }
        else if (baseLevelMatch != null && baseLevelMatch.IsMatched)
        {
            baseElevM = baseLevelMatch.TargetLevel!.ElevationMeters;
            baseElevFt = baseLevelMatch.TargetLevel!.ElevationFeet;
            topElevM = baseElevM + sourceRiseM;
            topElevFt = baseElevFt + (sourceRiseM * VerticalImportReferenceFrame.MetersToFeet);
        }
        else
        {
            baseElevM = flight.Z0Meters;
            topElevM = flight.Z1Meters;
            baseElevFt = projector.ToLocalElevationFeet(baseElevM);
            topElevFt = baseElevFt + (sourceRiseM * VerticalImportReferenceFrame.MetersToFeet);
        }

        double totalRiseM = topElevM - baseElevM;

        if (!options.IncludeStairs)
        {
            VerticalImportMetadata disabledMeta = BuildMetadata(
                flight.Id, flight.SourceUnitIds, flight.SourceRevitKeys, flight.Name, flight.BuildingKey,
                "stairs", string.Empty, normalizedDirection, string.Empty,
                ComputeHash("stairs", flight.Id, baseElevM, topElevM, widthM, lengthM, options.DefaultStairTypeName));
            return new StairPlan(
                flight.Id, flight.Name, flight.Shape, StairBuildMode.Skipped, options.DefaultStairTypeName,
                baseLevelMatch, topLevelMatch, baseElevM, topElevM, baseElevFt, topElevFt,
                widthM, lengthM, 0, Array.Empty<StairRunPlan>(), Array.Empty<StairLandingPlan>(),
                outlineRing, flight.TopDownStub, flight.Complex, normalizedDirection, disabledMeta,
                VerticalImportElementAction.SkipDisabled, null,
                Array.AsReadOnly(warningKeys.ToArray()), Array.AsReadOnly(warnings.ToArray()));
        }

        // Check mandatory host level availability.
        bool hasAnchorLevel = flight.TopDownStub
            ? (topLevelMatch != null && topLevelMatch.IsMatched)
            : (baseLevelMatch != null && baseLevelMatch.IsMatched);

        if (!hasAnchorLevel)
        {
            AddWarn(
                "VI-ST-001",
                "verticalImport.warn.stairBaseLevelUnmatched",
                VerticalImportWarningSeverity.Warning,
                $"Stair '{flight.Id}' skipped because host level '{flight.LowerLevelId}' is unmatched.");
            VerticalImportMetadata unmatchedMeta = BuildMetadata(
                flight.Id, flight.SourceUnitIds, flight.SourceRevitKeys, flight.Name, flight.BuildingKey,
                "stairs", string.Empty, normalizedDirection, string.Empty,
                ComputeHash("stairs", flight.Id, baseElevM, topElevM, widthM, lengthM, options.DefaultStairTypeName));
            return new StairPlan(
                flight.Id, flight.Name, flight.Shape, StairBuildMode.Skipped, options.DefaultStairTypeName,
                baseLevelMatch, topLevelMatch, baseElevM, topElevM, baseElevFt, topElevFt,
                widthM, lengthM, 0, Array.Empty<StairRunPlan>(), Array.Empty<StairLandingPlan>(),
                outlineRing, flight.TopDownStub, flight.Complex, normalizedDirection, unmatchedMeta,
                VerticalImportElementAction.SkipUnmatchedLevel, null,
                Array.AsReadOnly(warningKeys.ToArray()), Array.AsReadOnly(warnings.ToArray()));
        }

        if (totalRiseM < options.MinStairRiseMeters)
        {
            AddWarn(
                "VI-ST-002",
                "verticalImport.warn.stairRiseTooSmall",
                VerticalImportWarningSeverity.Warning,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Stair '{0}' skipped because vertical rise ({1:0.00} m) is below the minimum ({2:0.00} m).",
                    flight.Id, totalRiseM, options.MinStairRiseMeters));
            VerticalImportMetadata invalidMeta = BuildMetadata(
                flight.Id, flight.SourceUnitIds, flight.SourceRevitKeys, flight.Name, flight.BuildingKey,
                "stairs", string.Empty, normalizedDirection, string.Empty,
                ComputeHash("stairs", flight.Id, baseElevM, topElevM, widthM, lengthM, options.DefaultStairTypeName));
            return new StairPlan(
                flight.Id, flight.Name, flight.Shape, StairBuildMode.Skipped, options.DefaultStairTypeName,
                baseLevelMatch, topLevelMatch, baseElevM, topElevM, baseElevFt, topElevFt,
                widthM, lengthM, 0, Array.Empty<StairRunPlan>(), Array.Empty<StairLandingPlan>(),
                outlineRing, flight.TopDownStub, flight.Complex, normalizedDirection, invalidMeta,
                VerticalImportElementAction.SkipInvalid, null,
                Array.AsReadOnly(warningKeys.ToArray()), Array.AsReadOnly(warnings.ToArray()));
        }

        List<StairRunPlan> runs = new();
        List<StairLandingPlan> landings = new();
        StairBuildMode buildMode;
        int totalRisers = SolveIdealRiserCount(totalRiseM, options);

        bool hasBothLevels = !flight.TopDownStub &&
                             baseLevelMatch != null && baseLevelMatch.IsMatched &&
                             topLevelMatch != null && topLevelMatch.IsMatched;

        if (flight.TopDownStub)
        {
            buildMode = StairBuildMode.FallbackSteppedDirectShape;
            AddWarn(
                "VI-ST-010",
                "verticalImport.warn.stairTopDownStubFallback",
                VerticalImportWarningSeverity.Warning,
                $"Stair '{flight.Id}' is a top-down stub without a lower level; planned as stepped DirectShape fallback.");
            StairRunPlan stubRun = BuildStraightRun(
                0,
                flight.Obb.PointAt(-flight.Obb.HalfLenMeters, 0.0),
                flight.Obb.PointAt(flight.Obb.HalfLenMeters, 0.0),
                widthM,
                baseElevM,
                topElevM,
                baseElevM,
                baseElevFt,
                projector,
                options);
            runs.Add(stubRun);
            totalRisers = stubRun.DesiredRisers;
        }
        else if (!hasBothLevels)
        {
            buildMode = StairBuildMode.FallbackSteppedDirectShape;
            AddWarn(
                "VI-ST-011",
                "verticalImport.warn.stairMissingUpperLevelFallback",
                VerticalImportWarningSeverity.Warning,
                $"Stair '{flight.Id}' has no matched upper level ('{flight.UpperLevelId ?? "none"}'); planned as stepped DirectShape fallback.");
            StairRunPlan refRun = BuildStraightRun(
                0,
                flight.Obb.PointAt(-flight.Obb.HalfLenMeters, 0.0),
                flight.Obb.PointAt(flight.Obb.HalfLenMeters, 0.0),
                widthM,
                baseElevM,
                topElevM,
                baseElevM,
                baseElevFt,
                projector,
                options);
            runs.Add(refRun);
            totalRisers = refRun.DesiredRisers;
        }
        else if (flight.Shape == VerticalFlightShape.Irregular ||
                 (flight.Shape == VerticalFlightShape.Straight && flight.Complex))
        {
            buildMode = StairBuildMode.FallbackSteppedDirectShape;
            AddWarn(
                "VI-ST-012",
                "verticalImport.warn.stairIrregularFallback",
                VerticalImportWarningSeverity.Warning,
                $"Stair '{flight.Id}' has irregular/complex geometry; planned as stepped DirectShape fallback.");
            StairRunPlan refRun = BuildStraightRun(
                0,
                flight.Obb.PointAt(-flight.Obb.HalfLenMeters, 0.0),
                flight.Obb.PointAt(flight.Obb.HalfLenMeters, 0.0),
                widthM,
                baseElevM,
                topElevM,
                baseElevM,
                baseElevFt,
                projector,
                options);
            runs.Add(refRun);
            totalRisers = refRun.DesiredRisers;
        }
        else if (flight.Shape == VerticalFlightShape.Straight)
        {
            StairRunPlan run = BuildStraightRun(
                0,
                flight.Obb.PointAt(-flight.Obb.HalfLenMeters, 0.0),
                flight.Obb.PointAt(flight.Obb.HalfLenMeters, 0.0),
                widthM,
                baseElevM,
                topElevM,
                baseElevM,
                baseElevFt,
                projector,
                options);
            runs.Add(run);
            totalRisers = run.DesiredRisers;

            if (flight.UpperBridgeSMeters > 0.05d)
            {
                StairLandingPlan? bridge = BuildUpperBridgeLanding(flight.Obb, flight.UpperBridgeSMeters, topElevM, baseElevM, baseElevFt, projector, options);
                if (bridge != null)
                {
                    landings.Add(bridge);
                }
            }

            if (run.FitsStairsTypeLimits)
            {
                buildMode = StairBuildMode.NativeStraightRuns;
            }
            else
            {
                buildMode = outlineRing != null && outlineRing.IsValid
                    ? StairBuildMode.FallbackSketchedRun
                    : StairBuildMode.FallbackSteppedDirectShape;
                AddWarn(
                    "VI-ST-013",
                    "verticalImport.warn.stairTightGeometryFallback",
                    VerticalImportWarningSeverity.Warning,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Straight stair '{0}' geometry ({1:0.00} m run, {2:0.00} m width, {3:0.00} m rise -> {4:0.000} m tread) does not fit native StairsType limits; using {5}.",
                        flight.Id, run.RunLengthMeters, run.WidthMeters, totalRiseM, run.RawTreadDepthMeters, buildMode));
            }
        }
        else if (flight.Shape == VerticalFlightShape.LShaped)
        {
            if (TryDecomposeLShaped(flight, baseElevM, topElevM, baseElevFt, projector, options, out List<StairRunPlan> lRuns, out StairLandingPlan? lLanding, out int lTotalRisers, out bool lFits, out string? lFailReason))
            {
                runs.AddRange(lRuns);
                if (lLanding != null)
                {
                    landings.Add(lLanding);
                }

                totalRisers = lTotalRisers;
                if (lFits)
                {
                    buildMode = StairBuildMode.NativeStraightRuns;
                }
                else
                {
                    buildMode = outlineRing != null && outlineRing.IsValid
                        ? StairBuildMode.FallbackSketchedRun
                        : StairBuildMode.FallbackSteppedDirectShape;
                    AddWarn(
                        "VI-ST-013",
                        "verticalImport.warn.stairTightGeometryFallback",
                        VerticalImportWarningSeverity.Warning,
                        $"L-shaped stair '{flight.Id}' runs do not fit native StairsType limits ({lFailReason}); using {buildMode}.");
                }
            }
            else
            {
                buildMode = StairBuildMode.FallbackSteppedDirectShape;
                AddWarn(
                    "VI-ST-014",
                    "verticalImport.warn.stairSpecMissingFallback",
                    VerticalImportWarningSeverity.Warning,
                    $"L-shaped stair '{flight.Id}' could not be decomposed ({lFailReason}); using stepped DirectShape fallback.");
            }
        }
        else // UTurn
        {
            if (TryDecomposeUTurn(flight, baseElevM, topElevM, baseElevFt, projector, options, out List<StairRunPlan> uRuns, out StairLandingPlan? uLanding, out int uTotalRisers, out bool uFits, out string? uFailReason))
            {
                runs.AddRange(uRuns);
                if (uLanding != null)
                {
                    landings.Add(uLanding);
                }

                totalRisers = uTotalRisers;
                if (uFits)
                {
                    buildMode = StairBuildMode.NativeStraightRuns;
                }
                else
                {
                    buildMode = outlineRing != null && outlineRing.IsValid
                        ? StairBuildMode.FallbackSketchedRun
                        : StairBuildMode.FallbackSteppedDirectShape;
                    AddWarn(
                        "VI-ST-013",
                        "verticalImport.warn.stairTightGeometryFallback",
                        VerticalImportWarningSeverity.Warning,
                        $"U-turn stair '{flight.Id}' runs do not fit native StairsType limits ({uFailReason}); using {buildMode}.");
                }
            }
            else
            {
                buildMode = StairBuildMode.FallbackSteppedDirectShape;
                AddWarn(
                    "VI-ST-014",
                    "verticalImport.warn.stairSpecMissingFallback",
                    VerticalImportWarningSeverity.Warning,
                    $"U-turn stair '{flight.Id}' could not be decomposed ({uFailReason}); using stepped DirectShape fallback.");
            }
        }

        string hash = ComputeStairContentHash(flight.Id, buildMode, options.DefaultStairTypeName, baseElevM, topElevM, totalRisers, runs, landings, outlineRing);
        VerticalImportMetadata metadata = BuildMetadata(
            flight.Id,
            flight.SourceUnitIds,
            flight.SourceRevitKeys,
            flight.Name,
            flight.BuildingKey,
            "stairs",
            string.Empty,
            normalizedDirection,
            string.Empty,
            hash);

        (VerticalImportElementAction action, string? existingUid) = ResolveIdempotentAction(flight.Id, hash, existingById, options);

        return new StairPlan(
            flight.Id,
            flight.Name,
            flight.Shape,
            buildMode,
            options.DefaultStairTypeName,
            baseLevelMatch,
            topLevelMatch,
            baseElevM,
            topElevM,
            baseElevFt,
            topElevFt,
            widthM,
            lengthM,
            totalRisers,
            Array.AsReadOnly(runs.ToArray()),
            Array.AsReadOnly(landings.ToArray()),
            outlineRing,
            flight.TopDownStub,
            flight.Complex,
            normalizedDirection,
            metadata,
            action,
            existingUid,
            Array.AsReadOnly(warningKeys.ToArray()),
            Array.AsReadOnly(warnings.ToArray()));
    }

    private static bool TryDecomposeLShaped(
        VerticalCirculationFlight flight,
        double baseElevM,
        double topElevM,
        double baseElevFt,
        VerticalImportCoordinateProjector projector,
        VerticalImportPlanOptions options,
        out List<StairRunPlan> runs,
        out StairLandingPlan? landing,
        out int totalRisers,
        out bool fitsLimits,
        out string? failReason)
    {
        runs = new List<StairRunPlan>();
        landing = null;
        totalRisers = 0;
        fitsLimits = false;
        failReason = null;

        VerticalCirculationLSpec? spec = flight.LSpec;
        if (spec is null)
        {
            failReason = "missing l_spec";
            return false;
        }

        if (spec.Len1Meters <= 1e-3 || spec.Len2Meters <= 1e-3 || spec.W1Meters <= 1e-3 || spec.W2Meters <= 1e-3)
        {
            failReason = "non-positive L-shaped leg dimensions";
            return false;
        }

        Vec2D u1 = spec.U1.Normalized();
        Vec2D u2 = spec.U2.Normalized();
        if (Math.Abs(Vec2D.Dot(u1, u2)) > 0.25d)
        {
            failReason = "non-orthogonal L-shaped leg axes";
            return false;
        }

        double totalRiseM = topElevM - baseElevM;
        (int r1, int r2, double riserHeight, bool pairFits) = SolveTwoRunRisers(totalRiseM, spec.Len1Meters, spec.Len2Meters, options);
        totalRisers = r1 + r2;
        double midElevM = baseElevM + (r1 * riserHeight);
        double midElevFt = baseElevFt + ((midElevM - baseElevM) * VerticalImportReferenceFrame.MetersToFeet);

        // Run 1 climbs along +u1 into corner landing from -w2/2 - len1 to -w2/2.
        Vec2D start1Enu = spec.CornerCenter + ((-0.5d * spec.W2Meters) - spec.Len1Meters) * u1;
        Vec2D end1Enu = spec.CornerCenter + (-0.5d * spec.W2Meters) * u1;

        // Run 2 climbs along +u2 out of corner landing from +w1/2 to +w1/2 + len2.
        Vec2D start2Enu = spec.CornerCenter + (0.5d * spec.W1Meters) * u2;
        Vec2D end2Enu = spec.CornerCenter + ((0.5d * spec.W1Meters) + spec.Len2Meters) * u2;

        StairRunPlan run1 = BuildStraightRunWithFixedRisers(0, start1Enu, end1Enu, spec.W1Meters, baseElevM, midElevM, baseElevM, baseElevFt, r1, projector, options);
        StairRunPlan run2 = BuildStraightRunWithFixedRisers(1, start2Enu, end2Enu, spec.W2Meters, midElevM, topElevM, baseElevM, baseElevFt, r2, projector, options);

        // Corner landing rectangle spanning [-w2/2, +w2/2] along u1 and [-w1/2, +w1/2] along u2.
        double hw2 = 0.5d * spec.W2Meters;
        double hw1 = 0.5d * spec.W1Meters;
        VerticalImportPoint2D[] landingCorners =
        {
            projector.ProjectEnu(spec.CornerCenter - (hw2 * u1) - (hw1 * u2)),
            projector.ProjectEnu(spec.CornerCenter + (hw2 * u1) - (hw1 * u2)),
            projector.ProjectEnu(spec.CornerCenter + (hw2 * u1) + (hw1 * u2)),
            projector.ProjectEnu(spec.CornerCenter - (hw2 * u1) + (hw1 * u2)),
        };

        VerticalImportRing? landingRing = BuildCleanedRing(landingCorners, projector, options.MinSegmentMeters);
        if (landingRing is null || !landingRing.IsValid)
        {
            failReason = "degenerate corner landing polygon";
            return false;
        }

        runs.Add(run1);
        runs.Add(run2);
        landing = new StairLandingPlan(
            0,
            midElevM,
            midElevFt,
            midElevM - baseElevM,
            landingRing,
            isUpperBridge: false);

        fitsLimits = pairFits && run1.FitsStairsTypeLimits && run2.FitsStairsTypeLimits;
        if (!fitsLimits)
        {
            failReason = string.Format(
                CultureInfo.InvariantCulture,
                "run1 tread={0:0.000}m w={1:0.00}m, run2 tread={2:0.000}m w={3:0.00}m",
                run1.RawTreadDepthMeters, run1.WidthMeters, run2.RawTreadDepthMeters, run2.WidthMeters);
        }

        return true;
    }

    private static bool TryDecomposeUTurn(
        VerticalCirculationFlight flight,
        double baseElevM,
        double topElevM,
        double baseElevFt,
        VerticalImportCoordinateProjector projector,
        VerticalImportPlanOptions options,
        out List<StairRunPlan> runs,
        out StairLandingPlan? landing,
        out int totalRisers,
        out bool fitsLimits,
        out string? failReason)
    {
        runs = new List<StairRunPlan>();
        landing = null;
        totalRisers = 0;
        fitsLimits = false;
        failReason = null;

        VerticalCirculationUSpec? spec = flight.USpec;
        if (spec is null)
        {
            failReason = "missing u_spec";
            return false;
        }

        VerticalCirculationObb obb = spec.Obb;
        double hu = obb.HalfLenMeters;
        double hv = obb.HalfWidthMeters;
        double sLanding = spec.SLandingStartMeters;
        double tLo = spec.TSlotLoMeters;
        double tHi = spec.TSlotHiMeters;

        double runLen = sLanding - (-hu);
        double landingDepth = hu - sLanding;
        double w1 = tLo - (-hv);
        double w2 = hv - tHi;

        if (runLen <= 1e-3 || landingDepth <= 0.15d || w1 <= 1e-3 || w2 <= 1e-3 || tHi < tLo - 1e-4)
        {
            failReason = "invalid U-turn leg or landing bounds";
            return false;
        }

        double totalRiseM = topElevM - baseElevM;
        (int r1, int r2, double riserHeight, bool pairFits) = SolveTwoRunRisers(totalRiseM, runLen, runLen, options);
        totalRisers = r1 + r2;
        double midElevM = baseElevM + (r1 * riserHeight);
        double midElevFt = baseElevFt + ((midElevM - baseElevM) * VerticalImportReferenceFrame.MetersToFeet);

        double t1Center = 0.5d * (-hv + tLo);
        double t2Center = 0.5d * (tHi + hv);

        // Run 1 climbs along +u on -v leg from s = -hu to s_landing_start.
        Vec2D start1Enu = obb.PointAt(-hu, t1Center);
        Vec2D end1Enu = obb.PointAt(sLanding, t1Center);

        // Run 2 returns along -u on +v leg from s = s_landing_start to -hu.
        Vec2D start2Enu = obb.PointAt(sLanding, t2Center);
        Vec2D end2Enu = obb.PointAt(-hu, t2Center);

        StairRunPlan run1 = BuildStraightRunWithFixedRisers(0, start1Enu, end1Enu, w1, baseElevM, midElevM, baseElevM, baseElevFt, r1, projector, options);
        StairRunPlan run2 = BuildStraightRunWithFixedRisers(1, start2Enu, end2Enu, w2, midElevM, topElevM, baseElevM, baseElevFt, r2, projector, options);

        // Mid-landing across s in [s_landing_start, +hu], t in [-hv, +hv].
        VerticalImportPoint2D[] landingCorners =
        {
            projector.ProjectEnu(obb.PointAt(sLanding, -hv)),
            projector.ProjectEnu(obb.PointAt(hu, -hv)),
            projector.ProjectEnu(obb.PointAt(hu, hv)),
            projector.ProjectEnu(obb.PointAt(sLanding, hv)),
        };

        VerticalImportRing? landingRing = BuildCleanedRing(landingCorners, projector, options.MinSegmentMeters);
        if (landingRing is null || !landingRing.IsValid)
        {
            failReason = "degenerate U-turn mid-landing polygon";
            return false;
        }

        runs.Add(run1);
        runs.Add(run2);
        landing = new StairLandingPlan(
            0,
            midElevM,
            midElevFt,
            midElevM - baseElevM,
            landingRing,
            isUpperBridge: false);

        fitsLimits = pairFits && run1.FitsStairsTypeLimits && run2.FitsStairsTypeLimits;
        if (!fitsLimits)
        {
            failReason = string.Format(
                CultureInfo.InvariantCulture,
                "run1 tread={0:0.000}m w={1:0.00}m, run2 tread={2:0.000}m w={3:0.00}m",
                run1.RawTreadDepthMeters, run1.WidthMeters, run2.RawTreadDepthMeters, run2.WidthMeters);
        }

        return true;
    }

    private static StairLandingPlan? BuildUpperBridgeLanding(
        VerticalCirculationObb obb,
        double bridgeLenM,
        double topElevM,
        double stairBaseElevM,
        double stairBaseElevFt,
        VerticalImportCoordinateProjector projector,
        VerticalImportPlanOptions options)
    {
        double s0 = obb.HalfLenMeters;
        double s1 = obb.HalfLenMeters + bridgeLenM;
        double hv = obb.HalfWidthMeters;
        VerticalImportPoint2D[] corners =
        {
            projector.ProjectEnu(obb.PointAt(s0, -hv)),
            projector.ProjectEnu(obb.PointAt(s1, -hv)),
            projector.ProjectEnu(obb.PointAt(s1, hv)),
            projector.ProjectEnu(obb.PointAt(s0, hv)),
        };

        VerticalImportRing? ring = BuildCleanedRing(corners, projector, options.MinSegmentMeters);
        if (ring is null || !ring.IsValid)
        {
            return null;
        }

        double topElevFt = stairBaseElevFt + ((topElevM - stairBaseElevM) * VerticalImportReferenceFrame.MetersToFeet);
        return new StairLandingPlan(
            0,
            topElevM,
            topElevFt,
            topElevM - stairBaseElevM,
            ring,
            isUpperBridge: true);
    }

    private static EscalatorPlacementPlan PlanEscalatorOrWalkway(
        VerticalCirculationFlight flight,
        bool isMovingWalkway,
        Dictionary<string, VerticalImportLevelMatch> matchByKanizuId,
        VerticalImportCoordinateProjector projector,
        VerticalImportPlanOptions options,
        Dictionary<string, VerticalImportLinkElement> existingById,
        List<VerticalImportWarning> globalWarnings)
    {
        List<string> warningKeys = new();
        List<string> warnings = new();

        void AddWarn(string code, string key, VerticalImportWarningSeverity severity, string message)
        {
            warningKeys.Add(key);
            warnings.Add(message);
            globalWarnings.Add(new VerticalImportWarning(code, key, flight.Id, severity, message));
        }

        string familyName = isMovingWalkway ? options.MovingWalkwayFamilyName : options.EscalatorFamilyName;
        string gisKind = isMovingWalkway ? "moving_walkway" : "escalator";
        string gisCategory = isMovingWalkway ? VerticalCirculation.MovingWalkwayCategory : VerticalCirculation.EscalatorCategory;

        matchByKanizuId.TryGetValue(flight.LowerLevelId, out VerticalImportLevelMatch? lowerMatch);
        VerticalImportLevelMatch? upperMatch = null;
        if (!string.IsNullOrWhiteSpace(flight.UpperLevelId))
        {
            matchByKanizuId.TryGetValue(flight.UpperLevelId!, out upperMatch);
        }

        // For an unpaired top-down stub escalator, lower_level_id holds the top-floor host level at z1_m.
        bool isTopDownStub = !isMovingWalkway && flight.TopDownStub;
        VerticalImportLevelMatch? baseMatch = isTopDownStub ? null : lowerMatch;
        VerticalImportLevelMatch? topMatch = isTopDownStub ? lowerMatch : upperMatch;

        double sourceRiseM = Math.Max(0.0d, flight.Z1Meters - flight.Z0Meters);
        double baseElevM;
        double topElevM;
        double baseElevFt;
        double topElevFt;

        if (isTopDownStub)
        {
            if (topMatch != null && topMatch.IsMatched)
            {
                topElevM = topMatch.TargetLevel!.ElevationMeters;
                topElevFt = topMatch.TargetLevel!.ElevationFeet;
                baseElevM = topElevM - sourceRiseM;
                baseElevFt = topElevFt - (sourceRiseM * VerticalImportReferenceFrame.MetersToFeet);
            }
            else
            {
                topElevM = flight.Z1Meters;
                baseElevM = topElevM - sourceRiseM;
                topElevFt = projector.ToLocalElevationFeet(topElevM);
                baseElevFt = topElevFt - (sourceRiseM * VerticalImportReferenceFrame.MetersToFeet);
            }
        }
        else if (baseMatch != null && baseMatch.IsMatched &&
                 topMatch != null && topMatch.IsMatched)
        {
            baseElevM = baseMatch.TargetLevel!.ElevationMeters;
            baseElevFt = baseMatch.TargetLevel!.ElevationFeet;
            topElevM = topMatch.TargetLevel!.ElevationMeters;
            topElevFt = topMatch.TargetLevel!.ElevationFeet;
        }
        else if (baseMatch != null && baseMatch.IsMatched)
        {
            baseElevM = baseMatch.TargetLevel!.ElevationMeters;
            baseElevFt = baseMatch.TargetLevel!.ElevationFeet;
            double deltaM = isMovingWalkway ? 0.0d : sourceRiseM;
            topElevM = baseElevM + deltaM;
            topElevFt = baseElevFt + (deltaM * VerticalImportReferenceFrame.MetersToFeet);
        }
        else
        {
            baseElevM = flight.Z0Meters;
            topElevM = isMovingWalkway ? baseElevM : flight.Z1Meters;
            baseElevFt = projector.ToLocalElevationFeet(baseElevM);
            topElevFt = baseElevFt + ((topElevM - baseElevM) * VerticalImportReferenceFrame.MetersToFeet);
        }

        double riseM = Math.Max(0.0d, topElevM - baseElevM);
        double heightM = isMovingWalkway
            ? DefaultMovingWalkwayHeightMeters
            : (riseM > 0.1d ? riseM : DefaultEscalatorFallbackRiseMeters);

        double widthM = Math.Max(0.1d, flight.Obb.TotalWidthMeters);
        double lengthM = Math.Max(0.1d, flight.Obb.TotalLengthMeters);

        // Starter Kit KNZ_CIRC_Escalator & KNZ_CIRC_MovingWalkway local geometry:
        // origin (0,0,0) at lower-right corner, +X = width (-v_axis), +Y = run/climb (+u_axis).
        Vec2D originEnu = flight.Obb.CenterXy
            - (flight.Obb.HalfLenMeters * flight.Obb.UAxis)
            + (flight.Obb.HalfWidthMeters * flight.Obb.VAxis);

        VerticalImportPoint2D center = projector.ProjectPreferWgs84(flight.Obb.CenterXy, flight.Obb.CenterWgs84);
        VerticalImportPoint2D placementOrigin = projector.ProjectEnu(originEnu);
        Vec2D uLocal = projector.EnuDirectionToLocalUnit(flight.Obb.CenterXy, flight.Obb.UAxis);
        double familyRotationRad = VerticalImportCoordinateProjector.ComputeFamilyRotationRadiansForLocalY(uLocal);
        double climbYawRad = VerticalImportCoordinateProjector.ComputeYawRadians(uLocal);

        string direction = NormalizeDirection(flight.Direction);
        if (direction.Length == 0)
        {
            AddWarn(
                "VI-ESC-001",
                "verticalImport.warn.escalatorDirectionUnknown",
                VerticalImportWarningSeverity.Info,
                $"{(isMovingWalkway ? "Moving walkway" : "Escalator")} '{flight.Id}' has unknown travel direction; gis_direction left blank.");
        }

        VerticalImportRing? outlineRing = BuildCleanedRing(
            projector.ProjectRing(flight.OutlineRingXy, flight.OutlineRingWgs84),
            projector,
            options.MinSegmentMeters) ?? BuildObbRing(flight.Obb, projector, options.MinSegmentMeters);

        Dictionary<string, double> dimsMm = new(StringComparer.Ordinal)
        {
            ["Width"] = Math.Round(widthM * 1000.0d, 1),
            ["Length"] = Math.Round(lengthM * 1000.0d, 1),
            ["Height"] = Math.Round(heightM * 1000.0d, 1),
        };
        if (!isMovingWalkway)
        {
            dimsMm["Rise"] = Math.Round(riseM * 1000.0d, 1);
        }

        string hash = ComputeHash(
            gisCategory, flight.Id, familyName, placementOrigin.EastingMeters, placementOrigin.NorthingMeters,
            familyRotationRad, widthM, lengthM, riseM, baseElevM, direction, isTopDownStub);

        VerticalImportMetadata metadata = BuildMetadata(
            flight.Id,
            flight.SourceUnitIds,
            flight.SourceRevitKeys,
            flight.Name,
            flight.BuildingKey,
            gisCategory,
            gisKind,
            direction,
            string.Empty,
            hash);

        bool enabled = isMovingWalkway ? options.IncludeMovingWalkways : options.IncludeEscalators;
        VerticalImportElementAction action;
        string? existingUid = null;

        if (!enabled)
        {
            action = VerticalImportElementAction.SkipDisabled;
        }
        else if (isTopDownStub)
        {
            if (topMatch is null || !topMatch.IsMatched)
            {
                action = VerticalImportElementAction.SkipUnmatchedLevel;
                AddWarn(
                    "VI-ESC-002",
                    "verticalImport.warn.escalatorBaseLevelUnmatched",
                    VerticalImportWarningSeverity.Warning,
                    $"Escalator '{flight.Id}' skipped because top host level '{flight.LowerLevelId}' is unmatched.");
            }
            else
            {
                AddWarn(
                    "VI-ESC-003",
                    "verticalImport.warn.escalatorUpperLevelUnmatched",
                    VerticalImportWarningSeverity.Warning,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Escalator '{0}' is a top-down stub anchored at top level '{1}'; using source rise {2:0.00} m.",
                        flight.Id, topMatch.TargetLevel!.Name, riseM));
                (action, existingUid) = ResolveIdempotentAction(flight.Id, hash, existingById, options);
            }
        }
        else if (baseMatch is null || !baseMatch.IsMatched)
        {
            action = VerticalImportElementAction.SkipUnmatchedLevel;
            AddWarn(
                "VI-ESC-002",
                "verticalImport.warn.escalatorBaseLevelUnmatched",
                VerticalImportWarningSeverity.Warning,
                $"{(isMovingWalkway ? "Moving walkway" : "Escalator")} '{flight.Id}' skipped because lower level '{flight.LowerLevelId}' is unmatched.");
        }
        else
        {
            if (!isMovingWalkway && (topMatch is null || !topMatch.IsMatched))
            {
                AddWarn(
                    "VI-ESC-003",
                    "verticalImport.warn.escalatorUpperLevelUnmatched",
                    VerticalImportWarningSeverity.Warning,
                    $"Escalator '{flight.Id}' upper level '{flight.UpperLevelId ?? "none"}' is unmatched; using source rise {riseM:0.00} m.");
            }

            (action, existingUid) = ResolveIdempotentAction(flight.Id, hash, existingById, options);
        }

        return new EscalatorPlacementPlan(
            flight.Id,
            flight.Name,
            isMovingWalkway,
            familyName,
            familyName,
            baseMatch,
            topMatch,
            placementOrigin,
            center,
            familyRotationRad,
            climbYawRad,
            widthM,
            lengthM,
            riseM,
            heightM,
            baseElevM,
            topElevM,
            baseElevFt,
            topElevFt,
            direction,
            outlineRing,
            new ReadOnlyDictionary<string, double>(dimsMm),
            metadata,
            action,
            existingUid,
            Array.AsReadOnly(warningKeys.ToArray()),
            Array.AsReadOnly(warnings.ToArray()),
            topDownStub: isTopDownStub);
    }

    private static ElevatorShaftPlan PlanElevator(
        VerticalCirculationShaft shaft,
        Dictionary<string, VerticalImportLevelMatch> matchByKanizuId,
        IReadOnlyList<VerticalImportTargetLevel> targetLevels,
        VerticalImportCoordinateProjector projector,
        VerticalImportPlanOptions options,
        Dictionary<string, VerticalImportLinkElement> existingById,
        List<VerticalImportWarning> globalWarnings)
    {
        List<string> warningKeys = new();
        List<string> warnings = new();

        void AddWarn(string code, string key, VerticalImportWarningSeverity severity, string message)
        {
            warningKeys.Add(key);
            warnings.Add(message);
            globalWarnings.Add(new VerticalImportWarning(code, key, shaft.Id, severity, message));
        }

        string familyName = options.ElevatorFamilyName;

        // Starter Kit KNZ_CIRC_Elevator local geometry:
        // door portal sits on the -Y face (y=8..128), rear glazing on +Y (y=1940).
        // Therefore family local +Y = -doorFacing, local +X = (backDir.Y, -backDir.X).
        Vec2D? primaryDoorEnu = shaft.DoorFacingXy.HasValue && shaft.DoorFacingXy.Value.Length > 1e-6
            ? shaft.DoorFacingXy.Value.Normalized()
            : (Vec2D?)null;
        Vec2D backDirEnu = primaryDoorEnu.HasValue
            ? new Vec2D(-primaryDoorEnu.Value.X, -primaryDoorEnu.Value.Y)
            : shaft.Obb.UAxis.Normalized();

        ComputeElevatorPose(
            shaft.Obb,
            backDirEnu,
            projector,
            out VerticalImportPoint2D placementOrigin,
            out double familyRotationRad,
            out double widthM,
            out double depthM);

        VerticalImportPoint2D center = projector.ProjectPreferWgs84(shaft.Obb.CenterXy, shaft.Obb.CenterWgs84);
        Vec2D? doorFacingLocal = primaryDoorEnu.HasValue
            ? projector.EnuDirectionToLocalUnit(shaft.Obb.CenterXy, primaryDoorEnu.Value)
            : (Vec2D?)null;

        Dictionary<string, Vec2D> stopDoorByLevelId = new(StringComparer.Ordinal);
        foreach (VerticalCirculationStopDoor sd in shaft.StopDoors)
        {
            if (sd.DoorFacingXy.Length > 1e-6 && !stopDoorByLevelId.ContainsKey(sd.LevelId))
            {
                stopDoorByLevelId[sd.LevelId] = sd.DoorFacingXy.Normalized();
            }
        }

        List<ElevatorStopPlan> matchedStops = new();
        foreach (string stopLevelId in shaft.StopLevelIds)
        {
            if (!matchByKanizuId.TryGetValue(stopLevelId, out VerticalImportLevelMatch? stopMatch) || !stopMatch.IsMatched)
            {
                AddWarn(
                    "VI-EV-001",
                    "verticalImport.warn.elevatorStopLevelUnmatched",
                    VerticalImportWarningSeverity.Warning,
                    $"Elevator '{shaft.Id}' stop level '{stopLevelId}' could not be matched to a Revit level.");
                continue;
            }

            Vec2D? stopDoorEnu = stopDoorByLevelId.TryGetValue(stopLevelId, out Vec2D explicitDoor)
                ? explicitDoor
                : primaryDoorEnu;
            Vec2D stopBackEnu = stopDoorEnu.HasValue
                ? new Vec2D(-stopDoorEnu.Value.X, -stopDoorEnu.Value.Y)
                : backDirEnu;
            ComputeElevatorPose(
                shaft.Obb,
                stopBackEnu,
                projector,
                out VerticalImportPoint2D stopOrigin,
                out double stopRotRad,
                out _,
                out _);
            Vec2D? stopDoorLocal = stopDoorEnu.HasValue
                ? projector.EnuDirectionToLocalUnit(shaft.Obb.CenterXy, stopDoorEnu.Value)
                : (Vec2D?)null;

            matchedStops.Add(new ElevatorStopPlan(
                stopLevelId,
                stopMatch,
                stopMatch.TargetLevel!.ElevationMeters,
                stopMatch.TargetLevel!.ElevationFeet,
                stopDoorLocal,
                stopRotRad,
                stopOrigin));
        }

        matchedStops = matchedStops
            .OrderBy(s => s.ElevationMeters)
            .ThenBy(s => s.KanizuLevelId, StringComparer.Ordinal)
            .ToList();

        VerticalImportLevelMatch? baseMatch = matchedStops.Count > 0 ? matchedStops[0].LevelMatch : null;
        VerticalImportLevelMatch? topMatch = matchedStops.Count > 0 ? matchedStops[matchedStops.Count - 1].LevelMatch : null;

        double baseElevM;
        double topElevM;
        double baseElevFt;
        double topElevFt;
        if (baseMatch != null && baseMatch.IsMatched && topMatch != null && topMatch.IsMatched)
        {
            baseElevM = baseMatch.TargetLevel!.ElevationMeters;
            baseElevFt = baseMatch.TargetLevel!.ElevationFeet;
            topElevM = topMatch.TargetLevel!.ElevationMeters;
            topElevFt = topMatch.TargetLevel!.ElevationFeet;
        }
        else if (baseMatch != null && baseMatch.IsMatched)
        {
            baseElevM = baseMatch.TargetLevel!.ElevationMeters;
            baseElevFt = baseMatch.TargetLevel!.ElevationFeet;
            double spanM = Math.Max(0.0d, shaft.MaxZMeters - shaft.MinZMeters);
            topElevM = baseElevM + spanM;
            topElevFt = baseElevFt + (spanM * VerticalImportReferenceFrame.MetersToFeet);
        }
        else
        {
            baseElevM = shaft.MinZMeters;
            topElevM = shaft.MaxZMeters;
            baseElevFt = projector.ToLocalElevationFeet(baseElevM);
            topElevFt = baseElevFt + ((topElevM - baseElevM) * VerticalImportReferenceFrame.MetersToFeet);
        }
        // Include full car headroom above the highest stop so FloorPlanExport's ElevatorCar.StopsAt(topElevM)
        // (which checks Top - MinimumCarHeightMeters >= levelElevation) round-trips cleanly.
        double heightM = Math.Max(DefaultElevatorMinHeightMeters, Math.Max(0.0d, topElevM - baseElevM) + DefaultElevatorMinHeightMeters);

        string? stopList = BuildLevelsServedValue(shaft.Id, matchedStops, targetLevels, AddWarn);
        string levelsServed = stopList ?? string.Empty;

        if (matchedStops.Count == 1)
        {
            AddWarn(
                "VI-EV-002",
                "verticalImport.warn.elevatorSingleStop",
                VerticalImportWarningSeverity.Warning,
                $"Elevator '{shaft.Id}' only matched a single stop level ('{matchedStops[0].LevelMatch.TargetLevel!.Name}').");
        }

        VerticalImportRing? outlineRing = BuildCleanedRing(
            projector.ProjectRing(shaft.OutlineRingXy, shaft.OutlineRingWgs84),
            projector,
            options.MinSegmentMeters) ?? BuildObbRing(shaft.Obb, projector, options.MinSegmentMeters);

        Dictionary<string, double> dimsMm = new(StringComparer.Ordinal)
        {
            ["Width"] = Math.Round(widthM * 1000.0d, 1),
            ["Depth"] = Math.Round(depthM * 1000.0d, 1),
            ["Height"] = Math.Round(heightM * 1000.0d, 1),
        };

        string hash = ComputeHash(
            VerticalCirculation.ElevatorCategory, shaft.Id, familyName,
            placementOrigin.EastingMeters, placementOrigin.NorthingMeters,
            familyRotationRad, widthM, depthM, heightM, levelsServed);

        VerticalImportMetadata metadata = BuildMetadata(
            shaft.Id,
            shaft.SourceUnitIds,
            shaft.SourceRevitKeys,
            shaft.Name,
            shaft.BuildingKey,
            VerticalCirculation.ElevatorCategory,
            "elevator",
            string.Empty,
            levelsServed,
            hash);

        VerticalImportElementAction action;
        string? existingUid = null;
        if (!options.IncludeElevators)
        {
            action = VerticalImportElementAction.SkipDisabled;
        }
        else if (matchedStops.Count == 0)
        {
            action = VerticalImportElementAction.SkipUnmatchedLevel;
            AddWarn(
                "VI-EV-003",
                "verticalImport.warn.elevatorNoMatchedStops",
                VerticalImportWarningSeverity.Warning,
                $"Elevator '{shaft.Id}' skipped because none of its stop levels matched any Revit level.");
        }
        else if (stopList == null)
        {
            // An empty parameter would serve every level spanned by the car.
            action = VerticalImportElementAction.SkipInvalid;
        }
        else
        {
            (action, existingUid) = ResolveIdempotentAction(shaft.Id, hash, existingById, options);
        }

        return new ElevatorShaftPlan(
            shaft.Id,
            shaft.Name,
            familyName,
            familyName,
            baseMatch,
            topMatch,
            Array.AsReadOnly(matchedStops.ToArray()),
            levelsServed,
            placementOrigin,
            center,
            familyRotationRad,
            doorFacingLocal,
            widthM,
            depthM,
            heightM,
            baseElevM,
            topElevM,
            baseElevFt,
            topElevFt,
            outlineRing,
            new ReadOnlyDictionary<string, double>(dimsMm),
            metadata,
            action,
            existingUid,
            Array.AsReadOnly(warningKeys.ToArray()),
            Array.AsReadOnly(warnings.ToArray()));
    }

    private static string? BuildLevelsServedValue(
        string shaftId,
        IReadOnlyList<ElevatorStopPlan> matchedStops,
        IReadOnlyList<VerticalImportTargetLevel> targetLevels,
        Action<string, string, VerticalImportWarningSeverity, string> addWarn)
    {
        List<VerticalImportTargetLevel> uniqueTargets = new();
        HashSet<long> seenTargetIds = new();
        foreach (VerticalImportTargetLevel target in targetLevels)
        {
            if (seenTargetIds.Add(target.ElementId))
            {
                uniqueTargets.Add(target);
            }
        }

        List<string> tokens = new();
        HashSet<long> seenStopTargetIds = new();
        HashSet<string> seenTokens = new(StringComparer.OrdinalIgnoreCase);
        foreach (ElevatorStopPlan stop in matchedStops)
        {
            VerticalImportTargetLevel target = stop.LevelMatch.TargetLevel!;
            if (!seenStopTargetIds.Add(target.ElementId))
            {
                continue;
            }

            string shortCandidate = (target.ShortName ?? string.Empty).Trim();
            string fullCandidate = (target.Name ?? string.Empty).Trim();
            string chosen;
            if (shortCandidate.Length > 0 && IsUniqueLevelsServedToken(shortCandidate, target, uniqueTargets))
            {
                chosen = shortCandidate;
            }
            else if (fullCandidate.Length > 0 && IsUniqueLevelsServedToken(fullCandidate, target, uniqueTargets))
            {
                chosen = fullCandidate;
            }
            else
            {
                // Retain a single ambiguous token for the exporter's diagnostics. Splitting
                // a level name here could turn one stop into several unrelated floors.
                chosen = IsSingleLevelToken(fullCandidate) ? fullCandidate : shortCandidate;
                if (!IsSingleLevelToken(chosen))
                {
                    addWarn(
                        "VI-EV-005",
                        "verticalImport.warn.elevatorStopLevelTokenInvalid",
                        VerticalImportWarningSeverity.Warning,
                        $"Elevator '{shaftId}' skipped because level '{target.Name}' needs a name or short name without a list separator.");
                    return null;
                }

                addWarn(
                    "VI-EV-004",
                    "verticalImport.warn.elevatorStopLevelTokenAmbiguous",
                    VerticalImportWarningSeverity.Warning,
                    $"Elevator '{shaftId}' stop level '{(fullCandidate.Length > 0 ? fullCandidate : shortCandidate)}' has neither a unique short name nor a unique full name across Revit levels; gis_levels_served may be rejected on export.");
            }

            if (chosen.Length > 0 && seenTokens.Add(chosen))
            {
                tokens.Add(chosen);
            }
        }

        return string.Join(",", tokens);
    }

    private static bool TargetLevelAnswers(VerticalImportTargetLevel level, string token)
    {
        string trimmed = (token ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        return string.Equals((level.Name ?? string.Empty).Trim(), trimmed, StringComparison.OrdinalIgnoreCase) ||
               (!string.IsNullOrWhiteSpace(level.ShortName) &&
                string.Equals(level.ShortName!.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsSingleLevelToken(string candidate) =>
        !string.IsNullOrWhiteSpace(candidate) && !VerticalCirculation.ContainsLevelListSeparator(candidate);

    private static bool IsUniqueLevelsServedToken(
        string candidate,
        VerticalImportTargetLevel target,
        IReadOnlyList<VerticalImportTargetLevel> uniqueTargets)
    {
        if (!IsSingleLevelToken(candidate))
        {
            return false;
        }

        int matchCount = 0;
        bool matchedSelf = false;
        foreach (VerticalImportTargetLevel level in uniqueTargets)
        {
            if (TargetLevelAnswers(level, candidate))
            {
                matchCount++;
                if (level.ElementId == target.ElementId)
                {
                    matchedSelf = true;
                }
            }
        }

        return matchedSelf && matchCount == 1;
    }

    private static void ComputeElevatorPose(
        VerticalCirculationObb obb,
        Vec2D backDirEnu,
        VerticalImportCoordinateProjector projector,
        out VerticalImportPoint2D placementOrigin,
        out double familyRotationRad,
        out double widthM,
        out double depthM)
    {
        Vec2D back = backDirEnu.Normalized();
        Vec2D right = new(back.Y, -back.X);

        depthM = Math.Max(0.1d, 2.0d * ((Math.Abs(Vec2D.Dot(obb.UAxis, back)) * obb.HalfLenMeters) + (Math.Abs(Vec2D.Dot(obb.VAxis, back)) * obb.HalfWidthMeters)));
        widthM = Math.Max(0.1d, 2.0d * ((Math.Abs(Vec2D.Dot(obb.UAxis, right)) * obb.HalfLenMeters) + (Math.Abs(Vec2D.Dot(obb.VAxis, right)) * obb.HalfWidthMeters)));

        Vec2D originEnu = obb.CenterXy - (0.5d * depthM * back) - (0.5d * widthM * right);
        placementOrigin = projector.ProjectEnu(originEnu);

        Vec2D backLocal = projector.EnuDirectionToLocalUnit(obb.CenterXy, back);
        familyRotationRad = VerticalImportCoordinateProjector.ComputeFamilyRotationRadiansForLocalY(backLocal);
    }

    private static StairwellVoidPlan PlanVoid(
        VerticalCirculationVoid voidOpening,
        Dictionary<string, VerticalImportLevelMatch> matchByKanizuId,
        VerticalImportCoordinateProjector projector,
        VerticalImportPlanOptions options,
        VerticalImportLinkFile? existingLinkFile,
        List<VerticalImportWarning> globalWarnings)
    {
        List<string> warningKeys = new();
        List<string> warnings = new();

        void AddWarn(string code, string key, VerticalImportWarningSeverity severity, string message)
        {
            warningKeys.Add(key);
            warnings.Add(message);
            globalWarnings.Add(new VerticalImportWarning(code, key, voidOpening.Id, severity, message));
        }

        matchByKanizuId.TryGetValue(voidOpening.LevelId, out VerticalImportLevelMatch? levelMatch);
        double elevM = levelMatch != null && levelMatch.IsMatched
            ? levelMatch.TargetLevel!.ElevationMeters
            : (levelMatch?.KanizuLevel.ZMeters ?? 0.0d);
        double elevFt = levelMatch?.TargetLevel?.ElevationFeet ?? projector.ToLocalElevationFeet(elevM);

        VerticalImportRing? ring = BuildCleanedRing(
            projector.ProjectRing(voidOpening.RingXy, voidOpening.RingWgs84),
            projector,
            options.MinSegmentMeters);

        double areaM2 = ring != null ? ring.AreaSquareMeters : 0.0d;
        string hash = ComputeRingContentHash("void", voidOpening.Id, voidOpening.LevelId, elevM, ring);

        VerticalImportElementAction action;
        string? existingUid = null;

        if (!options.IncludeVoidCutouts)
        {
            action = VerticalImportElementAction.SkipDisabled;
        }
        else if (levelMatch is null || !levelMatch.IsMatched)
        {
            action = VerticalImportElementAction.SkipUnmatchedLevel;
            AddWarn(
                "VI-VOID-001",
                "verticalImport.warn.voidLevelUnmatched",
                VerticalImportWarningSeverity.Warning,
                $"Void cutout '{voidOpening.Id}' skipped because level '{voidOpening.LevelId}' is unmatched.");
        }
        else if (ring is null || !ring.IsValid)
        {
            action = VerticalImportElementAction.SkipInvalid;
            AddWarn(
                "VI-VOID-002",
                "verticalImport.warn.voidDegenerate",
                VerticalImportWarningSeverity.Warning,
                $"Void cutout '{voidOpening.Id}' skipped because its boundary ring is degenerate.");
        }
        else if (areaM2 < options.MinVoidAreaSquareMeters)
        {
            action = VerticalImportElementAction.SkipInvalid;
            AddWarn(
                "VI-VOID-003",
                "verticalImport.warn.voidBelowMinArea",
                VerticalImportWarningSeverity.Info,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Void cutout '{0}' skipped because its area ({1:0.000} m2) is below the minimum ({2:0.00} m2).",
                    voidOpening.Id, areaM2, options.MinVoidAreaSquareMeters));
        }
        else
        {
            (action, existingUid) = ResolveVoidIdempotentAction(voidOpening.Id, hash, existingLinkFile, options);
        }

        return new StairwellVoidPlan(
            voidOpening.Id,
            voidOpening.Reason,
            levelMatch,
            elevM,
            elevFt,
            ring,
            areaM2,
            voidOpening.SourceUnitId,
            voidOpening.SourceFlightId,
            voidOpening.SourceShaftId,
            hash,
            action,
            existingUid,
            Array.AsReadOnly(warningKeys.ToArray()),
            Array.AsReadOnly(warnings.ToArray()));
    }

    private static StairRunPlan BuildStraightRun(
        int runIndex,
        Vec2D startEnu,
        Vec2D endEnu,
        double widthMeters,
        double runBaseElevM,
        double runTopElevM,
        double stairBaseElevM,
        double stairBaseElevFt,
        VerticalImportCoordinateProjector projector,
        VerticalImportPlanOptions options)
    {
        double rise = Math.Max(0.0d, runTopElevM - runBaseElevM);
        double runLen = (endEnu - startEnu).Length;
        int risers = SolveRunRiserCount(rise, runLen, options);
        return BuildStraightRunWithFixedRisers(runIndex, startEnu, endEnu, widthMeters, runBaseElevM, runTopElevM, stairBaseElevM, stairBaseElevFt, risers, projector, options);
    }

    private static StairRunPlan BuildStraightRunWithFixedRisers(
        int runIndex,
        Vec2D startEnu,
        Vec2D endEnu,
        double widthMeters,
        double runBaseElevM,
        double runTopElevM,
        double stairBaseElevM,
        double stairBaseElevFt,
        int desiredRisers,
        VerticalImportCoordinateProjector projector,
        VerticalImportPlanOptions options)
    {
        VerticalImportPoint2D start = projector.ProjectEnu(startEnu);
        VerticalImportPoint2D end = projector.ProjectEnu(endEnu);
        double runLenM = start.DistanceMetersTo(end);
        double riseM = Math.Max(0.0d, runTopElevM - runBaseElevM);
        int risers = Math.Max(1, desiredRisers);
        int treads = Math.Max(1, risers - 1);

        double actualRiserHeightM = riseM / risers;
        double rawTreadDepthM = runLenM / treads;
        double actualTreadDepthM = Clamp(rawTreadDepthM, options.MinTreadDepthMeters, options.MaxTreadDepthMeters);

        bool fits =
            widthMeters >= options.MinRunWidthMeters - 1e-6 &&
            runLenM >= options.MinRunLengthMeters - 1e-6 &&
            actualRiserHeightM <= options.MaxRiserHeightMeters + 1e-6 &&
            actualRiserHeightM >= options.MinRiserHeightMeters * 0.5d &&
            rawTreadDepthM >= options.MinTreadDepthMeters - 1e-4;

        Vec2D dirLocal = new Vec2D(end.XFeet - start.XFeet, end.YFeet - start.YFeet).Normalized();
        double runBaseElevFt = stairBaseElevFt + ((runBaseElevM - stairBaseElevM) * VerticalImportReferenceFrame.MetersToFeet);
        double runTopElevFt = stairBaseElevFt + ((runTopElevM - stairBaseElevM) * VerticalImportReferenceFrame.MetersToFeet);

        return new StairRunPlan(
            runIndex,
            start,
            end,
            runLenM,
            widthMeters,
            runBaseElevM,
            runTopElevM,
            runBaseElevFt,
            runTopElevFt,
            runBaseElevM - stairBaseElevM,
            runTopElevM - stairBaseElevM,
            risers,
            actualRiserHeightM,
            actualTreadDepthM,
            rawTreadDepthM,
            fits,
            dirLocal);
    }

    private static int SolveIdealRiserCount(double riseMeters, VerticalImportPlanOptions options)
    {
        if (riseMeters <= 1e-6)
        {
            return 1;
        }

        int minRisers = Math.Max(2, (int)Math.Ceiling((riseMeters / options.MaxRiserHeightMeters) - 1e-9));
        int maxRisers = Math.Max(minRisers, (int)Math.Floor((riseMeters / options.MinRiserHeightMeters) + 1e-9));
        int ideal = (int)Math.Round(riseMeters / options.PreferredRiserHeightMeters);
        return ClampInt(ideal, minRisers, maxRisers);
    }

    private static int SolveRunRiserCount(double riseMeters, double runLengthMeters, VerticalImportPlanOptions options)
    {
        if (riseMeters <= 1e-6)
        {
            return 1;
        }

        int minRisers = Math.Max(2, (int)Math.Ceiling((riseMeters / options.MaxRiserHeightMeters) - 1e-9));
        int maxRisers = Math.Max(minRisers, (int)Math.Floor((riseMeters / options.MinRiserHeightMeters) + 1e-9));
        int ideal = ClampInt((int)Math.Round(riseMeters / options.PreferredRiserHeightMeters), minRisers, maxRisers);

        int bestRisers = ideal;
        double bestScore = double.PositiveInfinity;

        for (int n = minRisers; n <= maxRisers; n++)
        {
            int treads = Math.Max(1, n - 1);
            double treadDepth = runLengthMeters / treads;
            double riserHeight = riseMeters / n;

            bool treadInRange = treadDepth >= options.MinTreadDepthMeters - 1e-4 && treadDepth <= options.MaxTreadDepthMeters + 1e-4;
            bool treadMinOk = treadDepth >= options.MinTreadDepthMeters - 1e-4;

            double penalty = 0.0d;
            if (!treadMinOk)
            {
                penalty += 100.0d + ((options.MinTreadDepthMeters - treadDepth) * 100.0d);
            }
            else if (!treadInRange)
            {
                penalty += 10.0d + ((treadDepth - options.MaxTreadDepthMeters) * 10.0d);
            }

            double score = penalty + Math.Abs(riserHeight - options.PreferredRiserHeightMeters);
            if (score < bestScore)
            {
                bestScore = score;
                bestRisers = n;
            }
        }

        return bestRisers;
    }

    private static (int Run1Risers, int Run2Risers, double RiserHeight, bool FitsBoth) SolveTwoRunRisers(
        double totalRiseMeters,
        double len1Meters,
        double len2Meters,
        VerticalImportPlanOptions options)
    {
        int minTotal = Math.Max(2, (int)Math.Ceiling((totalRiseMeters / options.MaxRiserHeightMeters) - 1e-9));
        int maxTotal = Math.Max(minTotal, (int)Math.Floor((totalRiseMeters / options.MinRiserHeightMeters) + 1e-9));
        double ratio1 = (len1Meters + len2Meters) > 1e-6 ? len1Meters / (len1Meters + len2Meters) : 0.5d;

        int bestR1 = Math.Max(1, minTotal / 2);
        int bestR2 = Math.Max(1, minTotal - bestR1);
        double bestScore = double.PositiveInfinity;
        bool bestFits = false;

        for (int total = minTotal; total <= maxTotal; total++)
        {
            double riserH = totalRiseMeters / total;
            int nominalR1 = ClampInt((int)Math.Round(total * ratio1), 1, total - 1);
            int loR1 = Math.Max(1, nominalR1 - 2);
            int hiR1 = Math.Min(total - 1, nominalR1 + 2);

            for (int r1 = loR1; r1 <= hiR1; r1++)
            {
                int r2 = total - r1;
                double d1 = len1Meters / Math.Max(1, r1 - 1);
                double d2 = len2Meters / Math.Max(1, r2 - 1);
                bool fits = d1 >= options.MinTreadDepthMeters - 1e-4 && d2 >= options.MinTreadDepthMeters - 1e-4;

                double penalty = 0.0d;
                if (d1 < options.MinTreadDepthMeters - 1e-4)
                {
                    penalty += 100.0d + ((options.MinTreadDepthMeters - d1) * 100.0d);
                }

                if (d2 < options.MinTreadDepthMeters - 1e-4)
                {
                    penalty += 100.0d + ((options.MinTreadDepthMeters - d2) * 100.0d);
                }

                if (d1 > options.MaxTreadDepthMeters + 1e-4)
                {
                    penalty += 5.0d + (d1 - options.MaxTreadDepthMeters);
                }

                if (d2 > options.MaxTreadDepthMeters + 1e-4)
                {
                    penalty += 5.0d + (d2 - options.MaxTreadDepthMeters);
                }

                double balancePenalty = Math.Abs(r1 - (total * ratio1)) * 0.05d;
                double score = penalty + Math.Abs(riserH - options.PreferredRiserHeightMeters) + balancePenalty;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestR1 = r1;
                    bestR2 = r2;
                    bestFits = fits;
                }
            }
        }

        double finalRiserH = totalRiseMeters / Math.Max(2, bestR1 + bestR2);
        return (bestR1, bestR2, finalRiserH, bestFits);
    }

    private static VerticalImportRing? BuildObbRing(
        VerticalCirculationObb obb,
        VerticalImportCoordinateProjector projector,
        double minSegmentMeters)
    {
        VerticalImportPoint2D[] corners =
        {
            projector.ProjectEnu(obb.PointAt(-obb.HalfLenMeters, -obb.HalfWidthMeters)),
            projector.ProjectEnu(obb.PointAt(obb.HalfLenMeters, -obb.HalfWidthMeters)),
            projector.ProjectEnu(obb.PointAt(obb.HalfLenMeters, obb.HalfWidthMeters)),
            projector.ProjectEnu(obb.PointAt(-obb.HalfLenMeters, obb.HalfWidthMeters)),
        };
        return BuildCleanedRing(corners, projector, minSegmentMeters);
    }

    internal static VerticalImportRing? BuildCleanedRing(
        IReadOnlyList<VerticalImportPoint2D> rawPoints,
        VerticalImportCoordinateProjector projector,
        double minSegmentMeters)
    {
        if (rawPoints is null || rawPoints.Count < 3)
        {
            return null;
        }

        List<Coordinate> coords = new(rawPoints.Count + 1);
        for (int i = 0; i < rawPoints.Count; i++)
        {
            Coordinate c = new(rawPoints[i].EastingMeters, rawPoints[i].NorthingMeters);
            if (coords.Count == 0 || !coords[coords.Count - 1].Equals2D(c, 1e-9))
            {
                coords.Add(c);
            }
        }

        if (coords.Count > 1 && coords[0].Equals2D(coords[coords.Count - 1], 1e-9))
        {
            coords.RemoveAt(coords.Count - 1);
        }

        if (coords.Count < 3)
        {
            return null;
        }

        coords.Add(new Coordinate(coords[0].X, coords[0].Y));

        NtsPolygon? polygon;
        try
        {
            LinearRing ring = GeometryFactory.CreateLinearRing(coords.ToArray());
            NtsGeometry candidate = GeometryFactory.CreatePolygon(ring);
            if (!candidate.IsValid)
            {
                candidate = candidate.Buffer(0.0d);
            }

            polygon = ExtractLargestPolygon(candidate);
        }
        catch (TopologyException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }

        if (polygon is null || polygon.IsEmpty || polygon.Area <= 1e-6)
        {
            return null;
        }

        IReadOnlyList<IReadOnlyList<(double X, double Y)>> cleanedRings = UnitFloorRings.FromPolygon(polygon, minSegmentMeters);
        if (cleanedRings.Count == 0 || cleanedRings[0].Count < 3)
        {
            return null;
        }

        List<(double X, double Y)> shell = cleanedRings[0].ToList();
        double signedArea = ComputeSignedArea(shell);
        if (Math.Abs(signedArea) <= 1e-6)
        {
            return null;
        }

        if (signedArea < 0.0d)
        {
            shell.Reverse();
            signedArea = -signedArea;
        }

        List<VerticalImportPoint2D> vertices = new(shell.Count);
        for (int i = 0; i < shell.Count; i++)
        {
            vertices.Add(projector.FromProjectMeters(shell[i].X, shell[i].Y));
        }

        return new VerticalImportRing(Array.AsReadOnly(vertices.ToArray()), signedArea);
    }

    private static NtsPolygon? ExtractLargestPolygon(NtsGeometry geometry)
    {
        if (geometry is NtsPolygon poly && !poly.IsEmpty)
        {
            return poly;
        }

        if (geometry is GeometryCollection col)
        {
            NtsPolygon? best = null;
            for (int i = 0; i < col.NumGeometries; i++)
            {
                NtsPolygon? child = ExtractLargestPolygon(col.GetGeometryN(i));
                if (child != null && (best is null || child.Area > best.Area))
                {
                    best = child;
                }
            }

            return best;
        }

        return null;
    }

    private static double ComputeSignedArea(IReadOnlyList<(double X, double Y)> ring)
    {
        double area2 = 0.0d;
        for (int i = 0; i < ring.Count; i++)
        {
            (double x0, double y0) = ring[i];
            (double x1, double y1) = ring[(i + 1) % ring.Count];
            area2 += (x0 * y1) - (x1 * y0);
        }

        return area2 * 0.5d;
    }

    private static VerticalImportMetadata BuildMetadata(
        string canonicalId,
        IReadOnlyList<string> sourceUnitIds,
        IReadOnlyList<string> sourceRevitKeys,
        string name,
        string buildingKey,
        string gisCategory,
        string gisKind,
        string gisDirection,
        string gisLevelsServed,
        string contentHash)
    {
        string gisId = sourceUnitIds.Count == 1 && !string.IsNullOrWhiteSpace(sourceUnitIds[0])
            ? sourceUnitIds[0]
            : canonicalId;
        string gisRevitKey = sourceRevitKeys.Count > 0 && !string.IsNullOrWhiteSpace(sourceRevitKeys[0])
            ? sourceRevitKeys[0]
            : canonicalId;

        return new VerticalImportMetadata(
            canonicalId,
            gisId,
            gisRevitKey,
            sourceUnitIds,
            sourceRevitKeys,
            name,
            buildingKey,
            gisCategory,
            gisKind,
            gisDirection,
            gisLevelsServed,
            contentHash);
    }

    private static (VerticalImportElementAction Action, string? ExistingUniqueId) ResolveIdempotentAction(
        string canonicalId,
        string contentHash,
        Dictionary<string, VerticalImportLinkElement> existingById,
        VerticalImportPlanOptions options)
    {
        if (!existingById.TryGetValue(canonicalId, out VerticalImportLinkElement? existing))
        {
            return (VerticalImportElementAction.Create, null);
        }

        if (string.IsNullOrWhiteSpace(existing.ElementUniqueId)
            || (options.ElementExistsByUniqueId is not null && !options.ElementExistsByUniqueId(existing.ElementUniqueId)))
        {
            return (VerticalImportElementAction.Create, null);
        }

        if (!options.UpdateExistingOnChange ||
            string.Equals(existing.ContentHash, contentHash, StringComparison.OrdinalIgnoreCase))
        {
            return (VerticalImportElementAction.SkipExisting, existing.ElementUniqueId);
        }

        return (VerticalImportElementAction.Update, existing.ElementUniqueId);
    }

    /// <summary>
    /// Resolves idempotent action for a stairwell/shaft slab void cutout across ALL linked openings
    /// (both the primary entry and every secondary multi-host <c>::host:</c> opening entry) so a
    /// manually deleted secondary opening can never survive as a stale <c>SkipExisting</c> mapping (F11).
    /// </summary>
    private static (VerticalImportElementAction Action, string? ExistingUniqueId) ResolveVoidIdempotentAction(
        string canonicalId,
        string contentHash,
        VerticalImportLinkFile? existingLinkFile,
        VerticalImportPlanOptions options)
    {
        IReadOnlyList<VerticalImportLinkElement> linkedEntries = existingLinkFile is not null
            ? existingLinkFile.FindEntriesForCanonicalId(canonicalId)
            : Array.Empty<VerticalImportLinkElement>();
        if (linkedEntries.Count == 0)
        {
            return (VerticalImportElementAction.Create, null);
        }

        VerticalImportLinkElement? primary = null;
        bool allLive = true;
        bool anyLive = false;
        string? firstLiveUid = null;

        foreach (VerticalImportLinkElement entry in linkedEntries)
        {
            bool isPrimary = string.Equals(entry.CanonicalId, canonicalId, StringComparison.Ordinal);
            if (isPrimary && primary is null)
            {
                primary = entry;
            }

            bool entryLive = !string.IsNullOrWhiteSpace(entry.ElementUniqueId)
                && (options.ElementExistsByUniqueId is null || options.ElementExistsByUniqueId(entry.ElementUniqueId));
            if (entryLive)
            {
                anyLive = true;
                firstLiveUid ??= entry.ElementUniqueId;
            }
            else
            {
                allLive = false;
            }
        }

        if (primary is null)
        {
            allLive = false;
        }

        if (!allLive)
        {
            // If any linked opening still exists (e.g., primary exists while a secondary ::host: opening was deleted),
            // schedule Update so Apply removes the surviving partial opening(s) cleanly before re-cutting all host floors.
            return anyLive
                ? (VerticalImportElementAction.Update, firstLiveUid)
                : (VerticalImportElementAction.Create, null);
        }

        if (!options.UpdateExistingOnChange ||
            string.Equals(primary!.ContentHash, contentHash, StringComparison.OrdinalIgnoreCase))
        {
            return (VerticalImportElementAction.SkipExisting, primary!.ElementUniqueId);
        }

        return (VerticalImportElementAction.Update, primary!.ElementUniqueId);
    }

    private static string NormalizeDirection(VerticalTravelDirection direction)
    {
        return direction switch
        {
            VerticalTravelDirection.Up => VerticalCirculation.Up,
            VerticalTravelDirection.Down => VerticalCirculation.Down,
            VerticalTravelDirection.Bidirectional => VerticalCirculation.Both,
            _ => string.Empty,
        };
    }

    private static string ComputeStairContentHash(
        string id,
        StairBuildMode mode,
        string stairTypeName,
        double baseElevM,
        double topElevM,
        int totalRisers,
        IReadOnlyList<StairRunPlan> runs,
        IReadOnlyList<StairLandingPlan> landings,
        VerticalImportRing? outline)
    {
        StringBuilder sb = new();
        sb.Append("stairs|").Append(id).Append('|').Append(mode).Append('|').Append(stairTypeName).Append('|');
        sb.Append(Math.Round(baseElevM, 4).ToString("F4", CultureInfo.InvariantCulture)).Append('|');
        sb.Append(Math.Round(topElevM, 4).ToString("F4", CultureInfo.InvariantCulture)).Append('|');
        sb.Append(totalRisers.ToString(CultureInfo.InvariantCulture));
        foreach (StairRunPlan run in runs)
        {
            sb.Append("|R:")
                .Append(Math.Round(run.Start.EastingMeters, 4).ToString("F4", CultureInfo.InvariantCulture)).Append(',')
                .Append(Math.Round(run.Start.NorthingMeters, 4).ToString("F4", CultureInfo.InvariantCulture)).Append("->")
                .Append(Math.Round(run.End.EastingMeters, 4).ToString("F4", CultureInfo.InvariantCulture)).Append(',')
                .Append(Math.Round(run.End.NorthingMeters, 4).ToString("F4", CultureInfo.InvariantCulture)).Append(':')
                .Append(Math.Round(run.WidthMeters, 4).ToString("F4", CultureInfo.InvariantCulture)).Append(':')
                .Append(run.DesiredRisers.ToString(CultureInfo.InvariantCulture));
        }

        foreach (StairLandingPlan landing in landings)
        {
            sb.Append("|L:")
                .Append(Math.Round(landing.ElevationMeters, 4).ToString("F4", CultureInfo.InvariantCulture)).Append(':')
                .Append(Math.Round(landing.BoundaryRing.AreaSquareMeters, 4).ToString("F4", CultureInfo.InvariantCulture));
        }

        if (outline != null)
        {
            sb.Append("|O:")
                .Append(outline.Vertices.Count.ToString(CultureInfo.InvariantCulture))
                .Append(':')
                .Append(Math.Round(outline.AreaSquareMeters, 4).ToString("F4", CultureInfo.InvariantCulture));
        }

        return Sha256Prefix(sb.ToString());
    }

    private static string ComputeRingContentHash(string kind, string id, string levelId, double elevM, VerticalImportRing? ring)
    {
        StringBuilder sb = new();
        sb.Append(kind).Append('|').Append(id).Append('|').Append(levelId).Append('|');
        sb.Append(Math.Round(elevM, 4).ToString("F4", CultureInfo.InvariantCulture));
        if (ring != null)
        {
            foreach (VerticalImportPoint2D pt in ring.Vertices)
            {
                sb.Append('|')
                    .Append(Math.Round(pt.EastingMeters, 4).ToString("F4", CultureInfo.InvariantCulture)).Append(',')
                    .Append(Math.Round(pt.NorthingMeters, 4).ToString("F4", CultureInfo.InvariantCulture));
            }
        }

        return Sha256Prefix(sb.ToString());
    }

    private static string ComputeHash(params object[] parts)
    {
        StringBuilder sb = new();
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0)
            {
                sb.Append('|');
            }

            if (parts[i] is double d)
            {
                sb.Append(Math.Round(d, 4).ToString("F4", CultureInfo.InvariantCulture));
            }
            else
            {
                sb.Append(Convert.ToString(parts[i], CultureInfo.InvariantCulture));
            }
        }

        return Sha256Prefix(sb.ToString());
    }

    private static string Sha256Prefix(string text)
    {
        using SHA256 sha = SHA256.Create();
        byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
        StringBuilder hex = new(16);
        for (int i = 0; i < 8 && i < bytes.Length; i++)
        {
            hex.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
        }

        return hex.ToString();
    }

    private static double Clamp(double value, double min, double max) =>
        value < min ? min : (value > max ? max : value);

    private static int ClampInt(int value, int min, int max) =>
        value < min ? min : (value > max ? max : value);
}
