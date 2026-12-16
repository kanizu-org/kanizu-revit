using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.Core.Plateau.Catalog;
using RevitGeoSuite.Core.Plateau.Tiles3D;
using Xunit;

namespace RevitGeoSuite.Core.Plateau.Tests.Tiles3D;

public sealed class PlateauBuildingTileCoverageTests
{
    // Synthetic tertiary grids around 35.68N 139.77E.
    // A = 53394611: S 35.675, N 35.683333, W 139.7625, E 139.775
    // B = 53394612: east neighbour of A (W 139.775, E 139.7875)
    // C = 53394621: north neighbour of A (S 35.683333, N 35.691667)
    private const string A = "53394611";
    private const string B = "53394612";
    private const string C = "53394621";
    private const double LatSouth = 35.675;
    private const double LatMid = 35.675 + (1.0 / 120.0);
    private const double LatNorth = 35.675 + (2.0 / 120.0);
    private const double LonWest = 139.7625;
    private const double LonMid = 139.775;
    private const double LonEast = 139.7875;

    private static readonly Uri RootUrl = new Uri("https://example.com/bldg/tileset.json");

    [Fact]
    public async Task Bounded_leaf_marks_overlapping_grid_and_proves_absence_elsewhere_without_geometry_requests()
    {
        FakeHttpClient fake = new FakeHttpClient();
        fake.Strings[RootUrl] = Tileset(Root(Region(LonWest, LatSouth, LonEast, LatNorth),
            Leaf(Region(LonWest + 0.001, LatSouth + 0.001, LonWest + 0.004, LatSouth + 0.003), "a.b3dm")));

        IReadOnlyDictionary<string, BuildingTileEvidence> result = await Classify(fake, A, B, C);

        Assert.Equal(BuildingTileEvidence.Building, result[A]);
        Assert.Equal(BuildingTileEvidence.NoBuilding, result[B]);
        Assert.Equal(BuildingTileEvidence.NoBuilding, result[C]);
        Assert.Equal(new[] { RootUrl }, fake.Requested);
        Assert.Equal(0, fake.ByteRequests);
    }

    [Fact]
    public async Task Leaf_touching_only_a_shared_edge_is_not_positive_area_overlap()
    {
        FakeHttpClient fake = new FakeHttpClient();
        fake.Strings[RootUrl] = Tileset(Root(Region(LonWest, LatSouth, LonEast, LatNorth),
            Leaf(Region(LonWest + 0.002, LatSouth + 0.001, LonMid, LatSouth + 0.003), "a.b3dm")));

        IReadOnlyDictionary<string, BuildingTileEvidence> result = await Classify(fake, A, B);

        Assert.Equal(BuildingTileEvidence.Building, result[A]);
        Assert.Equal(BuildingTileEvidence.NoBuilding, result[B]);
    }

    [Fact]
    public async Task Leaf_with_only_an_inherited_bound_is_unknown_within_that_bound()
    {
        FakeHttpClient fake = new FakeHttpClient();
        fake.Strings[RootUrl] = Tileset(Root(Region(LonWest, LatSouth, LonEast, LatNorth),
            Leaf(Region(LonWest + 0.001, LatSouth + 0.001, LonWest + 0.004, LatSouth + 0.003), "a.b3dm"),
            Node(Region(LonMid + 0.001, LatSouth + 0.001, LonEast - 0.001, LatSouth + 0.004),
                "{\"content\":{\"uri\":\"unbounded.b3dm\"}}")));

        IReadOnlyDictionary<string, BuildingTileEvidence> result = await Classify(fake, A, B, C);

        Assert.Equal(BuildingTileEvidence.Building, result[A]);
        Assert.Equal(BuildingTileEvidence.Unknown, result[B]);
        Assert.Equal(BuildingTileEvidence.NoBuilding, result[C]);
    }

