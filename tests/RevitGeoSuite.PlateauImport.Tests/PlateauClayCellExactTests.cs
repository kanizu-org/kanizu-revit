using System;
using System.Collections.Generic;
using System.Linq;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.PlateauImport;
using Xunit;
using static RevitGeoSuite.PlateauImport.Tests.ClayFixtures;

namespace RevitGeoSuite.PlateauImport.Tests;

/// <summary>Exact ownership of clay cells: readback digests, unknown stamps, one key classification and honest completeness.</summary>
public sealed class PlateauClayCellExactTests
{
    private static readonly ContextShapePlan[] Three =
    {
        Building("1", 10, 10, 20, 20),
        Building("2", 70, 40, 80, 50),
        Building("3", 40, 70, 50, 80)
    };

    // An L whose interior point lies in cell 0,0 while its extent's centre lies in cell 1,0.
    private static ContextShapePlan CrossGridL()
        => Shape("L", PlateauFeatureType.Building, new[] { (Ft(150), Ft(10)), (Ft(270), Ft(10)), (Ft(270), Ft(30)), (Ft(170), Ft(30)), (Ft(170), Ft(110)), (Ft(150), Ft(110)) });

    private static FakeClayHost Imported(params ContextShapePlan[] shapes)
    {
        FakeClayHost host = new FakeClayHost();
        PlateauClayCellRefresh.Run(host, Cells(shapes), new List<string>());
        host.Log.Clear();
        return host;
    }

    private static string Manage(FakeClayHost host, long id)
        => PlateauContextInventoryReader.Build(
                "doc", 1, host.ReadStampedShapes().Select(f => new PlateauContextInventoryElementFacts(f.ElementId, f.UniqueId, f.StampOwner, f.StampKey, false)))
            .Entries.Single(e => e.ElementIds.Contains(id)).Status;

    private static IReadOnlyList<(double X, double Y, double Z)> Loop(params (double X, double Y, double Z)[] points) => points;

    // HOLD 1: identity is the exact readback, not sums over it.

