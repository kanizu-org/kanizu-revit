using System;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Handover;

public sealed class ProjectedHandoverV2WallCutTests
{
    private const double Ft = ProjectedHandoverTransform.MetersToFeet;
    private const double Tol = ProjectedHandoverV2Placement.TypeDimensionToleranceFeet;

    private static LocalPoint3DFeet P(double xM, double yM, double zM) => new(xM * Ft, yM * Ft, zM * Ft);

    private static WallCutPlan PlanOnWall(
        LocalPoint3DFeet start,
        LocalPoint3DFeet end,
        double bottomM,
        double topM,
        LocalPoint3DFeet sillCenter,
        double widthM = 1.8,
        double heightM = 2.4) =>
        ProjectedHandoverV2WallCut.Plan(start, end, bottomM * Ft, topM * Ft, sillCenter, widthM * Ft, heightM * Ft, 0.5d);

    [Fact]
    public void CutsTheRequestedRectangleCentredOnTheWallLine()
    {
        WallCutPlan plan = PlanOnWall(P(0, 0, 0), P(10, 0, 0), 0, 4, P(5, 0.05, 0));

        Assert.Null(plan.Error);
        AssertPoint(P(4.1, 0, 0), plan.Rect!.Start);
        AssertPoint(P(5.9, 0, 2.4), plan.Rect.End);
    }

    [Fact]
    public void KeepsTheSillAndTheLevelElevationOfANonZeroBase()
    {
        // Level at +12.5 m, wall base offset +0.3 m, opening sill 0.9 m above the level.
        WallCutPlan plan = PlanOnWall(P(0, 0, 12.8), P(6, 0, 12.8), 12.8, 16.8, P(3, 0, 13.4), widthM: 0.9, heightM: 1.2);

        Assert.Null(plan.Error);
        Assert.Equal(13.4 * Ft, plan.Rect!.Start.ZFeet, 9);
        Assert.Equal(14.6 * Ft, plan.Rect.End.ZFeet, 9);
    }

    [Fact]
    public void FollowsATurnedWall()
    {
        double a = 30.0 * Math.PI / 180.0;
        Vec2D u = new(Math.Cos(a), Math.Sin(a));
        LocalPoint3DFeet start = P(2, 1, 0);
        LocalPoint3DFeet end = P(2 + (8 * u.X), 1 + (8 * u.Y), 0);
        // 4 m along the wall and 0.1 m off its location line.
        LocalPoint3DFeet center = P(2 + (4 * u.X) - (0.1 * u.Y), 1 + (4 * u.Y) + (0.1 * u.X), 0);

        WallCutPlan plan = PlanOnWall(start, end, 0, 4, center);

        Assert.Null(plan.Error);
        AssertPoint(P(2 + (3.1 * u.X), 1 + (3.1 * u.Y), 0), plan.Rect!.Start);
        AssertPoint(P(2 + (4.9 * u.X), 1 + (4.9 * u.Y), 2.4), plan.Rect.End);
        Assert.Null(ProjectedHandoverV2WallCut.Verify(plan.Rect, plan.Rect.End, plan.Rect.Start));
    }

    [Theory]
    [InlineData(0.5, 0.0, "fit")]
    [InlineData(9.5, 0.0, "fit")]
    [InlineData(5.0, 0.4, "from host wall")]
    public void RefusesACutThatLeavesTheWallLine(double alongM, double offsetM, string reason)
    {
        WallCutPlan plan = PlanOnWall(P(0, 0, 0), P(10, 0, 0), 0, 4, P(alongM, offsetM, 0));

        Assert.Null(plan.Rect);
        Assert.Contains(reason, plan.Error);
    }

    [Theory]
    [InlineData(0.3, 4.0, 0.0)] // wall base raised above the sill
    [InlineData(0.0, 2.0, 0.0)] // wall lower than the door head
    [InlineData(0.0, 4.0, 2.0)] // sill pushes the head through the wall top
    public void RefusesACutOutsideTheWallHeight(double bottomM, double topM, double sillM)
    {
        WallCutPlan plan = PlanOnWall(P(0, 0, 0), P(10, 0, 0), bottomM, topM, P(5, 0, sillM));

        Assert.Null(plan.Rect);
        Assert.Contains("height", plan.Error);
    }

    [Theory]
    [InlineData(0.0, 2.4)]
    [InlineData(1.8, 0.0)]
    [InlineData(double.NaN, 2.4)]
    public void RefusesAnInvalidSize(double widthM, double heightM)
    {
        WallCutPlan plan = PlanOnWall(P(0, 0, 0), P(10, 0, 0), 0, 4, P(5, 0, 0), widthM, heightM);

        Assert.Null(plan.Rect);
        Assert.NotNull(plan.Error);
    }

    [Fact]
    public void RefusesADegenerateWall()
    {
        Assert.NotNull(PlanOnWall(P(1, 1, 0), P(1, 1, 0), 0, 4, P(1, 1, 0)).Error);
    }

    [Fact]
    public void VerifyAcceptsTheBuiltRectangleInEitherCornerOrder()
    {
        WallCutRect rect = PlanOnWall(P(0, 0, 0), P(10, 0, 0), 0, 4, P(5, 0, 0)).Rect!;

        Assert.Null(ProjectedHandoverV2WallCut.Verify(rect, rect.Start, rect.End));
        Assert.Null(ProjectedHandoverV2WallCut.Verify(rect, rect.End, rect.Start));
        Assert.Null(ProjectedHandoverV2WallCut.Verify(rect, P(4.1, 0, 2.4), P(5.9, 0, 0)));
    }

    [Theory]
    [InlineData(3.8, 0.0, 6.2, 2.4, "2.4 x 2.4")] // a body-width cut: wider than requested
    [InlineData(4.1, 0.0, 5.9, 2.1, "1.8 x 2.1")] // shorter
    [InlineData(4.6, 0.0, 6.4, 2.4, "centre")] // right size, shifted along the wall
    [InlineData(4.1, 0.3, 5.9, 2.7, "sill")] // right size, raised
    public void VerifyRejectsAWrongCut(double x0, double z0, double x1, double z1, string reason)
    {
        WallCutRect rect = PlanOnWall(P(0, 0, 0), P(10, 0, 0), 0, 4, P(5, 0, 0)).Rect!;

        string? error = ProjectedHandoverV2WallCut.Verify(rect, P(x0, 0, z0), P(x1, 0, z1));

        Assert.NotNull(error);
        Assert.Contains(reason, error);
    }

    private static void AssertPoint(LocalPoint3DFeet expected, LocalPoint3DFeet actual)
    {
        Assert.True(
            Math.Abs(expected.XFeet - actual.XFeet) < Tol &&
            Math.Abs(expected.YFeet - actual.YFeet) < Tol &&
            Math.Abs(expected.ZFeet - actual.ZFeet) < Tol,
            $"expected ({expected.XFeet:F4}, {expected.YFeet:F4}, {expected.ZFeet:F4}) ft, got ({actual.XFeet:F4}, {actual.YFeet:F4}, {actual.ZFeet:F4}) ft");
    }
}