    [Fact]
    public async Task Leaf_without_any_bound_makes_every_non_positive_grid_unknown()
    {
        FakeHttpClient fake = new FakeHttpClient();
        fake.Strings[RootUrl] = "{\"root\":{\"children\":[" +
            Leaf(Region(LonWest + 0.001, LatSouth + 0.001, LonWest + 0.004, LatSouth + 0.003), "a.b3dm") + "," +
            "{\"content\":{\"uri\":\"loose.b3dm\"}}]}}";

        IReadOnlyDictionary<string, BuildingTileEvidence> result = await Classify(fake, A, B, C);

        Assert.Equal(BuildingTileEvidence.Building, result[A]);
        Assert.Equal(BuildingTileEvidence.Unknown, result[B]);
        Assert.Equal(BuildingTileEvidence.Unknown, result[C]);
    }

    [Fact]
    public async Task Coarse_area_wide_leaf_bound_is_unknown_not_building()
    {
        FakeHttpClient fake = new FakeHttpClient();
        fake.Strings[RootUrl] = Tileset(Root(Region(LonWest - 0.05, LatSouth - 0.05, LonEast + 0.05, LatNorth + 0.05),
            Leaf(Region(LonWest - 0.05, LatSouth - 0.05, LonEast + 0.05, LatNorth + 0.05), "city.b3dm")));

        IReadOnlyDictionary<string, BuildingTileEvidence> result = await Classify(fake, A, B, C);

        Assert.All(result.Values, value => Assert.Equal(BuildingTileEvidence.Unknown, value));
    }

    [Fact]
    public async Task Verified_mesh_in_leaf_identity_is_positive_even_for_coarse_or_inherited_bounds()
    {
        FakeHttpClient fake = new FakeHttpClient();
        fake.Strings[RootUrl] = Tileset(Root(Region(LonWest - 0.05, LatSouth - 0.05, LonEast + 0.05, LatNorth + 0.05),
            "{\"content\":{\"uri\":\"data/53394611_bldg_6697_op.b3dm\"}}",
            Leaf(Region(LonWest - 0.05, LatSouth - 0.05, LonEast + 0.05, LatNorth + 0.05), "data/53394621_bldg_6697_op.b3dm")));

        IReadOnlyDictionary<string, BuildingTileEvidence> result = await Classify(fake, A, B, C);

        Assert.Equal(BuildingTileEvidence.Building, result[A]);
        Assert.Equal(BuildingTileEvidence.Unknown, result[B]);
        Assert.Equal(BuildingTileEvidence.Building, result[C]);
    }

    [Fact]
    public async Task Mesh_identity_contradicted_by_the_leaf_bound_or_outside_japan_is_not_evidence()
    {
        FakeHttpClient fake = new FakeHttpClient();
        fake.Strings[RootUrl] = Tileset(Root(Region(LonWest, LatSouth, LonEast, LatNorth),
            Leaf(Region(LonWest + 0.001, LatSouth + 0.001, LonWest + 0.004, LatSouth + 0.003), "53394612_bldg.b3dm"),
            Leaf(Region(LonWest + 0.001, LatSouth + 0.001, LonWest + 0.004, LatSouth + 0.003), "20230101_bldg.b3dm")));

        IReadOnlyDictionary<string, BuildingTileEvidence> result = await Classify(fake, A, B);

        Assert.Equal(BuildingTileEvidence.Building, result[A]);
        Assert.Equal(BuildingTileEvidence.NoBuilding, result[B]);
    }

    [Fact]
    public async Task External_tileset_is_walked_once_and_its_bounded_leaves_count()
    {
        FakeHttpClient fake = new FakeHttpClient();
        Uri subUrl = new Uri("https://example.com/bldg/sub/tileset.json");
        string subRef = Node(Region(LonMid, LatSouth, LonEast, LatMid), "{\"content\":{\"uri\":\"sub/tileset.json\"}}");
        fake.Strings[RootUrl] = Tileset(Root(Region(LonWest, LatSouth, LonEast, LatNorth),
            Leaf(Region(LonWest + 0.001, LatSouth + 0.001, LonWest + 0.004, LatSouth + 0.003), "a.b3dm"),
            subRef,
            subRef));
        fake.Strings[subUrl] = Tileset(Root(Region(LonMid, LatSouth, LonEast, LatMid),
            Leaf(Region(LonMid + 0.001, LatSouth + 0.001, LonMid + 0.003, LatSouth + 0.002), "b.b3dm")));

        IReadOnlyDictionary<string, BuildingTileEvidence> result = await Classify(fake, A, B, C);

        Assert.Equal(BuildingTileEvidence.Building, result[A]);
        Assert.Equal(BuildingTileEvidence.Building, result[B]);
        Assert.Equal(BuildingTileEvidence.NoBuilding, result[C]);
        Assert.Equal(1, fake.Requested.Count(url => url == subUrl));
    }

