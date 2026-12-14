using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.VerticalImport;

public sealed class VerticalImportPlannerTests
{
    private static readonly VerticalCirculationOrigin DefaultOrigin = new(139.7671, 35.6812, 0.0);

    private static VerticalImportTargetLevel[] StandardTargetLevels() =>
        new[]
        {
            new VerticalImportTargetLevel(1, "lvl-b1f", "B1F", -4.0, gisLevelId: "b1f", shortName: "B1F", ordinal: -1),
            new VerticalImportTargetLevel(2, "lvl-1f", "1F", 0.0, gisLevelId: "1f", shortName: "1F", ordinal: 0),
            new VerticalImportTargetLevel(3, "lvl-2f", "2F", 4.0, gisLevelId: "2f", shortName: "2F", ordinal: 1),
        };

    private static VerticalCirculationLevel[] StandardKanizuLevels() =>
        new[]
        {
            new VerticalCirculationLevel("b1f", "main", -1, "B1F", -4.0, 6.0, "set"),
            new VerticalCirculationLevel("1f", "main", 0, "1F", 0.0, 10.0, "set"),
            new VerticalCirculationLevel("2f", "main", 1, "2F", 4.0, 14.0, "set"),
        };

    [Fact]
    public void StraightStair_PlansNativeRunWithinStairsTypeLimitsAndOptionalUpperBridge()
    {
        VerticalCirculationFlight straight = new(
            id: "flight:stairs:b1f:st1:to:1f",
            buildingKey: "main",
            name: "Main Stair",
            recipe: VerticalFlightRecipe.Stairs,
            shape: VerticalFlightShape.Straight,
            lowerLevelId: "b1f",
            upperLevelId: "1f",
            z0Meters: -4.0,
            z1Meters: 0.0,
            obb: new VerticalCirculationObb(new Vec2D(5.0, 2.0), null, new Vec2D(1.0, 0.0), new Vec2D(0.0, 1.0), 3.3, 1.2),
            lSpec: null,
            uSpec: null,
            outlineRingXy: Rect(1.7, 0.8, 8.3, 3.2),
            outlineRingWgs84: Array.Empty<Vec2D>(),
            direction: VerticalTravelDirection.Bidirectional,
            upperBridgeSMeters: 0.8,
            topDownStub: false,
            sourceUnitIds: new[] { "st1_lo", "st1_hi" },
            sourceRevitKeys: new[] { "rk_st1" },
            orientationSource: "network",
            complex: false);

        VerticalCirculationDocument doc = MakeDoc(flights: new[] { straight });
        VerticalImportPlan plan = VerticalImportPlanner.Plan(doc, StandardTargetLevels());

        StairPlan stair = Assert.Single(plan.Stairs);
        Assert.Equal(StairBuildMode.NativeStraightRuns, stair.BuildMode);
        Assert.Equal(VerticalImportElementAction.Create, stair.Action);
        Assert.Equal("KNZ_Stair_Monolithic", stair.StairTypeName);
        Assert.Equal("rk_st1", stair.Metadata.GisRevitKey);
        Assert.Equal("both", stair.Direction);

        StairRunPlan run = Assert.Single(stair.Runs);
        Assert.True(run.FitsStairsTypeLimits);
        Assert.InRange(run.ActualRiserHeightMeters, 0.12, 0.19);
        Assert.InRange(run.ActualTreadDepthMeters, 0.25, 0.45);
        Assert.Equal(6.6, run.RunLengthMeters, 4);
        Assert.Equal(2.4, run.WidthMeters, 4);
        Assert.Equal(-4.0, run.BaseElevationMeters, 6);
        Assert.Equal(0.0, run.TopElevationMeters, 6);

        StairLandingPlan bridge = Assert.Single(stair.Landings);
        Assert.True(bridge.IsUpperBridge);
        Assert.Equal(0.0, bridge.ElevationMeters, 6);
        Assert.Equal(0.8 * 2.4, bridge.BoundaryRing.AreaSquareMeters, 3);
    }

    [Fact]
    public void LShapedStair_PlansTwoStraightRunsAndSnappedCornerLanding()
    {
        VerticalCirculationLSpec lSpec = new(
            cornerCenter: new Vec2D(10.0, 10.0),
            cornerCenterWgs84: null,
            u1: new Vec2D(1.0, 0.0),
            len1Meters: 3.4,
            w1Meters: 1.6,
            u2: new Vec2D(0.0, 1.0),
            len2Meters: 3.4,
            w2Meters: 1.8);

        VerticalCirculationFlight lStair = new(
            id: "flight:stairs:b1f:st_l:to:1f",
            buildingKey: "main",
            name: "Corner Stair",
            recipe: VerticalFlightRecipe.Stairs,
            shape: VerticalFlightShape.LShaped,
            lowerLevelId: "b1f",
            upperLevelId: "1f",
            z0Meters: -4.0,
            z1Meters: 0.0,
            obb: new VerticalCirculationObb(new Vec2D(10.0, 10.0), null, new Vec2D(1.0, 0.0), new Vec2D(0.0, 1.0), 4.0, 4.0),
            lSpec: lSpec,
            uSpec: null,
            outlineRingXy: Array.Empty<Vec2D>(),
            outlineRingWgs84: Array.Empty<Vec2D>(),
            direction: VerticalTravelDirection.Bidirectional,
            upperBridgeSMeters: 0.0,
            topDownStub: false,
            sourceUnitIds: new[] { "st_l" },
            sourceRevitKeys: Array.Empty<string>(),
            orientationSource: "jigsaw",
            complex: true);

        VerticalImportPlan plan = VerticalImportPlanner.Plan(MakeDoc(flights: new[] { lStair }), StandardTargetLevels());

        StairPlan stair = Assert.Single(plan.Stairs);
        Assert.Equal(StairBuildMode.NativeStraightRuns, stair.BuildMode);
        Assert.Equal(2, stair.Runs.Count);
        StairLandingPlan landing = Assert.Single(stair.Landings);

        StairRunPlan run1 = stair.Runs[0];
        StairRunPlan run2 = stair.Runs[1];

        // Exact riser-snapped mid-elevation continuity.
        Assert.Equal(run1.TopElevationMeters, landing.ElevationMeters, 6);
        Assert.Equal(run2.BaseElevationMeters, landing.ElevationMeters, 6);
        Assert.Equal(run1.ActualRiserHeightMeters, run2.ActualRiserHeightMeters, 6);
        Assert.Equal(stair.TotalDesiredRisers, run1.DesiredRisers + run2.DesiredRisers);

        // Exact contact geometry: Run 1 ends at x = 10 - 1.8/2 = 9.1, y = 10; Run 2 starts at x = 10, y = 10 + 1.6/2 = 10.8.
        Assert.Equal(9.1, run1.End.EastingMeters, 4);
        Assert.Equal(10.0, run1.End.NorthingMeters, 4);
        Assert.Equal(10.0, run2.Start.EastingMeters, 4);
        Assert.Equal(10.8, run2.Start.NorthingMeters, 4);
        Assert.Equal(1.6 * 1.8, landing.BoundaryRing.AreaSquareMeters, 4);
    }

