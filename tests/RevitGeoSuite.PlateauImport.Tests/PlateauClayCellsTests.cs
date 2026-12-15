using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using RevitGeoSuite.PlateauImport;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

/// <summary>Synthetic fixtures in project metres; the grid has 200 m cells counted from the project origin.</summary>
internal static class ClayFixtures
{
    public const double Tolerance = 0.0025602645572916664d;

    public static double Ft(double meters) => meters / 0.3048d;

    public static (double XFeet, double YFeet)[] Rect(double x0, double y0, double x1, double y1)
        => new[] { (Ft(x0), Ft(y0)), (Ft(x1), Ft(y0)), (Ft(x1), Ft(y1)), (Ft(x0), Ft(y1)) };

    public static ContextShapePlan Shape(
        string id,
        PlateauFeatureType type,
        (double XFeet, double YFeet)[] outer,
        string tile = "53394611",
        double baseMeters = 3,
        double heightMeters = 12,
        params (double XFeet, double YFeet)[][] holes)
        => new ContextShapePlan
        {
            DisplayName = id,
            SourceFeatureId = id,
            FeatureType = type,
            TileId = tile,
            SourceFilePath = @"C:\data\udx\bldg\" + tile + "_bldg_6697_op.gml",
            GeometryMode = PlateauGeometryImportMode.LightweightExtrusion,
            FootprintPointsFeet = outer,
            InteriorFootprintRingsFeet = holes.Select(h => (IReadOnlyCollection<(double XFeet, double YFeet)>)h).ToArray(),
            BaseElevationFeet = Ft(baseMeters),
            HeightFeet = Ft(heightMeters)
        };

    public static ContextShapePlan Building(string id, double x0, double y0, double x1, double y1, double heightMeters = 12, string tile = "53394611")
        => Shape(id, PlateauFeatureType.Building, Rect(x0, y0, x1, y1), tile, heightMeters: heightMeters);

    public static ContextImportPlan Plan(params ContextShapePlan[] shapes) => new ContextImportPlan
    {
        SourceFolderPath = @"C:\data",
        GeometryImportMode = PlateauGeometryImportMode.LightweightExtrusion,
        Shapes = shapes
    };

    public static PlateauClayCellPlan Cells(ContextImportPlan plan) => PlateauClayCellPlanner.Plan(plan, Tolerance);

    public static PlateauClayCellPlan Cells(params ContextShapePlan[] shapes) => Cells(Plan(shapes));

    public static double Area(IReadOnlyList<(double XFeet, double YFeet)> ring) => Math.Abs(PlateauExtrusionProfileBuilder.ComputeSignedArea(ring));
}

public sealed class PlateauClayCellPlannerTests
{
    [Theory]
    [InlineData(0d, 0d, 0L, 0L)]
    [InlineData(199.999d, 0.001d, 0L, 0L)]
    [InlineData(200d, 399.9d, 1L, 1L)]
    [InlineData(-0.001d, -200d, -1L, -1L)]
    [InlineData(-200.001d, 1000d, -2L, 5L)]
    public void Cells_are_200_m_squares_counted_from_the_project_origin(double xMeters, double yMeters, long cellX, long cellY)
    {
        Assert.Equal((cellX, cellY), PlateauClayGrid.CellOf(ClayFixtures.Ft(xMeters), ClayFixtures.Ft(yMeters)));
    }

    [Fact]
    public void A_partition_names_the_tile_and_cell_and_nothing_else_parses()
    {
        string partition = PlateauClayGrid.Partition("53394611", (-3, 12));

        Assert.Equal("53394611/200m/-3_12", partition);
        Assert.True(PlateauClayGrid.TryParsePartition(partition, out string tile, out (long X, long Y) cell));
        Assert.Equal("53394611", tile);
        Assert.Equal((-3L, 12L), cell);
        foreach (string other in new[] { "project", "53394611/100m/1_2", "53394611/200m/1_2/x", "/200m/1_2", "53394611/200m/01_2", "53394611/200m/1,2", "53394611/200m/1_+2" })
        {
            Assert.False(PlateauClayGrid.TryParsePartition(other, out _, out _), other);
        }
    }

    [Fact]
    public void Each_tile_cell_and_layer_becomes_one_cell_with_a_stamped_identity()
    {
        PlateauClayCellPlan plan = ClayFixtures.Cells(
            ClayFixtures.Building("b1", 10, 10, 30, 30),
            ClayFixtures.Building("b2", 50, 50, 70, 80),
            ClayFixtures.Building("b3", 250, 10, 270, 30),
            ClayFixtures.Building("b4", 10, 10, 30, 30, tile: "53394612"),
            ClayFixtures.Shape("r1", PlateauFeatureType.Road, ClayFixtures.Rect(0, 0, 100, 5)));

        Assert.Equal(new[] { "53394611/building", "53394611/road", "53394612/building" }, plan.Scopes.Select(s => s.TileId + "/" + s.Layer));
        PlateauClayScope buildings = plan.Scopes[0];
        Assert.True(buildings.IsComplete);
        Assert.Equal(
            new[] { "local/building/53394611/200m/0_0", "local/building/53394611/200m/1_0" },
            buildings.Cells.Select(c => c.Identity.ToString()));
        PlateauClayCell first = buildings.Cells[0];
        Assert.Equal(new[] { "b1", "b2" }, first.Manifest.FeatureIds);
        Assert.Equal(2, first.Manifest.Solids);
        Assert.Equal(new[] { "b1", "b2" }, first.Members.Select(m => m.FeatureId));
        Assert.True(PlateauContextOwnership.IsRevision(first.Revision));
        Assert.Equal(first.Revision, first.Manifest.Revision);
        Assert.Equal("landUse", PlateauClayGrid.LayerOf(PlateauFeatureType.LandUse));
        Assert.All(Enum.GetValues(typeof(PlateauFeatureType)).Cast<PlateauFeatureType>(), type => Assert.True(PlateauContextOwnership.IsKnownLayer(PlateauClayGrid.LayerOf(type))));
    }

    [Fact]
    public void A_building_across_a_cell_edge_stays_whole_in_the_cell_of_its_interior_point()
    {
        // 190..240 m: most of the footprint, and its interior point, lie in cell 1.
        PlateauClayCellPlan plan = ClayFixtures.Cells(ClayFixtures.Building("b", 150, 10, 290, 30));

        PlateauClayCell cell = Assert.Single(Assert.Single(plan.Scopes).Cells);
        Assert.Equal((1L, 0L), cell.Cell);
        PlateauClayMember member = Assert.Single(cell.Members);
        Assert.Equal(ClayFixtures.Area(ClayFixtures.Rect(150, 10, 290, 30)), ClayFixtures.Area(member.Profile.OuterRingFeet), 6);
    }