    [Fact]
    public async Task Unavailable_nested_tileset_is_unknown_only_within_its_bound()
    {
        FakeHttpClient fake = new FakeHttpClient();
        fake.Strings[RootUrl] = Tileset(Root(Region(LonWest, LatSouth, LonEast, LatNorth),
            Leaf(Region(LonWest + 0.001, LatSouth + 0.001, LonWest + 0.004, LatSouth + 0.003), "a.b3dm"),
            Node(Region(LonMid + 0.001, LatSouth + 0.001, LonEast - 0.001, LatMid - 0.001), "{\"content\":{\"uri\":\"missing/tileset.json\"}}"),
            Node(Region(LonMid + 0.001, LatSouth + 0.001, LonEast - 0.001, LatMid - 0.001), "{\"content\":{\"uri\":\"broken/tileset.json\"}}")));
        fake.Strings[new Uri("https://example.com/bldg/broken/tileset.json")] = "{\"root\":{\"children\":";

        IReadOnlyDictionary<string, BuildingTileEvidence> result = await Classify(fake, A, B, C);

        Assert.Equal(BuildingTileEvidence.Building, result[A]);
        Assert.Equal(BuildingTileEvidence.Unknown, result[B]);
        Assert.Equal(BuildingTileEvidence.NoBuilding, result[C]);
    }

    [Fact]
    public async Task Request_timeout_is_a_failed_request_not_a_cancellation()
    {
        FakeHttpClient fake = new FakeHttpClient { TimeoutUrl = new Uri("https://example.com/bldg/slow/tileset.json") };
        fake.Strings[RootUrl] = Tileset(Root(Region(LonWest, LatSouth, LonEast, LatNorth),
            Leaf(Region(LonWest + 0.001, LatSouth + 0.001, LonWest + 0.004, LatSouth + 0.003), "a.b3dm"),
            Node(Region(LonMid + 0.001, LatSouth + 0.001, LonEast - 0.001, LatMid - 0.001), "{\"content\":{\"uri\":\"slow/tileset.json\"}}")));

        IReadOnlyDictionary<string, BuildingTileEvidence> result = await Classify(fake, A, B);

        Assert.Equal(BuildingTileEvidence.Building, result[A]);
        Assert.Equal(BuildingTileEvidence.Unknown, result[B]);
    }

    [Fact]
    public async Task Unavailable_root_metadata_leaves_every_grid_unknown()
    {
        FakeHttpClient fake = new FakeHttpClient();

        IReadOnlyDictionary<string, BuildingTileEvidence> result = await Classify(fake, A, B);

        Assert.All(result.Values, value => Assert.Equal(BuildingTileEvidence.Unknown, value));
    }

