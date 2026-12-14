using System;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Handover;

/// <summary>
/// Gate, locker, escalator and moving-walkway placement against the Starter Kit families' real coarse footprints.
/// Plan coordinates in these tests are local metres (the synthetic transform has no rotation or scale).
/// </summary>
public sealed partial class ProjectedHandoverV2Tests
{
    private const double M = ProjectedHandoverTransform.MetersToFeet;
    private const double GeometryTolM = 1e-6d;

    [Theory]
    [InlineData("KNZ_FIX_TicketGateBank", "Width", "Depth")]
    [InlineData("KNZ_CIRC_Escalator", "Width", "Length")]
    [InlineData("KNZ_CIRC_MovingWalkway", "Width", "Length")]
    public void Placement_KitFootprintStartsAtOriginAndDimensionsAreTypeParameters(string family, string xParam, string yParam)
    {
        FamilyGeometryPlan plan = KitPlan(family);
        PlanPoint3D[] footprint = plan.CoarsePrimitives.SelectMany(p => p.ProfileVertices).ToArray();

        Assert.Equal(0.0d, footprint.Min(v => v.XMm), 6);
        Assert.Equal(0.0d, footprint.Min(v => v.YMm), 6);
        Assert.Equal(KitTypeMm(family, xParam), footprint.Max(v => v.XMm), 6);
        Assert.Equal(KitTypeMm(family, yParam), footprint.Max(v => v.YMm), 6);
        Assert.All(plan.DimensionParameters, d => Assert.False(d.IsInstance, $"{family} {d.Name}"));
    }

    [Fact]
    public void Placement_FixtureGateDoesNotFitKitTypeAndBuildsExactBox()
    {
        (JObject shell, _) = BuildFullTwelveKindPair(SyntheticModelId, 1);
        ProjectedGateElement gate = ParseShell(shell).Gates.Single();

        FixturePlacement placement = ProjectedHandoverV2Placement.Gate(Local(gate.Start), Local(gate.End), gate.DepthMeters, gate.HeightMeters);

        Assert.False(placement.TypeMatches(KitType("KNZ_FIX_TicketGateBank")));
        AssertBoxCorners(placement.Box, (2, 1.3), (6, 1.3), (6, 2.7), (2, 2.7));
        Assert.Equal(1.0d, placement.Box.HeightFeet / M, 9);
    }

    [Theory]
    [InlineData(0d)]
    [InlineData(30d)]
    [InlineData(90d)]
    [InlineData(180d)]
    [InlineData(247.5d)]
    public void Placement_KitSizedGateFamilyCoversSourceFootprint(double headingDeg)
    {
        Vec2D start = new(5, -3);
        Vec2D end = start + (Heading(headingDeg) * 3.2d);
        FixturePlacement placement = ProjectedHandoverV2Placement.Gate(At(start), At(end), 1.6d, 0.96d);

        Assert.True(placement.TypeMatches(KitType("KNZ_FIX_TicketGateBank")));
        AssertFamilyCoversBox("KNZ_FIX_TicketGateBank", placement);
        AssertBoxCorners(placement.Box, Plus(start, headingDeg, 0, -0.8), Plus(start, headingDeg, 3.2, -0.8),
            Plus(start, headingDeg, 3.2, 0.8), Plus(start, headingDeg, 0, 0.8));
    }

    [Fact]
    public void Placement_GateTypeMustDeclareEveryDimension()
    {
        FixturePlacement placement = ProjectedHandoverV2Placement.Gate(At(new Vec2D(0, 0)), At(new Vec2D(3.2, 0)), 1.6d, 0.96d);
        Func<string, double?> kit = KitType("KNZ_FIX_TicketGateBank");

        Assert.False(placement.TypeMatches(name => name == "Height" ? null : kit(name)));
        Assert.False(placement.TypeMatches(name => name == "Depth" ? kit(name) + (0.01d * M) : kit(name)));
        Assert.True(placement.TypeMatches(name => name == "Depth" ? kit(name) + (0.004d * M) : kit(name)));
    }

    [Fact]
    public void Placement_LockerHasNoKnownFamilyFrameAndBuildsExactBox()
    {
        (JObject shell, _) = BuildFullTwelveKindPair(SyntheticModelId, 1);
        ProjectedLockerElement locker = ParseShell(shell).Lockers.Single();

        FixturePlacement placement = ProjectedHandoverV2Placement.Locker(Local(locker.Start), Local(locker.End), locker.DepthMeters, locker.HeightMeters);

        Assert.Null(placement.Family);
        Assert.False(placement.TypeMatches(_ => 0.0d));
        AssertBoxCorners(placement.Box, (1, 6.7), (4, 6.7), (4, 7.3), (1, 7.3));
    }