    [Fact]
    public void An_area_surface_is_clipped_at_cell_edges_keeping_holes_height_and_total_area()
    {
        ContextShapePlan landUse = ClayFixtures.Shape(
            "luse_1",
            PlateauFeatureType.LandUse,
            ClayFixtures.Rect(100, 20, 300, 80),
            baseMeters: 4.5,
            heightMeters: 0.2,
            holes: new[] { ClayFixtures.Rect(120, 40, 140, 60) });

        PlateauClayScope scope = Assert.Single(ClayFixtures.Cells(landUse).Scopes);

        Assert.Equal(new[] { (0L, 0L), (1L, 0L) }, scope.Cells.Select(c => c.Cell));
        PlateauClayMember west = Assert.Single(scope.Cells[0].Members);
        PlateauClayMember east = Assert.Single(scope.Cells[1].Members);
        Assert.Single(west.Profile.InteriorRingsFeet);
        Assert.Empty(east.Profile.InteriorRingsFeet);
        Assert.All(new[] { west, east }, m =>
        {
            Assert.Equal(ClayFixtures.Ft(4.5), m.BaseElevationFeet);
            Assert.Equal(ClayFixtures.Ft(0.2), m.HeightFeet);
            Assert.Equal("luse_1", PlateauClayCell.BaseFeatureId(m.FeatureId));
        });
        double source = ClayFixtures.Area(ClayFixtures.Rect(100, 20, 300, 80)) - ClayFixtures.Area(ClayFixtures.Rect(120, 40, 140, 60));
        double pieces = scope.Cells.SelectMany(c => c.Members).Sum(m => m.Volume() / m.HeightFeet);
        Assert.Equal(source, pieces, 3);
        Assert.Equal(west.Profile.OuterRingFeet.Max(p => p.XFeet), ClayFixtures.Ft(200), 6);
    }

    [Fact]
    public void An_area_cut_in_two_inside_one_cell_keeps_both_pieces_as_one_feature()
    {
        // A U shape whose arms reach into the next cell: two separate pieces there.
        (double, double)[] u =
        {
            (ClayFixtures.Ft(150), ClayFixtures.Ft(0)), (ClayFixtures.Ft(260), ClayFixtures.Ft(0)), (ClayFixtures.Ft(260), ClayFixtures.Ft(10)),
            (ClayFixtures.Ft(190), ClayFixtures.Ft(10)), (ClayFixtures.Ft(190), ClayFixtures.Ft(20)), (ClayFixtures.Ft(260), ClayFixtures.Ft(20)),
            (ClayFixtures.Ft(260), ClayFixtures.Ft(30)), (ClayFixtures.Ft(150), ClayFixtures.Ft(30))
        };

        PlateauClayCell east = ClayFixtures.Cells(ClayFixtures.Shape("road_9", PlateauFeatureType.Road, u)).Scopes[0].Cells.Single(c => c.Cell == (1L, 0L));

        Assert.Equal(new[] { "road_9#1", "road_9#2" }, east.Members.Select(m => m.FeatureId));
        Assert.Equal(new[] { "road_9" }, east.Manifest.FeatureIds);
        Assert.Equal(2, east.Manifest.Solids);
    }

    [Fact]
    public void Bridge_parts_stay_together_with_their_largest_part()
    {
        PlateauClayCellPlan plan = ClayFixtures.Cells(
            ClayFixtures.Shape("brid_1::1", PlateauFeatureType.Bridge, ClayFixtures.Rect(150, 0, 199, 10)),
            ClayFixtures.Shape("brid_1::2", PlateauFeatureType.Bridge, ClayFixtures.Rect(201, 0, 300, 10)));

        PlateauClayCell cell = Assert.Single(Assert.Single(plan.Scopes).Cells);
        Assert.Equal((1L, 0L), cell.Cell);
        Assert.Equal(2, cell.Members.Count);
        Assert.Equal(new[] { "brid_1" }, cell.Manifest.FeatureIds);
    }

    [Fact]
    public void The_revision_follows_exact_geometry_and_feature_ids_but_not_order_paths_names_or_tile_neighbours()
    {
        ContextShapePlan[] shapes = { ClayFixtures.Building("b1", 10, 10, 30, 30), ClayFixtures.Building("b2", 50, 50, 70, 80) };
        string revision = ClayFixtures.Cells(shapes).Scopes[0].Cells[0].Revision;

        Assert.Equal(revision, ClayFixtures.Cells(shapes.Reverse().ToArray()).Scopes[0].Cells[0].Revision);

        ContextShapePlan renamed = ClayFixtures.Building("b2", 50, 50, 70, 80);
        renamed.SourceFilePath = @"D:\elsewhere\2024\lod2\file.gml";
        renamed.DisplayName = "Station tower";
        Assert.Equal(revision, ClayFixtures.Cells(shapes[0], renamed).Scopes[0].Cells[0].Revision);

        Assert.Equal(revision, ClayFixtures.Cells(shapes[0], shapes[1], ClayFixtures.Building("b9", 250, 10, 270, 30)).Scopes[0].Cells[0].Revision);

        Assert.NotEqual(revision, ClayFixtures.Cells(shapes[0], ClayFixtures.Building("b2", 50, 50, 70, 80.000001)).Scopes[0].Cells[0].Revision);
        Assert.NotEqual(revision, ClayFixtures.Cells(shapes[0], ClayFixtures.Building("b2", 50, 50, 70, 80, heightMeters: 12.5)).Scopes[0].Cells[0].Revision);
        Assert.NotEqual(revision, ClayFixtures.Cells(shapes[0], ClayFixtures.Building("b2x", 50, 50, 70, 80)).Scopes[0].Cells[0].Revision);
        Assert.NotEqual(revision, ClayFixtures.Cells(shapes[0]).Scopes[0].Cells[0].Revision);
    }

    [Fact]
    public void Manifest_bounds_and_volume_describe_the_planned_solids()
    {
        PlateauClayCell cell = ClayFixtures.Cells(ClayFixtures.Building("b1", 10, 10, 30, 30, heightMeters: 12)).Scopes[0].Cells[0];

        PlateauClayBounds b = cell.Manifest.Bounds;
        Assert.Equal(new[] { ClayFixtures.Ft(10), ClayFixtures.Ft(10), ClayFixtures.Ft(3), ClayFixtures.Ft(30), ClayFixtures.Ft(30), ClayFixtures.Ft(15) }, b.ToArray(), new ToleranceComparer(1e-9));
        Assert.Equal(ClayFixtures.Ft(20) * ClayFixtures.Ft(20) * ClayFixtures.Ft(12), cell.Manifest.Volume, 6);
    }

    [Fact]
    public void Incomplete_sources_mark_only_the_affected_scopes()
    {
        ContextImportPlan plan = ClayFixtures.Plan(
            ClayFixtures.Building("b1", 10, 10, 30, 30),
            ClayFixtures.Shape("r1", PlateauFeatureType.Road, ClayFixtures.Rect(0, 0, 100, 5)));
        plan.SkippedFeatures = new[] { ("53394611", PlateauFeatureType.Road) };

        PlateauClayCellPlan cells = ClayFixtures.Cells(plan);
        Assert.True(cells.Scopes[0].IsComplete);
        Assert.False(cells.Scopes[1].IsComplete);

        plan.IncompleteScan = true;
        Assert.All(ClayFixtures.Cells(plan).Scopes, s => Assert.False(s.IsComplete));
    }

    [Fact]
    public void A_footprint_that_collapses_is_left_out_and_makes_its_scope_incomplete()
    {
        ContextShapePlan sliver = ClayFixtures.Shape("b0", PlateauFeatureType.Building, ClayFixtures.Rect(10, 10, 10.0001, 10.0001));

        PlateauClayScope scope = Assert.Single(ClayFixtures.Cells(sliver, ClayFixtures.Building("b1", 50, 50, 60, 60)).Scopes);

        Assert.False(scope.IsComplete);
        Assert.Contains(scope.IncompleteReasons, r => r.Contains("b0"));
        Assert.Equal(new[] { "b1" }, Assert.Single(scope.Cells).Manifest.FeatureIds);
    }

    [Fact]
    public void A_detailed_shape_keeps_its_scope_on_the_per_feature_lifecycle()
    {
        ContextShapePlan detailed = ClayFixtures.Building("b1", 10, 10, 30, 30);
        detailed.GeometryMode = PlateauGeometryImportMode.DetailedDirectShape;

        PlateauClayScope scope = Assert.Single(ClayFixtures.Cells(detailed).Scopes);

        Assert.True(scope.PerFeatureOnly);
        Assert.Empty(scope.Cells);
        Assert.Same(detailed, Assert.Single(scope.SourceShapes));
    }