    [Theory]
    [InlineData("{\"content\":{\"uri\":\"mesh.glb\"}}")]
    [InlineData("{\"content\":{\"uri\":\"cells.cmpt\"}}")]
    [InlineData("{\"implicitTiling\":{\"subdivisionScheme\":\"QUADTREE\"},\"content\":{\"uri\":\"{level}/{x}/{y}.b3dm\"}}")]
    [InlineData("{\"extensions\":{\"3DTILES_implicit_tiling\":{}},\"content\":{\"uri\":\"{level}.b3dm\"}}")]
    [InlineData("{\"contents\":[{\"uri\":\"a.b3dm\"},{\"uri\":\"b.b3dm\"}]}")]
    [InlineData("{\"content\":{}}")]
    [InlineData("{\"children\":[null]}")]
    public async Task Unsupported_tiling_or_incomplete_metadata_is_unknown_within_its_bound(string unsupportedTileBody)
    {
        FakeHttpClient fake = new FakeHttpClient();
        string unsupported = unsupportedTileBody.Insert(1, "\"boundingVolume\":{\"region\":" + Region(LonMid + 0.001, LatSouth + 0.001, LonEast - 0.001, LatMid - 0.001) + "},");
        fake.Strings[RootUrl] = Tileset(Root(Region(LonWest, LatSouth, LonEast, LatNorth),
            Leaf(Region(LonWest + 0.001, LatSouth + 0.001, LonWest + 0.004, LatSouth + 0.003), "a.b3dm"),
            unsupported));

        IReadOnlyDictionary<string, BuildingTileEvidence> result = await Classify(fake, A, B, C);

        Assert.Equal(BuildingTileEvidence.Building, result[A]);
        Assert.Equal(BuildingTileEvidence.Unknown, result[B]);
        Assert.Equal(BuildingTileEvidence.NoBuilding, result[C]);
        Assert.Equal(0, fake.ByteRequests);
        Assert.Equal(new[] { RootUrl }, fake.Requested);
    }

    [Fact]
    public async Task Subtrees_outside_every_candidate_grid_are_not_fetched()
    {
        FakeHttpClient fake = new FakeHttpClient();
        fake.Strings[RootUrl] = Tileset(Root(Region(LonWest, LatSouth, LonEast + 1, LatNorth),
            Leaf(Region(LonWest + 0.001, LatSouth + 0.001, LonWest + 0.004, LatSouth + 0.003), "a.b3dm"),
            Node(Region(LonEast + 0.5, LatSouth, LonEast + 0.6, LatNorth), "{\"content\":{\"uri\":\"far/tileset.json\"}}")));

        IReadOnlyDictionary<string, BuildingTileEvidence> result = await Classify(fake, A, B);

        Assert.Equal(BuildingTileEvidence.Building, result[A]);
        Assert.Equal(BuildingTileEvidence.NoBuilding, result[B]);
        Assert.Equal(new[] { RootUrl }, fake.Requested);
    }

    [Fact]
    public async Task Document_budget_makes_every_non_positive_grid_unknown()
    {
        FakeHttpClient fake = new FakeHttpClient();
        fake.Strings[RootUrl] = Tileset(Root(Region(LonWest, LatSouth, LonEast, LatNorth),
            Leaf(Region(LonWest + 0.001, LatSouth + 0.001, LonWest + 0.004, LatSouth + 0.003), "a.b3dm"),
            Node(Region(LonWest, LatMid + 0.001, LonMid - 0.001, LatNorth - 0.001), "{\"content\":{\"uri\":\"sub/tileset.json\"}}")));
        fake.Strings[new Uri("https://example.com/bldg/sub/tileset.json")] = Tileset(Root(Region(LonWest, LatMid, LonMid, LatNorth)));

        PlateauBuildingTileCoverage coverage = new PlateauBuildingTileCoverage(fake, new PlateauBuildingTileCoverageLimits { MaxDocuments = 1 });
        IReadOnlyDictionary<string, BuildingTileEvidence> result = await coverage.ClassifyAsync(RootUrl, new[] { A, B, C }, CancellationToken.None);

        Assert.Equal(BuildingTileEvidence.Building, result[A]);
        Assert.Equal(BuildingTileEvidence.Unknown, result[B]);
        Assert.Equal(BuildingTileEvidence.Unknown, result[C]);
    }

