using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using NetTopologySuite.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;
using RevitGeoSuite.CesiumHandoff;
using RevitGeoSuite.FloorPlanExport.Core.GeoPackage;
using RevitGeoSuite.FloorPlanExport.Core.GisTools;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.FloorPlanExport.Core.UnitFloors;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.GisTools;

/// <summary>
/// A floor drawn in several pieces keeps each piece's <c>revit_key</c> part number from one export
/// to the next, so Kanizu keeps the GDB's values with the same piece (P1-6).
/// </summary>
public sealed class FloorPartHistoryTests : IDisposable
{
    private const string Model = "8d7f3c1e-2b4a-4f1e-9a51-0d3c2e1f4b6a";
    private const string Floor = "floor-unique-id";
    private const string Level = "lvl-1f";
    private const int Epsg = 6677;

    private readonly string _station = Path.Combine(Path.GetTempPath(), "rgs-floor-parts", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_station))
        {
            Directory.Delete(_station, recursive: true);
        }
    }

    /// <summary>A square piece with its south-west corner at (<paramref name="x"/>, <paramref name="y"/>).</summary>
    private static Polygon2D Square(double x, double y, double size = 10d) => new(new[]
    {
        new Point2D(x, y),
        new Point2D(x + size, y),
        new Point2D(x + size, y + size),
        new Point2D(x, y + size),
    });

    private static NtsGeometry Outline(Polygon2D square) => new GeometryFactory().CreatePolygon(
        square.ExteriorRing.Select(point => new Coordinate(point.X, point.Y)).Append(new Coordinate(square.ExteriorRing[0].X, square.ExteriorRing[0].Y)).ToArray());

    private static string Key(int part, string floor = Floor) => RevitKey.Create(Model, floor, part)!;

    private static FloorPartHistory History(params (int Part, Polygon2D Piece)[] pieces) =>
        FloorPartHistory.FromFeatures(Epsg, pieces.Select(piece => ((string?)Level, (string?)Key(piece.Part), (NtsGeometry?)Outline(piece.Piece))));

    private static IReadOnlyList<int> Number(FloorPartHistory history, params Polygon2D[] pieces) =>
        history.StartExport().Number(Level, Model, Floor, pieces);

    /// <summary>The part numbers of a merged layer's keys, in layer order.</summary>
    private static IEnumerable<int> Parts(ExportLayer layer) => layer.Features.Select(feature =>
        RevitKey.TryParse(feature.Attributes[RevitKey.AttributeName] as string, out _, out _, out int part) ? part : -1);

    [Fact]
    public void Without_a_previous_export_pieces_are_numbered_south_to_north_then_west_to_east()
    {
        Polygon2D north = Square(0, 50);
        Polygon2D southEast = Square(30, 0);
        Polygon2D southWest = Square(0, 0);

        Assert.Equal(new[] { 2, 1, 0 }, Number(FloorPartHistory.None, north, southEast, southWest));
        Assert.Equal(new[] { 0 }, Number(FloorPartHistory.None, north));
    }

    [Fact]
    public void A_piece_added_south_of_the_others_takes_a_new_number_and_leaves_theirs()
    {
        Polygon2D middle = Square(0, 20);
        Polygon2D north = Square(0, 40);
        FloorPartHistory history = History((0, middle), (1, north));

        // Numbered by position alone, the new southern piece would take 0 and move the others up,
        // so the GDB's values for the middle piece would land on the new one.
        Polygon2D added = Square(0, 0);
        Assert.Equal(new[] { 2, 0, 1 }, Number(history, added, middle, north));
    }

    [Fact]
    public void The_piece_left_after_another_is_removed_keeps_its_number()
    {
        Polygon2D south = Square(0, 0);
        Polygon2D north = Square(0, 40);
        FloorPartHistory history = History((0, south), (1, north));

        Assert.Equal(new[] { 1 }, Number(history, north));
    }

    [Fact]
    public void A_reshaped_piece_keeps_the_number_of_the_piece_it_overlaps_most()
    {
        FloorPartHistory history = History((0, Square(0, 0)), (1, Square(20, 0)));

        // The western piece grew north, so its centroid now lies north of the eastern piece's and
        // numbering by position alone would swap the two.
        Polygon2D grown = new(new[] { new Point2D(0, 0), new Point2D(10, 0), new Point2D(10, 30), new Point2D(0, 30) });
        Polygon2D east = Square(20, 0);

        Assert.Equal(new[] { 1, 0 }, Number(FloorPartHistory.None, grown, east));
        Assert.Equal(new[] { 0, 1 }, Number(history, grown, east));
    }

    [Fact]
    public void Pieces_that_only_touch_or_overlap_by_a_sliver_are_not_the_same_piece()
    {
        FloorPartHistory history = History((0, Square(0, 0)), (1, Square(0, 40)));

        // Touches the old southern piece along an edge, and overlaps the northern one by 0.5 % of its area.
        Polygon2D touching = Square(10, 0);
        Polygon2D sliver = Square(9.95, 40);

        Assert.Equal(new[] { 2, 3 }, Number(history, touching, sliver));
        Assert.Equal(new[] { 2, 0 }, Number(history, touching, Square(0, 1)));
    }

    [Fact]
    public void A_piece_added_in_one_view_leaves_the_number_of_a_piece_in_another_view()
    {
        // A section box splits the level into two views: the first shows the southern piece, the
        // second the northern one. Each view numbers only the pieces it shows.
        Polygon2D south = Square(0, 0);
        Polygon2D north = Square(0, 100);
        FloorPartHistory history = History((0, south), (1, north));

        Polygon2D added = Square(30, 0);
        FloorPartNumbering numbering = history.StartExport();
        numbering.BeginView();
        IReadOnlyList<int> first = numbering.Number(Level, Model, Floor, new[] { south, added });
        numbering.BeginView();
        IReadOnlyList<int> second = numbering.Number(Level, Model, Floor, new[] { north });

        Assert.Equal(new[] { 0, 2 }, first);
        Assert.Equal(new[] { 1 }, second);

        // Merged, the northern piece keeps 1, so Kanizu keeps its GDB values with it and not with
        // the new piece.
        ExportLayer firstView = UnitLayer((Key(first[0]), south), (Key(first[1]), added));
        ExportLayer secondView = UnitLayer((Key(second[0]), north));
        var merger = new RevitKeyMerger(new[] { firstView, secondView });
        var merged = new ExportLayer(firstView.Name, firstView.GeometryType, firstView.Attributes);
        Assert.Empty(merger.Append(merged, firstView));
        Assert.Empty(merger.Append(merged, secondView));

        Assert.Equal(
            new[] { Key(0), Key(2), Key(1) },
            merged.Features.Select(feature => feature.Attributes[RevitKey.AttributeName] as string));
    }

    [Fact]
    public void Overlapping_views_keep_their_own_copies_after_a_piece_is_removed()
    {
        // Two overlapping views both showed the floor's three pieces, so the previous export kept
        // the first view's copies as 0, 1, 2 and the second view's as 3, 4, 5.
        Polygon2D south = Square(0, 0);
        Polygon2D middle = Square(0, 40);
        Polygon2D north = Square(0, 80);
        FloorPartHistory history = History((0, south), (1, middle), (2, north), (3, south), (4, middle), (5, north));

        // The southern piece is removed. A view asks for a floor's pieces more than once.
        FloorPartNumbering numbering = history.StartExport();
        numbering.BeginView();
        IReadOnlyList<int> first = numbering.Number(Level, Model, Floor, new[] { middle, north });
        Assert.Equal(first, numbering.Number(Level, Model, Floor, new[] { middle, north }));
        numbering.BeginView();
        IReadOnlyList<int> second = numbering.Number(Level, Model, Floor, new[] { middle, north });
        Assert.Equal(second, numbering.Number(Level, Model, Floor, new[] { middle, north }));

        ExportLayer firstView = UnitLayer((Key(first[0]), middle), (Key(first[1]), north));
        ExportLayer secondView = UnitLayer((Key(second[0]), middle), (Key(second[1]), north));
        var merger = new RevitKeyMerger(new[] { firstView, secondView });
        var merged = new ExportLayer(firstView.Name, firstView.GeometryType, firstView.Attributes);
        Assert.Empty(merger.Append(merged, firstView));
        Assert.Empty(merger.Append(merged, secondView));

        // Each copy keeps its own key, so 4 never moves to the northern piece with the middle
        // piece's GDB values.
        Assert.Equal(new[] { 1, 2, 4, 5 }, Parts(merged));
    }

    [Fact]
    public void Overlapping_views_on_a_first_export_number_their_copies_apart()
    {
        Polygon2D south = Square(0, 0);
        Polygon2D north = Square(0, 40);
        FloorPartNumbering numbering = FloorPartHistory.None.StartExport();

        numbering.BeginView();
        Assert.Equal(new[] { 0, 1 }, numbering.Number(Level, Model, Floor, new[] { south, north }));
        numbering.BeginView();
        Assert.Equal(new[] { 2, 3 }, numbering.Number(Level, Model, Floor, new[] { south, north }));
    }

    [Theory]
    [InlineData("text")]
    [InlineData("not-a-geopackage-blob")]
    [InlineData("bad-wkb")]
    public void A_GeoPackage_with_an_unreadable_unit_falls_back_with_a_warning(string corruption)
    {
        string version = Publish(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), Epsg, (Key(0), Square(0, 0)), (Key(1), Square(0, 40)));
        string file = Path.Combine(version, "gis", "station.gpkg");
        Corrupt(file, corruption);
        List<string> warnings = new();

        FloorPartHistory history = FloorPartHistory.ReadVersion(version, warnings);

        // With only the southern piece known, a new piece would take the northern piece's 1.
        Assert.Same(FloorPartHistory.None, history);
        string warning = Assert.Single(warnings);
        Assert.Contains("station.gpkg", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void A_readable_GeoPackage_keeps_its_history_beside_an_unreadable_one()
    {
        string version = Publish(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), Epsg, (Key(1), Square(0, 0)));
        string broken = Path.Combine(version, "gis", "broken.gpkg");
        new GpkgWriter().Write(broken, Epsg, new[] { UnitLayer((Key(0, "another-floor"), Square(0, 40))) });
        Corrupt(broken, "text");
        List<string> warnings = new();

        FloorPartHistory history = FloorPartHistory.ReadVersion(version, warnings);

        Assert.Contains("broken.gpkg", Assert.Single(warnings), StringComparison.Ordinal);
        Assert.Equal(new[] { 1 }, Number(history, Square(0, 0)));
    }

    /// <summary>Overwrites the geometry of the first unit in <paramref name="file"/>.</summary>
    private static void Corrupt(string file, string corruption)
    {
        string geometryColumn = GeoPackageFeatureReader.ListTables(file).Single(table => table.Name == FloorPartHistory.UnitLayerName).GeometryColumn;
        object value = corruption switch
        {
            // SQLite stores any value in any column; a text geometry made the reader's cast throw.
            "text" => "POLYGON((0 0, 1 0, 1 1, 0 0))",
            // No GeoPackage header: the reader returns no geometry and no warning.
            "not-a-geopackage-blob" => new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 },
            // A GeoPackage header followed by truncated WKB: the reader warns.
            _ => new byte[] { (byte)'G', (byte)'P', 0, 0, 0, 0, 0, 0, 1, 3, 0 },
        };

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ConnectionString);
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"UPDATE \"{FloorPartHistory.UnitLayerName}\" SET \"{geometryColumn}\" = $value WHERE rowid = (SELECT MIN(rowid) FROM \"{FloorPartHistory.UnitLayerName}\");";
        command.Parameters.AddWithValue("$value", value);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    [Fact]
    public void Only_the_same_floor_on_the_same_level_counts()
    {
        Polygon2D south = Square(0, 0);
        Polygon2D north = Square(0, 40);
        FloorPartHistory history = History((1, south), (0, north));

        FloorPartNumbering numbering = history.StartExport();

        Assert.Equal(new[] { 1, 0 }, numbering.Number(Level, Model, Floor, new[] { south, north }));
        Assert.Equal(new[] { 0, 1 }, numbering.Number("lvl-2f", Model, Floor, new[] { south, north }));
        Assert.Equal(new[] { 0, 1 }, numbering.Number(Level, Model, "another-floor", new[] { south, north }));
        Assert.Equal(new[] { 0, 1 }, numbering.Number(Level, "another-model", Floor, new[] { south, north }));
    }

    [Fact]
    public void The_newest_station_version_of_the_model_gives_the_history()
    {
        Polygon2D south = Square(0, 0);
        Polygon2D north = Square(0, 40);
        DateTime start = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        Publish(start, Epsg, (Key(0), south), (Key(1), north));
        Publish(start.AddHours(1), Epsg, (Key(1), south), (Key(0), north));
        List<string> warnings = new();

        FloorPartHistory history = FloorPartHistory.ReadLatest(_station, Model, warnings);

        Assert.Empty(warnings);
        Assert.Equal(Epsg, history.Epsg);
        Assert.Equal(new[] { 1, 0 }, Number(history, south, north));
        Assert.Same(FloorPartHistory.None, FloorPartHistory.ReadLatest(_station, "11111111-2b4a-4f1e-9a51-0d3c2e1f4b6a", warnings));
        Assert.Same(FloorPartHistory.None, FloorPartHistory.ReadLatest(null, Model, warnings));
    }

    [Fact]
    public void GeoPackages_in_different_crss_give_no_history()
    {
        string version = Publish(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), Epsg, (Key(1), Square(0, 0)));
        new GpkgWriter().Write(Path.Combine(version, "gis", "second.gpkg"), 6678, new[] { UnitLayer((Key(0), Square(0, 40))) });
        List<string> warnings = new();

        Assert.Same(FloorPartHistory.None, FloorPartHistory.ReadVersion(version, warnings));
        Assert.Contains(warnings, warning => warning.IndexOf("EPSG:6677", StringComparison.Ordinal) >= 0 && warning.IndexOf("EPSG:6678", StringComparison.Ordinal) >= 0);
    }

    [Fact]
    public void A_history_in_another_frame_than_the_output_is_not_used()
    {
        FloorPartHistory history = History((1, Square(0, 0)));
        List<string> warnings = new();

        Assert.Same(history, history.ForOutput(Epsg, reprojected: false, warnings));
        Assert.Empty(warnings);
        Assert.Same(FloorPartHistory.None, history.ForOutput(6678, reprojected: false, warnings));
        Assert.Same(FloorPartHistory.None, history.ForOutput(Epsg, reprojected: true, warnings));
        Assert.Equal(2, warnings.Count);
        Assert.Same(FloorPartHistory.None, FloorPartHistory.None.ForOutput(6678, reprojected: true, warnings));
        Assert.Equal(2, warnings.Count);
    }

    private static ExportLayer UnitLayer(params (string Key, Polygon2D Piece)[] pieces)
    {
        var layer = new ExportLayer(
            FloorPartHistory.UnitLayerName,
            GpkgGeometryType.MultiPolygon,
            new[]
            {
                new AttributeDefinition("id", ExportAttributeType.Text),
                new AttributeDefinition(RevitKey.AttributeName, ExportAttributeType.Text),
                new AttributeDefinition("level_id", ExportAttributeType.Text),
            });
        foreach ((string key, Polygon2D piece) in pieces)
        {
            layer.AddFeature(new ExportPolygon(
                piece,
                new Dictionary<string, object?> { ["id"] = key, [RevitKey.AttributeName] = key, ["level_id"] = Level }));
        }

        return layer;
    }

    /// <summary>Publishes a station version of <see cref="Model"/> whose GeoPackage holds <paramref name="pieces"/>.</summary>
    private string Publish(DateTime createdUtc, int epsg, params (string Key, Polygon2D Piece)[] pieces)
    {
        CesiumPackageLayout staging = CesiumStationFolder.CreateStagingLayout(_station);
        new GpkgWriter().Write(Path.Combine(staging.GisDirectory, "station.gpkg"), epsg, new[] { UnitLayer(pieces) });
        var manifest = new CesiumPackageManifest
        {
            CreatedUtc = createdUtc,
            Source = new CesiumPackageSource { Model = "Station.rvt", DocumentKey = "path:station", ModelId = Model },
        };
        File.WriteAllText(staging.ManifestPath, CesiumPackageManifestSerializer.Serialize(manifest));
        return CesiumStationFolder.Publish(staging, _station, manifest).RootDirectory;
    }
}
