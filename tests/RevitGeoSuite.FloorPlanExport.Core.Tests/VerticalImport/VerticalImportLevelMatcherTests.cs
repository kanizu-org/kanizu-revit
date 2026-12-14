using System.Collections.Generic;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.VerticalImport;

public sealed class VerticalImportLevelMatcherTests
{
    [Fact]
    public void MatchesByPriority_UserOverride_GisLevelId_NormalizedName_Ordinal_Elevation()
    {
        VerticalCirculationLevel[] kanizuLevels =
        {
            new("b2f", "main", -2, "B2F", -8.0, 2.0, "set"),
            new("main:b1f_ord-1", "main", -1, "B1F", -4.0, 6.0, "set"),
            new("1f", "main", 0, "1F", 0.0, 10.0, "set"),
            new("2f", "main", 1, "Second Floor", 4.2, 14.2, "set"),
            new("mezz", "main", 99, "Mezzanine", 2.1, 12.1, "set"),
            new("roof", "main", 3, "RF", 12.0, 22.0, "set"),
        };

        VerticalImportTargetLevel[] targets =
        {
            new(101, "uid-101", "Custom Override Target", -8.0, gisLevelId: null, shortName: "OV", ordinal: -99),
            new(102, "uid-102", "Basement 1", -4.0, gisLevelId: "b1f", shortName: "B1", ordinal: -1),
            new(103, "uid-103", "1F", 0.0, gisLevelId: null, shortName: "1F", ordinal: 0),
            new(104, "uid-104", "Level Two", 4.2, gisLevelId: null, shortName: null, ordinal: 1),
            new(105, "uid-105", "Intermediate Slab", 2.05, gisLevelId: null, shortName: null, ordinal: null),
        };

        Dictionary<string, long> overrides = new()
        {
            ["b2f"] = 101,
        };

        IReadOnlyList<VerticalImportLevelMatch> matches = VerticalImportLevelMatcher.MatchLevels(
            kanizuLevels,
            targets,
            overrides,
            elevationToleranceMeters: 0.35);

        Assert.Equal(6, matches.Count);

        Assert.Equal(VerticalLevelMatchKind.UserOverride, matches[0].MatchKind);
        Assert.Equal(101, matches[0].TargetLevel!.ElementId);

        Assert.Equal(VerticalLevelMatchKind.GisLevelId, matches[1].MatchKind);
        Assert.Equal(102, matches[1].TargetLevel!.ElementId);

        Assert.Equal(VerticalLevelMatchKind.NormalizedName, matches[2].MatchKind);
        Assert.Equal(103, matches[2].TargetLevel!.ElementId);

        Assert.Equal(VerticalLevelMatchKind.Ordinal, matches[3].MatchKind);
        Assert.Equal(104, matches[3].TargetLevel!.ElementId);

        Assert.Equal(VerticalLevelMatchKind.Elevation, matches[4].MatchKind);
        Assert.Equal(105, matches[4].TargetLevel!.ElementId);

        Assert.Equal(VerticalLevelMatchKind.Unmatched, matches[5].MatchKind);
        Assert.Null(matches[5].TargetLevel);
    }

    [Fact]
    public void ElevationMatchCalibratesVerticalDatumOffset()
    {
        VerticalCirculationLevel[] kanizuLevels =
        {
            new("1f", "main", 0, "1F", 0.0, 10.0, "set"),
            new("unlabelled_upper", "main", 1, "Upper Deck", 4.5, 14.5, "set"),
        };

        // Revit elevations are shifted by +10.0 m (Tokyo Peil datum) relative to Kanizu z_m.
        VerticalImportTargetLevel[] targets =
        {
            new(201, "uid-201", "1F", 10.0, gisLevelId: "1f", shortName: "1F", ordinal: 0),
            new(202, "uid-202", "Deck Level", 14.45, gisLevelId: null, shortName: null, ordinal: null),
        };

        IReadOnlyList<VerticalImportLevelMatch> matches = VerticalImportLevelMatcher.MatchLevels(kanizuLevels, targets);

        Assert.Equal(VerticalLevelMatchKind.GisLevelId, matches[0].MatchKind);
        Assert.Equal(VerticalLevelMatchKind.Elevation, matches[1].MatchKind);
        Assert.Equal(202, matches[1].TargetLevel!.ElementId);
        Assert.InRange(matches[1].ElevationDeltaMeters, -0.1, 0.1);
    }

    [Fact]
    public void MatchLevels_AmbiguousCaseInsensitiveTargetCollision_DoesNotSilentlyPickAFloor()
    {
        VerticalCirculationLevel[] kanizuLevels =
        {
            new("k-hall", "main", 0, "Hall", 0.0, 10.0, "set"),
        };
        VerticalImportTargetLevel[] targets =
        {
            new(301, "uid-301", "Hall", 5.0, gisLevelId: null, shortName: null, ordinal: null),
            new(302, "uid-302", "hall", 9.0, gisLevelId: null, shortName: null, ordinal: null),
        };

        IReadOnlyList<VerticalImportLevelMatch> matches = VerticalImportLevelMatcher.MatchLevels(kanizuLevels, targets);

        Assert.Equal(VerticalLevelMatchKind.Unmatched, matches[0].MatchKind);
        Assert.Null(matches[0].TargetLevel);
    }

    [Fact]
    public void MatchLevels_AmbiguousCaseInsensitiveKanizuCollision_DoesNotSilentlyPickAFloor()
    {
        VerticalCirculationLevel[] kanizuLevels =
        {
            new("k-upper", "main", 0, "Hall", 0.0, 10.0, "set"),
            new("k-lower", "main", 1, "hall", 10.0, 20.0, "set"),
        };
        VerticalImportTargetLevel[] targets =
        {
            new(401, "uid-401", "HALL", 5.0, gisLevelId: null, shortName: null, ordinal: null),
        };

        IReadOnlyList<VerticalImportLevelMatch> matches = VerticalImportLevelMatcher.MatchLevels(kanizuLevels, targets);

        Assert.All(matches, m =>
        {
            Assert.Equal(VerticalLevelMatchKind.Unmatched, m.MatchKind);
            Assert.Null(m.TargetLevel);
        });
    }

    [Fact]
    public void MatchLevels_GisLevelIdPriorityRunsBeforeNormalizedNameAcrossAllLevels()
    {
        VerticalCirculationLevel[] kanizuLevels =
        {
            new("k-name-only", "main", 0, "1F", 0.0, 10.0, "set"),
            new("k-explicit-id", "main", 1, "Ground", 4.0, 14.0, "set"),
        };
        VerticalImportTargetLevel[] targets =
        {
            new(501, "uid-501", "1F", 4.0, gisLevelId: "k-explicit-id", shortName: "1F", ordinal: 1),
        };

        IReadOnlyList<VerticalImportLevelMatch> matches = VerticalImportLevelMatcher.MatchLevels(kanizuLevels, targets);

        Assert.Equal(VerticalLevelMatchKind.Unmatched, matches[0].MatchKind);
        Assert.Equal(VerticalLevelMatchKind.GisLevelId, matches[1].MatchKind);
        Assert.Equal(501, matches[1].TargetLevel!.ElementId);
    }
}
