using System;
using System.Collections.Generic;
using System.IO;
using RevitGeoSuite.CesiumHandoff;
using Xunit;

namespace RevitGeoSuite.CesiumHandoff.Tests;

public sealed class CesiumPackageLayoutBuilderTests : IDisposable
{
    private readonly string _root;

    public CesiumPackageLayoutBuilderTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "cesium-handoff-tests", Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static CesiumPackageBuildInputs CreateInputs()
    {
        return new CesiumPackageBuildInputs
        {
            BuildingId = "tower",
            BuildingName = "Shinjuku Tower",
            SourceModel = "Tower.rvt",
            DocumentKey = "doc-key",
            GeneratorVersion = "1.0.0",
            ProjectEpsg = 6677,
            CoordinateMode = "SharedCoordinates",
            GisEpsg = 6677,
            AnchorLat = 35.69,
            AnchorLon = 139.70,
            AnchorElevationMeters = 40.2,
            GeoidOffsetMeters = 36.7,
            LevelMap = new List<CesiumPackageLevelMapEntry>
            {
                new() { GisLevelId = "lvl-1", TilesLevelKey = "1f", Name = "1F" },
            },
        };
    }

    [Fact]
    public void CreateLayout_CreatesTilesAndGisDirectories()
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout layout = builder.CreateLayout(_root);