    [Fact]
    public void Manifest_json_round_trips_and_parsing_is_strict()
    {
        PlateauClayManifest manifest = ClayFixtures.Cells(ClayFixtures.Building("b1", 10, 10, 30, 30), ClayFixtures.Building("b2", 50, 50, 70, 80)).Scopes[0].Cells[0].Manifest;
        string digest = new string('a', 64);
        string json = manifest.WithDigest(digest).ToJson();

        Assert.StartsWith("{\"version\":3,\"revision\":\"" + manifest.Revision + "\",\"features\":[\"b1\",\"b2\"],\"solids\":2,\"bounds\":[", json);
        Assert.True(PlateauClayManifest.TryParse(json, out PlateauClayManifest? parsed));
        Assert.Equal(manifest.FeatureIds, parsed!.FeatureIds);
        Assert.Equal(manifest.Volume, parsed.Volume);
        Assert.Equal(manifest.Bounds.ToArray(), parsed.Bounds.ToArray());
        Assert.Equal(manifest.Moments, parsed.Moments);
        Assert.Equal(PlateauClayFingerprint.Length, parsed.Moments.Count);
        Assert.Equal(digest, parsed.Digest);
        Assert.EndsWith(",\"digest\":\"" + digest + "\"}", json);
        Assert.False(PlateauClayManifest.TryParse(manifest.ToJson(), out _));
        Assert.Null(PlateauClayManifest.UnsupportedVersionOf(json));
        Assert.Equal(2L, PlateauClayManifest.UnsupportedVersionOf(json.Replace("\"version\":3", "\"version\":2")));
        int moments = json.IndexOf(",\"moments\":", StringComparison.Ordinal);

        foreach (string bad in new[]
        {
            json.Replace("\"version\":3", "\"version\":2"),
            json.Replace("\"version\":3", "\"version\":1"),
            json.Substring(0, moments) + "}",
            json.Replace(digest, digest.ToUpperInvariant()),
            json.Replace(digest, digest.Substring(1)),
            json.Replace("\"" + digest + "\"", "null"),
            json.Replace("\"moments\":[", "\"moments\":[1,"),
            json.Replace("\"moments\":[", "\"moments\":[\"x\","),
            json.Replace("[\"b1\",\"b2\"]", "[\"b2\",\"b1\"]"),
            json.Replace("[\"b1\",\"b2\"]", "[\"b1\",\"b1\"]"),
            json.Replace("[\"b1\",\"b2\"]", "[]"),
            json.Replace("\"solids\":2", "\"solids\":0"),
            json.Replace(manifest.Revision, manifest.Revision.ToUpperInvariant()),
            json.Replace("{\"version\"", "{\"path\":\"C:/x\",\"version\""),
            json.Replace("\"solids\":2", "\"solids\":2,\"solids\":2"),
            json + " {}",
            "C:\\data\\file.gml",
            string.Empty
        })
        {
            Assert.False(PlateauClayManifest.TryParse(bad, out _), bad);
        }
    }

    [Theory]
    [InlineData("bldg_1", "bldg_1")]
    [InlineData("luse_2:part3", "luse_2")]
    [InlineData("luse_2:part3#2", "luse_2")]
    [InlineData("brid_4::2", "brid_4")]
    [InlineData("road_5#1", "road_5")]
    [InlineData("odd#name", "odd#name")]
    [InlineData("x:partial", "x:partial")]
    public void Member_ids_lead_back_to_their_source_feature(string memberId, string featureId)
    {
        Assert.Equal(featureId, PlateauClayCell.BaseFeatureId(memberId));
    }

    private sealed class ToleranceComparer : IEqualityComparer<double>
    {
        private readonly double tolerance;

        public ToleranceComparer(double tolerance) => this.tolerance = tolerance;

        public bool Equals(double x, double y) => Math.Abs(x - y) <= tolerance;

        public int GetHashCode(double obj) => 0;
    }
}

/// <summary>
/// Drives the clay cell refresh against a transactional fake of the Revit document: the committed model is
/// snapshotted at every group and transaction start, so a failed or refused run can be checked for leaving it intact.
/// </summary>
public sealed class PlateauClayCellRefreshTests
{
    private static readonly ContextShapePlan[] Town =
    {
        ClayFixtures.Building("b1", 10, 10, 30, 30),
        ClayFixtures.Building("b2", 50, 50, 70, 80),
        ClayFixtures.Building("b3", 250, 10, 270, 30),
        ClayFixtures.Shape("r1", PlateauFeatureType.Road, ClayFixtures.Rect(0, 0, 300, 5), baseMeters: 2, heightMeters: 0.1)
    };

    [Fact]
    public void First_import_creates_one_verified_stamped_shape_per_cell_in_one_undo_step()
    {
        FakeClayHost host = new FakeClayHost();
        List<string> warnings = new List<string>();

        PlateauClayRunResult result = PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(Town), warnings);

        Assert.True(result.Changed);
        Assert.Equal(4, result.Created);
        Assert.Equal(4, host.Model.Count);
        foreach (FakeClayShape shape in host.Model.Values)
        {
            Assert.Equal(PlateauContextOwnership.OwnerApplicationId, shape.Owner);
            Assert.True(PlateauContextLinkKey.TryParse(shape.Key, out PlateauContextLinkKey? key));
            Assert.Equal(shape.UniqueId, key!.UniqueId);
            Assert.Equal("local", key.Identity.ContextId);
            Assert.True(PlateauClayManifest.TryParse(shape.ApplicationDataId, out PlateauClayManifest? manifest));
            Assert.Equal(key.Revision, manifest!.Revision);
            Assert.DoesNotContain("\\", shape.ApplicationDataId);
            Assert.DoesNotContain("\\", shape.Key);
        }

