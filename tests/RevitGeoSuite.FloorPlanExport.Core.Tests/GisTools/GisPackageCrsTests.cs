using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using RevitGeoSuite.CesiumHandoff;
using RevitGeoSuite.FloorPlanExport.Core.Coordinates;
using RevitGeoSuite.FloorPlanExport.Core.GeoPackage;
using RevitGeoSuite.FloorPlanExport.Core.GisTools;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.GisTools;

/// <summary>
/// The package manifest's <c>crs.gisEpsg</c> is the CRS the GeoPackages were written in, checked
/// layer by layer, and stays apart from the project CRS (P1-2).
/// </summary>
public sealed class GisPackageCrsTests
{
    private const int ProjectEpsg = 6677;
    private const int ConfiguredTarget = 6676;
    private const int ConvertedTarget = 6678;

    private static string Package(string name)
    {
        string root = Path.Combine(Path.GetTempPath(), "rgs-gis-crs", name);
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }

        Directory.CreateDirectory(Path.Combine(root, "gis"));
        return root;
    }

    private static string Gis(string root) => Path.Combine(root, "gis");

    private static ExportLayer Layer(string name)
    {
        var layer = new ExportLayer(
            name,
            GpkgGeometryType.MultiPolygon,
            new[]
            {
                new AttributeDefinition("id", ExportAttributeType.Text),
                new AttributeDefinition("level_id", ExportAttributeType.Text),
            });
        layer.AddFeature(new ExportPolygon(
            new Polygon2D(new[] { new Point2D(0, 0), new Point2D(5, 0), new Point2D(5, 5), new Point2D(0, 5) }),
            new Dictionary<string, object?> { ["id"] = name + "-1", ["level_id"] = "lvl-1f" }));
        return layer;
    }

    /// <summary>A GeoPackage with unit, opening and level layers, all in EPSG:<paramref name="epsg"/>.</summary>
    private static void Write(string root, string file, int epsg) =>
        new GpkgWriter().Write(Path.Combine(Gis(root), file), epsg, new[] { Layer("unit"), Layer("opening"), Layer("level") });

    private static void Sql(string path, string sql)
    {
        using SqliteConnection connection = new($"Data Source={path};Pooling=False");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static CesiumPackageManifest Manifest(string root, string coordinateMode, int gisEpsg) =>
        new CesiumPackageLayoutBuilder().WriteManifest(new CesiumPackageLayout(root), new CesiumPackageBuildInputs
        {
            BuildingId = "b",
            BuildingName = "B",
            DocumentKey = "doc",
            ProjectEpsg = ProjectEpsg,
            CoordinateMode = coordinateMode,
            GisEpsg = gisEpsg,
        });

    [Fact]
    public void ASharedCoordinatesExportIsLabelledWithTheSharedCrsNotTheConfiguredTarget()
    {
        // The profile asks for EPSG:6676, but a shared-coordinates export writes the model's EPSG:6677.
        string root = Package("shared");
        Write(root, "station.gpkg", ProjectEpsg);

        InvalidDataException mislabel = Assert.Throws<InvalidDataException>(() => GisPackageCrs.Verify(Gis(root), ConfiguredTarget));
        Assert.Contains("station.gpkg", mislabel.Message);
        Assert.Contains("EPSG:6677", mislabel.Message);
        Assert.Contains("EPSG:6676", mislabel.Message);

        int gisEpsg = GisPackageCrs.Verify(Gis(root), ProjectEpsg);
        CesiumPackageCrs crs = Manifest(root, "SharedCoordinates", gisEpsg).Crs!;
        Assert.Equal((ProjectEpsg, "SharedCoordinates", ProjectEpsg), (crs.ProjectEpsg, crs.CoordinateMode, crs.GisEpsg));
    }

    [Fact]
    public void AConvertedExportKeepsItsGisCrsApartFromTheProjectCrs()
    {
        string root = Package("converted");
        Write(root, "station.gpkg", ConvertedTarget);

        Assert.Throws<InvalidDataException>(() => GisPackageCrs.Verify(Gis(root), ProjectEpsg));
        int gisEpsg = GisPackageCrs.Verify(Gis(root), ConvertedTarget);
        CesiumPackageCrs crs = Manifest(root, "ConvertToTargetCrs", gisEpsg).Crs!;
        Assert.Equal((ProjectEpsg, "ConvertToTargetCrs", ConvertedTarget), (crs.ProjectEpsg, crs.CoordinateMode, crs.GisEpsg));

        // What comes back for Revit is placed in the project CRS, never in the package's GIS CRS.
        GisNetworkFile network = GisNetwork.Read(NetworkSample());
        Assert.Equal(crs.ProjectEpsg, network.Epsg);
        var modelToProject = new AffineTransform2D(new Point2D(-7130, -34580), new Point2D(0.3048, 0), new Point2D(0, 0.3048));
        var levels = new Dictionary<string, NetworkLevel> { ["lvl-1f"] = new NetworkLevel(102, 0) };
        Assert.Equal(string.Empty, GisNetwork.Draw(network, modelToProject, crs.ProjectEpsg, levels).Refused);
        Assert.Contains("EPSG:6678", GisNetwork.Draw(network, modelToProject, crs.GisEpsg, levels).Refused);
    }

    [Fact]
    public void EveryLayerOfEveryGeoPackageMustBeInTheExportedCrs()
    {
        string root = Package("layers");
        Write(root, "a.gpkg", ProjectEpsg);
        Write(root, "b.gpkg", ProjectEpsg);
        Assert.Equal(ProjectEpsg, GisPackageCrs.Verify(Gis(root), ProjectEpsg));

        // One layer of the second file moved to another CRS.
        string b = Path.Combine(Gis(root), "b.gpkg");
        Sql(b, "INSERT INTO gpkg_spatial_ref_sys (srs_name, srs_id, organization, organization_coordsys_id, definition) VALUES ('JGD2011 / 8', 6676, 'EPSG', 6676, 'undefined');");
        Sql(b, "UPDATE gpkg_geometry_columns SET srs_id = 6676 WHERE table_name = 'opening';");
        InvalidDataException mixed = Assert.Throws<InvalidDataException>(() => GisPackageCrs.Verify(Gis(root), ProjectEpsg));
        Assert.Contains("b.gpkg layer \"opening\" is in EPSG:6676", mixed.Message);

        // A layer whose CRS names no EPSG code is not taken as the exported one.
        Sql(b, "UPDATE gpkg_geometry_columns SET srs_id = 0 WHERE table_name = 'opening';");
        InvalidDataException undefined = Assert.Throws<InvalidDataException>(() => GisPackageCrs.Verify(Gis(root), ProjectEpsg));
        Assert.Contains("names no EPSG code", undefined.Message);
    }

    [Fact]
    public void AGeoPackageThatCannotBeReadOrAnExportWithoutACrsIsRefused()
    {
        string root = Package("unreadable");
        File.WriteAllText(Path.Combine(Gis(root), "broken.gpkg"), "not a GeoPackage");
        Assert.Throws<InvalidDataException>(() => GisPackageCrs.Verify(Gis(root), ProjectEpsg));

        string unknown = Package("unknown");
        Write(unknown, "station.gpkg", ProjectEpsg);
        Assert.Throws<InvalidDataException>(() => GisPackageCrs.Verify(Gis(unknown), 0));
    }

    [Fact]
    public void AGeoPackageThatDeclaresNoGeometryLayerIsRefused()
    {
        // The writer always declares at least one layer, so a top-level file without one is not this
        // export's, and labelling it would claim a CRS nothing in it states.
        string root = Package("no-layers");
        Write(root, "station.gpkg", ProjectEpsg);
        string stray = Path.Combine(Gis(root), "stray.gpkg");
        Write(root, "stray.gpkg", ProjectEpsg);
        Sql(stray, "DELETE FROM gpkg_geometry_columns;");

        InvalidDataException refused = Assert.Throws<InvalidDataException>(() => GisPackageCrs.Verify(Gis(root), ProjectEpsg));
        Assert.Contains("stray.gpkg", refused.Message);
    }

    [Fact]
    public void ALayerWithNoFeaturesStillDeclaresItsCrs()
    {
        string root = Package("no-rows");
        Write(root, "station.gpkg", ProjectEpsg);
        Sql(Path.Combine(Gis(root), "station.gpkg"), "DELETE FROM unit; DELETE FROM opening; DELETE FROM level;");

        Assert.Equal(ProjectEpsg, GisPackageCrs.Verify(Gis(root), ProjectEpsg));
        Assert.Throws<InvalidDataException>(() => GisPackageCrs.Verify(Gis(root), ConvertedTarget));
    }

    [Fact]
    public void AFolderWithoutGeoPackagesHasNothingToLabel()
    {
        string root = Package("empty");
        Assert.Equal(ProjectEpsg, GisPackageCrs.Verify(Gis(root), ProjectEpsg));
        Assert.Equal(ProjectEpsg, GisPackageCrs.Verify(Path.Combine(root, "missing"), ProjectEpsg));
    }

    private static string NetworkSample([CallerFilePath] string path = "") =>
        Path.Combine(Path.GetDirectoryName(path)!, "..", "..", "Fixtures", "Conformance", "gis-network", "3f2a9c1e-0000-4000-8000-000000000001.gis-network.json");
}