        Assert.True(Directory.Exists(layout.TilesDirectory));
        Assert.True(Directory.Exists(layout.GisDirectory));
        Assert.Equal(Path.Combine(_root, "tiles"), layout.TilesDirectory);
        Assert.Equal(Path.Combine(_root, "gis"), layout.GisDirectory);
        Assert.Equal(Path.Combine(_root, "cesium-package.json"), layout.ManifestPath);
    }

    [Fact]
    public void CreateLayout_RemovesManagedArtifactsFromPreviousRun()
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout previous = builder.CreateLayout(_root);
        File.WriteAllText(
            Path.Combine(previous.TilesDirectory, "tileset.json"),
            "{\"asset\":{\"version\":\"1.1\"},\"root\":{\"content\":{\"uri\":\"stale.glb\"}}}");
        File.WriteAllText(Path.Combine(previous.TilesDirectory, "stale.glb"), "stale");
        File.WriteAllText(Path.Combine(previous.GisDirectory, "stale.gpkg"), "stale");
        builder.WriteManifest(previous, CreateInputs());
        File.WriteAllText(Path.Combine(_root, "keep.txt"), "keep");

        CesiumPackageLayout layout = builder.CreateLayout(_root);

        Assert.Empty(Directory.EnumerateFiles(layout.TilesDirectory));
        Assert.Empty(Directory.EnumerateFiles(layout.GisDirectory));
        Assert.False(File.Exists(layout.ManifestPath));
        Assert.True(File.Exists(Path.Combine(_root, "keep.txt")));
    }

    [Fact]
    public void CreateStagingLayout_DoesNotChangeExistingPackage()
    {
        Directory.CreateDirectory(Path.Combine(_root, "tiles"));
        Directory.CreateDirectory(Path.Combine(_root, "gis"));
        File.WriteAllText(Path.Combine(_root, "tiles", "tileset.json"), "old-tiles");
        File.WriteAllText(Path.Combine(_root, "gis", "old.gpkg"), "old-gis");
        File.WriteAllText(Path.Combine(_root, "cesium-package.json"), "old-manifest");

        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout staging = builder.CreateStagingLayout(_root);
        File.WriteAllText(Path.Combine(staging.TilesDirectory, "tileset.json"), "new-tiles");
        builder.DeleteStagingLayout(staging);

        Assert.Equal("old-tiles", File.ReadAllText(Path.Combine(_root, "tiles", "tileset.json")));
        Assert.Equal("old-gis", File.ReadAllText(Path.Combine(_root, "gis", "old.gpkg")));
        Assert.Equal("old-manifest", File.ReadAllText(Path.Combine(_root, "cesium-package.json")));
    }

    [Fact]
    public void PublishLayout_ReplacesManagedPackageAndPreservesOtherFiles()
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout previous = builder.CreateLayout(_root);
        File.WriteAllText(
            Path.Combine(previous.TilesDirectory, "tileset.json"),
            "{\"asset\":{\"version\":\"1.1\"},\"root\":{\"content\":{\"uri\":\"old.glb\"}}}");
        File.WriteAllText(Path.Combine(previous.TilesDirectory, "old.glb"), "old");
        File.WriteAllText(Path.Combine(previous.GisDirectory, "old.gpkg"), "old");
        builder.WriteManifest(previous, CreateInputs());
        File.WriteAllText(Path.Combine(_root, "keep.txt"), "keep");

        CesiumPackageLayout staging = builder.CreateStagingLayout(_root);
        File.WriteAllText(Path.Combine(staging.TilesDirectory, "tileset.json"), "{}");
        File.WriteAllText(Path.Combine(staging.GisDirectory, "new.gpkg"), "new");
        builder.WriteManifest(staging, CreateInputs());

        CesiumPackageLayout published = builder.PublishLayout(staging, _root);

        Assert.True(File.Exists(Path.Combine(published.TilesDirectory, "tileset.json")));
        Assert.True(File.Exists(Path.Combine(published.GisDirectory, "new.gpkg")));
        Assert.False(File.Exists(Path.Combine(published.TilesDirectory, "old.glb")));
        Assert.False(File.Exists(Path.Combine(published.GisDirectory, "old.gpkg")));
        Assert.True(File.Exists(published.ManifestPath));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(_root, "keep.txt")));
        Assert.False(Directory.Exists(staging.RootDirectory));
    }

    [Fact]
    public void PublishLayout_RestoresPreviousPackageWhenInstallationFails()
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout previous = builder.CreateLayout(_root);
        const string oldTileset = "{\"asset\":{\"version\":\"1.1\"}}";
        File.WriteAllText(Path.Combine(previous.TilesDirectory, "tileset.json"), oldTileset);
        File.WriteAllText(Path.Combine(previous.GisDirectory, "old.gpkg"), "old-gis");
        builder.WriteManifest(previous, CreateInputs());
        string oldManifestJson = File.ReadAllText(previous.ManifestPath);

        CesiumPackageLayout staging = builder.CreateStagingLayout(_root);
        // Must be a parseable tileset: WriteManifest walks it to resolve content references.
        File.WriteAllText(
            Path.Combine(staging.TilesDirectory, "tileset.json"),
            "{\"asset\":{\"version\":\"1.1\"}}");
        File.WriteAllText(Path.Combine(staging.GisDirectory, "new.gpkg"), "new-gis");
        builder.WriteManifest(staging, CreateInputs());
        Directory.Delete(staging.GisDirectory, recursive: true);

        Assert.ThrowsAny<Exception>(() => builder.PublishLayout(staging, _root));

        Assert.Equal(oldTileset, File.ReadAllText(Path.Combine(_root, "tiles", "tileset.json")));
        Assert.Equal("old-gis", File.ReadAllText(Path.Combine(_root, "gis", "old.gpkg")));
        Assert.Equal(oldManifestJson, File.ReadAllText(Path.Combine(_root, "cesium-package.json")));
    }

    [Fact]
    public void WriteManifest_ScansArtifactsAndWritesManifest()
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout layout = builder.CreateLayout(_root);

        File.WriteAllText(Path.Combine(layout.TilesDirectory, "tileset.json"), "{}");
        File.WriteAllText(Path.Combine(layout.TilesDirectory, "content.glb"), "glb");
        File.WriteAllText(Path.Combine(layout.TilesDirectory, "levels.json"), "{}");
        File.WriteAllText(Path.Combine(layout.TilesDirectory, "rooms.json"), "{}");
        File.WriteAllText(Path.Combine(layout.GisDirectory, "tower.gpkg"), "gpkg");

        CesiumPackageManifest manifest = builder.WriteManifest(layout, CreateInputs());

        Assert.True(File.Exists(layout.ManifestPath));
        Assert.Equal("tiles/tileset.json", manifest.Tiles!.Tileset);
        Assert.Equal("tiles/levels.json", manifest.Tiles!.Levels);
        Assert.Equal("tiles/rooms.json", manifest.Tiles!.Rooms);
        Assert.Null(manifest.Tiles!.Elements);
        CesiumPackageGisArtifact artifact = Assert.Single(manifest.Gis!.Artifacts!);
        Assert.Equal("gis/tower.gpkg", artifact.Path);
        Assert.Equal("geopackage", manifest.Gis!.Format);

        CesiumPackageManifest reloaded = CesiumPackageManifestSerializer.Deserialize(
            File.ReadAllText(layout.ManifestPath));
        Assert.Equal(manifest.PackageId, reloaded.PackageId);
        Assert.Equal("tower", reloaded.Building!.Id);
    }

    [Fact]
    public void WriteManifest_APackageWithoutTilesKeepsItsLevelsAndRoomsAndNoTileset()
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout layout = builder.CreateLayout(_root);
        File.WriteAllText(Path.Combine(layout.TilesDirectory, "levels.json"), "{}");
        File.WriteAllText(Path.Combine(layout.TilesDirectory, "rooms.json"), "{}");
        File.WriteAllText(Path.Combine(layout.GisDirectory, "tower.gpkg"), "gpkg");
        CesiumPackageBuildInputs inputs = CreateInputs();
        inputs.Export = new CesiumPackageExport { Scope = "whole" };

        CesiumPackageManifest manifest = builder.WriteManifest(layout, inputs);

        Assert.Null(manifest.Tiles!.Tileset);
        Assert.Equal("tiles/levels.json", manifest.Tiles!.Levels);
        Assert.Equal("tiles/rooms.json", manifest.Tiles!.Rooms);
        Assert.Null(manifest.Export);
        string json = File.ReadAllText(layout.ManifestPath);
        Assert.DoesNotContain("tileset", json);
        Assert.Null(CesiumPackageManifestSerializer.Deserialize(json).Tiles!.Tileset);
    }

    [Fact]
    public void WriteManifest_LevelsAloneAreNotAPackage()
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout layout = builder.CreateLayout(_root);
        File.WriteAllText(Path.Combine(layout.TilesDirectory, "levels.json"), "{}");

        Assert.Throws<InvalidOperationException>(() => builder.WriteManifest(layout, CreateInputs()));
    }

    [Fact]
    public void WriteManifest_IgnoresArtifactsInNestedHandoffPackage()
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout layout = builder.CreateLayout(_root);
        File.WriteAllText(Path.Combine(layout.GisDirectory, "tower.gpkg"), "gpkg");
        string nested = Path.Combine(layout.GisDirectory, "handoff-package-20260101-000000");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "tower.gpkg"), "gpkg");
        File.WriteAllText(Path.Combine(nested, "foo.gpkg"), "gpkg");
        File.WriteAllText(Path.Combine(nested, "package-manifest.json"), "{}");

        CesiumPackageManifest manifest = builder.WriteManifest(layout, CreateInputs());

        Assert.Equal("gis/tower.gpkg", Assert.Single(manifest.Gis!.Artifacts!).Path);
        Assert.Null(manifest.Gis!.PackageManifest);
    }

    [Fact]
    public void WriteManifest_WithOnlyNestedHandoffPackage_HasNoGisSection()
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout layout = builder.CreateLayout(_root);
        File.WriteAllText(Path.Combine(layout.TilesDirectory, "tileset.json"), "{}");
        string nested = Path.Combine(layout.GisDirectory, "handoff-package-20260101-000000");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "foo.gpkg"), "gpkg");

        CesiumPackageManifest manifest = builder.WriteManifest(layout, CreateInputs());

        Assert.Null(manifest.Gis);
    }

    [Fact]
    public void WriteManifest_WritesAnchorSourceNumbersAndModelId()
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout layout = builder.CreateLayout(_root);
        File.WriteAllText(Path.Combine(layout.TilesDirectory, "tileset.json"), "{}");
        CesiumPackageBuildInputs inputs = CreateInputs();
        inputs.GeoidModel = "EGM2008";
        inputs.HeightDatum = "tp";
        inputs.AnchorEasting = -5995.25;
        inputs.AnchorNorthing = -35370.5;
        inputs.ModelId = "8d7f3c1e-2b4a-4f1e-9a51-0d3c2e1f4b6a";

        builder.WriteManifest(layout, inputs);

        CesiumPackageManifest reloaded = CesiumPackageManifestSerializer.Deserialize(
            File.ReadAllText(layout.ManifestPath));
        CesiumPackageAnchor anchor = reloaded.Anchor!;
        Assert.Equal(40.2, anchor.ElevationMeters, 9);
        Assert.Equal(36.7, anchor.GeoidOffsetMeters!.Value, 9);
        Assert.Equal(3.5, anchor.OrthometricHeightMeters!.Value, 9);
        Assert.Equal("EGM2008", anchor.GeoidModel);
        Assert.Equal(CesiumHeightDatums.Tp, anchor.HeightDatum);
        Assert.Equal(-5995.25, anchor.Easting!.Value, 9);
        Assert.Equal(-35370.5, anchor.Northing!.Value, 9);
        Assert.Equal("8d7f3c1e-2b4a-4f1e-9a51-0d3c2e1f4b6a", reloaded.Source!.ModelId);
    }

    [Fact]
    public void WriteManifest_WritesZeroOffsetAndUnknownDatumWhenNotGiven()
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout layout = builder.CreateLayout(_root);
        File.WriteAllText(Path.Combine(layout.TilesDirectory, "tileset.json"), "{}");
        CesiumPackageBuildInputs inputs = CreateInputs();
        inputs.GeoidOffsetMeters = null;

        CesiumPackageManifest manifest = builder.WriteManifest(layout, inputs);

        Assert.Equal(0d, manifest.Anchor!.GeoidOffsetMeters);
        Assert.Equal(40.2, manifest.Anchor.OrthometricHeightMeters!.Value, 9);
        Assert.Equal(CesiumHeightDatums.Unknown, manifest.Anchor.HeightDatum);
        Assert.Null(manifest.Source!.ModelId);
        string json = File.ReadAllText(layout.ManifestPath);
        Assert.Contains("\"geoidOffsetMeters\"", json);
    }

    [Theory]
    [InlineData("notTp")]
    [InlineData("unknown")]
    [InlineData("")]
    public void WriteManifest_SaysUnknownForEveryAnswerButTp(string answer)
    {
        // The model remembers "notTp" so the dialog knows it was answered; Kanizu reads only TP or
        // unknown, and must never apply a height that was not set from T.P.
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout layout = builder.CreateLayout(_root);
        File.WriteAllText(Path.Combine(layout.TilesDirectory, "tileset.json"), "{}");
        CesiumPackageBuildInputs inputs = CreateInputs();
        inputs.HeightDatum = answer;

        builder.WriteManifest(layout, inputs);

        CesiumPackageManifest reloaded = CesiumPackageManifestSerializer.Deserialize(File.ReadAllText(layout.ManifestPath));
        Assert.Equal(CesiumHeightDatums.Unknown, reloaded.Anchor!.HeightDatum);
        Assert.DoesNotContain("notTp", File.ReadAllText(layout.ManifestPath), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("TP", "TP")]
    [InlineData(" tp ", "TP")]
    [InlineData("unknown", "unknown")]
    [InlineData("ellipsoidal", "unknown")]
    [InlineData(null, "unknown")]
    [InlineData("notTp", "unknown")]
    public void HeightDatums_NormalizeMapsRequestValues(string? value, string expected)
    {
        Assert.Equal(expected, CesiumHeightDatums.Normalize(value));
    }

    [Theory]
    [InlineData(" tp ", "TP")]
    [InlineData("notTp", "notTp")]
    [InlineData("NOTTP", "notTp")]
    [InlineData("unknown", "unknown")]
    [InlineData(null, "unknown")]
    [InlineData("", "unknown")]
    [InlineData("ellipsoidal", "unknown")]
    public void HeightDatums_AnswerKeepsWhetherTheQuestionWasAnswered(string? value, string expected)
    {
        Assert.Equal(expected, CesiumHeightDatums.Answer(value));
    }

    [Theory]
    [InlineData(" tp ", "TP")]
    [InlineData("notTp", "")]
    [InlineData("unknown", "")]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("ellipsoidal", "unknown")]
    public void HeightDatums_ForComparisonStatesNoDatumForNo(string? stored, string expected)
    {
        Assert.Equal(expected, CesiumHeightDatums.ForComparison(stored));
    }

    [Fact]
    public void WriteManifest_OmitsTilesSectionWhenNoTileset()
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout layout = builder.CreateLayout(_root);
        File.WriteAllText(Path.Combine(layout.GisDirectory, "tower.gpkg"), "gpkg");

        CesiumPackageManifest manifest = builder.WriteManifest(layout, CreateInputs());

        Assert.Null(manifest.Tiles);
        Assert.NotNull(manifest.Gis);
    }

    [Fact]
    public void WriteManifest_OmitsGisSectionWhenNoArtifacts()
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout layout = builder.CreateLayout(_root);
        File.WriteAllText(Path.Combine(layout.TilesDirectory, "tileset.json"), "{}");

        CesiumPackageManifest manifest = builder.WriteManifest(layout, CreateInputs());

        Assert.NotNull(manifest.Tiles);
        Assert.Null(manifest.Gis);
    }

    [Fact]
    public void WriteManifest_ThrowsWhenPackageIsEmpty()
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout layout = builder.CreateLayout(_root);

        Assert.Throws<InvalidOperationException>(() => builder.WriteManifest(layout, CreateInputs()));
    }

    [Fact]
    public void WriteManifest_ListsShapefileArtifactsWithShpFormat()
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout layout = builder.CreateLayout(_root);
        File.WriteAllText(Path.Combine(layout.GisDirectory, "unit.shp"), "shp");
        File.WriteAllText(Path.Combine(layout.GisDirectory, "unit.dbf"), "dbf");
        File.WriteAllText(Path.Combine(layout.GisDirectory, "unit.prj"), "prj");

        CesiumPackageManifest manifest = builder.WriteManifest(layout, CreateInputs());

        Assert.Equal("shapefile", manifest.Gis!.Format);
        CesiumPackageGisArtifact artifact = Assert.Single(manifest.Gis!.Artifacts!);
        Assert.Equal("gis/unit.shp", artifact.Path);
    }


    [Theory]
    [InlineData("tiles", "elements.json")]
    [InlineData("tiles", "rooms.json")]
    [InlineData("tiles", "levels.json")]
    [InlineData("gis", "gis-fields.json")]
    public void WriteManifest_ContentHashCoversTheIndexesAndTheFieldList(string directory, string fileName)
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout layout = builder.CreateLayout(_root);
        File.WriteAllText(Path.Combine(layout.TilesDirectory, "tileset.json"), "{}");
        File.WriteAllText(Path.Combine(layout.TilesDirectory, "levels.json"), "{}");
        File.WriteAllText(Path.Combine(layout.TilesDirectory, "elements.json"), "{}");
        File.WriteAllText(Path.Combine(layout.TilesDirectory, "rooms.json"), "{}");
        File.WriteAllText(Path.Combine(layout.GisDirectory, "tower.gpkg"), "gpkg");
        File.WriteAllText(Path.Combine(layout.GisDirectory, "gis-fields.json"), "{}");

        string? before = builder.WriteManifest(layout, CreateInputs()).ContentHash;
        File.WriteAllText(Path.Combine(_root, directory, fileName), "{\"changed\":true}");
        string? after = builder.WriteManifest(layout, CreateInputs()).ContentHash;

        Assert.False(string.IsNullOrEmpty(before));
        Assert.NotEqual(before, after);
    }

    [Fact]
    public void WriteManifest_ContentHashIsTheSameWithoutAFieldList()
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout layout = builder.CreateLayout(_root);
        File.WriteAllText(Path.Combine(layout.GisDirectory, "tower.gpkg"), "gpkg");

        string? hash = builder.WriteManifest(layout, CreateInputs()).ContentHash;

        Assert.Equal(CesiumPackageContentHasher.Compute(_root, new[] { "gis/tower.gpkg" }), hash);
    }

    [Fact]
    public void WriteManifest_WritesNormalizedModelRoleAndOmitsWhenUnset()
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout layout = builder.CreateLayout(_root);
        File.WriteAllText(Path.Combine(layout.TilesDirectory, "tileset.json"), "{}");

        CesiumPackageBuildInputs legacyInputs = CreateInputs();
        legacyInputs.ModelRole = null;
        CesiumPackageManifest legacy = builder.WriteManifest(layout, legacyInputs);
        Assert.Null(legacy.Source!.ModelRole);
        Assert.DoesNotContain("\"modelRole\"", File.ReadAllText(layout.ManifestPath));

        CesiumPackageBuildInputs v3Inputs = CreateInputs();
        v3Inputs.ModelRole = " AUTHORING ";
        CesiumPackageManifest authored = builder.WriteManifest(layout, v3Inputs);
        Assert.Equal(CesiumModelRoles.Authoring, authored.Source!.ModelRole);
        Assert.Contains("\"modelRole\": \"authoring\"", File.ReadAllText(layout.ManifestPath));
    }
}