        Assert.Equal(new[] { "building", "building", "road", "road" }, host.Model.Values.Select(s => s.Identity.Layer).OrderBy(l => l));
        Assert.Equal(1, host.Count("begin-group"));
        Assert.Equal(1, host.Count("assimilate"));
        Assert.Equal(1, host.Count("record-state"));
        Assert.Empty(warnings);
    }

    [Fact]
    public void An_identical_repeat_changes_nothing_and_adds_no_undo_step()
    {
        FakeClayHost host = new FakeClayHost();
        PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(Town), new List<string>());
        Dictionary<long, FakeClayShape> before = host.Snapshot();
        host.Log.Clear();

        PlateauClayRunResult again = PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(Town.Reverse().ToArray()), new List<string>());

        Assert.False(again.Changed);
        Assert.Equal(4, again.Reused);
        Assert.Equal(before.Keys, host.Model.Keys);
        Assert.DoesNotContain(host.Log, op => op != "read-stamped" && op != "read-per-feature" && !op.StartsWith("read-shape", StringComparison.Ordinal));
    }

    [Fact]
    public void A_changed_cell_is_staged_stamped_and_verified_before_the_earlier_one_is_retired()
    {
        FakeClayHost host = new FakeClayHost();
        PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(Town), new List<string>());
        long oldCell = host.IdOf("local/building/53394611/200m/0_0");
        long untouched = host.IdOf("local/building/53394611/200m/1_0");
        host.Log.Clear();

        ContextShapePlan[] changed = Town.Select(s => s.SourceFeatureId == "b2" ? ClayFixtures.Building("b2", 50, 50, 70, 80, heightMeters: 40) : s).ToArray();
        PlateauClayRunResult result = PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(changed), new List<string>());

        Assert.Equal(1, result.Replaced);
        Assert.Equal(3, result.Reused);
        Assert.False(host.Model.ContainsKey(oldCell));
        Assert.True(host.Model.ContainsKey(untouched));
        long newCell = host.IdOf("local/building/53394611/200m/0_0");
        int create = host.Log.IndexOf("create " + newCell);
        int stamp = host.Log.IndexOf("stamp " + newCell);
        int verify = host.Log.LastIndexOf("read-shape " + newCell);
        int delete = host.Log.IndexOf("delete " + oldCell);
        Assert.True(create < stamp && stamp < verify && verify < delete, string.Join(", ", host.Log));
        Assert.Equal(1, host.Count("assimilate"));
    }

    [Fact]
    public void A_building_that_moves_to_another_cell_retires_the_cell_it_left()
    {
        FakeClayHost host = new FakeClayHost();
        PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(ClayFixtures.Building("b1", 10, 10, 30, 30)), new List<string>());
        long left = host.IdOf("local/building/53394611/200m/0_0");

        PlateauClayRunResult result = PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(ClayFixtures.Building("b1", 210, 10, 230, 30)), new List<string>());

        Assert.Equal(1, result.Created);
        Assert.Equal(1, result.Retired);
        Assert.False(host.Model.ContainsKey(left));
        Assert.Equal("local/building/53394611/200m/1_0", Assert.Single(host.Model.Values).Identity.ToString());
    }

    [Fact]
    public void An_edited_cell_keeps_its_whole_scope_so_features_never_stack_or_swap_partly()
    {
        FakeClayHost host = new FakeClayHost();
        PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(ClayFixtures.Building("b1", 10, 10, 30, 30), ClayFixtures.Building("b3", 250, 10, 270, 30)), new List<string>());
        host.Model[host.IdOf("local/building/53394611/200m/0_0")].Move(5);
        Dictionary<long, FakeClayShape> before = host.Snapshot();
        host.Log.Clear();
        List<string> warnings = new List<string>();

        // b1 moves into cell 1: cell 0 would be retired and cell 1 replaced, but cell 0 was edited.
        // Keeping everything imports nothing, so the run fails instead of reporting success.
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(
            host, ClayFixtures.Cells(ClayFixtures.Building("b1", 210, 50, 230, 70), ClayFixtures.Building("b3", 250, 10, 270, 30)), warnings));

        Assert.Contains("Nothing was imported", error.Message);
        host.AssertModelEquals(before);
        Assert.Contains(warnings, w => w.Contains("Kept every clay cell of the buildings in tile 53394611") && w.Contains("changed after the import"));
        Assert.Equal(0, host.Count("begin-group"));
    }

    [Theory]
    [InlineData("it is pinned")]
    [InlineData("2 of its faces are painted")]
    [InlineData("1 other element(s) depend on it")]
    public void A_protected_cell_is_kept_while_other_scopes_refresh(string protection)
    {
        FakeClayHost host = new FakeClayHost();
        PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(Town), new List<string>());
        long building = host.IdOf("local/building/53394611/200m/0_0");
        host.Model[building].Protections = new[] { protection };
        List<string> warnings = new List<string>();

        ContextShapePlan[] changed = Town.Select(s => s.SourceFeatureId switch
        {
            "b2" => ClayFixtures.Building("b2", 50, 50, 70, 80, heightMeters: 40),
            "r1" => ClayFixtures.Shape("r1", PlateauFeatureType.Road, ClayFixtures.Rect(0, 0, 300, 6), baseMeters: 2, heightMeters: 0.1),
            _ => s
        }).ToArray();
        PlateauClayRunResult result = PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(changed), warnings);

        Assert.True(host.Model.ContainsKey(building));
        Assert.Contains(warnings, w => w.Contains(protection));
        Assert.Equal(PlateauClayScopeOutcome.Kept, result.Scopes.Single(s => s.Scope.FeatureType == PlateauFeatureType.Building).Outcome);
        Assert.Equal(PlateauClayScopeOutcome.Refreshed, result.Scopes.Single(s => s.Scope.FeatureType == PlateauFeatureType.Road).Outcome);
        Assert.Equal(2, result.Replaced);
    }

    [Fact]
    public void A_copied_cell_is_kept_and_reported_and_the_original_still_refreshes()
    {
        FakeClayHost host = new FakeClayHost();
        PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(ClayFixtures.Building("b1", 10, 10, 30, 30)), new List<string>());
        long original = host.IdOf("local/building/53394611/200m/0_0");
        long copy = host.AddCopyOf(original);
        List<string> warnings = new List<string>();

        PlateauClayRunResult result = PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(ClayFixtures.Building("b1", 10, 10, 30, 31)), warnings);

        Assert.Equal(1, result.Replaced);
        Assert.False(host.Model.ContainsKey(original));
        Assert.True(host.Model.ContainsKey(copy));
        Assert.Contains(warnings, w => w.Contains("copied PLATEAU element") && w.Contains(copy.ToString()));
    }

    [Fact]
    public void Two_originals_claiming_one_cell_keep_the_scope()
    {
        FakeClayHost host = new FakeClayHost();
        PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(ClayFixtures.Building("b1", 10, 10, 30, 30)), new List<string>());
        host.AddForgedTwinOf(host.IdOf("local/building/53394611/200m/0_0"));
        Dictionary<long, FakeClayShape> before = host.Snapshot();
        List<string> warnings = new List<string>();

        Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(ClayFixtures.Building("b1", 10, 10, 30, 31)), warnings));

        host.AssertModelEquals(before);
        Assert.Contains(warnings, w => w.Contains("all claim to be"));
    }

    [Fact]
    public void Unreadable_stamps_are_reported_once_and_left_alone()
    {
        FakeClayHost host = new FakeClayHost();
        long odd = host.AddUnreadable(at: (500, 500));
        List<string> warnings = new List<string>();

        PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(Town), warnings);

        Assert.True(host.Model.ContainsKey(odd));
        Assert.Single(warnings, w => w.Contains("unreadable") && w.Contains(odd.ToString()));
    }

    [Fact]
    public void An_incomplete_source_keeps_earlier_cells_and_creates_where_there_were_none()
    {
        FakeClayHost host = new FakeClayHost();
        PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(ClayFixtures.Building("b1", 10, 10, 30, 30)), new List<string>());
        Dictionary<long, FakeClayShape> before = host.Snapshot();

        ContextImportPlan partial = ClayFixtures.Plan(ClayFixtures.Building("b1", 10, 10, 30, 40), ClayFixtures.Shape("r1", PlateauFeatureType.Road, ClayFixtures.Rect(0, 0, 100, 5)));
        partial.IncompleteScan = true;
        List<string> warnings = new List<string>();
        PlateauClayRunResult result = PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(partial), warnings);

        Assert.Equal(PlateauClayScopeOutcome.Kept, result.Scopes.Single(s => s.Scope.FeatureType == PlateauFeatureType.Building).Outcome);
        Assert.Equal(PlateauClayScopeOutcome.Refreshed, result.Scopes.Single(s => s.Scope.FeatureType == PlateauFeatureType.Road).Outcome);
        foreach (KeyValuePair<long, FakeClayShape> entry in before)
        {
            Assert.Equal(entry.Value.ApplicationDataId, host.Model[entry.Key].ApplicationDataId);
        }

        Assert.Contains(warnings, w => w.Contains("Kept the earlier clay cells of the buildings"));
        Assert.Contains(warnings, w => w.Contains("Imported the roads in tile 53394611 although"));
    }

    [Fact]
    public void A_scope_with_per_feature_imports_keeps_that_lifecycle_and_a_mixed_scope_is_kept()
    {
        FakeClayHost host = new FakeClayHost();
        host.PerFeatureScopes.Add(("53394611", PlateauFeatureType.Road));
        List<string> warnings = new List<string>();

        PlateauClayRunResult result = PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(Town), warnings);

        Assert.Equal(PlateauClayScopeOutcome.PerFeature, result.Scopes.Single(s => s.Scope.FeatureType == PlateauFeatureType.Road).Outcome);
        Assert.Equal(new[] { "r1" }, host.PerFeatureImports.Single().Select(s => s.SourceFeatureId));
        Assert.DoesNotContain(host.Model.Values, s => s.Identity.Layer == "road");
        Assert.Equal(1, result.PerFeatureImported);
        Assert.True(host.Log.IndexOf("per-feature") < host.Log.IndexOf("assimilate"));

        // Cells exist for buildings; per-feature imports appear there too: neither is touched.
        host.PerFeatureScopes.Add(("53394611", PlateauFeatureType.Building));
        Dictionary<long, FakeClayShape> before = host.Snapshot();
        host.PerFeatureImports.Clear();
        PlateauClayRunResult mixed = PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(Town.Select(s => s.SourceFeatureId == "b1" ? ClayFixtures.Building("b1", 10, 10, 30, 35) : s).ToArray()), warnings);

        Assert.Equal(PlateauClayScopeOutcome.Kept, mixed.Scopes.Single(s => s.Scope.FeatureType == PlateauFeatureType.Building).Outcome);
        Assert.DoesNotContain(host.PerFeatureImports.SelectMany(p => p), s => s.FeatureType == PlateauFeatureType.Building);
        host.AssertModelEquals(before);
        Assert.Contains(warnings, w => w.Contains("both clay cells and separately imported features"));
    }

    [Fact]
    public void When_revit_builds_a_cell_differently_the_scope_rolls_back_and_the_earlier_cell_stays()
    {
        FakeClayHost host = new FakeClayHost();
        PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(Town), new List<string>());
        Dictionary<long, FakeClayShape> before = host.Snapshot();
        host.DistortNewShapes = true;
        host.Log.Clear();
        List<string> warnings = new List<string>();

        ContextShapePlan[] changed = Town.Select(s => s.SourceFeatureId == "b3" ? ClayFixtures.Building("b3", 250, 10, 270, 35) : s).ToArray();
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(changed), warnings));

        Assert.Contains("earlier geometry was kept", error.Message);
        Assert.Contains("differently from the plan", error.Message);
        host.AssertModelEquals(before);
        Assert.Equal(1, host.Count("rollback-group"));
        Assert.Equal(0, host.Count("record-state"));
    }

    [Fact]
    public void A_failed_scope_rolls_back_alone_while_a_good_scope_commits()
    {
        FakeClayHost host = new FakeClayHost();
        PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(Town), new List<string>());
        long road = host.IdOf("local/road/53394611/200m/0_0");
        host.FailCreateFor = "local/building/53394611/200m/1_0";
        host.Log.Clear();
        List<string> warnings = new List<string>();

        ContextShapePlan[] changed = Town.Select(s => s.SourceFeatureId switch
        {
            "b1" => ClayFixtures.Building("b1", 10, 10, 30, 35),
            "b3" => ClayFixtures.Building("b3", 250, 10, 270, 35),
            "r1" => ClayFixtures.Shape("r1", PlateauFeatureType.Road, ClayFixtures.Rect(0, 0, 300, 6), baseMeters: 2, heightMeters: 0.1),
            _ => s
        }).ToArray();
        long building0 = host.IdOf("local/building/53394611/200m/0_0");
        Dictionary<long, string> buildingsBefore = host.Model.Where(e => e.Value.Identity.Layer == "building").ToDictionary(e => e.Key, e => e.Value.Describe());
        PlateauClayRunResult result = PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(changed), warnings);

        Assert.Equal(PlateauClayScopeOutcome.Failed, result.Scopes.Single(s => s.Scope.FeatureType == PlateauFeatureType.Building).Outcome);
        Assert.Equal(PlateauClayScopeOutcome.Refreshed, result.Scopes.Single(s => s.Scope.FeatureType == PlateauFeatureType.Road).Outcome);
        Assert.True(host.Model.ContainsKey(building0), "cell 0_0 of the failed scope must not be swapped alone");
        Assert.Equal(buildingsBefore, host.Model.Where(e => e.Value.Identity.Layer == "building").ToDictionary(e => e.Key, e => e.Value.Describe()));
        Assert.False(host.Model.ContainsKey(road));
        Assert.Contains(warnings, w => w.Contains("Kept the earlier geometry of the buildings in tile 53394611"));
        Assert.Equal(1, host.Count("assimilate"));
    }

    [Fact]
    public void A_deletion_that_takes_other_elements_with_it_is_rolled_back()
    {
        FakeClayHost host = new FakeClayHost();
        PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(ClayFixtures.Building("b1", 10, 10, 30, 30)), new List<string>());
        Dictionary<long, FakeClayShape> before = host.Snapshot();
        host.ExtraDeletion = 999;

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
            PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(ClayFixtures.Building("b1", 10, 10, 30, 31)), new List<string>()));

        Assert.Contains("999", error.Message);
        host.AssertModelEquals(before);
    }

    [Fact]
    public void An_unconfirmed_stamp_rolls_the_scope_back()
    {
        FakeClayHost host = new FakeClayHost { DropStamps = true };

        Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(Town), new List<string>()));

        Assert.Empty(host.Model);
    }

    [Fact]
    public void Cancellation_rolls_back_everything_and_surfaces_as_cancellation()
    {
        FakeClayHost host = new FakeClayHost();
        PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(Town), new List<string>());
        Dictionary<long, FakeClayShape> before = host.Snapshot();
        host.Log.Clear();
        using CancellationTokenSource cts = new CancellationTokenSource();
        host.OnCreate = () => cts.Cancel();

        ContextShapePlan[] changed = Town.Select(s => ClayFixtures.Shape(s.SourceFeatureId, s.FeatureType, s.FootprintPointsFeet.ToArray(), heightMeters: 50)).ToArray();
        Assert.ThrowsAny<OperationCanceledException>(() => PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(changed), new List<string>(), cts.Token));

        host.AssertModelEquals(before);
        Assert.Equal(0, host.Count("assimilate"));
    }

    [Fact]
    public void A_group_revit_will_not_assimilate_is_rolled_back()
    {
        FakeClayHost host = new FakeClayHost { AssimilateResult = false };

        Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(Town), new List<string>()));

        Assert.Empty(host.Model);
    }

    [Fact]
    public void Unedited_means_our_application_id_the_stamped_revision_matching_solids_extent_volume_and_fingerprint_and_the_recorded_digest()
    {
        PlateauClayCell cell = ClayFixtures.Cells(ClayFixtures.Building("b1", 10, 10, 30, 30)).Scopes[0].Cells[0];
        PlateauClayManifest m = cell.Manifest;
        IReadOnlyList<IReadOnlyList<PlateauClayTriangle>> surfaces = cell.Members.Select(member => member.WallTriangles()).ToList();
        List<FakePrism> prisms = cell.Members.Select(member => new FakePrism(
            new[] { (IReadOnlyList<(double X, double Y)>)member.Profile.OuterRingFeet.ToList() }, member.BaseElevationFeet, member.BaseElevationFeet + member.HeightFeet)).ToList();
        IReadOnlyList<IReadOnlyList<PlateauClayFace>> faces = prisms.Select(p => p.Faces()).ToList();
        string recorded = m.WithDigest(PlateauClayDigest.Of(faces)!).ToJson();
        PlateauClayShapeFacts Facts(string? app = null, string? data = null, int? solids = null, double dx = 0, double volume = 0, bool noSurfaces = false, bool noFaces = false, double faceDx = 0)
            => new(app ?? PlateauContextOwnership.OwnerApplicationId, data ?? recorded, solids ?? m.Solids,
                new PlateauClayBounds(m.Bounds.MinX + dx, m.Bounds.MinY, m.Bounds.MinZ, m.Bounds.MaxX + dx, m.Bounds.MaxY, m.Bounds.MaxZ), m.Volume + volume,
                noSurfaces ? null : surfaces,
                faces: noFaces ? null : prisms.Select(p => p.Map(q => (q.X + faceDx, q.Y)).Faces()).ToList());

        Assert.True(PlateauClayCellRefresh.IsUnedited(Facts(dx: 0.005), cell.Revision));
        Assert.False(PlateauClayCellRefresh.IsUnedited(null, cell.Revision));
        Assert.False(PlateauClayCellRefresh.IsUnedited(Facts(app: "RevitGeoSuite.PlateauImport"), cell.Revision));
        Assert.False(PlateauClayCellRefresh.IsUnedited(Facts(data: "{}"), cell.Revision));
        Assert.False(PlateauClayCellRefresh.IsUnedited(Facts(data: m.ToJson()), cell.Revision));
        Assert.False(PlateauClayCellRefresh.IsUnedited(Facts(data: m.WithDigest(new string('0', 64)).ToJson()), cell.Revision));
        Assert.False(PlateauClayCellRefresh.IsUnedited(Facts(), new string('0', 64)));
        Assert.False(PlateauClayCellRefresh.IsUnedited(Facts(solids: 2), cell.Revision));
        Assert.False(PlateauClayCellRefresh.IsUnedited(Facts(dx: 0.05), cell.Revision));
        Assert.False(PlateauClayCellRefresh.IsUnedited(Facts(volume: m.Volume * 0.01), cell.Revision));
        Assert.False(PlateauClayCellRefresh.IsUnedited(Facts(noSurfaces: true), cell.Revision));
        Assert.False(PlateauClayCellRefresh.IsUnedited(Facts(noFaces: true), cell.Revision));
        Assert.False(PlateauClayCellRefresh.IsUnedited(Facts(faceDx: 0.001), cell.Revision));
    }

    [Fact]
    public void A_per_feature_import_skips_scopes_that_hold_original_clay_cells()
    {
        FakeClayHost host = new FakeClayHost();
        PlateauClayCellRefresh.Run(host, ClayFixtures.Cells(ClayFixtures.Building("b1", 10, 10, 30, 30)), new List<string>());
        long copyOnly = host.AddCopyOf(host.IdOf("local/building/53394611/200m/0_0"), tile: "53394612");
        ContextImportPlan detailed = ClayFixtures.Plan(
            ClayFixtures.Building("b1", 10, 10, 30, 30),
            ClayFixtures.Building("b9", 10, 10, 30, 30, tile: "53394612"),
            ClayFixtures.Shape("r1", PlateauFeatureType.Road, ClayFixtures.Rect(0, 0, 100, 5)));
        detailed.SkippedFeatures = new[] { ("53394611", PlateauFeatureType.Building), ("53394611", PlateauFeatureType.Road) };
        List<string> warnings = new List<string>();

        ContextImportPlan filtered = PlateauClayCellRefresh.WithoutCellScopes(detailed, host.ReadStampedShapes(), host.ReadExtent, warnings);

        Assert.Equal(new[] { "b9", "r1" }, filtered.Shapes.Select(s => s.SourceFeatureId));
        Assert.Equal(new[] { ("53394611", PlateauFeatureType.Road) }, filtered.SkippedFeatures.Select(s => (s.TileId, s.Type)));
        Assert.Contains(warnings, w => w.Contains("Kept the clay cells of buildings in tile 53394611"));
        Assert.True(copyOnly > 0);
        Assert.Same(detailed, PlateauClayCellRefresh.WithoutCellScopes(detailed, Array.Empty<PlateauContextElementFacts>(), _ => null, new List<string>()));
    }
}