    [Fact]
    public void UTurnStair_PlansTwoOpposingRunsAndSnappedMidLanding()
    {
        VerticalCirculationObb uObb = new(new Vec2D(20.0, 5.0), null, new Vec2D(1.0, 0.0), new Vec2D(0.0, 1.0), 2.6, 1.6);
        VerticalCirculationUSpec uSpec = new(uObb, sLandingStartMeters: 1.2, tSlotLoMeters: -0.1, tSlotHiMeters: 0.1);

        VerticalCirculationFlight uStair = new(
            id: "flight:stairs:1f:st_u:to:2f",
            buildingKey: "main",
            name: "Switchback Stair",
            recipe: VerticalFlightRecipe.Stairs,
            shape: VerticalFlightShape.UTurn,
            lowerLevelId: "1f",
            upperLevelId: "2f",
            z0Meters: 0.0,
            z1Meters: 4.0,
            obb: uObb,
            lSpec: null,
            uSpec: uSpec,
            outlineRingXy: Array.Empty<Vec2D>(),
            outlineRingWgs84: Array.Empty<Vec2D>(),
            direction: VerticalTravelDirection.Bidirectional,
            upperBridgeSMeters: 0.0,
            topDownStub: false,
            sourceUnitIds: new[] { "st_u_lo", "st_u_hi" },
            sourceRevitKeys: Array.Empty<string>(),
            orientationSource: "breakline",
            complex: true);

        VerticalImportPlan plan = VerticalImportPlanner.Plan(MakeDoc(flights: new[] { uStair }), StandardTargetLevels());

        StairPlan stair = Assert.Single(plan.Stairs);
        Assert.Equal(StairBuildMode.NativeStraightRuns, stair.BuildMode);
        Assert.Equal(2, stair.Runs.Count);
        StairLandingPlan landing = Assert.Single(stair.Landings);

        StairRunPlan run1 = stair.Runs[0];
        StairRunPlan run2 = stair.Runs[1];

        // Opposing directions (+u vs -u).
        Assert.Equal(1.0, run1.DirectionUnitLocal.X, 4);
        Assert.Equal(-1.0, run2.DirectionUnitLocal.X, 4);

        // Both legs touch s = s_landing_start (x = 20 + 1.2 = 21.2).
        Assert.Equal(21.2, run1.End.EastingMeters, 4);
        Assert.Equal(21.2, run2.Start.EastingMeters, 4);
        Assert.Equal(1.5, run1.WidthMeters, 4);
        Assert.Equal(1.5, run2.WidthMeters, 4);
        Assert.Equal(3.8, run1.RunLengthMeters, 4);
        Assert.Equal(3.8, run2.RunLengthMeters, 4);

        // Landing covers [1.2, 2.6] x [-1.6, 1.6] = 1.4 * 3.2 = 4.48 m2.
        Assert.Equal(1.4 * 3.2, landing.BoundaryRing.AreaSquareMeters, 4);
        Assert.Equal(run1.TopElevationMeters, landing.ElevationMeters, 6);
        Assert.Equal(run2.BaseElevationMeters, landing.ElevationMeters, 6);
    }

    [Fact]
    public void IrregularTopDownStubMissingUpperAndTightGeometry_DegradeGracefullyWithWarningKeys()
    {
        VerticalCirculationFlight irregular = new(
            "f_irreg", "main", "Irregular", VerticalFlightRecipe.Stairs, VerticalFlightShape.Irregular,
            "b1f", "1f", -4.0, 0.0,
            new VerticalCirculationObb(new Vec2D(0, 0), null, new Vec2D(1, 0), new Vec2D(0, 1), 3.0, 1.2),
            null, null, Rect(-3, -1.2, 3, 1.2), Array.Empty<Vec2D>(),
            VerticalTravelDirection.Bidirectional, 0.0, false, new[] { "u1" }, Array.Empty<string>(), "geometry", true);

        VerticalCirculationFlight stub = new(
            "f_stub", "main", "Top Stub", VerticalFlightRecipe.Stairs, VerticalFlightShape.Straight,
            "1f", null, -3.5, 0.0,
            new VerticalCirculationObb(new Vec2D(10, 0), null, new Vec2D(1, 0), new Vec2D(0, 1), 2.5, 1.0),
            null, null, Rect(7.5, -1, 12.5, 1), Array.Empty<Vec2D>(),
            VerticalTravelDirection.Bidirectional, 0.0, topDownStub: true, new[] { "u2" }, Array.Empty<string>(), "geometry", false);

        VerticalCirculationFlight missingUpper = new(
            "f_noup", "main", "Missing Upper", VerticalFlightRecipe.Stairs, VerticalFlightShape.Straight,
            "1f", "unmatched_3f", 0.0, 4.0,
            new VerticalCirculationObb(new Vec2D(20, 0), null, new Vec2D(1, 0), new Vec2D(0, 1), 3.5, 1.2),
            null, null, Rect(16.5, -1.2, 23.5, 1.2), Array.Empty<Vec2D>(),
            VerticalTravelDirection.Bidirectional, 0.0, false, new[] { "u3" }, Array.Empty<string>(), "network", false);

        // Very short horizontal run (2.0 m) for 4.0 m rise -> 22 risers need 5.25 m at 0.25 m tread -> fails StairsType limits.
        VerticalCirculationFlight tight = new(
            "f_tight", "main", "Tight Stair", VerticalFlightRecipe.Stairs, VerticalFlightShape.Straight,
            "b1f", "1f", -4.0, 0.0,
            new VerticalCirculationObb(new Vec2D(30, 0), null, new Vec2D(1, 0), new Vec2D(0, 1), 1.0, 1.0),
            null, null, Rect(29, -1, 31, 1), Array.Empty<Vec2D>(),
            VerticalTravelDirection.Bidirectional, 0.0, false, new[] { "u4" }, Array.Empty<string>(), "geometry", false);

        VerticalImportPlan plan = VerticalImportPlanner.Plan(
            MakeDoc(flights: new[] { irregular, stub, missingUpper, tight }),
            StandardTargetLevels());

        Assert.Equal(4, plan.Stairs.Count);
        Assert.Equal(4, plan.FallbackStairCount);

        Assert.Equal(StairBuildMode.FallbackSteppedDirectShape, plan.Stairs[0].BuildMode);
        Assert.Contains("verticalImport.warn.stairIrregularFallback", plan.Stairs[0].WarningKeys);

        Assert.Equal(StairBuildMode.FallbackSteppedDirectShape, plan.Stairs[1].BuildMode);
        Assert.Contains("verticalImport.warn.stairTopDownStubFallback", plan.Stairs[1].WarningKeys);
        Assert.Equal(-3.5, plan.Stairs[1].BaseElevationMeters, 6);
        Assert.Equal(0.0, plan.Stairs[1].TopElevationMeters, 6);

        Assert.Equal(StairBuildMode.FallbackSteppedDirectShape, plan.Stairs[2].BuildMode);
        Assert.Contains("verticalImport.warn.stairMissingUpperLevelFallback", plan.Stairs[2].WarningKeys);

        Assert.Equal(StairBuildMode.FallbackSketchedRun, plan.Stairs[3].BuildMode);
        Assert.Contains("verticalImport.warn.stairTightGeometryFallback", plan.Stairs[3].WarningKeys);
        Assert.False(plan.Stairs[3].Runs[0].FitsStairsTypeLimits);
    }

