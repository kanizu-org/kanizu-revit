using System;
using System.Collections.Generic;
using System.Linq;
using RevitGeoSuite.Core.Plateau.Tiles3D;
using RevitGeoSuite.PlateauImport;
using RevitGeoSuite.PlateauImport.Online;
using Xunit;
using PlateauOnlineImportMetadata = RevitGeoSuite.PlateauImport.Online.PlateauTilesImporter.PlateauOnlineImportMetadata;

namespace RevitGeoSuite.PlateauImport.Tests.Online;

public sealed class PlateauTilesImporterScopeTests
{
    [Fact]
    public void Selected_grids_with_complete_coverage_can_replace_a_smaller_footprint()
    {
        var existing = new PlateauOnlineImportMetadata {
            AreaCode = "13101", Dataset = "bldg", GridId = "53394536", GmlId = "shared", Lod = "1"
        };
        var incoming = new PlateauTilesetModel("https://example.test/a", "bldg", "2", false, "13101",
            new[] { BuildFeature("shared", "53394536") }, new[] { "53394536" });
        var candidates = PlateauTilesImporter.ClassifyExisting(new[] { (42L, existing) }, incoming, out _);
        var warnings = new List<string>();
        var (batches, covered) = PlateauTilesImporter.PlanBatches(incoming, candidates, _ => (0d, 0d, 1.002d, 1d), warnings);
        Assert.Single(covered);
        Assert.Single(batches);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Omitted_leaf_also_protects_an_absent_building_from_grid_cleanup()
    {
        var existing = new PlateauOnlineImportMetadata {
            AreaCode = "13101", Dataset = "bldg", GridId = "53394536", GmlId = "prior", Lod = "2"
        };
        var incoming = new PlateauTilesetModel("https://example.test/a", "bldg", "2", false, "13101",
            new[] { BuildFeature("new", "53394536") }, new[] { "53394536" }, new[] { (0.5, 0.5, 5d, 5d) });
        var candidates = PlateauTilesImporter.ClassifyExisting(new[] { (42L, existing) }, incoming, out _);
        Assert.Equal(PlateauReplacementMatch.SamePartition, Assert.Single(candidates).Match);
        var (batches, covered) = PlateauTilesImporter.PlanBatches(incoming, candidates, _ => (0d, 0d, 1d, 1d), new List<string>());
        Assert.Single(batches);
        Assert.Empty(covered);
    }

    [Theory]
    [InlineData(true, 2.0, 1.5, 0)]   // The omitted leaf includes the end of a wider building.
    [InlineData(true, 1.0, 0.7, 0)]   // The retained triangle has the same bounds as the original square.
    [InlineData(true, 1.0, 1.5, 1)]   // The omitted leaf is elsewhere.
    [InlineData(false, 2.0, 1.5, 1)]  // Complete imports may intentionally shrink a building.
    public void A_mesh_fragment_cannot_replace_a_building_when_its_previous_extent_overlaps_an_omitted_leaf(
        bool selectedOnly, double previousWidth, double omittedWest, int expectedReplaced)
    {
        var previous = new PlateauOnlineImportMetadata {
            AreaCode = "13101", Dataset = "bldg", GridId = "53394536", GmlId = "shared", Lod = "1"
        };
        var incoming = new PlateauTilesetModel("https://example.test/lod2/tileset.json", "bldg", "2", false, "13101",
            new[] { BuildFeature("shared", "53394536"), BuildFeature("new", "53394536") },
            selectedOnly ? new[] { "53394536" } : null,
            selectedOnly ? new[] { (omittedWest, 0.7, 3d, 1.0) } : null);
        var candidates = PlateauTilesImporter.ClassifyExisting(new[] { (42L, previous) }, incoming, out _);
        var ledger = PlateauTilesImporter.PlanLedger(incoming, sourceIsComplete: true);
        var warnings = new List<string>();
        var (batches, covered) = PlateauTilesImporter.PlanBatches(incoming, candidates, _ => (0d, 0d, previousWidth, 1d), warnings);
        var created = batches.SelectMany(batch => batch.Features).ToArray();
        Assert.Contains(created, feature => feature.Id == "new");
        foreach (var feature in created)
        {
            ledger.Built(PlateauTilesImporter.PartitionOf(feature), PlateauTilesImporter.FeatureKeyOf(feature));
        }

        var decision = PlateauReplacementPolicy.Decide(covered, ledger);
        Assert.Equal(expectedReplaced, decision.SupersededElementIds.Count);
        Assert.Equal(expectedReplaced, created.Count(feature => feature.Id == "shared"));
        Assert.Equal(expectedReplaced == 0, warnings.Count != 0);
    }

    [Fact]
    public void Classify_keeps_first_grid_when_importing_second_grid_in_same_area()
    {
        PlateauTilesetModel gridAModel = BuildModel("13101", "bldg", "2", "53394536", "bldg-grid-a");
        PlateauTilesetModel gridBModel = BuildModel("13101", "bldg", "2", "53394537", "bldg-grid-b");

        string storedJson = PlateauTilesImporter.SerializeMetadata(
            gridAModel,
            gridAModel.Features[0],
            PlateauOnlineGeometryMode.Lod2Untextured);

        Assert.True(PlateauTilesImporter.TryReadMetadata(storedJson, out PlateauTilesImporter.PlateauOnlineImportMetadata? existing));
        HashSet<string> incomingGrids = PlateauTilesImporter.CollectIncomingGridIds(gridBModel);

        AssertMatch(PlateauReplacementMatch.None, PlateauTilesImporter.Classify(existing!, gridBModel, incomingGrids));
    }

    [Fact]
    public void Classify_replaces_exact_matching_area_dataset_lod_grid()
    {
        PlateauTilesetModel gridAModel = BuildModel("13101", "bldg", "2", "53394536", "bldg-grid-a");
        PlateauTilesetModel reimportGridA = BuildModel("13101", "bldg", "2", "53394536", "bldg-grid-a-new");

        string storedJson = PlateauTilesImporter.SerializeMetadata(
            gridAModel,
            gridAModel.Features[0],
            PlateauOnlineGeometryMode.Lod2Untextured);

        Assert.True(PlateauTilesImporter.TryReadMetadata(storedJson, out PlateauTilesImporter.PlateauOnlineImportMetadata? existing));
        HashSet<string> incomingGrids = PlateauTilesImporter.CollectIncomingGridIds(reimportGridA);

        AssertMatch(PlateauReplacementMatch.SamePartition, PlateauTilesImporter.Classify(existing!, reimportGridA, incomingGrids));
    }

    [Theory]
    [InlineData("13102", "bldg", "2", "53394536", "bldg-1")] // different area
    [InlineData("13101", "brid", "2", "53394536", "bldg-1")] // different dataset
    [InlineData("13101", "bldg", "2", "53394538", "bldg-2")] // different grid & building
    public void Classify_does_not_match_when_any_scope_dimension_differs(
        string incomingArea,
        string incomingDataset,
        string incomingLod,
        string incomingGrid,
        string incomingFeatureId)
    {
        PlateauTilesetModel existingModel = BuildModel("13101", "bldg", "2", "53394536", "bldg-1");
        PlateauTilesetModel incomingModel = BuildModel(incomingArea, incomingDataset, incomingLod, incomingGrid, incomingFeatureId);

        string storedJson = PlateauTilesImporter.SerializeMetadata(
            existingModel,
            existingModel.Features[0],
            PlateauOnlineGeometryMode.Lod2Untextured);

        Assert.True(PlateauTilesImporter.TryReadMetadata(storedJson, out PlateauTilesImporter.PlateauOnlineImportMetadata? existing));
        HashSet<string> incomingGrids = PlateauTilesImporter.CollectIncomingGridIds(incomingModel);

        AssertMatch(PlateauReplacementMatch.None, PlateauTilesImporter.Classify(existing!, incomingModel, incomingGrids));
    }

    [Fact]
    public void Classify_keeps_legacy_shapes_without_grid_id_unless_the_same_feature_is_reimported()
    {
        // Legacy DirectShape JSON written by main (no "dataset" and no "grid_id").
        const string legacyJson =
            "{\"gml_id\":\"bldg-old\",\"feature_type\":\"bldg:Building\",\"source_url\":\"https://example.test/tileset.json\",\"area_code\":\"13101\",\"lod\":\"2\",\"mode\":\"Lod2Untextured\"}";

        Assert.True(PlateauTilesImporter.TryReadMetadata(legacyJson, out PlateauTilesImporter.PlateauOnlineImportMetadata? legacy));

        // A legacy shape has no grid, so a different building in the same area is not proof of replacement.
        PlateauTilesetModel sameScopeGridImport = BuildModel("13101", "bldg", "2", "53394536", "bldg-new");
        AssertMatch(PlateauReplacementMatch.None, PlateauTilesImporter.Classify(
            legacy!,
            sameScopeGridImport,
            PlateauTilesImporter.CollectIncomingGridIds(sameScopeGridImport)));

        PlateauTilesetModel sameFeature = BuildModel("13101", "bldg", "2", "53394536", "bldg-old");
        AssertMatch(PlateauReplacementMatch.SameFeature, PlateauTilesImporter.Classify(
            legacy!,
            sameFeature,
            PlateauTilesImporter.CollectIncomingGridIds(sameFeature)));

        // Legacy shapes from a different area or source URL are still preserved.
        PlateauTilesetModel differentArea = BuildModel("13102", "bldg", "2", "53394536", "bldg-new");
        AssertMatch(PlateauReplacementMatch.None, PlateauTilesImporter.Classify(
            legacy!,
            differentArea,
            PlateauTilesImporter.CollectIncomingGridIds(differentArea)));

        PlateauTilesetModel differentSource = new PlateauTilesetModel(
            "https://example.test/other-dataset/tileset.json",
            "brid",
            "2",
            false,
            "13101",
            new[] { BuildFeature("brid-1", "53394536") });
        AssertMatch(PlateauReplacementMatch.None, PlateauTilesImporter.Classify(
            legacy!,
            differentSource,
            PlateauTilesImporter.CollectIncomingGridIds(differentSource)));
    }

    [Fact]
    public void Classify_deduplicates_straddling_building_across_grids_without_deleting_unrelated_grid_a_buildings()
    {
        PlateauTilesetModel gridAModel = new PlateauTilesetModel(
            "https://example.test/tileset.json",
            "bldg",
            "2",
            false,
            "13101",
            new[]
            {
                BuildFeature("bldg-a-only", "53394536"),
                BuildFeature("bldg-straddle", "53394536")
            });

        PlateauTilesetModel gridBModel = new PlateauTilesetModel(
            "https://example.test/tileset.json",
            "bldg",
            "2",
            false,
            "13101",
            new[]
            {
                BuildFeature("bldg-b-only", "53394537"),
                BuildFeature("bldg-straddle", "53394537")
            });

        string storedAOnlyJson = PlateauTilesImporter.SerializeMetadata(gridAModel, gridAModel.Features[0], PlateauOnlineGeometryMode.Lod2Untextured);
        string storedStraddleJson = PlateauTilesImporter.SerializeMetadata(gridAModel, gridAModel.Features[1], PlateauOnlineGeometryMode.Lod2Untextured);

        Assert.True(PlateauTilesImporter.TryReadMetadata(storedAOnlyJson, out PlateauTilesImporter.PlateauOnlineImportMetadata? existingAOnly));
        Assert.True(PlateauTilesImporter.TryReadMetadata(storedStraddleJson, out PlateauTilesImporter.PlateauOnlineImportMetadata? existingStraddle));

        HashSet<string> gridBGrids = PlateauTilesImporter.CollectIncomingGridIds(gridBModel);
        HashSet<string> gridBFeatures = PlateauTilesImporter.CollectIncomingFeatureIds(gridBModel);

        // Straddling building stored under grid A must be replaced when grid B re-imports it.
        AssertMatch(PlateauReplacementMatch.SameFeature, PlateauTilesImporter.Classify(existingStraddle!, gridBModel, gridBGrids, gridBFeatures));

        // Unrelated buildings in grid A must remain untouched.
        AssertMatch(PlateauReplacementMatch.None, PlateauTilesImporter.Classify(existingAOnly!, gridBModel, gridBGrids, gridBFeatures));
    }

    [Fact]
    public void Classify_handles_null_area_code_for_osm_buildings()
    {
        PlateauTilesetModel osmTile1 = BuildModel(areaCode: null, dataset: "OSM Buildings", lod: null, gridId: "tile-abc", featureId: "osm-1");
        PlateauTilesetModel osmTile2 = BuildModel(areaCode: null, dataset: "OSM Buildings", lod: null, gridId: "tile-def", featureId: "osm-2");

        string storedJson = PlateauTilesImporter.SerializeMetadata(
            osmTile1,
            osmTile1.Features[0],
            PlateauOnlineGeometryMode.Lod2Untextured);

        Assert.Contains("\"area_code\":null", storedJson, StringComparison.Ordinal);
        Assert.True(PlateauTilesImporter.TryReadMetadata(storedJson, out PlateauTilesImporter.PlateauOnlineImportMetadata? existing));

        // Re-importing the same OSM tile replaces it (fixing the old "\"area_code\":\"\"" mismatch).
        AssertMatch(PlateauReplacementMatch.SameFeature, PlateauTilesImporter.Classify(
            existing!,
            osmTile1,
            PlateauTilesImporter.CollectIncomingGridIds(osmTile1)));

        // Importing an adjacent OSM tile keeps the first tile.
        AssertMatch(PlateauReplacementMatch.None, PlateauTilesImporter.Classify(
            existing!,
            osmTile2,
            PlateauTilesImporter.CollectIncomingGridIds(osmTile2)));
    }

    [Fact]
    public void Classify_does_not_mass_delete_legacy_osm_buildings_outside_smaller_reimport()
    {
        const string legacyOsmFarJson =
            "{\"gml_id\":\"osm-far\",\"feature_type\":\"bldg:Building\",\"source_url\":\"https://example.test/tileset.json\",\"area_code\":null,\"lod\":null,\"mode\":\"Lod2Untextured\"}";
        const string legacyOsmNearJson =
            "{\"gml_id\":\"osm-near\",\"feature_type\":\"bldg:Building\",\"source_url\":\"https://example.test/tileset.json\",\"area_code\":null,\"lod\":null,\"mode\":\"Lod2Untextured\"}";

        Assert.True(PlateauTilesImporter.TryReadMetadata(legacyOsmFarJson, out PlateauTilesImporter.PlateauOnlineImportMetadata? legacyFar));
        Assert.True(PlateauTilesImporter.TryReadMetadata(legacyOsmNearJson, out PlateauTilesImporter.PlateauOnlineImportMetadata? legacyNear));

        PlateauTilesetModel smallReimport = BuildModel(areaCode: null, dataset: "OSM Buildings", lod: null, gridId: "53394536", featureId: "osm-near");
        HashSet<string> grids = PlateauTilesImporter.CollectIncomingGridIds(smallReimport);
        HashSet<string> features = PlateauTilesImporter.CollectIncomingFeatureIds(smallReimport);

        // Legacy OSM building outside the smaller bounding box is preserved.
        AssertMatch(PlateauReplacementMatch.None, PlateauTilesImporter.Classify(legacyFar!, smallReimport, grids, features));

        // Legacy OSM building whose feature ID matches the incoming re-import IS replaced.
        AssertMatch(PlateauReplacementMatch.SameFeature, PlateauTilesImporter.Classify(legacyNear!, smallReimport, grids, features));
    }

    [Fact]
    public void Classify_does_not_delete_other_osm_buildings_in_same_1km_mesh_on_partial_bbox_reimport()
    {
        PlateauTilesetModel existingMeshModel = new PlateauTilesetModel(
            "https://example.test/tileset.json",
            "OSM Buildings",
            null,
            false,
            null,
            new[]
            {
                BuildFeature("osm-outside-bbox", "53394536"),
                BuildFeature("osm-inside-bbox", "53394536")
            });

        string storedOutsideJson = PlateauTilesImporter.SerializeMetadata(
            existingMeshModel,
            existingMeshModel.Features[0],
            PlateauOnlineGeometryMode.Lod2Untextured);
        string storedInsideJson = PlateauTilesImporter.SerializeMetadata(
            existingMeshModel,
            existingMeshModel.Features[1],
            PlateauOnlineGeometryMode.Lod2Untextured);

        Assert.True(PlateauTilesImporter.TryReadMetadata(storedOutsideJson, out PlateauTilesImporter.PlateauOnlineImportMetadata? existingOutside));
        Assert.True(PlateauTilesImporter.TryReadMetadata(storedInsideJson, out PlateauTilesImporter.PlateauOnlineImportMetadata? existingInside));

        // Partial-mesh OSM re-import covering only "osm-inside-bbox" within the same 1 km mesh "53394536".
        PlateauTilesetModel partialReimport = BuildModel(
            areaCode: null,
            dataset: "OSM Buildings",
            lod: null,
            gridId: "53394536",
            featureId: "osm-inside-bbox");
        HashSet<string> grids = PlateauTilesImporter.CollectIncomingGridIds(partialReimport);
        HashSet<string> features = PlateauTilesImporter.CollectIncomingFeatureIds(partialReimport);

        // Other OSM building in the same 1 km mesh must NOT be deleted.
        AssertMatch(PlateauReplacementMatch.None, PlateauTilesImporter.Classify(existingOutside!, partialReimport, grids, features));

        // Exact matching OSM building IS replaced.
        AssertMatch(PlateauReplacementMatch.SameFeature, PlateauTilesImporter.Classify(existingInside!, partialReimport, grids, features));
    }

    [Fact]
    public void Legacy_osm_batch_shapes_are_preserved_and_emit_a_warning_on_reimport()
    {
        const string legacyOsmBatchJson =
            "{\"gml_id\":\"batch-0\",\"feature_type\":\"bldg:Building\",\"source_url\":\"https://example.test/tileset.json\",\"area_code\":null,\"lod\":null,\"mode\":\"Lod2Untextured\"}";

        Assert.True(PlateauTilesImporter.TryReadMetadata(legacyOsmBatchJson, out PlateauTilesImporter.PlateauOnlineImportMetadata? legacyBatch));

        PlateauTilesetModel incomingOsm = BuildModel(
            areaCode: null,
            dataset: "OSM Buildings",
            lod: null,
            gridId: "53394536",
            featureId: "tile-abcd1234-batch-0");
        HashSet<string> grids = PlateauTilesImporter.CollectIncomingGridIds(incomingOsm);
        HashSet<string> features = PlateauTilesImporter.CollectIncomingFeatureIds(incomingOsm);

        // Legacy batch-* OSM shape is left untouched (safe against cross-tile collisions)...
        AssertMatch(PlateauReplacementMatch.None, PlateauTilesImporter.Classify(legacyBatch!, incomingOsm, grids, features));

        // ...and flagged so the importer emits a clear warning to the user.
        Assert.True(PlateauTilesImporter.IsLegacyUnmatchedOsmBatchShape(legacyBatch!, incomingOsm));
        string? warning = PlateauTilesImporter.BuildLegacyOsmWarningIfNeeded(1);
        Assert.NotNull(warning);
        Assert.Contains("legacy OSM", warning!, StringComparison.OrdinalIgnoreCase);

        // Non-OSM (PLATEAU) re-imports must not emit the legacy OSM warning.
        PlateauTilesetModel incomingPlateau = BuildModel("13101", "bldg", "2", "53394536", "bldg-1");
        Assert.False(PlateauTilesImporter.IsLegacyUnmatchedOsmBatchShape(legacyBatch!, incomingPlateau));
        Assert.Null(PlateauTilesImporter.BuildLegacyOsmWarningIfNeeded(0));
    }

    [Fact]
    public void Partial_group_warning_names_the_group_and_both_counts()
    {
        string warning = PlateauOwnedElementRemover.BuildPartialGroupWarning("PLATEAU Online 13101", 2, 5);

        Assert.Contains("Dissolved group 'PLATEAU Online 13101'", warning, StringComparison.Ordinal);
        Assert.Contains("replace 2 matched", warning, StringComparison.Ordinal);
        Assert.Contains("other 5 element(s) were kept", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void PartitionIntoBatches_groups_by_grid_and_chunks_large_grids()
    {
        List<PlateauTilesetFeature> features = new List<PlateauTilesetFeature>();
        for (int i = 0; i < 5; i++)
        {
            features.Add(BuildFeature($"b-g2-{i}", "53394537"));
        }
        for (int i = 0; i < 3; i++)
        {
            features.Add(BuildFeature($"b-g1-{i}", "53394536"));
        }

        PlateauTilesetModel model = new PlateauTilesetModel(
            "https://example.test/tileset.json",
            "bldg",
            "2",
            false,
            "13101",
            features);

        IReadOnlyList<PlateauTilesImporter.OnlineImportBatch> batches =
            PlateauTilesImporter.PartitionIntoBatches(model, maxFeaturesPerBatch: 2);

        // Grid 53394536 (3 features -> 2 chunks) then Grid 53394537 (5 features -> 3 chunks).
        Assert.Equal(5, batches.Count);
        Assert.Equal("53394536", batches[0].GridId);
        Assert.Equal(2, batches[0].Features.Count);
        Assert.Equal(1, batches[0].ChunkNumber);
        Assert.Equal(2, batches[0].TotalChunks);

        Assert.Equal("53394536", batches[1].GridId);
        Assert.Single(batches[1].Features);
        Assert.Equal(2, batches[1].ChunkNumber);

        Assert.Equal("53394537", batches[2].GridId);
        Assert.Equal(2, batches[2].Features.Count);
        Assert.Equal(3, batches[2].TotalChunks);
        Assert.Equal(8, batches.Sum(b => b.Features.Count));
    }

    [Fact]
    public void Classify_treats_lod_as_a_revision_of_the_same_building()
    {
        PlateauOnlineImportMetadata lod1Same = Stored(BuildModel("13101", "bldg", "1", "53394536", "bldg-1"));
        PlateauOnlineImportMetadata lod1Other = Stored(BuildModel("13101", "bldg", "1", "53394536", "bldg-only-lod1"));
        PlateauOnlineImportMetadata lod2Other = Stored(BuildModel("13101", "bldg", "2", "53394536", "bldg-stale"));
        PlateauTilesetModel lod2 = BuildModel("13101", "bldg", "2", "53394536", "bldg-1");
        HashSet<string> grids = PlateauTilesImporter.CollectIncomingGridIds(lod2);

        AssertMatch(PlateauReplacementMatch.SameFeature, PlateauTilesImporter.Classify(lod1Same, lod2, grids));
        // A LOD2 dataset may not cover every LOD1 building, so a different building at another LOD stays.
        AssertMatch(PlateauReplacementMatch.None, PlateauTilesImporter.Classify(lod1Other, lod2, grids));
        AssertMatch(PlateauReplacementMatch.SamePartition, PlateauTilesImporter.Classify(lod2Other, lod2, grids));
    }

    [Fact]
    public void Classify_matches_legacy_lod1_shape_from_another_tileset_url_only_by_gml_id()
    {
        const string legacyLod1Json =
            "{\"gml_id\":\"bldg-1\",\"feature_type\":\"bldg:Building\",\"source_url\":\"https://example.test/lod1/tileset.json\",\"area_code\":\"13101\",\"lod\":\"1\",\"mode\":\"Lod2Untextured\"}";
        Assert.True(PlateauTilesImporter.TryReadMetadata(legacyLod1Json, out PlateauOnlineImportMetadata? legacy));

        PlateauTilesetModel lod2Same = new PlateauTilesetModel("https://example.test/lod2/tileset.json", "bldg", "2", false, "13101", new[] { BuildFeature("bldg-1", "53394536") });
        PlateauTilesetModel lod2Other = new PlateauTilesetModel("https://example.test/lod2/tileset.json", "bldg", "2", false, "13101", new[] { BuildFeature("bldg-2", "53394536") });

        AssertMatch(PlateauReplacementMatch.SameFeature, PlateauTilesImporter.Classify(legacy!, lod2Same, PlateauTilesImporter.CollectIncomingGridIds(lod2Same)));
        AssertMatch(PlateauReplacementMatch.None, PlateauTilesImporter.Classify(legacy!, lod2Other, PlateauTilesImporter.CollectIncomingGridIds(lod2Other)));
    }

    [Fact]
    public void Replacement_keeps_every_existing_shape_when_nothing_was_built()
    {
        PlateauTilesetModel incoming = TwoFeatureGrid("2", "bldg-1", "bldg-2");
        PlateauReplacementDecision decision = Decide(
            incoming,
            sourceIsComplete: true,
            built: Array.Empty<string>(),
            (1, Stored(TwoFeatureGrid("2", "bldg-1", "bldg-2"), 0)),
            (2, Stored(TwoFeatureGrid("2", "bldg-1", "bldg-2"), 1)),
            (3, Stored(TwoFeatureGrid("2", "bldg-stale", "x"), 0)));

        Assert.Empty(decision.SupersededElementIds);
        Assert.Equal(3, decision.KeptElementCount);
    }

    [Fact]
    public void Replacement_from_an_empty_download_has_no_candidates_even_for_legacy_shapes()
    {
        PlateauTilesetModel empty = new PlateauTilesetModel("https://example.test/tileset.json", "bldg", "2", false, "13101", Array.Empty<PlateauTilesetFeature>());
        const string legacyJson =
            "{\"gml_id\":\"bldg-old\",\"feature_type\":\"bldg:Building\",\"source_url\":\"https://example.test/tileset.json\",\"area_code\":\"13101\",\"lod\":\"2\"}";
        Assert.True(PlateauTilesImporter.TryReadMetadata(legacyJson, out PlateauOnlineImportMetadata? legacy));

        IReadOnlyList<PlateauReplacementCandidate> candidates = PlateauTilesImporter.ClassifyExisting(
            new[] { (1L, legacy!), (2L, Stored(TwoFeatureGrid("2", "bldg-1", "bldg-2"), 0)) },
            empty,
            out _);

        Assert.Empty(candidates);
    }

    [Fact]
    public void A_partial_download_keeps_all_existing_buildings()
    {
        PlateauTilesetModel incoming = TwoFeatureGrid("2", "bldg-1", "bldg-2");
        PlateauReplacementDecision decision = Decide(
            incoming,
            sourceIsComplete: false,
            built: new[] { "bldg-1", "bldg-2" },
            (1, Stored(incoming, 0)),
            (2, Stored(incoming, 1)),
            (3, Stored(TwoFeatureGrid("2", "bldg-in-failed-tile", "x"), 0)));

        Assert.Empty(decision.SupersededElementIds);
        Assert.Equal(3, decision.KeptElementCount);
    }

    [Fact]
    public void Replacement_with_a_failed_building_keeps_its_old_copy_and_stale_grid_members()
    {
        PlateauTilesetModel incoming = TwoFeatureGrid("2", "bldg-1", "bldg-2");
        PlateauReplacementDecision decision = Decide(
            incoming,
            sourceIsComplete: true,
            built: new[] { "bldg-1" },
            (1, Stored(incoming, 0)),
            (2, Stored(incoming, 1)),
            (3, Stored(TwoFeatureGrid("2", "bldg-stale", "x"), 0)));

        Assert.Equal(new long[] { 1 }, decision.SupersededElementIds);
        Assert.Equal(2, decision.KeptElementCount);
    }

    [Fact]
    public void A_surviving_fragment_of_a_partial_download_cannot_replace_a_complete_building()
    {
        var fragment = BuildModel("13101", "bldg", "2", "53394536", "shared");
        var original = Stored(BuildModel("13101", "bldg", "1", "53394536", "shared"));
        var decision = Decide(fragment, sourceIsComplete: false, built: new[] { "shared" }, (1, original));
        Assert.Empty(decision.SupersededElementIds);
        Assert.Equal(1, decision.KeptElementCount);
    }

    [Fact]
    public void Complete_lod_upgrade_replaces_matching_buildings_and_keeps_lod1_only_buildings()
    {
        PlateauTilesetModel lod1 = TwoFeatureGrid("1", "bldg-1", "bldg-only-lod1");
        PlateauTilesetModel lod2 = TwoFeatureGrid("2", "bldg-1", "bldg-new");
        PlateauReplacementDecision decision = Decide(
            lod2,
            sourceIsComplete: true,
            built: new[] { "bldg-1", "bldg-new" },
            (1, Stored(lod1, 0)),
            (2, Stored(lod1, 1)),
            (3, Stored(TwoFeatureGrid("2", "bldg-demolished", "x"), 0)));

        Assert.Equal(new long[] { 1, 3 }, decision.SupersededElementIds.OrderBy(id => id));
        Assert.Equal(0, decision.KeptElementCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_boundary_building_cannot_expand_the_requested_replacement_area(bool selectNeighbor)
    {
        const string local = "53394536";
        const string neighbor = "53394537";
        var selected = new List<string> { local };
        if (selectNeighbor)
        {
            selected.Add(neighbor);
        }

        var incoming = new PlateauTilesetModel(
            "https://example.test/tileset.json", "bldg", "2", false, "13101",
            new[] { BuildFeature("local", local), BuildFeature("boundary", neighbor) }, selected);
        selected.Clear();

        PlateauReplacementDecision decision = Decide(
            incoming,
            sourceIsComplete: true,
            built: new[] { "local", "boundary" },
            (1, Stored(BuildModel("13101", "bldg", "2", local, "gone"))),
            (2, Stored(BuildModel("13101", "bldg", "1", neighbor, "boundary"))),
            (3, Stored(BuildModel("13101", "bldg", "2", neighbor, "unrelated"))));

        long[] expected = selectNeighbor ? new long[] { 1, 2, 3 } : new long[] { 1, 2 };
        Assert.Equal(expected, decision.SupersededElementIds.OrderBy(id => id));
    }

    private static PlateauReplacementDecision Decide(
        PlateauTilesetModel incoming,
        bool sourceIsComplete,
        IReadOnlyCollection<string> built,
        params (long Id, PlateauOnlineImportMetadata Metadata)[] existing)
    {
        PlateauReplacementLedger ledger = PlateauTilesImporter.PlanLedger(incoming, sourceIsComplete);
        foreach (PlateauTilesetFeature feature in incoming.Features.Where(feature => built.Contains(feature.Id)))
        {
            ledger.Built(PlateauTilesImporter.PartitionOf(feature), PlateauTilesImporter.FeatureKeyOf(feature));
        }

        return PlateauReplacementPolicy.Decide(PlateauTilesImporter.ClassifyExisting(existing, incoming, out _), ledger);
    }

    private static PlateauTilesetModel TwoFeatureGrid(string lod, string first, string second)
    {
        return new PlateauTilesetModel(
            "https://example.test/tileset.json",
            "bldg",
            lod,
            false,
            "13101",
            new[] { BuildFeature(first, "53394536"), BuildFeature(second, "53394536") });
    }

    private static PlateauOnlineImportMetadata Stored(PlateauTilesetModel model, int featureIndex = 0)
    {
        string json = PlateauTilesImporter.SerializeMetadata(model, model.Features[featureIndex], PlateauOnlineGeometryMode.Lod2Untextured);
        Assert.True(PlateauTilesImporter.TryReadMetadata(json, out PlateauOnlineImportMetadata? metadata));
        return metadata!;
    }

    private static void AssertMatch(PlateauReplacementMatch expected, PlateauReplacementMatch actual)
    {
        Assert.Equal(expected, actual);
    }

    private static PlateauTilesetModel BuildModel(
        string? areaCode,
        string dataset,
        string? lod,
        string? gridId,
        string featureId = "bldg-1")
    {
        return new PlateauTilesetModel(
            "https://example.test/tileset.json",
            dataset,
            lod,
            false,
            areaCode,
            new[] { BuildFeature(featureId, gridId) });
    }

    private static PlateauTilesetFeature BuildFeature(string id, string? gridId)
    {
        return new PlateauTilesetFeature(
            id,
            new Dictionary<string, object?> { ["feature_type"] = "bldg:Building" },
            new List<PlateauTilesetTriangle>
            {
                new PlateauTilesetTriangle(
                    new Vector3d(0d, 0d, 0d),
                    new Vector3d(1d, 0d, 0d),
                    new Vector3d(0d, 1d, 0d))
            },
            gridId);
    }
}