/// <summary>One extruded solid of a fake DirectShape: rings in plan (outer counter-clockwise, holes clockwise) and a Z range.</summary>
internal sealed class FakePrism
{
    public FakePrism(IReadOnlyList<IReadOnlyList<(double X, double Y)>> rings, double bottom, double top)
    {
        Rings = rings;
        Bottom = bottom;
        Top = top;
    }

    public IReadOnlyList<IReadOnlyList<(double X, double Y)>> Rings { get; }

    public double Bottom { get; }

    public double Top { get; }

    public FakePrism Map(Func<(double X, double Y), (double X, double Y)> map, bool reverse = false)
        => new(Rings.Select(r => (IReadOnlyList<(double X, double Y)>)(reverse ? r.Select(map).Reverse() : r.Select(map)).ToList()).ToList(), Bottom, Top);

    /// <summary>
    /// The surface as Revit would triangulate it: walls split on the other diagonal than the planner's, plus top
    /// and bottom fans. Those are horizontal, so the x-flux ignores them; they add only the same vertices.
    /// </summary>
    public IReadOnlyList<PlateauClayTriangle> Surface()
    {
        List<PlateauClayTriangle> triangles = new List<PlateauClayTriangle>();
        foreach (IReadOnlyList<(double X, double Y)> ring in Rings)
        {
            for (int i = 0; i < ring.Count; i++)
            {
                (double x0, double y0) = ring[i];
                (double x1, double y1) = ring[(i + 1) % ring.Count];
                triangles.Add(new PlateauClayTriangle((x0, y0, Bottom), (x1, y1, Bottom), (x0, y0, Top)));
                triangles.Add(new PlateauClayTriangle((x1, y1, Bottom), (x1, y1, Top), (x0, y0, Top)));
            }

            for (int i = 1; i + 1 < ring.Count; i++)
            {
                triangles.Add(new PlateauClayTriangle((ring[0].X, ring[0].Y, Top), (ring[i].X, ring[i].Y, Top), (ring[i + 1].X, ring[i + 1].Y, Top)));
                triangles.Add(new PlateauClayTriangle((ring[0].X, ring[0].Y, Bottom), (ring[i + 1].X, ring[i + 1].Y, Bottom), (ring[i].X, ring[i].Y, Bottom)));
            }
        }

        return triangles;
    }