    [Fact]
    public void EscalatorAndMovingWalkway_MatchStarterKitFamilyOriginYawAndParameters()
    {
        // Escalator climbing due East (+X) centered at (10, 5), length 9.6 m, width 1.2 m, rise 4.0 m.
        VerticalCirculationFlight esc = new(
            "flight:escalator:b1f:esc1:to:1f", "main", "ESC 1",
            VerticalFlightRecipe.Escalator, VerticalFlightShape.Straight,
            "b1f", "1f", -4.0, 0.0,
            new VerticalCirculationObb(new Vec2D(10.0, 5.0), null, new Vec2D(1.0, 0.0), new Vec2D(0.0, 1.0), 4.8, 0.6),
            null, null, Rect(5.2, 4.4, 14.8, 5.6), Array.Empty<Vec2D>(),
            VerticalTravelDirection.Up, 0.0, false, new[] { "esc1" }, Array.Empty<string>(), "network", false);

        // Moving walkway heading North (+Y), bidirectional, flat on 1F.
        VerticalCirculationFlight mw = new(
            "flight:movingwalkway:1f:mw1", "main", "MW 1",
            VerticalFlightRecipe.MovingWalkway, VerticalFlightShape.Straight,
            "1f", null, 0.0, 0.0,
            new VerticalCirculationObb(new Vec2D(25.0, 10.0), null, new Vec2D(0.0, 1.0), new Vec2D(-1.0, 0.0), 6.0, 0.7),
            null, null, Rect(24.3, 4.0, 25.7, 16.0), Array.Empty<Vec2D>(),
            VerticalTravelDirection.Bidirectional, 0.0, false, new[] { "mw1" }, Array.Empty<string>(), "network", false);

        VerticalImportPlan plan = VerticalImportPlanner.Plan(MakeDoc(flights: new[] { esc, mw }), StandardTargetLevels());

        EscalatorPlacementPlan escPlan = Assert.Single(plan.Escalators);
        Assert.Equal("KNZ_CIRC_Escalator", escPlan.FamilyName);
        Assert.Equal("escalator", escPlan.Metadata.GisKind);
        Assert.Equal("up", escPlan.Direction);
        Assert.Equal(1200.0, escPlan.DimensionParametersMm["Width"], 1);
        Assert.Equal(9600.0, escPlan.DimensionParametersMm["Length"], 1);
        Assert.Equal(4000.0, escPlan.DimensionParametersMm["Rise"], 1);
        Assert.Equal(4000.0, escPlan.DimensionParametersMm["Height"], 1);

        // Verify local box [0..1.2, 0..9.6] rotated by FamilyRotationRadians from PlacementOrigin covers exact OBB [5.2..14.8, 4.4..5.6]!
        double cos = Math.Cos(escPlan.FamilyRotationRadians);
        double sin = Math.Sin(escPlan.FamilyRotationRadians);
        double localCenterX = escPlan.PlacementOrigin.EastingMeters + (0.6 * cos) - (4.8 * sin);
        double localCenterY = escPlan.PlacementOrigin.NorthingMeters + (0.6 * sin) + (4.8 * cos);
        Assert.Equal(10.0, localCenterX, 4);
        Assert.Equal(5.0, localCenterY, 4);

        EscalatorPlacementPlan mwPlan = Assert.Single(plan.MovingWalkways);
        Assert.Equal("KNZ_CIRC_MovingWalkway", mwPlan.FamilyName);
        Assert.Equal("moving_walkway", mwPlan.Metadata.GisKind);
        Assert.Equal("both", mwPlan.Direction);
        Assert.Equal(1400.0, mwPlan.DimensionParametersMm["Width"], 1);
        Assert.Equal(12000.0, mwPlan.DimensionParametersMm["Length"], 1);
        Assert.Equal(1100.0, mwPlan.DimensionParametersMm["Height"], 1);
        Assert.False(mwPlan.DimensionParametersMm.ContainsKey("Rise"));
        Assert.Equal(0.0, mwPlan.FamilyRotationRadians, 6);
        Assert.Equal(24.3, mwPlan.PlacementOrigin.EastingMeters, 4);
        Assert.Equal(4.0, mwPlan.PlacementOrigin.NorthingMeters, 4);
    }