    [Fact]
    public async Task Tile_budget_makes_every_non_positive_grid_unknown()
    {
        FakeHttpClient fake = new FakeHttpClient();
        fake.Strings[RootUrl] = Tileset(Root(Region(LonWest, LatSouth, LonEast, LatNorth),
            Leaf(Region(LonWest + 0.001, LatSouth + 0.001, LonWest + 0.004, LatSouth + 0.003), "a.b3dm"),
            Leaf(Region(LonWest + 0.001, LatSouth + 0.001, LonWest + 0.004, LatSouth + 0.003), "a2.b3dm"),
            Leaf(Region(LonWest + 0.001, LatSouth + 0.001, LonWest + 0.004, LatSouth + 0.003), "a3.b3dm")));

        PlateauBuildingTileCoverage coverage = new PlateauBuildingTileCoverage(fake, new PlateauBuildingTileCoverageLimits { MaxTiles = 2 });
        IReadOnlyDictionary<string, BuildingTileEvidence> result = await coverage.ClassifyAsync(RootUrl, new[] { A, B }, CancellationToken.None);

        Assert.Equal(BuildingTileEvidence.Building, result[A]);
        Assert.Equal(BuildingTileEvidence.Unknown, result[B]);
    }

    [Fact]
    public async Task Oversized_document_is_unavailable_metadata()
    {
        FakeHttpClient fake = new FakeHttpClient();
        fake.Strings[RootUrl] = Tileset(Root(Region(LonWest, LatSouth, LonEast, LatNorth),
            Leaf(Region(LonWest + 0.001, LatSouth + 0.001, LonWest + 0.004, LatSouth + 0.003), "a.b3dm")));

        PlateauBuildingTileCoverage coverage = new PlateauBuildingTileCoverage(fake, new PlateauBuildingTileCoverageLimits { MaxDocumentChars = 16 });
        IReadOnlyDictionary<string, BuildingTileEvidence> result = await coverage.ClassifyAsync(RootUrl, new[] { A, B }, CancellationToken.None);

        Assert.All(result.Values, value => Assert.Equal(BuildingTileEvidence.Unknown, value));
    }

    [Fact]
    public async Task Cyclic_external_reference_terminates_and_is_unknown_within_its_bound()
    {
        FakeHttpClient fake = new FakeHttpClient();
        fake.Strings[RootUrl] = Tileset(Root(Region(LonWest, LatSouth, LonEast, LatNorth),
            Leaf(Region(LonWest + 0.001, LatSouth + 0.001, LonWest + 0.004, LatSouth + 0.003), "a.b3dm"),
            Node(Region(LonMid + 0.001, LatSouth + 0.001, LonEast - 0.001, LatMid - 0.001), "{\"content\":{\"uri\":\"tileset.json\"}}")));

        IReadOnlyDictionary<string, BuildingTileEvidence> result = await Classify(fake, A, B, C);

        Assert.Equal(BuildingTileEvidence.Building, result[A]);
        Assert.Equal(BuildingTileEvidence.Unknown, result[B]);
        Assert.Equal(BuildingTileEvidence.NoBuilding, result[C]);
    }

    [Fact]
    public async Task Metadata_without_any_building_leaf_proves_nothing()
    {
        FakeHttpClient fake = new FakeHttpClient();
        fake.Strings[RootUrl] = Tileset(Root(Region(LonWest, LatSouth, LonEast, LatNorth)));

        IReadOnlyDictionary<string, BuildingTileEvidence> result = await Classify(fake, A, B);

        Assert.All(result.Values, value => Assert.Equal(BuildingTileEvidence.Unknown, value));
    }

    [Fact]
    public async Task Replace_parent_content_is_superseded_by_children_but_add_parent_content_counts()
    {
        string coarse = Region(LonWest - 0.05, LatSouth - 0.05, LonEast + 0.05, LatNorth + 0.05);
        string child = Leaf(Region(LonWest + 0.001, LatSouth + 0.001, LonWest + 0.004, LatSouth + 0.003), "a.b3dm");

        FakeHttpClient replace = new FakeHttpClient();
        replace.Strings[RootUrl] = "{\"root\":{\"refine\":\"REPLACE\",\"boundingVolume\":{\"region\":" + coarse + "},\"content\":{\"uri\":\"coarse.b3dm\"},\"children\":[" + child + "]}}";
        IReadOnlyDictionary<string, BuildingTileEvidence> replaced = await Classify(replace, A, B);
        Assert.Equal(BuildingTileEvidence.Building, replaced[A]);
        Assert.Equal(BuildingTileEvidence.NoBuilding, replaced[B]);

        FakeHttpClient add = new FakeHttpClient();
        add.Strings[RootUrl] = "{\"root\":{\"refine\":\"ADD\",\"boundingVolume\":{\"region\":" + coarse + "},\"content\":{\"uri\":\"coarse.b3dm\"},\"children\":[" + child + "]}}";
        IReadOnlyDictionary<string, BuildingTileEvidence> added = await Classify(add, A, B);
        Assert.Equal(BuildingTileEvidence.Building, added[A]);
        Assert.Equal(BuildingTileEvidence.Unknown, added[B]);
    }