    /// <summary>
    /// The faces as Revit would read them back, deliberately unlike the plan's order: walls first and in reverse,
    /// every loop starting one vertex later and wound the other way, and a straight edge split in two.
    /// </summary>
    public IReadOnlyList<PlateauClayFace> Faces()
    {
        static List<(double X, double Y, double Z)> Loop(IEnumerable<(double X, double Y)> ring, double z)
        {
            List<(double X, double Y, double Z)> points = ring.Select(p => (p.X, p.Y, z)).ToList();
            points.Add(points[0]);
            points.RemoveAt(0);
            points.Reverse();
            return points;
        }

        List<PlateauClayFace> faces = new List<PlateauClayFace>();
        foreach (IReadOnlyList<(double X, double Y)> ring in Rings.Reverse())
        {
            for (int i = ring.Count - 1; i >= 0; i--)
            {
                (double x0, double y0) = ring[i];
                (double x1, double y1) = ring[(i + 1) % ring.Count];
                faces.Add(new PlateauClayFace(new[] { (IReadOnlyList<(double, double, double)>)new[] { (x1, y1, Top), (x0, y0, Top), (x0, y0, Bottom), (x1, y1, Bottom) } }));
            }
        }

        List<(double X, double Y, double Z)> bottomOuter = Loop(Rings[0], Bottom);
        bottomOuter.Insert(1, ((bottomOuter[0].X + bottomOuter[1].X) / 2, (bottomOuter[0].Y + bottomOuter[1].Y) / 2, Bottom));
        faces.Add(new PlateauClayFace(new[] { (IReadOnlyList<(double, double, double)>)bottomOuter }.Concat(Rings.Skip(1).Select(r => (IReadOnlyList<(double, double, double)>)Loop(r, Bottom))).ToList()));
        faces.Add(new PlateauClayFace(Rings.Select(r => (IReadOnlyList<(double, double, double)>)Loop(r, Top)).ToList()));
        return faces;
    }