    [Theory]
    [InlineData(90d, false)]
    [InlineData(0d, false)]
    [InlineData(-37d, false)]
    [InlineData(90d, true)]
    [InlineData(200d, true)]
    public void Placement_KitSizedEscalatorFamilyFollowsCenterlineFromLowerEnd(double headingDeg, bool pathStartsHigh)
    {
        Vec2D low = new(0, 0);
        Vec2D high = low + (Heading(headingDeg) * 9.6d);
        LocalPoint3DFeet lowPt = At(low, 0.0d);
        LocalPoint3DFeet highPt = At(high, 4.2d);

        FixturePlacement placement = pathStartsHigh
            ? ProjectedHandoverV2Placement.Escalator(highPt, lowPt, 1.2d, null)
            : ProjectedHandoverV2Placement.Escalator(lowPt, highPt, 1.2d, null);

        Assert.True(placement.TypeMatches(KitType("KNZ_CIRC_Escalator")));
        AssertFamilyCoversBox("KNZ_CIRC_Escalator", placement);
        // The lower landing (family Y = 0) sits at the low end and the upper landing at the high end, on the centerline.
        AssertNear(low, FamilyPoint(placement, 600, 0));
        AssertNear(high, FamilyPoint(placement, 600, 9600));
        Assert.Equal(0.0d, placement.Family!.Value.ZFeet, 9);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Placement_UpperBridgeExtendsBoxBeyondHigherEnd(bool pathStartsHigh)
    {
        LocalPoint3DFeet lowPt = At(new Vec2D(0, 0), 0.0d);
        LocalPoint3DFeet highPt = At(new Vec2D(0, 9.6), 4.2d);

        FixturePlacement placement = pathStartsHigh
            ? ProjectedHandoverV2Placement.Escalator(highPt, lowPt, 1.2d, 1.25d)
            : ProjectedHandoverV2Placement.Escalator(lowPt, highPt, 1.2d, 1.25d);

        Assert.False(placement.TypeMatches(KitType("KNZ_CIRC_Escalator")));
        Func<string, double?> kit = KitType("KNZ_CIRC_Escalator");
        Assert.True(placement.TypeMatches(name => name == "UpperBridgeLength" ? 1.25d * M : kit(name)));
        AssertBoxCorners(placement.Box, (0.6, 0), (0.6, 10.85), (-0.6, 10.85), (-0.6, 0));
        Assert.Equal(0.0d, placement.Box.BaseZFeet, 9);
    }

    [Theory]
    [InlineData(1.25d, 12.5d)]
    [InlineData(null, 11.25d)]
    public void Placement_FixtureEscalatorBoxCoversRunAndUpperBridge(double? bridge, double expectedEndX)
    {
        (_, JObject vertical) = BuildFullTwelveKindPair(SyntheticModelId, 1);
        JObject attrs = (JObject)Element(vertical, "escalator:es1")["sync"]!["facets"]!["attrs"]!;
        if (bridge is null)
        {
            attrs.Remove("upper_bridge_s_m");
        }

        ProjectedEscalatorElement esc = ParseVertical(Resign(vertical)).Escalators.Single(e => e.SyncKey == "escalator:es1");
        Assert.Equal(bridge, esc.UpperBridgeSMeters);

        FixturePlacement placement = ProjectedHandoverV2Placement.Escalator(Local(esc.Start), Local(esc.End), esc.WidthMeters, esc.UpperBridgeSMeters);

        Assert.False(placement.TypeMatches(KitType(esc.Family)));
        AssertBoxCorners(placement.Box, (0, 13.4), (expectedEndX, 13.4), (expectedEndX, 14.6), (0, 14.6));
        Assert.Equal(4.5d + 1.0d, placement.Box.HeightFeet / M, 9);
    }

    [Fact]
    public void Placement_LevelMovingWalkwayUsesKitTypeOnlyAtKitLength()
    {
        FixturePlacement kitSized = ProjectedHandoverV2Placement.Escalator(At(new Vec2D(0, 17)), At(new Vec2D(12, 17)), 1.4d, null);
        Assert.True(kitSized.TypeMatches(KitType("KNZ_CIRC_MovingWalkway")));
        AssertFamilyCoversBox("KNZ_CIRC_MovingWalkway", kitSized);

        (_, JObject vertical) = BuildFullTwelveKindPair(SyntheticModelId, 1);
        ProjectedEscalatorElement walkway = ParseVertical(vertical).Escalators.Single(e => e.SyncKey == "escalator:mw1");
        FixturePlacement fixture = ProjectedHandoverV2Placement.Escalator(Local(walkway.Start), Local(walkway.End), walkway.WidthMeters, null);
        Assert.False(fixture.TypeMatches(KitType(walkway.Family)));
        AssertBoxCorners(fixture.Box, (0, 16.3), (15, 16.3), (15, 17.7), (0, 17.7));
    }

    private static FamilyGeometryPlan KitPlan(string family)
    {
        StarterKitSpec kit = StarterKitSpecLoader.LoadEmbedded().Spec!;
        return FamilyGeometryPlanBuilder.Build(kit.FindFamily(family)!, kit);
    }

    private static double KitTypeMm(string family, string name) =>
        KitPlan(family).DimensionParameters.Single(d => d.Name == name).ValueMm;

    /// <summary>Reads type parameters the way the executor reads a loaded Starter Kit <c>FamilySymbol</c>.</summary>
    private static Func<string, double?> KitType(string family)
    {
        FamilyGeometryPlan plan = KitPlan(family);
        return name => plan.DimensionParameters.FirstOrDefault(d => d.Name == name && !d.IsInstance)?.ValueFeet;
    }

    private static LocalPoint3DFeet Local(ProjectedPoint3D point) => SyntheticTransform().ToLocalPoint3D(point, 0.0d);

    private static LocalPoint3DFeet At(Vec2D xyMeters, double zMeters = 0.0d) =>
        new(xyMeters.X * M, xyMeters.Y * M, zMeters * M);

    private static Vec2D Heading(double degrees) =>
        new(Math.Cos(degrees * Math.PI / 180.0d), Math.Sin(degrees * Math.PI / 180.0d));

    private static (double, double) Plus(Vec2D origin, double headingDeg, double along, double left)
    {
        Vec2D u = Heading(headingDeg);
        Vec2D p = origin + (u * along) + (new Vec2D(-u.Y, u.X) * left);
        return (p.X, p.Y);
    }

    /// <summary>A family-local point (mm) in plan metres after the instance placement.</summary>
    private static Vec2D FamilyPoint(FixturePlacement placement, double xMm, double yMm)
    {
        FamilyPlacementFeet family = placement.Family!.Value;
        Vec2D local = new(xMm / 304.8d, yMm / 304.8d);
        Vec2D feet = family.Origin + ProjectedHandoverV2Placement.Rotate(local, family.RotationRadians);
        return feet * (1.0d / M);
    }

    /// <summary>The kit family's real coarse footprint, placed as the executor places it, matches the source box.</summary>
    private static void AssertFamilyCoversBox(string family, FixturePlacement placement)
    {
        Vec2D[] placed = KitPlan(family).CoarsePrimitives
            .SelectMany(p => p.ProfileVertices)
            .Select(v => FamilyPoint(placement, v.XMm, v.YMm))
            .ToArray();
        PlanBoxFeet box = placement.Box;
        Vec2D center = box.Center * (1.0d / M);
        Vec2D left = new(-box.Axis.Y, box.Axis.X);
        double[] along = placed.Select(p => Vec2D.Dot(p - center, box.Axis)).ToArray();
        double[] across = placed.Select(p => Vec2D.Dot(p - center, left)).ToArray();

        Assert.Equal(-box.LengthFeet / M / 2, along.Min(), 6);
        Assert.Equal(box.LengthFeet / M / 2, along.Max(), 6);
        Assert.Equal(-box.WidthFeet / M / 2, across.Min(), 6);
        Assert.Equal(box.WidthFeet / M / 2, across.Max(), 6);
    }

    /// <summary>Box corners in plan metres, counterclockwise from the start-right corner.</summary>
    private static void AssertBoxCorners(PlanBoxFeet box, params (double X, double Y)[] expected)
    {
        Vec2D c = box.Center * (1.0d / M);
        Vec2D u = box.Axis * (box.LengthFeet / M / 2);
        Vec2D v = new Vec2D(-box.Axis.Y, box.Axis.X) * (box.WidthFeet / M / 2);
        Vec2D[] actual = { c - u - v, c + u - v, c + u + v, c - u + v };
        for (int i = 0; i < 4; i++)
        {
            AssertNear(new Vec2D(expected[i].X, expected[i].Y), actual[i]);
        }
    }

    private static void AssertNear(Vec2D expected, Vec2D actual)
    {
        Assert.True(
            Math.Abs(expected.X - actual.X) < GeometryTolM && Math.Abs(expected.Y - actual.Y) < GeometryTolM,
            $"Expected ({expected.X:F6}, {expected.Y:F6}) m, got ({actual.X:F6}, {actual.Y:F6}) m.");
    }
}