    [Fact]
    public void Three_buildings_turned_half_way_round_the_cell_match_every_sum_but_not_the_digest_and_are_kept()
    {
        FakeClayHost host = Imported(Three);
        long id = host.Model.Keys.Single();
        PlateauClayCell planned = Cells(Three).Scopes.Single().Cells.Single();
        Assert.True(PlateauClayCellRefresh.IsUnedited(host.ReadShape(id), planned.Revision));

        host.Model[id].TurnHalfway();
        PlateauClayShapeFacts turned = host.ReadShape(id)!;
        Dictionary<long, FakeClayShape> before = host.Snapshot();
        List<string> warnings = new List<string>();

        // The sums the fingerprint compares can't see this turn; only the digest can.
        Assert.True(PlateauClayCellRefresh.MatchesPlan(turned, planned.Manifest));
        Assert.False(PlateauClayCellRefresh.IsUnedited(turned, planned.Revision));
        Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(host, Cells(Building("1", 10, 10, 20, 20, 18), Three[1], Three[2]), warnings));
        host.AssertModelEquals(before);
        Assert.Contains(warnings, w => w.Contains("changed after the import"));
    }

    [Fact]
    public void The_digest_ignores_face_order_loop_start_winding_and_split_edges_but_sees_position_holes_and_shape()
    {
        IReadOnlyList<(double X, double Y, double Z)> square = Loop((0, 0, 0), (10, 0, 0), (10, 10, 0), (0, 10, 0));
        IReadOnlyList<(double X, double Y, double Z)> hole = Loop((2, 2, 0), (2, 4, 0), (4, 4, 0), (4, 2, 0));
        PlateauClayFace top = new PlateauClayFace(new[] { Loop((0, 0, 5), (10, 0, 5), (10, 10, 5), (0, 10, 5)) });
        string? Digest(params PlateauClayFace[][] solids) => PlateauClayDigest.Of(solids.Select(s => (IReadOnlyList<PlateauClayFace>)s).ToList());
        string? reference = Digest(new[] { new PlateauClayFace(new[] { square, hole }), top });

        Assert.NotNull(reference);
        Assert.Equal(reference, Digest(new[] { top, new PlateauClayFace(new[] { hole, square }) }));
        Assert.Equal(reference, Digest(new[] { new PlateauClayFace(new[] { Loop((10, 10, 0), (10, 0, 0), (0, 0, 0), (0, 10, 0)), hole }), top }));
        Assert.Equal(reference, Digest(new[] { new PlateauClayFace(new[] { Loop((0, 0, 0), (5, 0, 0), (10, 0, 0), (10, 10, 0), (0, 10, 0)), hole }), top }));
        Assert.Equal(reference, Digest(new[] { new PlateauClayFace(new[] { Loop((0, 0, 0), (10, 0, 0), (10, 10, 0), (0, 10, 0), (0, 0, 0)), hole }), top }));

        Assert.NotEqual(reference, Digest(new[] { new PlateauClayFace(new[] { square }), top }));
        Assert.NotEqual(reference, Digest(new[] { new PlateauClayFace(new[] { square, Loop((6, 2, 0), (6, 4, 0), (8, 4, 0), (8, 2, 0)) }), top }));
        Assert.NotEqual(reference, Digest(new[] { new PlateauClayFace(new[] { Loop((0, 0, 0), (10, 0, 0), (10, 10.001, 0), (0, 10, 0)), hole }), top }));
        Assert.NotEqual(reference, Digest(new[] { new PlateauClayFace(new[] { square, hole }), top }, new[] { top }));
        Assert.Null(PlateauClayDigest.Of(null));
        Assert.Null(PlateauClayDigest.Of(new[] { (IReadOnlyList<PlateauClayFace>)Array.Empty<PlateauClayFace>() }));
    }

    [Theory]
    [InlineData("move")]
    [InlineData("swap")]
    [InlineData("hole")]
    public void Edits_that_keep_count_extent_and_volume_are_not_unedited(string edit)
    {
        ContextShapePlan courtyard = Shape("c", PlateauFeatureType.Building, Rect(10, 10, 40, 40), holes: Rect(15, 15, 20, 20));
        ContextShapePlan[] shapes = { courtyard, Building("a", 60, 10, 70, 20), Building("b", 60, 60, 70, 70, heightMeters: 20) };
        FakeClayHost host = Imported(shapes);
        long id = host.Model.Keys.Single();
        PlateauClayCell planned = Cells(shapes).Scopes.Single().Cells.Single();
        FakeClayShape shape = host.Model[id];
        FakePrism Moved(FakePrism p, double dx, double dy) => p.Map(q => (q.X + Ft(dx), q.Y + Ft(dy)));
        int a = shape.Prisms.FindIndex(p => p.Rings[0].Min(q => q.Y) < Ft(11) && p.Rings[0].Min(q => q.X) > Ft(59));
        int b = shape.Prisms.FindIndex(p => p.Rings[0].Min(q => q.Y) > Ft(59));
        int c = shape.Prisms.FindIndex(p => p.Rings.Count == 2);
        switch (edit)
        {
            case "move":
                // Building a moves 20 m north inside the extent.
                shape.Prisms[a] = Moved(shape.Prisms[a], 0, 20);
                break;
            case "swap":
                // Buildings a and b, of different heights, trade places: same count, extent and volume.
                FakePrism pa = shape.Prisms[a];
                shape.Prisms[a] = Moved(shape.Prisms[b], 0, -50);
                shape.Prisms[b] = Moved(pa, 0, 50);
                break;
            case "hole":
                // The courtyard moves inside the building: same area, same extent.
                FakePrism p = shape.Prisms[c];
                shape.Prisms[c] = new FakePrism(new[] { p.Rings[0], (IReadOnlyList<(double X, double Y)>)p.Rings[1].Select(q => (q.X + Ft(10), q.Y + Ft(10))).ToList() }, p.Bottom, p.Top);
                break;
        }

        Assert.False(PlateauClayCellRefresh.IsUnedited(host.ReadShape(id), planned.Revision));
    }

    [Fact]
    public void A_new_cell_records_the_digest_of_its_own_readback_before_anything_is_deleted()
    {
        FakeClayHost host = Imported(Three);
        long old = host.Model.Keys.Single();

        PlateauClayCellRefresh.Run(host, Cells(Building("1", 10, 10, 20, 20, 18), Three[1], Three[2]), new List<string>());

        long created = host.Model.Keys.Single();
        Assert.True(PlateauClayManifest.TryParse(host.Model[created].ApplicationDataId, out PlateauClayManifest? manifest));
        Assert.Equal(PlateauClayDigest.Of(host.ReadShape(created)!.Faces), manifest!.Digest);
        int create = host.Log.IndexOf("create " + created), record = host.Log.IndexOf("manifest " + created), delete = host.Log.IndexOf("delete " + old);
        int reread = host.Log.IndexOf("read-shape " + created, record + 1);
        Assert.True(create < host.Log.IndexOf("read-shape " + created) && host.Log.IndexOf("read-shape " + created) < record && record < reread && reread < delete, string.Join(", ", host.Log));
    }

    [Fact]
    public void A_new_cell_that_reads_back_differently_after_recording_rolls_its_scope_back()
    {
        FakeClayHost host = Imported(Three);
        Dictionary<long, FakeClayShape> before = host.Snapshot();
        host.OnWriteManifest = id => host.Model[id].Move(0.001);
        List<string> warnings = new List<string>();

        Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(host, Cells(Building("1", 10, 10, 20, 20, 18), Three[1], Three[2]), warnings));

        host.AssertModelEquals(before);
        Assert.Contains(warnings, w => w.Contains("did not read cell") && w.Contains("back the same way twice"));
    }

    [Theory]
    [InlineData("earlier")]
    [InlineData("malformed")]
    public void A_cell_from_an_earlier_version_or_with_malformed_metadata_is_kept(string kind)
    {
        FakeClayHost host = Imported(Three);
        long id = host.Model.Keys.Single();
        string json = host.Model[id].ApplicationDataId!;
        int digest = json.IndexOf(",\"digest\":", StringComparison.Ordinal);
        host.Model[id].ApplicationDataId = kind == "earlier"
            ? json.Substring(0, digest).Replace("\"version\":3", "\"version\":2") + "}"
            : json.Replace("\"digest\":\"", "\"digest\":\"x");
        Dictionary<long, FakeClayShape> before = host.Snapshot();
        List<string> warnings = new List<string>();

        Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(host, Cells(Building("1", 10, 10, 20, 20, 18), Three[1], Three[2]), warnings));
        Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(host, Cells(Three), warnings));

        host.AssertModelEquals(before);
        Assert.Equal(kind == "earlier", warnings.Any(w => w.Contains("made by an earlier version")));
    }

    // HOLD 2: an unknown stamp protects whatever its own geometry may overlap, on both paths.

    [Fact]
    public void An_unknown_stamp_on_a_cross_grid_L_blocks_a_duplicate_in_the_cell_of_its_interior_point()
    {
        FakeClayHost host = Imported(CrossGridL());
        long id = host.Model.Keys.Single();
        PlateauClayBounds b = host.Model[id].Bounds;
        Assert.Equal(PlateauClayGrid.Partition("53394611", (0, 0)), host.Model[id].Identity.Partition);
        Assert.Equal((1L, 0L), PlateauClayGrid.CellOf((b.MinX + b.MaxX) / 2, (b.MinY + b.MaxY) / 2));
        host.Model[id].Key = "{\"version\":2}";
        Dictionary<long, FakeClayShape> before = host.Snapshot();
        List<string> warnings = new List<string>();

        Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(host, Cells(CrossGridL()), warnings));

        host.AssertModelEquals(before);
        Assert.Equal(PlateauContextInventoryReader.StatusUnreadable, Manage(host, id));
        Assert.Contains(warnings, w => w.Contains("may overlap it") && w.Contains(id.ToString()));
    }

    [Fact]
    public void A_detailed_import_skips_layers_an_unknown_stamp_may_overlap_and_keeps_the_rest()
    {
        FakeClayHost host = Imported(CrossGridL());
        long id = host.Model.Keys.Single();
        host.Model[id].Key = "{\"version\":2}";
        ContextImportPlan detailed = Plan(CrossGridL(), Building("far", 400, 400, 410, 410), Building("t2", 255, 25, 265, 28, tile: "53394612"));
        detailed.GeometryImportMode = PlateauGeometryImportMode.DetailedDirectShape;
        List<string> warnings = new List<string>();

        ContextImportPlan filtered = PlateauClayCellRefresh.WithoutCellScopes(detailed, host.ReadStampedShapes(), host.ReadExtent, warnings);

        // Tile 53394611 has the L under the stamp; tile 53394612's building meets its extent in another grid cell.
        Assert.Empty(filtered.Shapes);
        Assert.Equal(2, warnings.Count(w => w.Contains("may overlap it")));
    }

    [Fact]
    public void An_unknown_stamp_whose_layer_is_known_blocks_only_that_layer_where_it_may_overlap()
    {
        FakeClayHost host = Imported(Shape("r", PlateauFeatureType.Road, Rect(0, 0, 100, 5)));
        long road = host.Model.Keys.Single();
        host.Model[road].Key = host.Model[road].Key!.Replace("\"version\":1", "\"version\":2").Replace("53394611/200m/0_0", "elsewhere");
        List<string> warnings = new List<string>();

        PlateauClayRunResult result = PlateauClayCellRefresh.Run(host, Cells(Building("b", 10, 1, 20, 20), Shape("r", PlateauFeatureType.Road, Rect(0, 0, 100, 6))), warnings);

        Assert.Equal(PlateauClayScopeOutcome.Refreshed, result.Scopes.Single(s => s.Scope.FeatureType == PlateauFeatureType.Building).Outcome);
        Assert.Equal(PlateauClayScopeOutcome.Kept, result.Scopes.Single(s => s.Scope.FeatureType == PlateauFeatureType.Road).Outcome);
        Assert.True(host.Model.ContainsKey(road));
    }

    [Fact]
    public void An_unknown_stamp_without_readable_geometry_could_be_anywhere_and_blocks_both_paths()
    {
        FakeClayHost host = new FakeClayHost();
        long odd = host.AddUnreadable();
        List<string> warnings = new List<string>();

        Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(host, Cells(Building("far", 900, 900, 910, 910)), warnings));
        ContextImportPlan filtered = PlateauClayCellRefresh.WithoutCellScopes(Plan(Building("far", 900, 900, 910, 910)), host.ReadStampedShapes(), host.ReadExtent, new List<string>());

        Assert.Equal(new[] { odd }, host.Model.Keys);
        Assert.Empty(filtered.Shapes);
    }

    // HOLD 3: Manage and refresh read a stamp key the same way.

    [Theory]
    [InlineData(4096, false)]
    [InlineData(4097, true)]
    public void A_key_manage_cannot_read_is_one_refresh_never_touches(int length, bool unreadable)
    {
        FakeClayHost host = Imported(Three);
        long id = host.Model.Keys.Single();
        string key = host.Model[id].Key!;
        host.Model[id].Key = key.Replace("{", "{" + new string(' ', length - key.Length));
        Assert.Equal(length, host.Model[id].Key!.Length);
        Dictionary<long, FakeClayShape> before = host.Snapshot();
        List<string> warnings = new List<string>();

        Assert.Equal(unreadable ? PlateauContextInventoryReader.StatusUnreadable : PlateauContextInventoryReader.StatusOriginal, Manage(host, id));
        Assert.Equal(unreadable ? PlateauContextClaimKind.Unreadable : PlateauContextClaimKind.Original, PlateauContextOwnership.Classify(host.Model[id].Owner, host.Model[id].Key, host.Model[id].UniqueId).Kind);
        if (unreadable)
        {
            Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(host, Cells(Building("1", 10, 10, 20, 20, 18), Three[1], Three[2]), warnings));
            host.AssertModelEquals(before);
        }
        else
        {
            Assert.Equal(1, PlateauClayCellRefresh.Run(host, Cells(Building("1", 10, 10, 20, 20, 18), Three[1], Three[2]), warnings).Replaced);
        }
    }

    // HOLD 4: a partial layer is never reported as imported, and nothing is destroyed for it.

    [Fact]
    public void A_tile_whose_roads_were_all_skipped_is_not_imported()
    {
        ContextImportPlan plan = Plan(Building("1", 10, 10, 20, 20), Building("2", 10, 10, 20, 20, tile: "53394612"));
        plan.SkippedFeatures = new[] { ("53394611", PlateauFeatureType.Road) };
        List<string> warnings = new List<string>();

        PlateauClayRunResult result = PlateauClayCellRefresh.Run(new FakeClayHost(), Cells(plan), warnings);

        PlateauClayScopeResult roads = result.Scopes.Single(s => s.Scope.FeatureType == PlateauFeatureType.Road);
        Assert.False(roads.Scope.IsComplete);
        Assert.Equal(PlateauClayScopeOutcome.Empty, roads.Outcome);
        Assert.Equal(new[] { "53394612" }, result.ImportedTileIds);
        Assert.Contains(warnings, w => w.Contains("Imported nothing for the roads in tile 53394611"));
    }

    [Fact]
    public void Skipped_only_roads_keep_their_earlier_cells_and_are_never_handed_to_the_per_feature_lifecycle()
    {
        FakeClayHost host = Imported(Shape("r", PlateauFeatureType.Road, Rect(0, 0, 100, 5)));
        host.PerFeatureScopes.Add(("53394612", PlateauFeatureType.Road));
        Dictionary<long, FakeClayShape> before = host.Snapshot();
        ContextImportPlan plan = Plan(Building("1", 10, 10, 20, 20));
        plan.SkippedFeatures = new[] { ("53394611", PlateauFeatureType.Road), ("53394612", PlateauFeatureType.Road) };
        List<string> warnings = new List<string>();

        PlateauClayRunResult result = PlateauClayCellRefresh.Run(host, Cells(plan), warnings);

        Assert.Equal(PlateauClayScopeOutcome.Kept, result.Scopes.Single(s => s.Scope.TileId == "53394611" && s.Scope.FeatureType == PlateauFeatureType.Road).Outcome);
        Assert.Equal(PlateauClayScopeOutcome.Empty, result.Scopes.Single(s => s.Scope.TileId == "53394612").Outcome);
        Assert.Empty(host.PerFeatureImports);
        Assert.Empty(result.ImportedTileIds);
        foreach (long id in before.Keys)
        {
            Assert.Equal(before[id].Describe(), host.Model[id].Describe());
        }
    }

    [Fact]
    public void A_fresh_layer_with_one_collapsed_member_is_imported_but_not_recorded_or_summarized_as_complete()
    {
        ContextImportPlan plan = Plan(Building("1", 10, 10, 20, 20), Building("2", 10, 10, 20, 20, tile: "53394612"), Building("3", 10, 10, 10.0001, 10.0001));
        List<string> warnings = new List<string>();

        PlateauClayRunResult result = PlateauClayCellRefresh.Run(new FakeClayHost(), Cells(plan), warnings);

        PlateauClayScopeResult partial = result.Scopes.Single(s => s.Scope.TileId == "53394611");
        Assert.Equal(PlateauClayScopeOutcome.Refreshed, partial.Outcome);
        Assert.False(partial.Scope.IsComplete);
        Assert.Equal(new[] { "53394612" }, result.ImportedTileIds);
        Assert.Contains("1 tile layer(s) were imported without some of their features", PlateauImportCoordinator.BuildClaySummary(result));
        Assert.Contains(warnings, w => w.Contains("Imported the buildings in tile 53394611 although"));
    }

    [Fact]
    public void A_detailed_import_records_only_tiles_it_describes_completely()
    {
        ContextImportPlan plan = Plan(Building("1", 10, 10, 20, 20), Building("2", 10, 10, 20, 20, tile: "53394612"));
        plan.SkippedFeatures = new[] { ("53394611", PlateauFeatureType.Road) };

        var ledger = PlateauContextImporter.PlanLedger(plan);
        Assert.Empty(PlateauImportCoordinator.CompleteTileIds(plan, ledger));
        foreach (ContextShapePlan shape in plan.Shapes)
        {
            ledger.Built(PlateauContextImporter.PartitionOf(shape), string.Empty);
        }

        Assert.Equal(new[] { "53394612" }, PlateauImportCoordinator.CompleteTileIds(plan, ledger));
        plan.IncompleteScan = true;
        Assert.Empty(PlateauImportCoordinator.CompleteTileIds(plan, ledger));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Detailed_triangle_overlap_keeps_the_earlier_cell_and_never_counts_a_partial_tile(bool unknownStamp)
    {
        const string tile = "53394611";
        PlateauContextFeature Feature(PlateauFeatureType type, double x) {
            var ring = new PlateauCoordinate3D[] { new(x,0,0), new(x+10,0,0), new(x+10,10,0), new(x,10,0), new(x,0,0) };
            return new PlateauContextFeature {
                TileId = tile, Id = type.ToString(), FeatureType = type, ExteriorRing = ring,
                GeometrySurfaces = new[] { new PlateauGeometrySurface { SurfaceId = "s", Lod = 1, ExteriorRing = ring } }
            };
        }
        var reference = new PlateauImportReferenceContext { ProjectCrs = new CrsReference{EpsgCode = 6677}, AnchorProjectedCoordinate = new ProjectedCoordinate(0,0) };
        var model = new PlateauCityModel { SourcePath = tile + "_synthetic_6677.gml", FileTileId = tile, EpsgCode = 6677, Features = new[]{ Feature(PlateauFeatureType.Building,0), Feature(PlateauFeatureType.Road,30) }};
        var builder = new ContextGeometryBuilder();
        var detail = builder.BuildPlan(model, reference, PlateauGeometryImportMode.DetailedDirectShape);
        var light = builder.BuildPlan(model, reference, PlateauGeometryImportMode.LightweightExtrusion);
        var cell = PlateauClayCellPlanner.Plan(light,0.001).Scopes.Single(s=>s.FeatureType == PlateauFeatureType.Building).Cells.Single();

        ContextShapePlan building = detail.Shapes.Single(s => s.FeatureType == PlateauFeatureType.Building);
        Assert.Empty(building.FootprintPointsFeet);
        Assert.NotEmpty(building.Triangles);
        string stamp = unknownStamp ? "{\"version\":2}" : new PlateauContextLinkKey("owner", cell.Identity, cell.Revision).ToJson();
        var facts = new[] { new PlateauContextElementFacts(17, "owner", PlateauContextOwnership.OwnerApplicationId, stamp) };
        var warnings = new List<string>();
        var allowed = PlateauClayCellRefresh.WithoutCellScopes(detail, facts, _ => cell.Manifest.Bounds, warnings);

        Assert.Equal(PlateauFeatureType.Road, Assert.Single(allowed.Shapes).FeatureType);
        Assert.Single(warnings);
        var ledger = PlateauContextImporter.PlanLedger(allowed);
        Assert.False(ledger.IsPartitionPlanned(PlateauContextImporter.PartitionOf(building)));
        ledger.Built(PlateauContextImporter.PartitionOf(allowed.Shapes.Single()), string.Empty);
        Assert.Empty(PlateauImportCoordinator.CompleteTileIds(detail, ledger));
    }

    [Fact]
    public void Per_feature_rollback_excludes_only_the_tile_that_lost_a_layer()
    {
        var host = new FakeClayHost { SkipPerFeatureImport = true };
        host.PerFeatureScopes.Add(("53394611", PlateauFeatureType.Road));
        var plan = Cells(
            Shape("road", PlateauFeatureType.Road, Rect(0, 0, 10, 5)),
            Building("b1", 20, 0, 30, 10),
            Building("b2", 40, 0, 50, 10, tile: "53394612"));

        var result = PlateauClayCellRefresh.Run(host, plan, new List<string>());

        Assert.Equal(new[] { "53394612" }, result.ImportedTileIds);
        Assert.Contains("1 tile layer(s)", PlateauImportCoordinator.BuildClaySummary(result));
    }
}