    public double Volume => Rings.Sum(r => PlateauExtrusionProfileBuilder.ComputeSignedArea(r.Select(p => (p.X, p.Y)).ToList())) * (Top - Bottom);
}

/// <summary>A fake DirectShape whose solids are real prisms, so Revit's readback is computed, not copied from the plan.</summary>
internal sealed class FakeClayShape
{
    public string UniqueId { get; set; } = string.Empty;

    public string? Owner { get; set; }

    public string? Key { get; set; }

    public string? ApplicationId { get; set; }

    public string? ApplicationDataId { get; set; }

    public List<FakePrism> Prisms { get; set; } = new();

    public string? Comments { get; set; }

    public string? Mark { get; set; }

    public List<PlateauGroundParameter> Parameters { get; set; } = new();

    public IReadOnlyList<string> Protections { get; set; } = Array.Empty<string>();

    public PlateauContextIdentity Identity => PlateauContextLinkKey.TryParse(Key, out PlateauContextLinkKey? key) ? key!.Identity : default;

    public int Solids => Prisms.Count;

    public double Volume => Prisms.Sum(p => p.Volume);

    public PlateauClayBounds Bounds
    {
        get
        {
            List<(double X, double Y)> points = Prisms.SelectMany(p => p.Rings[0]).ToList();
            return new PlateauClayBounds(points.Min(p => p.X), points.Min(p => p.Y), Prisms.Min(p => p.Bottom), points.Max(p => p.X), points.Max(p => p.Y), Prisms.Max(p => p.Top));
        }
    }

    public void Move(double dxFeet) => Prisms = Prisms.Select(p => p.Map(q => (q.X + dxFeet, q.Y))).ToList();

    /// <summary>Turns the whole shape half way round its plan extent's centre: count, extent and volume stay the same.</summary>
    public void TurnHalfway()
    {
        PlateauClayBounds b = Bounds;
        Prisms = Prisms.Select(p => p.Map(q => (b.MinX + b.MaxX - q.X, b.MinY + b.MaxY - q.Y))).ToList();
    }

    /// <summary>Mirrors the shape across its plan extent's vertical centre line: count, extent and volume stay the same.</summary>
    public void Mirror()
    {
        PlateauClayBounds b = Bounds;
        Prisms = Prisms.Select(p => p.Map(q => (b.MinX + b.MaxX - q.X, q.Y), reverse: true)).ToList();
    }

    public FakeClayShape Clone()
    {
        FakeClayShape clone = (FakeClayShape)MemberwiseClone();
        clone.Prisms = Prisms.ToList();
        clone.Parameters = Parameters.ToList();
        return clone;
    }

    public string Describe() => string.Join(
        "|", UniqueId, Owner, Key, ApplicationId, ApplicationDataId, Comments, Mark, string.Join(",", Protections),
        string.Join(",", Parameters.Select(p => p.Key + "=" + p.Value)),
        string.Join(";", Prisms.Select(p => p.Bottom.ToString("R") + ":" + p.Top.ToString("R") + ":" + string.Join("/", p.Rings.Select(r => string.Join(" ", r.Select(q => q.X.ToString("R") + "," + q.Y.ToString("R"))))))));
}

/// <summary>A transactional fake document: snapshots at group and transaction start, restores on rollback.</summary>
internal sealed class FakeClayHost : IPlateauClayCellHost
{
    private long nextId = 100;
    private Dictionary<long, FakeClayShape>? groupSnapshot;
    private Dictionary<long, FakeClayShape>? transactionSnapshot;

    public Dictionary<long, FakeClayShape> Model { get; } = new();

    public List<string> Log { get; } = new();

    public HashSet<(string TileId, PlateauFeatureType Type)> PerFeatureScopes { get; } = new();

    public List<IReadOnlyList<ContextShapePlan>> PerFeatureImports { get; } = new();

    public bool DistortNewShapes { get; set; }

    /// <summary>Revit turns each new shape half way round: same count, extent and volume, different geometry.</summary>
    public bool TurnNewShapes { get; set; }

    /// <summary>Protections a new shape reports, such as a dependent element Revit adds to every DirectShape.</summary>
    public IReadOnlyList<string> NewShapeProtections { get; set; } = Array.Empty<string>();

    /// <summary>Parameter values every new shape gets from its category, such as a Yes/No default.</summary>
    public List<PlateauGroundParameter> NewShapeParameters { get; } = new();

    public Action? OnRecordState { get; set; }

    /// <summary>Runs after a manifest is written, such as Revit reading the shape back differently the next time.</summary>
    public Action<long>? OnWriteManifest { get; set; }

    public string? FailCreateFor { get; set; }

    public long? ExtraDeletion { get; set; }

    public bool DropStamps { get; set; }

    public bool AssimilateResult { get; set; } = true;

    public Action? OnCreate { get; set; }

    public int Count(string op) => Log.Count(entry => entry == op);

    public long IdOf(string identity) => Model.Single(e => e.Value.Identity.ToString() == identity && e.Value.UniqueId == UniqueIdOf(e.Key)).Key;

    public Dictionary<long, FakeClayShape> Snapshot() => Model.ToDictionary(e => e.Key, e => e.Value.Clone());

    public void AssertModelEquals(Dictionary<long, FakeClayShape> expected)
    {
        Assert.Equal(expected.Keys.OrderBy(k => k), Model.Keys.OrderBy(k => k));
        foreach (KeyValuePair<long, FakeClayShape> entry in expected)
        {
            Assert.Equal(entry.Value.Describe(), Model[entry.Key].Describe());
        }
    }

    public long AddCopyOf(long original, string? tile = null)
    {
        long id = nextId++;
        FakeClayShape copy = Model[original].Clone();
        copy.UniqueId = UniqueIdOf(id);
        if (tile is not null)
        {
            PlateauContextLinkKey.TryParse(copy.Key, out PlateauContextLinkKey? key);
            copy.Key = new PlateauContextLinkKey(key!.UniqueId, new PlateauContextIdentity("local", key.Identity.Layer, PlateauClayGrid.Partition(tile, (0, 0))), key.Revision).ToJson();
        }

        Model[id] = copy;
        return id;
    }

    /// <summary>Another element whose stamp names itself for the same identity: two originals.</summary>
    public long AddForgedTwinOf(long original)
    {
        long id = nextId++;
        FakeClayShape twin = Model[original].Clone();
        twin.UniqueId = UniqueIdOf(id);
        PlateauContextLinkKey.TryParse(twin.Key, out PlateauContextLinkKey? key);
        twin.Key = new PlateauContextLinkKey(twin.UniqueId, key!.Identity, key.Revision).ToJson();
        Model[id] = twin;
        return id;
    }