    [Fact]
    public async Task Content_bounding_volume_tightens_the_tile_bound()
    {
        FakeHttpClient fake = new FakeHttpClient();
        fake.Strings[RootUrl] = Tileset(Root(Region(LonWest, LatSouth, LonEast, LatNorth),
            "{\"boundingVolume\":{\"region\":" + Region(LonWest, LatSouth, LonEast, LatNorth) + "},\"content\":{\"uri\":\"a.b3dm\",\"boundingVolume\":{\"region\":" +
            Region(LonWest + 0.001, LatSouth + 0.001, LonWest + 0.004, LatSouth + 0.003) + "}}}"));

        IReadOnlyDictionary<string, BuildingTileEvidence> result = await Classify(fake, A, B);

        Assert.Equal(BuildingTileEvidence.Building, result[A]);
        Assert.Equal(BuildingTileEvidence.NoBuilding, result[B]);
    }

    [Fact]
    public async Task Invalid_grid_ids_are_unknown()
    {
        FakeHttpClient fake = new FakeHttpClient();
        fake.Strings[RootUrl] = Tileset(Root(Region(LonWest, LatSouth, LonEast, LatNorth),
            Leaf(Region(LonWest + 0.001, LatSouth + 0.001, LonWest + 0.004, LatSouth + 0.003), "a.b3dm")));

        IReadOnlyDictionary<string, BuildingTileEvidence> result = await Classify(fake, A, "5339461", "53398611");

        Assert.Equal(BuildingTileEvidence.Building, result[A]);
        Assert.Equal(BuildingTileEvidence.Unknown, result["5339461"]);
        Assert.Equal(BuildingTileEvidence.Unknown, result["53398611"]);
    }

