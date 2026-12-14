using System;
using System.Collections.Generic;
using System.Linq;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Handover;

public sealed class ProjectedHandoverV2WallCutExportTests
{
    private const double Ft = ProjectedHandoverTransform.MetersToFeet;

    private static LocalPoint3DFeet P(double xM, double yM, double zM) => new(xM * Ft, yM * Ft, zM * Ft);

    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(30.0, 12.5)]
    [InlineData(137.0, -3.2)]
    [InlineData(-90.0, 0.0)]
    public void ExportsTheHostedRectangleOfA1800x2400CutAsItsPlanWidth(double degrees, double levelM)
    {
        double a = degrees * Math.PI / 180.0;
        Vec2D u = new(Math.Cos(a), Math.Sin(a));
        LocalPoint3DFeet start = P(2, 1, levelM);
        LocalPoint3DFeet end = P(2 + (8 * u.X), 1 + (8 * u.Y), levelM);
        // The opening point 4 m along the wall and 0.1 m off its location line, as the executor receives it.
        LocalPoint3DFeet sill = P(2 + (4 * u.X) - (0.1 * u.Y), 1 + (4 * u.Y) + (0.1 * u.X), levelM);
        WallCutRect rect = ProjectedHandoverV2WallCut.Plan(
            start, end, levelM * Ft, (levelM + 4) * Ft, sill, 1.8 * Ft, 2.4 * Ft, 0.5d).Rect!;

        // Revit's BoundaryRect gives the two opposite corners the executor verified.
        WallCutCenterline line = ProjectedHandoverV2WallCutExport.Centerline(rect.Start, rect.End)!;

        Assert.Equal(1.8 * Ft, Distance(line.Start, line.End), 6);
        Assert.Equal(levelM * Ft, line.Start.ZFeet, 6);
        Assert.Equal(levelM * Ft, line.End.ZFeet, 6);
        // Centred on the opening point projected onto the wall line, and lying on that line.
        Assert.Equal(2 + (4 * u.X), (line.Start.XFeet + line.End.XFeet) * 0.5 / Ft, 6);
        Assert.Equal(1 + (4 * u.Y), (line.Start.YFeet + line.End.YFeet) * 0.5 / Ft, 6);
        Assert.Equal(0.0, Cross(u, line.Start, start), 6);
        Assert.Equal(0.0, Cross(u, line.End, start), 6);
    }

    [Fact]
    public void GivesTheSameLineWhicheverCornerRevitListsFirst()
    {
        LocalPoint3DFeet low = P(4.1, 2, 0);
        LocalPoint3DFeet high = P(5.9, 2, 2.4);

        WallCutCenterline forward = ProjectedHandoverV2WallCutExport.Centerline(low, high)!;
        WallCutCenterline reversed = ProjectedHandoverV2WallCutExport.Centerline(high, low)!;

        Assert.Equal(forward.Start, reversed.Start);
        Assert.Equal(forward.End, reversed.End);
    }

    [Fact]
    public void KeepsTheSillOutOfThePlanLineButStaysAtTheCutBottom()
    {
        WallCutCenterline line = ProjectedHandoverV2WallCutExport.Centerline(P(1, 0, 0.9), P(2.8, 0, 3.3))!;

        Assert.Equal(0.9 * Ft, line.Start.ZFeet, 9);
        Assert.Equal(1.8 * Ft, Distance(line.Start, line.End), 9);
    }

    [Theory]
    [InlineData(1, 0, 0, 1, 0, 2.4)]
    [InlineData(1, 0, 0, 1.0005, 0, 2.4)]
    [InlineData(double.NaN, 0, 0, 2, 0, 2.4)]
    public void RejectsACutWithNoPlanWidth(double ax, double ay, double az, double bx, double by, double bz)
    {
        Assert.Null(ProjectedHandoverV2WallCutExport.Centerline(P(ax, ay, az), P(bx, by, bz)));
    }

    [Theory]
    [InlineData(ProjectedHandoverV2Planner.ShellOwnerApplicationId, "station:door-1", true)]
    [InlineData(ProjectedHandoverV2Planner.VerticalOwnerApplicationId, "station:door-1", true)]
    [InlineData(ProjectedHandoverV2Planner.ShellOwnerApplicationId, " ", false)]
    [InlineData(ProjectedHandoverV2Planner.ShellOwnerApplicationId, null, false)]
    [InlineData("Kanizu.ShellImport", "station:door-1", false)]
    [InlineData("kanizu.handoverv2.shell", "station:door-1", false)]
    [InlineData(null, "station:door-1", false)]
    public void ExportsOnlyCutsAV2HandoverSyncOwns(string? owner, string? key, bool expected)
    {
        Assert.Equal(expected, ProjectedHandoverV2WallCutExport.IsKanizuWallCut(owner, key));
    }

    [Fact]
    public void ExportsEachCutOnceUnlessItsOwnerAlreadyEmittedTheDoor()
    {
        var cuts = new[]
        {
            (Id: 12L, Key: "s:door-b"),
            (Id: 10L, Key: "s:door-a"),
            (Id: 12L, Key: "s:door-b"),
            (Id: 11L, Key: "s:door-c"),
        };

        IReadOnlyList<(long Id, string Key)> chosen = ProjectedHandoverV2WallCutExport.Select(
            cuts, c => c.Id, c => (ProjectedHandoverV2Planner.ShellOwnerApplicationId, c.Key),
            new HashSet<(string, string)>
            {
                (ProjectedHandoverV2Planner.ShellOwnerApplicationId, "s:door-c"),
                (ProjectedHandoverV2Planner.VerticalOwnerApplicationId, "s:door-b"),
                ("Kanizu.ShellImport", "s:door-a"),
            });

        Assert.Equal(new long[] { 10, 12 }, chosen.Select(c => c.Id).ToArray());
    }

    [Theory]
    [InlineData(12.5, 12.5, true)]
    [InlineData(12.6, 12.5, true)]
    [InlineData(16.5, 12.5, false)]
    [InlineData(8.5, 12.5, false)]
    public void PutsALinkedCutOnTheLevelOfItsWall(double wallLevelM, double exportLevelM, bool expected)
    {
        Assert.Equal(expected, ProjectedHandoverV2WallCutExport.IsOnLevel(wallLevelM * Ft, exportLevelM * Ft));
    }

    private static double Distance(LocalPoint3DFeet a, LocalPoint3DFeet b) =>
        Math.Sqrt(Math.Pow(a.XFeet - b.XFeet, 2) + Math.Pow(a.YFeet - b.YFeet, 2));

    private static double Cross(Vec2D u, LocalPoint3DFeet p, LocalPoint3DFeet origin) =>
        Vec2D.Cross(u, new Vec2D(p.XFeet - origin.XFeet, p.YFeet - origin.YFeet)) / Ft;
}