    /// <summary>An element with our owner id and an unsupported key; with <paramref name="at"/>, a 1 m box there (metres).</summary>
    public long AddUnreadable((double X, double Y)? at = null)
    {
        long id = nextId++;
        Model[id] = new FakeClayShape { UniqueId = UniqueIdOf(id), Owner = PlateauContextOwnership.OwnerApplicationId, Key = "{\"version\":2}" };
        if (at is { } p)
        {
            Model[id].Prisms.Add(new FakePrism(new[] { (IReadOnlyList<(double X, double Y)>)ClayFixtures.Rect(p.X, p.Y, p.X + 1, p.Y + 1).Select(q => (q.XFeet, q.YFeet)).ToList() }, 0, 1));
        }

        return id;
    }

    public IReadOnlyList<PlateauContextElementFacts> ReadStampedShapes()
    {
        Log.Add("read-stamped");
        return Model
            .Where(e => e.Value.Owner == PlateauContextOwnership.OwnerApplicationId)
            .Select(e => new PlateauContextElementFacts(e.Key, e.Value.UniqueId, e.Value.Owner, e.Value.Key, e.Value.Protections))
            .ToList();
    }

    public PlateauClayShapeFacts? ReadShape(long elementId)
    {
        Log.Add("read-shape " + elementId);
        return Model.TryGetValue(elementId, out FakeClayShape? shape) && shape.Prisms.Count > 0
            ? new PlateauClayShapeFacts(
                shape.ApplicationId, shape.ApplicationDataId, shape.Solids, shape.Bounds, shape.Volume,
                shape.Prisms.Select(p => p.Surface()).ToList(), shape.Comments, shape.Mark, shape.Parameters.ToList(),
                shape.Prisms.Select(p => p.Faces()).ToList())
            : null;
    }

    public PlateauClayBounds? ReadExtent(long elementId)
    {
        Log.Add("read-extent " + elementId);
        return Model.TryGetValue(elementId, out FakeClayShape? shape) && shape.Prisms.Count > 0 ? shape.Bounds : null;
    }

    public void WriteManifest(long elementId, string manifestJson)
    {
        Assert.NotNull(transactionSnapshot);
        Log.Add("manifest " + elementId);
        Model[elementId].ApplicationDataId = manifestJson;
        OnWriteManifest?.Invoke(elementId);
    }

    public IReadOnlyCollection<(string TileId, PlateauFeatureType Type)> ReadPerFeatureScopes()
    {
        Log.Add("read-per-feature");
        return PerFeatureScopes.ToList();
    }

    public void BeginGroup()
    {
        Log.Add("begin-group");
        Assert.Null(groupSnapshot);
        groupSnapshot = Snapshot();
    }

    public bool AssimilateGroup()
    {
        Log.Add("assimilate");
        Assert.Null(transactionSnapshot);
        if (!AssimilateResult)
        {
            return false;
        }

        groupSnapshot = null;
        return true;
    }

    public bool RollBackGroup()
    {
        Log.Add("rollback-group");
        if (groupSnapshot is not null)
        {
            Restore(groupSnapshot);
            groupSnapshot = null;
        }

        transactionSnapshot = null;
        return true;
    }

    public void BeginTransaction(string name)
    {
        Log.Add("begin " + name);
        Assert.NotNull(groupSnapshot);
        Assert.Null(transactionSnapshot);
        transactionSnapshot = Snapshot();
    }

    public bool CommitTransaction()
    {
        Log.Add("commit");
        transactionSnapshot = null;
        return true;
    }

    public bool RollBackTransaction()
    {
        Log.Add("rollback");
        if (transactionSnapshot is not null)
        {
            Restore(transactionSnapshot);
            transactionSnapshot = null;
        }

        return true;
    }

    public long CreateShape(PlateauClayCell cell, string manifestJson)
    {
        Assert.NotNull(transactionSnapshot);
        OnCreate?.Invoke();
        if (FailCreateFor == cell.Identity.ToString())
        {
            throw new InvalidOperationException("Revit rejected a footprint");
        }

        long id = nextId++;
        Log.Add("create " + id);
        Assert.Equal(cell.Manifest.ToJson(), manifestJson);
        Assert.False(PlateauClayManifest.TryParse(manifestJson, out _));
        FakeClayShape shape = new FakeClayShape
        {
            UniqueId = UniqueIdOf(id),
            ApplicationId = PlateauContextOwnership.OwnerApplicationId,
            ApplicationDataId = manifestJson,
            Prisms = cell.Members.Select(m => new FakePrism(
                new[] { m.Profile.OuterRingFeet }.Concat(m.Profile.InteriorRingsFeet).Select(r => (IReadOnlyList<(double X, double Y)>)r.Select(p => (p.XFeet, p.YFeet)).ToList()).ToList(),
                m.BaseElevationFeet,
                m.BaseElevationFeet + m.HeightFeet * (DistortNewShapes ? 1.01 : 1))).ToList(),
            Protections = NewShapeProtections,
            Parameters = NewShapeParameters.ToList()
        };
        if (TurnNewShapes)
        {
            shape.TurnHalfway();
        }

        Model[id] = shape;
        return id;
    }

    public string ReadUniqueId(long elementId) => Model[elementId].UniqueId;

    public void Stamp(long elementId, string ownerApplicationId, string linkKey)
    {
        Assert.NotNull(transactionSnapshot);
        Log.Add("stamp " + elementId);
        if (!DropStamps)
        {
            Model[elementId].Owner = ownerApplicationId;
            Model[elementId].Key = linkKey;
        }
    }

    public (string? Owner, string? Key) ReadStamp(long elementId) => (Model[elementId].Owner, Model[elementId].Key);

    public IReadOnlyList<string> ReadProtections(long elementId)
    {
        Log.Add("read-protections " + elementId);
        return Model[elementId].Protections;
    }

    public IReadOnlyCollection<long> Delete(long elementId)
    {
        Assert.NotNull(transactionSnapshot);
        Log.Add("delete " + elementId);
        Model.Remove(elementId);
        return ExtraDeletion.HasValue ? new[] { elementId, ExtraDeletion.Value } : new[] { elementId };
    }

    public bool SkipPerFeatureImport { get; set; }

    public (int Imported, PlateauReplacementLedger Ledger) ImportPerFeature(IReadOnlyList<PlateauClayScope> scopes, ICollection<string> warnings)
    {
        Assert.NotNull(groupSnapshot);
        Log.Add("per-feature");
        List<ContextShapePlan> shapes = scopes.SelectMany(s => s.SourceShapes).ToList();
        var ledger = PlateauContextImporter.PlanLedger(ClayFixtures.Plan(shapes.ToArray()));
        if (SkipPerFeatureImport) return (0, ledger);
        PerFeatureImports.Add(shapes);
        foreach (ContextShapePlan shape in shapes)
        {
            ledger.Built(PlateauContextImporter.PartitionOf(shape), string.Empty);
        }

        return (shapes.Count, ledger);
    }

    public void RecordState(PlateauClayRunResult result)
    {
        Assert.NotNull(groupSnapshot);
        Assert.Null(transactionSnapshot);
        Log.Add("record-state");
        OnRecordState?.Invoke();
    }

    private static string UniqueIdOf(long id) => "uid-" + id;

    private void Restore(Dictionary<long, FakeClayShape> snapshot)
    {
        Model.Clear();
        foreach (KeyValuePair<long, FakeClayShape> entry in snapshot)
        {
            Model[entry.Key] = entry.Value.Clone();
        }
    }
}