    [Fact]
    public async Task Cancellation_propagates_instead_of_degrading_to_unknown()
    {
        FakeHttpClient fake = new FakeHttpClient();
        fake.Strings[RootUrl] = Tileset(Root(Region(LonWest, LatSouth, LonEast, LatNorth),
            Leaf(Region(LonWest + 0.001, LatSouth + 0.001, LonWest + 0.004, LatSouth + 0.003), "a.b3dm")));
        using CancellationTokenSource cts = new CancellationTokenSource();
        cts.Cancel();

        PlateauBuildingTileCoverage coverage = new PlateauBuildingTileCoverage(fake);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => coverage.ClassifyAsync(RootUrl, new[] { A }, cts.Token));
    }

    [Fact]
    public async Task Cancellation_during_a_nested_fetch_propagates()
    {
        using CancellationTokenSource cts = new CancellationTokenSource();
        Uri subUrl = new Uri("https://example.com/bldg/sub/tileset.json");
        FakeHttpClient fake = new FakeHttpClient { CancelOn = subUrl, CancelSource = cts };
        fake.Strings[RootUrl] = Tileset(Root(Region(LonWest, LatSouth, LonEast, LatNorth),
            Node(Region(LonMid, LatSouth, LonEast, LatMid), "{\"content\":{\"uri\":\"sub/tileset.json\"}}")));

        PlateauBuildingTileCoverage coverage = new PlateauBuildingTileCoverage(fake);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => coverage.ClassifyAsync(RootUrl, new[] { A, B }, cts.Token));
    }

    [Fact]
    public async Task Areas_sharing_a_dataset_walk_it_once_and_keep_separate_results()
    {
        Uri otherUrl = new Uri("https://example.com/other/tileset.json");
        FakeHttpClient fake = new FakeHttpClient();
        fake.Strings[RootUrl] = Tileset(Root(Region(LonWest, LatSouth, LonEast, LatNorth),
            Leaf(Region(LonWest + 0.001, LatSouth + 0.001, LonWest + 0.004, LatSouth + 0.003), "a.b3dm")));
        fake.Strings[otherUrl] = Tileset(Root(Region(LonWest, LatSouth, LonEast, LatNorth),
            Leaf(Region(LonMid + 0.001, LatSouth + 0.001, LonMid + 0.004, LatSouth + 0.003), "b.b3dm")));

        IReadOnlyDictionary<string, IReadOnlyDictionary<string, BuildingTileEvidence>> byArea =
            await PlateauBuildingTileCoverage.ClassifyAreasAsync(
                fake,
                new[]
                {
                    new PlateauBuildingTileCoverageRequest("13101", RootUrl, new[] { A }),
                    new PlateauBuildingTileCoverageRequest("13102", RootUrl, new[] { B }),
                    new PlateauBuildingTileCoverageRequest("13103", otherUrl, new[] { A, B })
                },
                CancellationToken.None);

        Assert.Equal(1, fake.Requested.Count(url => url == RootUrl));
        Assert.Equal(BuildingTileEvidence.Building, byArea["13101"][A]);
        Assert.False(byArea["13101"].ContainsKey(B));
        Assert.Equal(BuildingTileEvidence.NoBuilding, byArea["13102"][B]);
        Assert.Equal(BuildingTileEvidence.NoBuilding, byArea["13103"][A]);
        Assert.Equal(BuildingTileEvidence.Building, byArea["13103"][B]);
    }

    [Fact]
    public async Task Slow_metadata_leaves_unchecked_areas_unknown_and_keeps_completed_results()
    {
        var slow = new Uri("https://example.com/slow/tileset.json");
        var last = new Uri("https://example.com/last/tileset.json");
        using var deadline = new CancellationTokenSource();
        var fake = new FakeHttpClient { SlowUrl = slow, OnSlowRequest = deadline.Cancel };
        fake.Strings[RootUrl] = Tileset(Root(Region(LonWest, LatSouth, LonEast, LatNorth),
            Leaf(Region(LonWest + 0.001, LatSouth + 0.001, LonWest + 0.004, LatSouth + 0.003), "a.b3dm")));
        fake.Strings[last] = fake.Strings[RootUrl];
        var requests = new[]
        {
            new PlateauBuildingTileCoverageRequest("done", RootUrl, new[] { A }),
            new PlateauBuildingTileCoverageRequest("slow", slow, new[] { A }),
            new PlateauBuildingTileCoverageRequest("last", last, new[] { A })
        };

        var result = await PlateauBuildingTileCoverage.ClassifyAreasAsync(fake, requests, CancellationToken.None,
            deadline.Token);

        Assert.Equal(new[] { RootUrl, slow }, fake.Requested);
        var partition = PlateauBuildingTileCoverage.Partition(A, new[] { "done", "slow", "last" }, result);
        Assert.Equal(new[] { "done" }, partition.Building);
        Assert.Equal(new[] { "slow", "last" }, partition.Unknown);
        Assert.Empty(partition.NoBuilding);
    }

    [Fact]
    public async Task Cancelling_grid_listing_still_cancels_the_job()
    {
        using var user = new CancellationTokenSource();
        var fake = new FakeHttpClient { CancelOn = RootUrl, CancelSource = user };
        var requests = new[] { new PlateauBuildingTileCoverageRequest("area", RootUrl, new[] { A }) };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PlateauBuildingTileCoverage.ClassifyAreasAsync(fake, requests, user.Token));
    }

    [Fact]
    public void Partition_puts_each_area_code_in_exactly_one_array_and_defaults_to_unknown()
    {
        Dictionary<string, IReadOnlyDictionary<string, BuildingTileEvidence>> byArea = new(StringComparer.Ordinal)
        {
            ["13101"] = new Dictionary<string, BuildingTileEvidence> { [A] = BuildingTileEvidence.Building },
            ["13102"] = new Dictionary<string, BuildingTileEvidence> { [A] = BuildingTileEvidence.NoBuilding },
            ["13103"] = new Dictionary<string, BuildingTileEvidence> { [A] = BuildingTileEvidence.Unknown },
            ["13104"] = new Dictionary<string, BuildingTileEvidence> { [B] = BuildingTileEvidence.Building }
        };

        BuildingTileAreaPartition partition = PlateauBuildingTileCoverage.Partition(
            A, new[] { "13101", "13102", "13103", "13104", "13105", "13101" }, byArea);

        Assert.Equal(new[] { "13101" }, partition.Building);
        Assert.Equal(new[] { "13102" }, partition.NoBuilding);
        Assert.Equal(new[] { "13103", "13104", "13105" }, partition.Unknown);
    }

    private static Task<IReadOnlyDictionary<string, BuildingTileEvidence>> Classify(FakeHttpClient fake, params string[] gridIds)
    {
        return new PlateauBuildingTileCoverage(fake).ClassifyAsync(RootUrl, gridIds, CancellationToken.None);
    }

    private static string Tileset(string root) => "{\"asset\":{\"version\":\"1.0\"},\"root\":" + root + "}";

    private static string Root(string region, params string[] children) =>
        "{\"boundingVolume\":{\"region\":" + region + "},\"refine\":\"ADD\",\"children\":[" + string.Join(",", children) + "]}";

    private static string Leaf(string region, string uri) =>
        "{\"boundingVolume\":{\"region\":" + region + "},\"content\":{\"uri\":\"" + uri + "\"}}";

    private static string Node(string region, params string[] children) =>
        "{\"boundingVolume\":{\"region\":" + region + "},\"children\":[" + string.Join(",", children) + "]}";

    private static string Region(double westDeg, double southDeg, double eastDeg, double northDeg)
    {
        static string R(double deg) => (deg * Math.PI / 180.0).ToString("R", CultureInfo.InvariantCulture);
        return "[" + R(westDeg) + "," + R(southDeg) + "," + R(eastDeg) + "," + R(northDeg) + ",0,100]";
    }

    private sealed class FakeHttpClient : IPlateauHttpClient
    {
        public Dictionary<Uri, string> Strings { get; } = new();

        public List<Uri> Requested { get; } = new();

        public int ByteRequests { get; private set; }

        public Uri? SlowUrl { get; set; }

        public Action? OnSlowRequest { get; set; }

        private static async Task<string> SlowMetadata(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            return "{}";
        }

        public Uri? TimeoutUrl { get; set; }

        public Uri? CancelOn { get; set; }

        public CancellationTokenSource? CancelSource { get; set; }

        public Task<string> GetStringAsync(Uri url, CancellationToken cancellationToken)
        {
            Requested.Add(url);
            if (!url.AbsolutePath.EndsWith(".json", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Geometry request {url}");
            }

            if (url == CancelOn)
            {
                CancelSource!.Cancel();
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (url == SlowUrl)
            {
                OnSlowRequest?.Invoke();
                return SlowMetadata(cancellationToken);
            }
            if (url == TimeoutUrl)
            {
                throw new TaskCanceledException("Request timed out.");
            }

            if (Strings.TryGetValue(url, out string? body)) return Task.FromResult(body);
            throw new InvalidOperationException($"404 {url}");
        }

        public Task<byte[]> GetBytesAsync(Uri url, CancellationToken cancellationToken)
        {
            ByteRequests++;
            throw new InvalidOperationException($"Geometry request {url}");
        }

        public Task DownloadAsync(Uri url, Stream destination, IProgress<double>? progress, CancellationToken cancellationToken)
        {
            ByteRequests++;
            throw new InvalidOperationException($"Geometry request {url}");
        }

        public Task DownloadResumableAsync(Uri url, string destinationPath, IProgress<double>? progress, CancellationToken cancellationToken)
        {
            ByteRequests++;
            throw new InvalidOperationException($"Geometry request {url}");
        }
    }
}
