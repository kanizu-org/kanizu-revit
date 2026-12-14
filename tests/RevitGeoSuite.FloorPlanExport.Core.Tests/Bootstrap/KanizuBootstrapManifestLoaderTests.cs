using System;
using System.IO;
using System.Text;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Bootstrap;

public sealed class KanizuBootstrapManifestLoaderTests : IDisposable
{
    private readonly string _tempDir;

    public KanizuBootstrapManifestLoaderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "RevitGeoSuiteTests", "BootstrapManifest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup failure.
        }
    }

    [Fact]
    public void Load_ValidBundleOnDisk_ParsesFieldsAndResolvesPaths()
    {
        string siteDir = Path.Combine(_tempDir, "site-map");
        string gdbDir = Path.Combine(_tempDir, "gdb-2d");
        string handoverDir = Path.Combine(_tempDir, "handover");
        Directory.CreateDirectory(siteDir);
        Directory.CreateDirectory(gdbDir);
        Directory.CreateDirectory(handoverDir);

        File.WriteAllText(Path.Combine(siteDir, "site-map.geojson"), "{\"type\":\"FeatureCollection\",\"features\":[]}", Encoding.UTF8);
        File.WriteAllText(Path.Combine(gdbDir, "b1f.geojson"), "{\"type\":\"FeatureCollection\",\"features\":[]}", Encoding.UTF8);
        File.WriteAllText(Path.Combine(gdbDir, "1f.geojson"), "{\"type\":\"FeatureCollection\",\"features\":[]}", Encoding.UTF8);
        File.WriteAllText(Path.Combine(handoverDir, "station-shell.v2.json"), "{}", Encoding.UTF8);
        // Intentionally omit vertical-circulation.v2.json to verify non-fatal warning handling.

        string manifestPath = Path.Combine(_tempDir, "kanizu-bootstrap.json");
        File.WriteAllText(manifestPath, BuildSampleManifestJson(), Encoding.UTF8);

        LoadedKanizuBootstrap loaded = KanizuBootstrapManifestLoader.Load(manifestPath);

        Assert.Equal("kanizu.revit-bootstrap", loaded.Manifest.Schema);
        Assert.Equal(1, loaded.Manifest.SchemaVersion);
        Assert.Equal("shibuya-station", loaded.Manifest.StationId);
        Assert.Equal("Shibuya Station", loaded.Manifest.StationName);
        Assert.Equal("渋谷駅", loaded.Manifest.StationNameJa);
        Assert.NotNull(loaded.Manifest.Crs);
        Assert.Equal(6677, loaded.Manifest.Crs!.ProjectEpsg);
        Assert.Equal(6695, loaded.Manifest.Crs.VerticalDatumEpsg);
        Assert.Equal("gridNorth", loaded.Manifest.Crs.NorthReference);
        Assert.Equal(0.9998902d, loaded.Manifest.Crs.CombinedScaleFactor!.Value, 7);
        Assert.NotNull(loaded.Manifest.Anchor);
        Assert.Equal(35.658034d, loaded.Manifest.Anchor!.Latitude, 6);
        Assert.Equal(15.20d, loaded.Manifest.Anchor.ElevationTpM, 3);
        Assert.Equal(2, loaded.Manifest.Levels.Count);

        Assert.NotNull(loaded.Paths.SiteMapGeoJson);
        Assert.True(loaded.Paths.SiteMapGeoJson!.Exists);
        Assert.Equal("KNZ_Ref_SiteMap.dxf", loaded.Paths.SiteMapDxfFileName);
        Assert.True(loaded.Paths.LevelGdb2dGeoJsonsByLevelId["level:B1F"].Exists);
        Assert.True(loaded.Paths.LevelGdb2dGeoJsonsByLevelId["level:1F"].Exists);
        Assert.NotNull(loaded.Paths.StationShell);
        Assert.True(loaded.Paths.StationShell!.Exists);
        Assert.NotNull(loaded.Paths.VerticalCirculation);
        Assert.False(loaded.Paths.VerticalCirculation!.Exists);
        Assert.Contains(loaded.Warnings, w => w.IndexOf("vertical-circulation.v2.json", StringComparison.OrdinalIgnoreCase) >= 0);
    }

    [Theory]
    [InlineData("other.schema", "1")]
    [InlineData("kanizu.revit-bootstrap", "2")]
    [InlineData("kanizu.revit-bootstrap", "0")]
    [InlineData("kanizu.revit-bootstrap", "\"1\"")]
    public void ParseAndValidate_InvalidSchemaOrVersion_Throws(string schema, string versionToken)
    {
        string json = BuildSampleManifestJson()
            .Replace("\"kanizu.revit-bootstrap\"", $"\"{schema}\"")
            .Replace("\"schemaVersion\": 1", $"\"schemaVersion\": {versionToken}");

        Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapManifestLoader.ParseAndValidate(json, _tempDir, checkFilesExist: false));
    }

    [Theory]
    [InlineData("../outside.geojson")]
    [InlineData("site-map/../../escape.geojson")]
    [InlineData("/etc/passwd")]
    [InlineData("\\server\\share\\site-map.geojson")]
    [InlineData("C:\\temp\\site-map.geojson")]
    public void ParseAndValidate_PathTraversalOrRootedPath_Rejected(string maliciousPath)
    {
        string escaped = maliciousPath.Replace("\\", "\\\\");
        string json = BuildSampleManifestJson().Replace("site-map/site-map.geojson", escaped);

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapManifestLoader.ParseAndValidate(json, _tempDir, checkFilesExist: false));

        Assert.Contains("siteMap.geoJsonPath", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseAndValidate_LevelPathTraversal_Rejected()
    {
        string json = BuildSampleManifestJson().Replace("gdb-2d/b1f.geojson", "../gdb-2d/b1f.geojson");

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapManifestLoader.ParseAndValidate(json, _tempDir, checkFilesExist: false));

        Assert.Contains("gdb2dGeoJsonPath", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("../evil.dxf")]
    [InlineData("KNZ_Ref_SiteMap.dxf:ads")]
    [InlineData("site*map.dxf")]
    [InlineData("site?map.dxf")]
    [InlineData("site<map>.dxf")]
    public void ParseAndValidate_InvalidOrNtfsAdsDxfFileName_Rejected(string badDxfFileName)
    {
        string json = BuildSampleManifestJson().Replace("KNZ_Ref_SiteMap.dxf", badDxfFileName);

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapManifestLoader.ParseAndValidate(json, _tempDir, checkFilesExist: false));

        Assert.Contains("siteMap.dxfFileName", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseAndValidate_NtfsAdsColonInRelativePath_Rejected()
    {
        string json = BuildSampleManifestJson().Replace("site-map/site-map.geojson", "site-map/site-map.geojson:hidden");

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapManifestLoader.ParseAndValidate(json, _tempDir, checkFilesExist: false));

        Assert.Contains("siteMap.geoJsonPath", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NormalizeDirectoryPath_PreservesRootDirectory()
    {
        string root = Path.GetPathRoot(_tempDir)!;
        string normalized = KanizuBootstrapManifestLoader.NormalizeDirectoryPath(root);
        Assert.Equal(root, normalized);
    }

    [Fact]
    public void ParseAndValidate_InvalidAnchorLatitudeOrEpsg_Rejected()
    {
        string badLat = BuildSampleManifestJson().Replace("35.658034", "95.0");
        Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapManifestLoader.ParseAndValidate(badLat, _tempDir, checkFilesExist: false));

        string badEpsg = BuildSampleManifestJson().Replace("6677", "0");
        Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapManifestLoader.ParseAndValidate(badEpsg, _tempDir, checkFilesExist: false));
    }

    [Fact]
    public void ParseAndValidate_DuplicateLevelNames_Rejected()
    {
        string dup = BuildSampleManifestJson().Replace("\"name\": \"B1F\"", "\"name\": \"1F\"");
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapManifestLoader.ParseAndValidate(dup, _tempDir, checkFilesExist: false));

        Assert.Contains("Duplicate level name", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseAndValidate_CaseInsensitiveDuplicateLevelNames_Rejected()
    {
        string dup = BuildSampleManifestJson().Replace("\"name\": \"B1F\"", "\"name\": \"1f\"");
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapManifestLoader.ParseAndValidate(dup, _tempDir, checkFilesExist: false));

        Assert.Contains("Duplicate level name", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    internal static string BuildSampleManifestJson()
    {
        return @"{
  ""schema"": ""kanizu.revit-bootstrap"",
  ""schemaVersion"": 1,
  ""generatedAtUtc"": ""2026-12-09T08:00:00Z"",
  ""stationId"": ""shibuya-station"",
  ""stationName"": ""Shibuya Station"",
  ""stationNameJa"": ""渋谷駅"",
  ""crs"": {
    ""projectEpsg"": 6677,
    ""verticalDatumEpsg"": 6695,
    ""northReference"": ""gridNorth"",
    ""combinedScaleFactor"": 0.9998902,
    ""meridianConvergenceRad"": -0.0006748
  },
  ""anchor"": {
    ""latitude"": 35.658034,
    ""longitude"": 139.701636,
    ""eastingM"": -11912.345,
    ""northingM"": -37930.123,
    ""elevationTpM"": 15.20,
    ""trueNorthAngleDeg"": 0.0
  },
  ""levels"": [
    {
      ""id"": ""level:1F"",
      ""name"": ""1F"",
      ""ordinal"": 0,
      ""elevationTpM"": 15.20,
      ""floorHeightM"": 4.50,
      ""gdb2dGeoJsonPath"": ""gdb-2d/1f.geojson""
    },
    {
      ""id"": ""level:B1F"",
      ""name"": ""B1F"",
      ""ordinal"": -1,
      ""elevationTpM"": 10.70,
      ""floorHeightM"": 4.50,
      ""gdb2dGeoJsonPath"": ""gdb-2d/b1f.geojson""
    }
  ],
  ""siteMap"": {
    ""geoJsonPath"": ""site-map/site-map.geojson"",
    ""dxfFileName"": ""KNZ_Ref_SiteMap.dxf"",
    ""elevationTpM"": 15.20
  },
  ""handover"": {
    ""stationShellPath"": ""handover/station-shell.v2.json"",
    ""verticalCirculationPath"": ""handover/vertical-circulation.v2.json""
  }
}";
    }
}
