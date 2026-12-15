using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using RevitGeoSuite.PlateauImport;
using RevitGeoSuite.Shell.Handlers;
using Xunit;
using static RevitGeoSuite.PlateauImport.Tests.ClayFixtures;

namespace RevitGeoSuite.PlateauImport.Tests;

/// <summary>Faithful clipping, live geometry proof, honest outcomes and late cancellation for clay cells.</summary>
public sealed class PlateauClayCellProofTests
{
    private const double SquareMetresPerSquareFoot = 0.3048d * 0.3048d;

    private static ContextShapePlan L(string tile = "53394611")
        => Shape("L", PlateauFeatureType.Building, new[] { (Ft(1), Ft(1)), (Ft(11), Ft(1)), (Ft(11), Ft(3)), (Ft(3), Ft(3)), (Ft(3), Ft(11)), (Ft(1), Ft(11)) }, tile);

    private static ContextShapePlan Neighbour(double heightMeters = 12) => Building("n", 50, 50, 60, 60, heightMeters);

    private static FakeClayHost Imported(params ContextShapePlan[] shapes)
    {
        FakeClayHost host = new FakeClayHost();
        PlateauClayCellRefresh.Run(host, Cells(shapes), new List<string>());
        host.Log.Clear();
        return host;
    }

    // HOLD 1: the area check runs on sanitized members, so a cut never drops a hole or a whole feature.

    [Fact]
    public void A_courtyard_that_a_cut_would_lose_keeps_its_feature_whole()
    {
        ContextShapePlan park = Shape("park", PlateauFeatureType.LandUse, Rect(170, 10, 220, 60), "53394611", 0, 1, Rect(180, 20, 199.9995, 40));
        List<string> warnings = new List<string>();

        PlateauClayCellPlan plan = PlateauClayCellPlanner.Plan(Plan(park), Tolerance);

        PlateauClayScope scope = Assert.Single(plan.Scopes);
        Assert.True(scope.IsComplete);
        PlateauClayMember member = Assert.Single(scope.Cells.SelectMany(c => c.Members));
        Assert.Equal("park", member.FeatureId);
        Assert.Single(member.Profile.InteriorRingsFeet);
        Assert.Equal(2500 - 19.9995 * 20, member.Volume() / member.HeightFeet * SquareMetresPerSquareFoot, 3);
        Assert.DoesNotContain(plan.Warnings, w => w.Contains("interior loop"));
    }

    [Fact]
    public void A_clean_cut_is_still_clipped_and_keeps_its_hole()
    {
        ContextShapePlan park = Shape("park", PlateauFeatureType.LandUse, Rect(170, 10, 230, 60), "53394611", 0, 1, Rect(180, 20, 190, 40));

        PlateauClayScope scope = Assert.Single(Cells(park).Scopes);

        Assert.Equal(2, scope.Cells.Count);
        IReadOnlyList<PlateauClayMember> members = scope.Cells.SelectMany(c => c.Members).ToList();
        Assert.Equal(1, members.Sum(m => m.Profile.InteriorRingsFeet.Count));
        Assert.Equal(3000 - 200, members.Sum(m => m.Volume() / m.HeightFeet) * SquareMetresPerSquareFoot, 6);
    }

    [Fact]
    public void A_surface_whose_every_piece_collapses_makes_the_scope_incomplete_and_keeps_earlier_cells()
    {
        FakeClayHost host = Imported(Shape("road", PlateauFeatureType.Road, Rect(195, 40, 205, 60)));
        Dictionary<long, FakeClayShape> before = host.Snapshot();
        PlateauClayCellPlan thin = Cells(Shape("road", PlateauFeatureType.Road, Rect(-0.0001, 0, 0.0001, 0.0002)));
        List<string> warnings = new List<string>();

        Assert.False(thin.Scopes.Single().IsComplete);
        Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(host, thin, warnings));