    [Fact]
    public void ElevatorShaft_SupportsSkipFloorPassThroughDoorsAndFloorPlanExportRoundTrip()
    {
        // Skip-floor elevator serving B1F (-4 m) and 2F (+4 m), skipping 1F, with pass-through doors.
        VerticalCirculationShaft shaft = new(
            id: "shaft:elevator:b1f:ev1",
            buildingKey: "main",
            name: "EV Skip",
            stopLevelIds: new[] { "b1f", "2f" },
            minZMeters: -4.0,
            maxZMeters: 4.0,
            obb: new VerticalCirculationObb(new Vec2D(15.0, 5.0), null, new Vec2D(1.0, 0.0), new Vec2D(0.0, 1.0), 1.2, 1.0),
            outlineRingXy: Rect(13.8, 4.0, 16.2, 6.0),
            outlineRingWgs84: Array.Empty<Vec2D>(),
            doorFacingXy: new Vec2D(-1.0, 0.0), // Door faces West (-X)
            stopDoors: new[]
            {
                new VerticalCirculationStopDoor("b1f", new Vec2D(-1.0, 0.0)),
                new VerticalCirculationStopDoor("2f", new Vec2D(1.0, 0.0)),
            },
            sourceUnitIds: new[] { "ev1_b1f", "ev1_2f" },
            sourceRevitKeys: new[] { "rk_ev1" });

        VerticalImportPlan plan = VerticalImportPlanner.Plan(MakeDoc(shafts: new[] { shaft }), StandardTargetLevels());

        ElevatorShaftPlan ev = Assert.Single(plan.Elevators);
        Assert.Equal("KNZ_CIRC_Elevator", ev.FamilyName);
        Assert.Equal("elevator", ev.Metadata.GisKind);
        Assert.Equal("B1F,2F", ev.GisLevelsServedValue);
        Assert.Equal("B1F,2F", ev.Metadata.GisLevelsServed);
        Assert.Equal(2, ev.Stops.Count);

        // Door faces West (-1, 0), so local -Y = (-1, 0) => local +Y = (+1, 0).
        // Depth along +Y (+X world) = 2 * halfLen = 2.4 m; Width along +X (-Y world) = 2 * halfWidth = 2.0 m.
        Assert.Equal(2.0, ev.WidthMeters, 4);
        Assert.Equal(2.4, ev.DepthMeters, 4);
        Assert.Equal(10.6, ev.HeightMeters, 4); // (4 - (-4)) + 2.6 headroom = 10.6 m
        Assert.Equal(2000.0, ev.DimensionParametersMm["Width"], 1);
        Assert.Equal(2400.0, ev.DimensionParametersMm["Depth"], 1);
        Assert.Equal(10600.0, ev.DimensionParametersMm["Height"], 1);

        // Verify FloorPlanExport's ElevatorCar.StopsAt round-trips cleanly for both B1F and 2F!
        ElevatorCar car = new(1, 13.8, 4.0, 16.2, 6.0, ev.BaseElevationMeters, ev.BaseElevationMeters + ev.HeightMeters);
        Assert.True(car.StopsAt(-4.0));
        Assert.True(car.StopsAt(4.0));

        // Pass-through stops have opposite rotations (180 degrees apart).
        double rotDiff = Math.Abs(ev.Stops[0].FamilyRotationRadians - ev.Stops[1].FamilyRotationRadians);
        Assert.Equal(Math.PI, rotDiff, 4);
    }

    [Fact]
    public void VoidCutouts_ValidateCleanCcwRingsAndFilterBelowMinArea()
    {
        // Valid 2x3m clockwise ring with duplicate/micro-jitter vertex (< 2 mm).
        Vec2D[] validCwWithShortEdge =
        {
            new(0.0, 0.0),
            new(0.0, 3.0),
            new(0.0005, 3.0), // 0.5 mm short edge — must be dropped!
            new(2.0, 3.0),
            new(2.0, 0.0),
            new(0.0, 0.0),
        };

        // Tiny 0.2m x 0.2m = 0.04 m2 ring — below 0.25 m2 threshold.
        Vec2D[] tinyRing = Rect(5.0, 5.0, 5.2, 5.2);

        VerticalCirculationVoid validVoid = new("void:1f:ok", "main", "1f", validCwWithShortEdge, Array.Empty<Vec2D>(), 6.0, "flight_upper", "st_hi", "f1", null);
        VerticalCirculationVoid tinyVoid = new("void:1f:tiny", "main", "1f", tinyRing, Array.Empty<Vec2D>(), 0.04, "flight_upper", "st_tiny", "f2", null);

        VerticalImportPlan plan = VerticalImportPlanner.Plan(MakeDoc(voids: new[] { validVoid, tinyVoid }), StandardTargetLevels());

        Assert.Equal(2, plan.Voids.Count);

        StairwellVoidPlan ok = plan.Voids[0];
        Assert.Equal(VerticalImportElementAction.Create, ok.Action);
        Assert.NotNull(ok.BoundaryRing);
        Assert.Equal(4, ok.BoundaryRing!.Vertices.Count);
        Assert.Equal(6.0, ok.AreaSquareMeters, 4);

        StairwellVoidPlan skipped = plan.Voids[1];
        Assert.Equal(VerticalImportElementAction.SkipInvalid, skipped.Action);
        Assert.Contains("verticalImport.warn.voidBelowMinArea", skipped.WarningKeys);
    }

    [Fact]
    public void LinkFile_RoundTripsAtomicallyAndDrivesIdempotentSkipVsUpdate()
    {
        VerticalCirculationFlight straight = new(
            "flight:stairs:b1f:st1:to:1f", "main", "Main Stair",
            VerticalFlightRecipe.Stairs, VerticalFlightShape.Straight,
            "b1f", "1f", -4.0, 0.0,
            new VerticalCirculationObb(new Vec2D(5.0, 2.0), null, new Vec2D(1.0, 0.0), new Vec2D(0.0, 1.0), 3.3, 1.2),
            null, null, Rect(1.7, 0.8, 8.3, 3.2), Array.Empty<Vec2D>(),
            VerticalTravelDirection.Bidirectional, 0.0, false, new[] { "st1_lo", "st1_hi" }, new[] { "rk_st1" }, "network", false);

        VerticalCirculationDocument doc = MakeDoc(flights: new[] { straight });
        VerticalImportPlan initialPlan = VerticalImportPlanner.Plan(doc, StandardTargetLevels());
        StairPlan initialStair = Assert.Single(initialPlan.Stairs);
        Assert.Equal(VerticalImportElementAction.Create, initialStair.Action);

        // Save link file with matching content hash.
        string tempDir = Path.Combine(Path.GetTempPath(), $"vi_link_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string sourcePath = Path.Combine(tempDir, "vertical_circulation.json");
            string linkPath = VerticalImportLinkFile.PathFor(sourcePath);

            VerticalImportLinkFile link = new()
            {
                CreatedUtc = "2026-12-01T00:00:00Z",
                Source = new VerticalImportLinkSource { Path = sourcePath, StationName = "Sample Station", ProjectEpsg = 6677 },
                Model = new VerticalImportLinkModel { Title = "StationModel" },
                Elements = new List<VerticalImportLinkElement>
                {
                    new()
                    {
                        CanonicalId = initialStair.Id,
                        Kind = "stairs",
                        GisId = initialStair.Metadata.GisId,
                        GisRevitKey = initialStair.Metadata.GisRevitKey,
                        SourceUnitIds = initialStair.Metadata.SourceUnitIds.ToList(),
                        ElementUniqueId = "revit-uid-123",
                        ElementId = 999,
                        BuildMode = initialStair.BuildMode.ToString(),
                        FamilyOrTypeName = initialStair.StairTypeName,
                        BaseLevelId = "b1f",
                        TopLevelId = "1f",
                        ContentHash = initialStair.Metadata.ContentHash,
                    },
                },
            };
            link.Save(linkPath);
            VerticalImportLinkFile reloaded = VerticalImportLinkFile.Load(linkPath);

            // Re-plan unchanged -> SkipExisting!
            VerticalImportPlan secondPlan = VerticalImportPlanner.Plan(doc, StandardTargetLevels(), existingLinkFile: reloaded);
            Assert.Equal(VerticalImportElementAction.SkipExisting, secondPlan.Stairs[0].Action);
            Assert.Equal("revit-uid-123", secondPlan.Stairs[0].ExistingElementUniqueId);

            // Mutate content hash in link -> Update when UpdateExistingOnChange=true!
            reloaded.Elements[0].ContentHash = "0000000000000000";
            VerticalImportPlan updatePlan = VerticalImportPlanner.Plan(doc, StandardTargetLevels(), existingLinkFile: reloaded);
            Assert.Equal(VerticalImportElementAction.Update, updatePlan.Stairs[0].Action);
            Assert.Equal("revit-uid-123", updatePlan.Stairs[0].ExistingElementUniqueId);

            // With UpdateExistingOnChange=false -> SkipExisting even on hash mismatch!
            VerticalImportPlan noUpdatePlan = VerticalImportPlanner.Plan(
                doc,
                StandardTargetLevels(),
                options: new VerticalImportPlanOptions { UpdateExistingOnChange = false },
                existingLinkFile: reloaded);
            Assert.Equal(VerticalImportElementAction.SkipExisting, noUpdatePlan.Stairs[0].Action);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void NonZeroAnchorElevation_KeepsDerivedFeetConsistentWithMatchedTargetLevels()
    {
        VerticalImportReferenceFrame frame = new()
        {
            ProjectEpsg = 0,
            AnchorElevationMeters = 10.0,
            AnchorZFeet = 0.0,
        };

        VerticalCirculationLSpec lSpec = new(
            cornerCenter: new Vec2D(10.0, 10.0),
            cornerCenterWgs84: null,
            u1: new Vec2D(1.0, 0.0),
            len1Meters: 3.4,
            w1Meters: 1.6,
            u2: new Vec2D(0.0, 1.0),
            len2Meters: 3.4,
            w2Meters: 1.8);

        VerticalCirculationFlight lStair = new(
            "flight:stairs:b1f:st_l:to:1f", "main", "Corner Stair",
            VerticalFlightRecipe.Stairs, VerticalFlightShape.LShaped,
            "b1f", "1f", -4.0, 0.0,
            new VerticalCirculationObb(new Vec2D(10.0, 10.0), null, new Vec2D(1.0, 0.0), new Vec2D(0.0, 1.0), 4.0, 4.0),
            lSpec, null, Array.Empty<Vec2D>(), Array.Empty<Vec2D>(),
            VerticalTravelDirection.Bidirectional, 0.0, false, new[] { "st_l" }, Array.Empty<string>(), "jigsaw", true);

        VerticalCirculationFlight topStub = new(
            "flight:stairs:1f:stub", "main", "Stub Stair",
            VerticalFlightRecipe.Stairs, VerticalFlightShape.Straight,
            "1f", null, -3.5, 0.0,
            new VerticalCirculationObb(new Vec2D(20.0, 0.0), null, new Vec2D(1.0, 0.0), new Vec2D(0.0, 1.0), 2.5, 1.0),
            null, null, Rect(17.5, -1.0, 22.5, 1.0), Array.Empty<Vec2D>(),
            VerticalTravelDirection.Bidirectional, 0.0, topDownStub: true, new[] { "st_stub" }, Array.Empty<string>(), "geometry", false);

        VerticalCirculationFlight escUnmatchedUpper = new(
            "flight:escalator:1f:esc_unmatched", "main", "ESC Unmatched Upper",
            VerticalFlightRecipe.Escalator, VerticalFlightShape.Straight,
            "1f", "missing_3f", 0.0, 4.2,
            new VerticalCirculationObb(new Vec2D(30.0, 0.0), null, new Vec2D(1.0, 0.0), new Vec2D(0.0, 1.0), 4.5, 0.6),
            null, null, Rect(25.5, -0.6, 34.5, 0.6), Array.Empty<Vec2D>(),
            VerticalTravelDirection.Up, 0.0, false, new[] { "esc_u" }, Array.Empty<string>(), "network", false);

        VerticalCirculationShaft evSingleStop = new(
            "shaft:elevator:1f:ev_single", "main", "EV Single",
            new[] { "1f", "missing_3f" }, 0.0, 4.0,
            new VerticalCirculationObb(new Vec2D(40.0, 0.0), null, new Vec2D(1.0, 0.0), new Vec2D(0.0, 1.0), 1.0, 1.0),
            Rect(39.0, -1.0, 41.0, 1.0), Array.Empty<Vec2D>(),
            new Vec2D(-1.0, 0.0), Array.Empty<VerticalCirculationStopDoor>(),
            new[] { "ev_s" }, Array.Empty<string>());

        VerticalImportTargetLevel[] targets = StandardTargetLevels();
        VerticalImportPlan plan = VerticalImportPlanner.Plan(
            MakeDoc(flights: new[] { lStair, topStub, escUnmatchedUpper }, shafts: new[] { evSingleStop }),
            targets,
            referenceFrame: frame);

        double m2ft = VerticalImportReferenceFrame.MetersToFeet;

        // L-shaped stair: TargetLevel B1F = -4 m (-13.123 ft), 1F = 0 m (0 ft) — NOT shifted by -10 m (-32.8 ft).
        StairPlan plannedL = plan.Stairs[0];
        Assert.Equal(StairBuildMode.NativeStraightRuns, plannedL.BuildMode);
        Assert.Equal(-4.0 * m2ft, plannedL.BaseElevationFeet, 5);
        Assert.Equal(0.0, plannedL.TopElevationFeet, 5);
        Assert.Equal(-4.0 * m2ft, plannedL.Runs[0].BaseElevationFeet, 5);
        Assert.Equal(plannedL.Landings[0].ElevationFeet, plannedL.Runs[0].TopElevationFeet, 5);
        Assert.Equal(plannedL.Landings[0].ElevationFeet, plannedL.Runs[1].BaseElevationFeet, 5);
        Assert.Equal(0.0, plannedL.Runs[1].TopElevationFeet, 5);
        Assert.Equal(plannedL.BaseElevationFeet + (plannedL.Landings[0].OffsetFromStairMeters * m2ft), plannedL.Landings[0].ElevationFeet, 5);

        // Top-down stub anchored at 1F (0 ft) extending down by 3.5 m.
        StairPlan plannedStub = plan.Stairs[1];
        Assert.Equal(0.0, plannedStub.TopElevationFeet, 5);
        Assert.Equal(-3.5 * m2ft, plannedStub.BaseElevationFeet, 5);
        Assert.Equal(3.5 * m2ft, plannedStub.TopElevationFeet - plannedStub.BaseElevationFeet, 5);
        Assert.Equal(-3.5 * m2ft, plannedStub.Runs[0].BaseElevationFeet, 5);
        Assert.Equal(0.0, plannedStub.Runs[0].TopElevationFeet, 5);

        // Escalator with unmatched upper level anchored at 1F (0 ft) + 4.2 m rise.
        EscalatorPlacementPlan plannedEsc = Assert.Single(plan.Escalators);
        Assert.Equal(0.0, plannedEsc.BaseElevationFeet, 5);
        Assert.Equal(4.2 * m2ft, plannedEsc.TopElevationFeet, 5);

        // Elevator with 1 matched stop anchored at 1F (0 ft).
        ElevatorShaftPlan plannedEv = Assert.Single(plan.Elevators);
        Assert.Equal(0.0, plannedEv.BaseElevationFeet, 5);
        Assert.Equal(0.0, plannedEv.TopElevationFeet, 5);
    }

    [Fact]
    public void TopDownStubEscalator_AnchorsToTopHostLevelAndPlansBelowIt()
    {
        VerticalImportReferenceFrame frame = new()
        {
            ProjectEpsg = 0,
            AnchorElevationMeters = 10.0,
            AnchorZFeet = 0.0,
        };

        VerticalCirculationFlight stubEsc = new(
            "flight:escalator:1f:esc_stub", "main", "ESC Top Stub",
            VerticalFlightRecipe.Escalator, VerticalFlightShape.Straight,
            lowerLevelId: "1f",
            upperLevelId: null,
            z0Meters: -4.0,
            z1Meters: 0.0,
            obb: new VerticalCirculationObb(new Vec2D(10.0, 5.0), null, new Vec2D(1.0, 0.0), new Vec2D(0.0, 1.0), 4.8, 0.6),
            lSpec: null,
            uSpec: null,
            outlineRingXy: Rect(5.2, 4.4, 14.8, 5.6),
            outlineRingWgs84: Array.Empty<Vec2D>(),
            direction: VerticalTravelDirection.Down,
            upperBridgeSMeters: 0.0,
            topDownStub: true,
            sourceUnitIds: new[] { "esc_stub_hi" },
            sourceRevitKeys: Array.Empty<string>(),
            orientationSource: "geometry",
            complex: false);

        VerticalImportPlan plan = VerticalImportPlanner.Plan(
            MakeDoc(flights: new[] { stubEsc }),
            StandardTargetLevels(),
            referenceFrame: frame);

        EscalatorPlacementPlan esc = Assert.Single(plan.Escalators);
        Assert.True(esc.TopDownStub);
        Assert.Equal(VerticalImportElementAction.Create, esc.Action);
        Assert.Null(esc.BaseLevelMatch);
        Assert.NotNull(esc.TopLevelMatch);
        Assert.Equal("1F", esc.TopLevelMatch!.TargetLevel!.Name);
        Assert.Equal(0.0, esc.TopElevationMeters, 6);
        Assert.Equal(-4.0, esc.BaseElevationMeters, 6);
        Assert.Equal(0.0, esc.TopElevationFeet, 5);
        Assert.Equal(-4.0 * VerticalImportReferenceFrame.MetersToFeet, esc.BaseElevationFeet, 5);
        Assert.Equal(4.0, esc.RiseMeters, 6);
        Assert.Equal(4000.0, esc.DimensionParametersMm["Rise"], 1);
        Assert.Equal("down", esc.Direction);
    }

    [Fact]
    public void ElevatorShaft_DisambiguatesCollidingShortNamesWithFullNameAndRoundTripsThroughExport()
    {
        VerticalImportTargetLevel[] targets =
        {
            new(1, "lvl-north-1f", "North 1F", 0.0, gisLevelId: "north-1f", shortName: "1F", ordinal: 0),
            new(2, "lvl-south-1f", "South 1F", 0.0, gisLevelId: "south-1f", shortName: "1f", ordinal: 0),
            new(3, "lvl-second", "Second", 4.0, gisLevelId: "second-2f", shortName: "2F", ordinal: 1),
        };
        VerticalCirculationLevel[] kanizuLevels =
        {
            new("north-1f", "main", 0, "North 1F", 0.0, 10.0, "set"),
            new("south-1f", "main", 0, "South 1F", 0.0, 10.0, "set"),
            new("second-2f", "main", 1, "Second", 4.0, 14.0, "set"),
        };
        VerticalCirculationShaft shaft = new(
            id: "shaft:elevator:north-1f:ev1",
            buildingKey: "main",
            name: "EV North",
            stopLevelIds: new[] { "north-1f", "second-2f" },
            minZMeters: 0.0,
            maxZMeters: 4.0,
            obb: new VerticalCirculationObb(new Vec2D(10.0, 5.0), null, new Vec2D(1.0, 0.0), new Vec2D(0.0, 1.0), 1.0, 1.0),
            outlineRingXy: Rect(9.0, 4.0, 11.0, 6.0),
            outlineRingWgs84: Array.Empty<Vec2D>(),
            doorFacingXy: new Vec2D(-1.0, 0.0),
            stopDoors: Array.Empty<VerticalCirculationStopDoor>(),
            sourceUnitIds: new[] { "ev_n1", "ev_s2" },
            sourceRevitKeys: Array.Empty<string>());

        VerticalCirculationDocument doc = new(
            VerticalCirculationDocument.ExpectedSchema,
            VerticalCirculationDocument.SupportedSchemaVersion,
            "Sample Station",
            "EPSG:4326",
            "enu_meters",
            DefaultOrigin,
            10.0,
            kanizuLevels,
            Array.Empty<VerticalCirculationFlight>(),
            new[] { shaft },
            Array.Empty<VerticalCirculationVoid>());

        VerticalImportPlan plan = VerticalImportPlanner.Plan(doc, targets);
        ElevatorShaftPlan ev = Assert.Single(plan.Elevators);

        Assert.Equal("North 1F,2F", ev.GisLevelsServedValue);
        Assert.Equal("North 1F,2F", ev.Metadata.GisLevelsServed);
        Assert.DoesNotContain("verticalImport.warn.elevatorStopLevelTokenAmbiguous", ev.WarningKeys);

        // Round-trip through FloorPlanExport's VerticalCirculation.ResolveLevelsServed with both 1F levels present.
        ElevatorStop[] exportStops =
        {
            new("lv-north", "North 1F", "1F", 0.0),
            new("lv-south", "South 1F", "1f", 0.0),
            new("lv-second", "Second", "2F", 4.0),
        };
        List<string> unknown = new();
        List<string> ambiguous = new();
        IReadOnlyList<string> resolved = VerticalCirculation.ResolveLevelsServed(
            exportStops,
            new[] { new ElevatorCar(1, 9.0, 4.0, 11.0, 6.0, ev.BaseElevationMeters, ev.BaseElevationMeters + ev.HeightMeters) },
            ev.GisLevelsServedValue,
            unknown,
            ambiguous);

        Assert.Equal(new[] { "lv-north", "lv-second" }, resolved);
        Assert.Empty(unknown);
        Assert.Empty(ambiguous);
    }

    [Fact]
    public void ElevatorShaft_RoundTripsCaseTrimmedAliasesAndSameLevelDuplicates()
    {
        // Case + trimmed cross-field collision (North's short " 1F " collides with South's full " 1f "),
        // plus same-level alias duplicate (Second has Name " 2F " and ShortName "2f"),
        // plus duplicate target level entry (same ElementId) and duplicate stopLevelId on the shaft.
        VerticalImportTargetLevel[] targets =
        {
            new(1, "lvl-north-1f", "  North 1F  ", 0.0, gisLevelId: "north-1f", shortName: " 1F ", ordinal: 0),
            new(2, "lvl-south-1f", " 1f ", 0.0, gisLevelId: "south-1f", shortName: null, ordinal: 0),
            new(3, "lvl-second", " 2F ", 4.0, gisLevelId: "second-2f", shortName: "2f", ordinal: 1),
            new(3, "lvl-second", " 2F ", 4.0, gisLevelId: "second-2f", shortName: "2f", ordinal: 1),
        };
        VerticalCirculationLevel[] kanizuLevels =
        {
            new("north-1f", "main", 0, "North 1F", 0.0, 10.0, "set"),
            new("second-2f", "main", 1, "Second", 4.0, 14.0, "set"),
        };
        VerticalCirculationShaft shaft = new(
            id: "shaft:elevator:trimmed:ev1",
            buildingKey: "main",
            name: "EV Trimmed",
            stopLevelIds: new[] { "north-1f", "north-1f", "second-2f" },
            minZMeters: 0.0,
            maxZMeters: 4.0,
            obb: new VerticalCirculationObb(new Vec2D(10.0, 5.0), null, new Vec2D(1.0, 0.0), new Vec2D(0.0, 1.0), 1.0, 1.0),
            outlineRingXy: Rect(9.0, 4.0, 11.0, 6.0),
            outlineRingWgs84: Array.Empty<Vec2D>(),
            doorFacingXy: new Vec2D(-1.0, 0.0),
            stopDoors: Array.Empty<VerticalCirculationStopDoor>(),
            sourceUnitIds: new[] { "ev_t1", "ev_t2" },
            sourceRevitKeys: Array.Empty<string>());

        VerticalCirculationDocument doc = new(
            VerticalCirculationDocument.ExpectedSchema,
            VerticalCirculationDocument.SupportedSchemaVersion,
            "Sample Station",
            "EPSG:4326",
            "enu_meters",
            DefaultOrigin,
            10.0,
            kanizuLevels,
            Array.Empty<VerticalCirculationFlight>(),
            new[] { shaft },
            Array.Empty<VerticalCirculationVoid>());

        VerticalImportPlan plan = VerticalImportPlanner.Plan(doc, targets);
        ElevatorShaftPlan ev = Assert.Single(plan.Elevators);

        Assert.Equal("North 1F,2f", ev.GisLevelsServedValue);
        Assert.DoesNotContain("verticalImport.warn.elevatorStopLevelTokenAmbiguous", ev.WarningKeys);

        // Round-trip on export including duplicate ElevatorStop entries for the same ExportId.
        ElevatorStop[] exportStops =
        {
            new("lv-north", "  North 1F  ", " 1F ", 0.0),
            new("lv-south", " 1f ", null, 0.0),
            new("lv-second", " 2F ", "2f", 4.0),
            new("lv-second", " 2F ", "2f", 4.0),
        };
        List<string> unknown = new();
        List<string> ambiguous = new();
        IReadOnlyList<string> resolved = VerticalCirculation.ResolveLevelsServed(
            exportStops,
            new[] { new ElevatorCar(1, 9.0, 4.0, 11.0, 6.0, ev.BaseElevationMeters, ev.BaseElevationMeters + ev.HeightMeters) },
            ev.GisLevelsServedValue,
            unknown,
            ambiguous);

        Assert.Equal(new[] { "lv-north", "lv-second" }, resolved);
        Assert.Empty(unknown);
        Assert.Empty(ambiguous);
    }

    [Fact]
    public void ElevatorShaft_WarnsWhenNeitherShortNameNorFullNameIsUnique()
    {
        VerticalImportTargetLevel[] targets =
        {
            new(1, "lvl-a", "North 1F", 0.0, gisLevelId: "north-1f", shortName: "1F", ordinal: 0),
            new(2, "lvl-b", "north 1f", 0.5, gisLevelId: "south-1f", shortName: "1f", ordinal: 0),
            new(3, "lvl-second", "Second", 4.0, gisLevelId: "second-2f", shortName: "2F", ordinal: 1),
        };
        VerticalCirculationLevel[] kanizuLevels =
        {
            new("north-1f", "main", 0, "North", 0.0, 10.0, "set"),
            new("second-2f", "main", 1, "Second", 4.0, 14.0, "set"),
        };
        VerticalCirculationShaft shaft = new(
            id: "shaft:elevator:ambig:ev1",
            buildingKey: "main",
            name: "EV Ambiguous",
            stopLevelIds: new[] { "north-1f", "second-2f" },
            minZMeters: 0.0,
            maxZMeters: 4.0,
            obb: new VerticalCirculationObb(new Vec2D(10.0, 5.0), null, new Vec2D(1.0, 0.0), new Vec2D(0.0, 1.0), 1.0, 1.0),
            outlineRingXy: Rect(9.0, 4.0, 11.0, 6.0),
            outlineRingWgs84: Array.Empty<Vec2D>(),
            doorFacingXy: new Vec2D(-1.0, 0.0),
            stopDoors: Array.Empty<VerticalCirculationStopDoor>(),
            sourceUnitIds: new[] { "ev_a1", "ev_a2" },
            sourceRevitKeys: Array.Empty<string>());

        VerticalCirculationDocument doc = new(
            VerticalCirculationDocument.ExpectedSchema,
            VerticalCirculationDocument.SupportedSchemaVersion,
            "Sample Station",
            "EPSG:4326",
            "enu_meters",
            DefaultOrigin,
            10.0,
            kanizuLevels,
            Array.Empty<VerticalCirculationFlight>(),
            new[] { shaft },
            Array.Empty<VerticalCirculationVoid>());

        VerticalImportPlan plan = VerticalImportPlanner.Plan(doc, targets);
        ElevatorShaftPlan ev = Assert.Single(plan.Elevators);

        Assert.Contains("verticalImport.warn.elevatorStopLevelTokenAmbiguous", ev.WarningKeys);
        Assert.Contains(plan.Warnings, w => w.Code == "VI-EV-004" && w.ItemId == shaft.Id);

        // Cross-swapped collision (Level A's Name == Level B's ShortName and vice versa) also warns.
        VerticalImportTargetLevel[] swappedTargets =
        {
            new(1, "lvl-a", "1F", 0.0, gisLevelId: "north-1f", shortName: "Level 1", ordinal: 0),
            new(2, "lvl-b", "level 1", 0.5, gisLevelId: "south-1f", shortName: "1f", ordinal: 0),
            new(3, "lvl-second", "Second", 4.0, gisLevelId: "second-2f", shortName: "2F", ordinal: 1),
        };
        VerticalImportPlan swappedPlan = VerticalImportPlanner.Plan(doc, swappedTargets);
        ElevatorShaftPlan swappedEv = Assert.Single(swappedPlan.Elevators);
        Assert.Contains("verticalImport.warn.elevatorStopLevelTokenAmbiguous", swappedEv.WarningKeys);
        Assert.Contains(swappedPlan.Warnings, w => w.Code == "VI-EV-004" && w.ItemId == shaft.Id);

        // On export, the ambiguous token is rejected into ambiguousNames rather than silently picking a floor.
        ElevatorStop[] exportStops =
        {
            new("lv-a", "North 1F", "1F", 0.0),
            new("lv-b", "north 1f", "1f", 0.5),
            new("lv-second", "Second", "2F", 4.0),
        };
        List<string> unknown = new();
        List<string> ambiguous = new();
        IReadOnlyList<string> resolved = VerticalCirculation.ResolveLevelsServed(
            exportStops,
            new[] { new ElevatorCar(1, 9.0, 4.0, 11.0, 6.0, ev.BaseElevationMeters, ev.BaseElevationMeters + ev.HeightMeters) },
            ev.GisLevelsServedValue,
            unknown,
            ambiguous);

        Assert.Equal(new[] { "lv-second" }, resolved);
        Assert.Empty(unknown);
        Assert.Single(ambiguous);
    }

    [Theory]
    [InlineData("、")]
    [InlineData(",")]
    [InlineData("，")]
    [InlineData(";")]
    [InlineData("；")]
    [InlineData("\n")]
    public void ElevatorStopLabelCannotAddOtherLevelsOnExport(string separator)
    {
        string name = "1F" + separator + "2F";
        VerticalCirculationShaft shaft = new(
            id: "express",
            buildingKey: "main",
            name: "Express",
            stopLevelIds: new[] { "b1f", "2f" },
            minZMeters: -4.0, maxZMeters: 4.0,
            obb: new VerticalCirculationObb(new Vec2D(10, 5), null, new Vec2D(1, 0), new Vec2D(0, 1), 1, 1),
            outlineRingXy: Rect(9, 4, 11, 6),
            outlineRingWgs84: Array.Empty<Vec2D>(),
            doorFacingXy: new Vec2D(-1, 0),
            stopDoors: Array.Empty<VerticalCirculationStopDoor>(),
            sourceUnitIds: new[] { "car" },
            sourceRevitKeys: Array.Empty<string>());
        var doc = MakeDoc(shafts: new[] { shaft });
        var targets = StandardTargetLevels().ToList();
        targets[0] = new(1, "lvl-b1f", name, -4, gisLevelId: "b1f", shortName: "L", ordinal: -1);
        targets.Add(new(4, "other", "Annex", 8, gisLevelId: "other", shortName: "l", ordinal: 2));

        var ev = Assert.Single(VerticalImportPlanner.Plan(doc, targets).Elevators);
        var stops = targets.Select(level => new ElevatorStop(level.ElementId.ToString(),
            level.Name, level.ShortName, 0)).ToArray();
        List<string> ambiguous = new();
        List<string> unknown = new();
        var resolved = VerticalCirculation.ResolveLevelsServed(stops, Array.Empty<ElevatorCar>(),
            ev.GisLevelsServedValue, unknown, ambiguous);
        Assert.Equal(new[] { "3" }, resolved);
        Assert.Equal(new[] { "L" }, ambiguous);
        Assert.Empty(unknown);

        // Neither label can represent one stop. An empty value would serve every floor the car spans.
        targets[0] = new(1, "lvl-b1f", name, -4, gisLevelId: "b1f", shortName: name, ordinal: -1);
        var skipped = VerticalImportPlanner.Plan(doc, targets);
        Assert.Equal(VerticalImportElementAction.SkipInvalid, Assert.Single(skipped.Elevators).Action);
        Assert.Contains(skipped.Warnings, w => w.Code == "VI-EV-005" && w.ItemId == shaft.Id);
    }

    private static VerticalCirculationDocument MakeDoc(
        IReadOnlyList<VerticalCirculationFlight>? flights = null,
        IReadOnlyList<VerticalCirculationShaft>? shafts = null,
        IReadOnlyList<VerticalCirculationVoid>? voids = null) =>
        new(
            VerticalCirculationDocument.ExpectedSchema,
            VerticalCirculationDocument.SupportedSchemaVersion,
            "Sample Station",
            "EPSG:4326",
            "enu_meters",
            DefaultOrigin,
            10.0,
            StandardKanizuLevels(),
            flights ?? Array.Empty<VerticalCirculationFlight>(),
            shafts ?? Array.Empty<VerticalCirculationShaft>(),
            voids ?? Array.Empty<VerticalCirculationVoid>());

    private static Vec2D[] Rect(double x0, double y0, double x1, double y1) =>
        new[]
        {
            new Vec2D(x0, y0),
            new Vec2D(x1, y0),
            new Vec2D(x1, y1),
            new Vec2D(x0, y1),
            new Vec2D(x0, y0),
        };
}