        host.AssertModelEquals(before);
        Assert.Contains(warnings, w => w.Contains("Kept the earlier clay cells of the roads") && w.Contains("'road' has no valid footprint"));
    }

    // HOLD 2: the readback proof sees shape, not just count, extent and volume; user settings and stamps are guarded.

    [Fact]
    public void The_plan_walls_and_a_closed_triangulated_box_give_the_exact_moments()
    {
        FakePrism box = new FakePrism(new[] { (IReadOnlyList<(double X, double Y)>)new[] { (0d, 0d), (2d, 0d), (2d, 3d), (0d, 3d) } }, 0, 4);
        double s = PlateauClayGrid.CellSizeFeet;

        double[] moments = PlateauClayFingerprint.Of(new[] { box.Surface() }, (0, 0, 0));

        List<double> expected = new List<double>();
        foreach (int order in new[] { 1, 2 })
        {
            foreach ((int a, int b, int c) in Exponents(order))
            {
                expected.Add(Math.Pow(2, a + 1) * Math.Pow(3, b + 1) * Math.Pow(4, c + 1) / ((a + 1) * (b + 1) * (c + 1) * Math.Pow(s, a + b + c)));
            }
        }

        foreach (int order in new[] { 2, 3 })
        {
            foreach ((int a, int b, int c) in Exponents(order))
            {
                expected.Add(1 * 1.5 * 2 * Even(a) * Even(b) * Even(c));
            }
        }

        Assert.Equal(expected.Count, moments.Length);
        for (int i = 0; i < moments.Length; i++)
        {
            Assert.True(Math.Abs(expected[i] - moments[i]) <= 1e-12 * 24, $"moment {i}: {expected[i]} vs {moments[i]}");
        }

        static double Even(int k) => k % 2 == 1 ? 0 : 2d / (k + 1);
        static IEnumerable<(int, int, int)> Exponents(int order)
        {
            for (int a = order; a >= 0; a--)
                for (int b = order - a; b >= 0; b--)
                    yield return (a, b, order - a - b);
        }
    }

    [Theory]
    [InlineData("turn")]
    [InlineData("mirror")]
    public void A_cell_with_the_same_count_extent_and_volume_but_another_shape_is_not_unedited(string edit)
    {
        FakeClayHost host = Imported(L(), Neighbour());
        long id = host.Model.Keys.Single();
        PlateauClayCell planned = Cells(L(), Neighbour()).Scopes[0].Cells[0];
        Assert.True(PlateauClayCellRefresh.IsUnedited(host.ReadShape(id), planned.Revision));
        PlateauClayBounds bounds = host.Model[id].Bounds;
        double volume = host.Model[id].Volume;

        if (edit == "turn") host.Model[id].TurnHalfway(); else host.Model[id].Mirror();

        PlateauClayShapeFacts edited = host.ReadShape(id)!;
        Assert.True(edited.Bounds.IsNear(bounds, 1e-9));
        Assert.Equal(volume, edited.Volume, 6);
        Assert.Equal(2, edited.Solids);
        Assert.False(PlateauClayCellRefresh.IsUnedited(edited, planned.Revision));
    }

    [Fact]
    public void A_single_building_turned_about_its_centroid_in_a_dense_cell_is_still_detected()
    {
        // Turning about the centroid keeps the cell's extent, volume, centroid and second moments; only the
        // building's own third moments change. 200 neighbours dilute it, as in a dense city block.
        ContextShapePlan ell = Shape("L", PlateauFeatureType.Building, new[] { (Ft(91), Ft(91)), (Ft(101), Ft(91)), (Ft(101), Ft(93)), (Ft(93), Ft(93)), (Ft(93), Ft(101)), (Ft(91), Ft(101)) });
        ContextShapePlan[] town = Enumerable.Range(0, 200)
            .Select(i => Building("t" + i, 20 + (i % 15) * 11, 20 + (i / 15) * 11, 28 + (i % 15) * 11, 28 + (i / 15) * 11))
            .Append(ell)
            .ToArray();
        FakeClayHost host = Imported(town);
        long id = host.Model.Keys.Single();
        PlateauClayCell planned = Cells(town).Scopes[0].Cells[0];
        FakeClayShape shape = host.Model[id];
        PlateauClayBounds bounds = shape.Bounds;
        FakePrism prism = shape.Prisms.Single(p => p.Rings[0].Count == 6);
        double c = Ft(90 + 152d / 36);
        shape.Prisms[shape.Prisms.IndexOf(prism)] = prism.Map(q => (2 * c - q.X, 2 * c - q.Y));

        PlateauClayShapeFacts turned = host.ReadShape(id)!;
        Assert.True(turned.Bounds.IsNear(bounds, 1e-9));
        Assert.False(PlateauClayCellRefresh.IsUnedited(turned, planned.Revision));
    }

    [Fact]
    public void A_cell_the_user_turned_round_keeps_its_scope_when_the_source_changes()
    {
        FakeClayHost host = Imported(L(), Neighbour());
        host.Model.Values.Single().TurnHalfway();
        Dictionary<long, FakeClayShape> before = host.Snapshot();
        List<string> warnings = new List<string>();

        Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(host, Cells(L(), Neighbour(heightMeters: 20)), warnings));

        host.AssertModelEquals(before);
        Assert.Contains(warnings, w => w.Contains("changed after the import"));
        Assert.Equal(0, host.Count("begin-group"));
    }

    [Fact]
    public void A_new_cell_that_revit_builds_turned_round_fails_its_scope_and_the_earlier_cell_stays()
    {
        FakeClayHost host = Imported(L(), Neighbour());
        Dictionary<long, FakeClayShape> before = host.Snapshot();
        host.TurnNewShapes = true;

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(host, Cells(L(), Neighbour(heightMeters: 20)), new List<string>()));

        Assert.Contains("differently from the plan", error.Message);
        host.AssertModelEquals(before);
    }

    [Fact]
    public void Comments_or_a_mark_keep_an_identical_cell_and_block_its_replacement()
    {
        FakeClayHost host = Imported(L(), Neighbour());
        host.Model.Values.Single().Comments = "keep: reviewed by planning";
        Dictionary<long, FakeClayShape> before = host.Snapshot();

        PlateauClayRunResult same = PlateauClayCellRefresh.Run(host, Cells(L(), Neighbour()), new List<string>());
        Assert.False(same.Changed);
        Assert.Equal(1, same.Reused);

        List<string> warnings = new List<string>();
        Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(host, Cells(L(), Neighbour(heightMeters: 20)), warnings));
        host.AssertModelEquals(before);
        Assert.Contains(warnings, w => w.Contains("its Comments were changed"));
    }

    [Fact]
    public void A_mark_on_a_cell_that_is_no_longer_needed_keeps_it()
    {
        FakeClayHost host = Imported(Building("b1", 10, 10, 30, 30), Building("b3", 250, 10, 270, 30));
        host.Model[host.IdOf("local/building/53394611/200m/0_0")].Mark = "A-17";
        Dictionary<long, FakeClayShape> before = host.Snapshot();
        List<string> warnings = new List<string>();

        Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(host, Cells(Building("b1", 210, 50, 230, 70), Building("b3", 250, 10, 270, 30)), warnings));

        host.AssertModelEquals(before);
        Assert.Contains(warnings, w => w.Contains("its Mark was set"));
    }

    [Theory]
    [InlineData("project:812", "Phase note", "survey 2026", null, false)]
    [InlineData("shared:5e0c1d2a-0000-4000-8000-000000000001", "Kanizu Zone", "Z3", null, false)]
    [InlineData("project:812", "Is Context", "0", "0", true)]
    public void A_project_or_shared_parameter_a_new_cell_would_not_keep_blocks_the_replacement(string key, string name, string value, string? newDefault, bool replaced)
    {
        FakeClayHost host = Imported(L(), Neighbour());
        host.Model.Values.Single().Parameters.Add(new PlateauGroundParameter(key, name, value));
        if (newDefault is not null)
        {
            host.NewShapeParameters.Add(new PlateauGroundParameter(key, name, newDefault));
        }

        Dictionary<long, FakeClayShape> before = host.Snapshot();
        List<string> warnings = new List<string>();
        PlateauClayCellPlan changed = Cells(L(), Neighbour(heightMeters: 20));

        if (replaced)
        {
            Assert.Equal(1, PlateauClayCellRefresh.Run(host, changed, warnings).Replaced);
            return;
        }

        Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(host, changed, warnings));
        host.AssertModelEquals(before);
        Assert.Contains(warnings, w => w.Contains("its " + name + " parameter was set"));
    }

    [Fact]
    public void An_unreadable_parameter_counts_as_the_users()
    {
        FakeClayHost host = Imported(L(), Neighbour());
        host.Model.Values.Single().Parameters.Add(PlateauGroundParameter.Unreadable("project:9", "Odd"));
        List<string> warnings = new List<string>();

        Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(host, Cells(L(), Neighbour(heightMeters: 20)), warnings));

        Assert.Single(host.Model);
        Assert.Contains(warnings, w => w.Contains("its Odd parameter can't be read"));
    }

    [Fact]
    public void A_new_cell_a_later_import_could_not_retire_is_not_committed()
    {
        FakeClayHost host = new FakeClayHost { NewShapeProtections = new[] { "1 other element(s) depend on it" } };
        List<string> warnings = new List<string>();

        Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(host, Cells(L()), warnings));

        Assert.Empty(host.Model);
        Assert.Contains(warnings, w => w.Contains("could not be refreshed later") && w.Contains("depend on it"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_cell_with_an_unsupported_stamp_version_is_kept_and_nothing_stacks_on_it(bool keyNamesTheCell)
    {
        FakeClayHost host = Imported(L(), Neighbour());
        FakeClayShape old = host.Model.Values.Single();
        old.Key = keyNamesTheCell ? old.Key!.Replace("\"version\":1", "\"version\":2") : "{\"version\":2}";
        Dictionary<long, FakeClayShape> before = host.Snapshot();
        List<string> warnings = new List<string>();

        foreach (PlateauClayCellPlan plan in new[] { Cells(L(), Neighbour()), Cells(L(), Neighbour(heightMeters: 20)) })
        {
            Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(host, plan, warnings));
            host.AssertModelEquals(before);
        }

        Assert.Contains(warnings, w => w.Contains("can't read and name this layer or may overlap it, so new cells could stack"));
    }

    [Fact]
    public void An_unidentified_stamp_blocks_only_the_scopes_whose_features_meet_its_extent()
    {
        FakeClayHost host = Imported(L(), Building("far", 410, 10, 420, 20, tile: "53394612"));
        long far = host.IdOf("local/building/53394612/200m/2_0");
        host.Model[far].Key = "{\"version\":2}";
        FakeClayShape before = host.Model[far].Clone();

        PlateauClayRunResult result = PlateauClayCellRefresh.Run(host, Cells(L(), Neighbour(), Building("far", 410, 10, 420, 25, tile: "53394612")), new List<string>());

        Assert.Equal(PlateauClayScopeOutcome.Refreshed, result.Scopes.Single(s => s.Scope.TileId == "53394611").Outcome);
        Assert.Equal(PlateauClayScopeOutcome.Kept, result.Scopes.Single(s => s.Scope.TileId == "53394612").Outcome);
        Assert.Equal(new[] { "53394611" }, result.ImportedTileIds);
        Assert.Equal(before.Describe(), host.Model[far].Describe());
        Assert.Equal(2, host.Model.Count);
    }

    [Fact]
    public void A_detailed_import_skips_a_scope_whose_cell_has_a_readable_but_unsupported_stamp()
    {
        FakeClayHost host = Imported(L(), Neighbour());
        FakeClayShape old = host.Model.Values.Single();
        old.Key = old.Key!.Replace("\"version\":1", "\"version\":2");
        ContextImportPlan detailed = Plan(L(), Building("x", 100, 100, 110, 110, tile: "53394612"));
        List<string> warnings = new List<string>();

        ContextImportPlan filtered = PlateauClayCellRefresh.WithoutCellScopes(detailed, host.ReadStampedShapes(), host.ReadExtent, warnings);

        Assert.Equal(new[] { "x" }, filtered.Shapes.Select(s => s.SourceFeatureId));
    }

    // HOLD 3: only real outcomes count as imported.

    [Fact]
    public void An_import_whose_footprints_all_collapse_fails_without_touching_the_model()
    {
        FakeClayHost host = new FakeClayHost();
        List<string> warnings = new List<string>();

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(host, Cells(Building("bad", 1, 1, 1.0001, 1.0001)), warnings));

        Assert.Contains("Nothing was imported", error.Message);
        Assert.Contains("Imported nothing for the buildings in tile 53394611", error.Message);
        Assert.Empty(host.Model);
        Assert.Equal(0, host.Count("begin-group"));
    }

    [Fact]
    public void An_import_where_every_change_is_blocked_fails_instead_of_reporting_up_to_date()
    {
        FakeClayHost host = Imported(L(), Neighbour());
        host.Model.Values.Single().Protections = new[] { "it is pinned" };

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => PlateauClayCellRefresh.Run(host, Cells(L(), Neighbour(heightMeters: 20)), new List<string>()));

        Assert.Contains("it is pinned", error.Message);
        Assert.DoesNotContain("up to date", error.Message);
    }

    [Fact]
    public void A_run_that_keeps_some_layers_and_finds_the_rest_unchanged_does_not_claim_to_be_up_to_date()
    {
        FakeClayHost host = Imported(L(), Neighbour(), Shape("r1", PlateauFeatureType.Road, Rect(0, 0, 100, 5)));
        host.Model[host.IdOf("local/road/53394611/200m/0_0")].Protections = new[] { "it is pinned" };

        PlateauClayRunResult run = PlateauClayCellRefresh.Run(host, Cells(L(), Neighbour(), Shape("r1", PlateauFeatureType.Road, Rect(0, 0, 100, 6))), new List<string>());

        Assert.False(run.Changed);
        string summary = PlateauImportCoordinator.BuildClaySummary(run);
        Assert.DoesNotContain("up to date", summary);
        Assert.Contains("1 tile layer(s) kept their earlier geometry", summary);
        Assert.Empty(run.ImportedTileIds);
    }

    [Fact]
    public void Only_tiles_whose_layers_all_landed_are_recorded_and_reported()
    {
        FakeClayHost host = new FakeClayHost();
        ContextImportPlan plan = Plan(Building("1", 1, 1, 9, 9, tile: "53394536"), Building("2", 2, 2, 9, 9, tile: "53394537"), Building("bad", 1, 1, 1.0001, 1.0001, tile: "53394538"), Building("3", 20, 20, 29, 29, tile: "53394538"));
        plan.SelectedTileIds = new[] { "53394536", "53394537", "53394538", "53394539" };
        PlateauClayCellPlan cells = Cells(plan);
        host.FailCreateFor = cells.Scopes[0].Cells[0].Identity.ToString();

        PlateauClayRunResult run = PlateauClayCellRefresh.Run(host, cells, new List<string>());

        // Tile 53394538 lost a collapsed feature, so its layer is incomplete and the tile is not recorded.
        Assert.Equal(new[] { "53394537" }, run.ImportedTileIds);
        PlateauImportState previous = new PlateauImportState { ImportedTileIds = new List<string> { "53394536" } };
        PlateauImportState state = PlateauImportCoordinator.BuildUpdatedState(previous, plan, new PlateauContextImportExecutionResult { ImportedElementCount = run.Created }, PlateauImportReferenceSource.WorkingProjectBasePoint, run.ImportedTileIds);
        Assert.Equal(new[] { "53394536", "53394537" }, state.ImportedTileIds);
        Assert.Equal(plan.SelectedTileIds, state.LastSelectedTileIds);
        Assert.Contains("1 tile layer(s) kept their earlier geometry", PlateauImportCoordinator.BuildClaySummary(run));
    }

    [Fact]
    public void A_scope_that_produced_nothing_keeps_its_tile_out_of_the_imported_tiles()
    {
        FakeClayHost host = new FakeClayHost();
        ContextImportPlan plan = Plan(Building("1", 1, 1, 9, 9), Shape("r", PlateauFeatureType.Road, Rect(0, 0, 0.0001, 0.0001)), Building("2", 1, 1, 9, 9, tile: "53394612"));
        List<string> warnings = new List<string>();

        PlateauClayRunResult run = PlateauClayCellRefresh.Run(host, Cells(plan), warnings);

        Assert.Equal(PlateauClayScopeOutcome.Empty, run.Scopes.Single(s => s.Scope.FeatureType == PlateauFeatureType.Road).Outcome);
        Assert.Equal(new[] { "53394612" }, run.ImportedTileIds);
        Assert.Contains("1 tile layer(s) produced nothing to import", PlateauImportCoordinator.BuildClaySummary(run));
        Assert.Contains(warnings, w => w.Contains("Imported nothing for the roads in tile 53394611"));
    }

    [Fact]
    public void The_job_result_reports_the_tiles_the_import_brought_in_not_the_tiles_requested()
    {
        PlateauImportResult result = new PlateauImportResult { ImportedTileIds = new[] { "53394537" }, ImportedElementCount = 1, SummaryMessage = "s" };

        object payload = PlateauImportTilesHandler.SolidsResult(result);

        Assert.Equal(1, payload.GetType().GetProperty("tilesImported")!.GetValue(payload));
        Assert.Equal(1, payload.GetType().GetProperty("importedElements")!.GetValue(payload));
        Assert.Equal(new[] { "tilesImported", "importedElements", "groups", "summary", "warnings" }, payload.GetType().GetProperties().Select(p => p.Name));
    }

    // HOLD 4: a cancel that arrives while the state is recorded still rolls everything back.

    [Fact]
    public void Cancelling_while_the_state_is_recorded_rolls_the_whole_import_back()
    {
        FakeClayHost host = Imported(L(), Neighbour());
        Dictionary<long, FakeClayShape> before = host.Snapshot();
        using CancellationTokenSource cts = new CancellationTokenSource();
        host.OnRecordState = cts.Cancel;

        Assert.ThrowsAny<OperationCanceledException>(() => PlateauClayCellRefresh.Run(host, Cells(L(), Neighbour(heightMeters: 20)), new List<string>(), cts.Token));

        host.AssertModelEquals(before);
        Assert.Equal(1, host.Count("record-state"));
        Assert.Equal(0, host.Count("assimilate"));
        Assert.Equal(1, host.Count("rollback-group"));
    }
}
