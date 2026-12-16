using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.Mesh;
using RevitGeoSuite.Core.Plateau.Schema;
using RevitGeoSuite.Core.ProjectMetadata;
using RevitGeoSuite.RevitInterop.GeoPlacement;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.Shell.Handlers;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

/// <summary>
/// The local solids feature and geometry choices of <c>plateau.importTiles</c>: parsing, refusal before any
/// job starts, and how the choice reaches scan, plan and replacement.
/// </summary>
public sealed class PlateauLocalImportChoicesTests
{
    private const double MetersToFeet = 1.0 / 0.3048d;
    private const string Tile = "53394536";

    private static readonly PlateauFeatureType[] AllSix =
    {
        PlateauFeatureType.Building,
        PlateauFeatureType.Bridge,
        PlateauFeatureType.Road,
        PlateauFeatureType.Sidewalk,
        PlateauFeatureType.Vegetation,
        PlateauFeatureType.LandUse,
    };

    [Fact]
    public void Older_requests_keep_all_six_themes_and_lightweight_extrusion()
    {
        foreach (JObject request in new[]
        {
            new JObject(),
            new JObject { ["mode"] = "solids" },
            new JObject { ["featureTypes"] = null, ["geometryMode"] = null, ["mode"] = "solids" },
            new JObject { ["mode"] = "dxf" },
            new JObject { ["mode"] = "dxf", ["featureTypes"] = null, ["geometryMode"] = null },
        })
        {
            PlateauLocalImportChoices choices = PlateauLocalImportChoices.Parse(request);
            Assert.Equal(AllSix, choices.FeatureTypes);
            Assert.Equal(PlateauGeometryImportMode.LightweightExtrusion, choices.GeometryMode);
            Assert.DoesNotContain(PlateauFeatureType.Relief, choices.ScanTypes);
        }
    }

    [Fact]
    public void Explicit_choices_are_kept_in_canonical_order_without_duplicates()
    {
        PlateauLocalImportChoices choices = PlateauLocalImportChoices.Parse(new JObject
        {
            ["documentId"] = "doc-a",
            ["featureTypes"] = new JArray("LandUse", "Building", "Road", "Building"),
            ["geometryMode"] = "DetailedDirectShape",
        });

        Assert.Equal(new[] { PlateauFeatureType.Building, PlateauFeatureType.Road, PlateauFeatureType.LandUse }, choices.FeatureTypes);
        Assert.Equal(PlateauGeometryImportMode.DetailedDirectShape, choices.GeometryMode);
        Assert.Equal(choices.FeatureTypes, choices.ScanTypes);
    }

    [Theory]
    [InlineData("LightweightExtrusion", PlateauGeometryImportMode.LightweightExtrusion)]
    [InlineData("DetailedDirectShape", PlateauGeometryImportMode.DetailedDirectShape)]
    [InlineData("LightweightMassOnRelief", PlateauGeometryImportMode.LightweightMassOnRelief)]
    public void Every_reported_geometry_mode_is_accepted(string code, PlateauGeometryImportMode expected)
    {
        PlateauLocalImportChoices choices = PlateauLocalImportChoices.Parse(new JObject
        {
            ["documentId"] = "doc-a",
            ["geometryMode"] = code,
        });

        Assert.Equal(expected, choices.GeometryMode);
        Assert.Equal(AllSix, choices.FeatureTypes);
    }

    [Fact]
    public void Mass_on_relief_reads_dem_for_sampling_without_selecting_relief_output()
    {
        PlateauLocalImportChoices choices = PlateauLocalImportChoices.Parse(new JObject
        {
            ["documentId"] = "doc-a",
            ["featureTypes"] = new JArray("Building"),
            ["geometryMode"] = "LightweightMassOnRelief",
        });

        Assert.Equal(new[] { PlateauFeatureType.Building }, choices.FeatureTypes);
        Assert.Equal(new[] { PlateauFeatureType.Building, PlateauFeatureType.Relief }, choices.ScanTypes);
    }

    public static IEnumerable<object[]> RefusedRequests()
    {
        // Unknown, wrongly cased, numeric, terrain-only and empty feature selections.
        yield return new object[] { new JObject { ["documentId"] = "d", ["featureTypes"] = new JArray("Relief") } };
        yield return new object[] { new JObject { ["documentId"] = "d", ["featureTypes"] = new JArray("Ground") } };
        yield return new object[] { new JObject { ["documentId"] = "d", ["featureTypes"] = new JArray("building") } };
        yield return new object[] { new JObject { ["documentId"] = "d", ["featureTypes"] = new JArray("0") } };
        yield return new object[] { new JObject { ["documentId"] = "d", ["featureTypes"] = new JArray("Building", "Tunnel") } };
        yield return new object[] { new JObject { ["documentId"] = "d", ["featureTypes"] = new JArray() } };
        yield return new object[] { new JObject { ["documentId"] = "d", ["featureTypes"] = new JArray(1) } };
        yield return new object[] { new JObject { ["documentId"] = "d", ["featureTypes"] = new JArray(JValue.CreateNull()) } };
        yield return new object[] { new JObject { ["documentId"] = "d", ["featureTypes"] = "Building" } };
        // Unknown, empty, wrongly cased and numeric geometry choices.
        yield return new object[] { new JObject { ["documentId"] = "d", ["geometryMode"] = "" } };
        yield return new object[] { new JObject { ["documentId"] = "d", ["geometryMode"] = "Relief" } };
        yield return new object[] { new JObject { ["documentId"] = "d", ["geometryMode"] = "lightweightextrusion" } };
        yield return new object[] { new JObject { ["documentId"] = "d", ["geometryMode"] = "1" } };
        yield return new object[] { new JObject { ["documentId"] = "d", ["geometryMode"] = 1 } };
        // The new choices are local solids only.
        yield return new object[] { new JObject { ["documentId"] = "d", ["mode"] = "dxf", ["featureTypes"] = new JArray("Building") } };
        yield return new object[] { new JObject { ["documentId"] = "d", ["mode"] = "dxf", ["geometryMode"] = "LightweightExtrusion" } };
        // A selection belongs to the project it was made for.
        yield return new object[] { new JObject { ["featureTypes"] = new JArray("Building") } };
        yield return new object[] { new JObject { ["documentId"] = "  ", ["geometryMode"] = "DetailedDirectShape" } };
    }

    [Theory]
    [MemberData(nameof(RefusedRequests))]
    public void Unknown_empty_or_misplaced_choices_are_refused(JObject request)
    {
        RpcFailureException refused = Assert.Throws<RpcFailureException>(() => PlateauLocalImportChoices.Parse(request));
        Assert.Equal(PlateauLocalImportChoices.InvalidChoicesCode, refused.Code);
        Assert.False(string.IsNullOrWhiteSpace(refused.Message));
    }

    [Fact]
    public void Refused_choices_never_start_a_job()
    {
        var events = new List<string>();
        var jobs = new JobManager((name, _) => events.Add(name));
        var handler = new PlateauImportTilesHandler(jobs);

        // The refusal is thrown synchronously, before jobs.Start, not reported later as a failed job.
        Task<object?>? started = null;
        RpcFailureException? refused = null;
        try
        {
            started = handler.HandleAsync(new JObject
            {
                ["path"] = "C:/unused",
                ["tileIds"] = new JArray(Tile),
                ["documentId"] = "doc-a",
                ["featureTypes"] = new JArray("Building", "Relief"),
            });
        }
        catch (RpcFailureException ex)
        {
            refused = ex;
        }

        Assert.Null(started);
        Assert.Equal(PlateauLocalImportChoices.InvalidChoicesCode, refused?.Code);
        Assert.Empty(events);
        Assert.Null(jobs.TryGetActiveJob());
    }

    [Fact]
    public void Reported_capabilities_are_exactly_the_codes_the_import_accepts()
    {
        Assert.Equal(
            new[] { "Building", "Bridge", "Road", "Sidewalk", "Vegetation", "LandUse", "Railway", "WaterBody", "Square", "CityFurniture" },
            PlateauLocalImportChoices.FeatureTypeCodes);
        Assert.Equal(
            new[] { "LightweightExtrusion", "DetailedDirectShape", "LightweightMassOnRelief" },
            PlateauLocalImportChoices.GeometryModeCodes);

        foreach (string code in PlateauLocalImportChoices.FeatureTypeCodes)
        {
            var parsed = PlateauLocalImportChoices.Parse(new JObject { ["documentId"] = "d", ["featureTypes"] = new JArray(code) });
            Assert.Equal(code, Assert.Single(parsed.FeatureTypes).ToString());
        }

        foreach (string code in PlateauLocalImportChoices.GeometryModeCodes)
        {
            var parsed = PlateauLocalImportChoices.Parse(new JObject { ["documentId"] = "d", ["geometryMode"] = code });
            Assert.Equal(code, parsed.GeometryMode.ToString());
        }
    }

    [Fact]
    public void Building_only_refresh_retains_buildings_from_mixed_transport_files()
    {
        string root = CreateTempDirectory("ChoicesMixed");
        try
        {
            WriteFixtureFolder(root, withDem: false);
            string transport = Path.Combine(root, "udx", "tran", "53394536_tran_6697_op.gml");
            var road = XDocument.Load(transport);
            var buildings = XDocument.Load(Path.Combine(root, "udx", "bldg", "53394536_bldg_6697_op.gml"));
            var second = buildings.Root!.Elements().Single();
            second.Elements().Single().SetAttributeValue(PlateauConstants.GmlNamespace + "id", "bldg-2");
            road.Root!.Add(second);
            road.Save(transport);

            string[] BuildingIds(PlateauLocalImportChoices choices) =>
                PlateauImportTilesHandler.PlanLocalImport(
                    root, new[] { Tile }, choices, IdentityReference(), new CoordinateTransformer(new CrsRegistry()), null)
                .Shapes.Where(shape => shape.FeatureType == PlateauFeatureType.Building)
                .Select(shape => shape.SourceFeatureId).OrderBy(id => id, StringComparer.Ordinal).ToArray();

            string[] all = BuildingIds(PlateauLocalImportChoices.Parse(new JObject()));
            Assert.Equal(new[] { "bldg-1", "bldg-2" }, all);
            Assert.Equal(all, BuildingIds(Parse("Building")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("53394536", "533945", "53394536", "bldg")]
    [InlineData("533945", "53394536", "533945", "tran")]
    public void Sampling_mixed_dem_cannot_suppress_parent_or_child_coverage(
        string selection, string source, string samplingTile, string theme)
    {
        string root = CreateTempDirectory("ChoicesDemCoverage");
        try
        {
            ProjectedCoordinate c = TileCenter(Tile);
            string a = Path.Combine(root, "udx", theme, $"{source}_{theme}.gml");
            string b = Path.Combine(root, "udx", $"{source}_extra.gml");
            double top = theme == "bldg" ? 12 : 0;
            WriteFeatureGml(a, theme, "feature-a", c.Easting, c.Northing, c.Easting + 5, c.Northing + 5, 0, top);
            WriteFeatureGml(b, theme, "feature-b", c.Easting - 10, c.Northing, c.Easting - 5, c.Northing + 5, 0, top);
            string dem = Path.Combine(root, "udx", "dem", $"{samplingTile}_dem.gml");
            WriteDemGml(dem, Tile, 17.5d);
            var terrain = XDocument.Load(dem);
            var unrelated = XDocument.Load(a).Root!.Elements().Single();
            unrelated.Elements().Single().SetAttributeValue(PlateauConstants.GmlNamespace + "id", "unrelated");
            terrain.Root!.Add(unrelated);
            terrain.Save(dem);

            string[] Features(PlateauGeometryImportMode mode) =>
                PlateauImportTilesHandler.PlanLocalImport(root, new[] { selection },
                    Parse(mode, "Building", "Road"), IdentityReference(), new CoordinateTransformer(new CrsRegistry()), null)
                .Shapes.Select(s => s.SourceFeatureId).OrderBy(id => id, StringComparer.Ordinal).ToArray();

            var expected = new[] { "feature-a", "feature-b" };
            Assert.Equal(expected, Features(PlateauGeometryImportMode.LightweightExtrusion));
            Assert.Equal(expected, Features(PlateauGeometryImportMode.LightweightMassOnRelief));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Sampling_a_mixed_dem_does_not_add_buildings_that_an_extrusion_refresh_would_delete()
    {
        string root = CreateTempDirectory("ChoicesDemMixed");
        try
        {
            WriteFixtureFolder(root, withDem: false);
            string dem = Path.Combine(root, "udx", "dem", "53394536_dem_6697_op.gml");
            WriteDemGml(dem, Tile, 17.5d);
            var terrain = XDocument.Load(dem);
            var buildings = XDocument.Load(Path.Combine(root, "udx", "bldg", "53394536_bldg_6697_op.gml"));
            var second = buildings.Root!.Elements().Single();
            second.Elements().Single().SetAttributeValue(PlateauConstants.GmlNamespace + "id", "bldg-2");
            terrain.Root!.Add(second);
            terrain.Save(dem);

            ContextImportPlan Plan(PlateauGeometryImportMode mode) =>
                PlateauImportTilesHandler.PlanLocalImport(root, new[] { Tile }, Parse(mode, "Building"),
                    IdentityReference(), new CoordinateTransformer(new CrsRegistry()), null);

            var mass = Plan(PlateauGeometryImportMode.LightweightMassOnRelief);
            var plain = Plan(PlateauGeometryImportMode.LightweightExtrusion);
            Assert.Equal("bldg-1", Assert.Single(plain.Shapes).SourceFeatureId);
            Assert.Equal("bldg-1", Assert.Single(mass.Shapes).SourceFeatureId);
            Assert.Contains(mass.SourceModels, model => model.SourcePath == dem);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(PlateauImportReferenceSource.WorkingProjectBasePoint)]
    [InlineData(PlateauImportReferenceSource.CanonicalOrigin)]
    public void Failed_live_placement_read_cannot_use_the_stored_origin(PlateauImportReferenceSource source)
    {
        var resolver = new PlateauImportReferenceResolver(new CoordinateTransformer(new CrsRegistry()));
        var state = new CurrentProjectStateSummary { IsSupportedDocument = false };
        var info = new GeoProjectInfo
        {
            ProjectCrs = IdentityReference().ProjectCrs,
            Origin = new ProjectOrigin { Latitude = 35, Longitude = 139 },
        };

        Assert.Null(resolver.Resolve(state, info, source));
    }

    [Fact]
    public void Scan_and_plan_follow_the_selected_themes()
    {
        string root = CreateTempDirectory("ChoicesThemes");
        try
        {
            WriteFixtureFolder(root, withDem: true);

            PlateauLocalImportChoices buildingsOnly = Parse("Building");
            ContextImportPlan plan = PlateauImportTilesHandler.PlanLocalImport(
                root, new[] { Tile }, buildingsOnly, IdentityReference(), new CoordinateTransformer(new CrsRegistry()), null);

            Assert.Equal(new[] { "53394536_bldg_6697_op.gml" }, plan.SourceModels.Select(m => Path.GetFileName(m.SourcePath)).ToArray());
            Assert.Equal(new[] { PlateauFeatureType.Building }, plan.SelectedFeatureTypes);
            Assert.NotEmpty(plan.Shapes);
            Assert.All(plan.Shapes, shape => Assert.Equal(PlateauFeatureType.Building, shape.FeatureType));

            PlateauLocalImportChoices roadsAndLandUse = Parse("Road", "LandUse");
            ContextImportPlan other = PlateauImportTilesHandler.PlanLocalImport(
                root, new[] { Tile }, roadsAndLandUse, IdentityReference(), new CoordinateTransformer(new CrsRegistry()), null);
            Assert.Equal(
                new[] { "53394536_luse_6697_op.gml", "53394536_tran_6697_op.gml" },
                other.SourceModels.Select(m => Path.GetFileName(m.SourcePath)).OrderBy(n => n, StringComparer.Ordinal).ToArray());
            Assert.Equal(new[] { PlateauFeatureType.Road, PlateauFeatureType.LandUse }, other.SelectedFeatureTypes);
            Assert.DoesNotContain(other.Shapes, shape => shape.FeatureType == PlateauFeatureType.Building);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Default_choices_plan_exactly_what_the_previous_request_planned()
    {
        string root = CreateTempDirectory("ChoicesDefault");
        try
        {
            WriteFixtureFolder(root, withDem: true);
            var transformer = new CoordinateTransformer(new CrsRegistry());

            ContextImportPlan viaChoices = PlateauImportTilesHandler.PlanLocalImport(
                root, new[] { Tile }, PlateauLocalImportChoices.Parse(new JObject()), IdentityReference(), transformer, null);

            // The base handler scanned every theme except Relief and built lightweight extrusions.
            PlateauFolderScanResult scan = PlateauImportTilesHandler.ScanLocalContextFolder(root, null, new[] { Tile });
            ContextImportPlan previous = new ContextGeometryBuilder(transformer).BuildPlan(
                scan, IdentityReference(), AllSix, new[] { Tile }, PlateauGeometryImportMode.LightweightExtrusion);

            Assert.DoesNotContain(viaChoices.SourceModels, m => Path.GetFileName(m.SourcePath).Contains("_dem_"));
            Assert.Equal(Describe(previous), Describe(viaChoices));
            Assert.Equal(PlateauGeometryImportMode.LightweightExtrusion, viaChoices.GeometryImportMode);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Importing_one_theme_never_replaces_shapes_of_unrequested_themes()
    {
        string root = CreateTempDirectory("ChoicesReplace");
        try
        {
            WriteFixtureFolder(root, withDem: false);
            ContextImportPlan plan = PlateauImportTilesHandler.PlanLocalImport(
                root, new[] { Tile }, Parse("Building"), IdentityReference(), new CoordinateTransformer(new CrsRegistry()), null);

            var existing = new List<(long ElementId, PlateauImportedElementMetadata Metadata)>
            {
                (1, new PlateauImportedElementMetadata { TileId = Tile, FeatureType = PlateauFeatureType.Building, SourceFeatureId = "old-bldg" }),
                (2, new PlateauImportedElementMetadata { TileId = Tile, FeatureType = PlateauFeatureType.Road, SourceFeatureId = "old-road" }),
                (3, new PlateauImportedElementMetadata { TileId = Tile, FeatureType = PlateauFeatureType.LandUse, SourceFeatureId = "old-luse" }),
                (4, new PlateauImportedElementMetadata { TileId = Tile, FeatureType = PlateauFeatureType.Relief, SourceFeatureId = "old-dem" }),
            };

            PlateauReplacementLedger ledger = PlateauContextImporter.PlanLedger(plan);
            foreach (ContextShapePlan shape in plan.Shapes)
            {
                ledger.Built(PlateauContextImporter.PartitionOf(shape), string.Empty);
            }

            Assert.Equal(new long[] { 1 }, PlateauContextImporter.ClassifyExisting(existing, ledger).Select(c => c.ElementId).ToArray());
            PlateauReplacementDecision decision = PlateauReplacementPolicy.Decide(PlateauContextImporter.ClassifyExisting(existing, ledger), ledger);
            Assert.Equal(new long[] { 1 }, decision.SupersededElementIds);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Mass_on_relief_samples_local_dem_without_creating_terrain()
    {
        string root = CreateTempDirectory("ChoicesRelief");
        try
        {
            WriteFixtureFolder(root, withDem: true, demElevationMeters: 17.5d);
            ContextImportPlan plan = PlateauImportTilesHandler.PlanLocalImport(
                root,
                new[] { Tile },
                Parse(PlateauGeometryImportMode.LightweightMassOnRelief, "Building"),
                IdentityReference(),
                new CoordinateTransformer(new CrsRegistry()),
                null);

            Assert.Contains(plan.SourceModels, m => Path.GetFileName(m.SourcePath) == "533945_dem_6697_op.gml");
            Assert.Equal(PlateauGeometryImportMode.LightweightMassOnRelief, plan.GeometryImportMode);
            Assert.Equal(new[] { PlateauFeatureType.Building }, plan.SelectedFeatureTypes);
            Assert.DoesNotContain(plan.Shapes, shape => shape.FeatureType == PlateauFeatureType.Relief);

            ContextShapePlan building = Assert.Single(plan.Shapes);
            Assert.Equal(17.5d * MetersToFeet, building.BaseElevationFeet, 4);
            Assert.DoesNotContain(plan.WarningMessages, w => w.IndexOf("falling back", StringComparison.OrdinalIgnoreCase) >= 0);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Mass_on_relief_without_local_dem_warns_that_it_fell_back()
    {
        string root = CreateTempDirectory("ChoicesNoDem");
        try
        {
            WriteFixtureFolder(root, withDem: false);
            ContextImportPlan plan = PlateauImportTilesHandler.PlanLocalImport(
                root,
                new[] { Tile },
                Parse(PlateauGeometryImportMode.LightweightMassOnRelief, "Building"),
                IdentityReference(),
                new CoordinateTransformer(new CrsRegistry()),
                null);

            ContextShapePlan building = Assert.Single(plan.Shapes);
            Assert.Equal(0d, building.BaseElevationFeet, 4);
            Assert.Contains(plan.WarningMessages, w => w.IndexOf("no Relief surfaces were found", StringComparison.Ordinal) >= 0);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Mass_on_relief_sampler_reads_dem_even_when_relief_is_not_an_output_theme()
    {
        // ContextGeometryBuilder is the sampler's owner: the output selection must not hide the DEM.
        ProjectedCoordinate c = TileCenter(Tile);
        var scan = new PlateauFolderScanResult
        {
            FolderPath = "synthetic",
            CityModels = new[]
            {
                new PlateauCityModel
                {
                    SourcePath = "53394536_bldg.gml",
                    FileTileId = Tile,
                    EpsgCode = 6677,
                    Features = new PlateauContextFeature[]
                    {
                        new PlateauBuildingFeature
                        {
                            Id = "b1",
                            Name = "b1",
                            TileId = Tile,
                            BaseElevationMeters = 0d,
                            TopElevationMeters = 9d,
                            ExteriorRing = Rect(c.Easting - 5, c.Northing - 5, c.Easting + 5, c.Northing + 5, 0d),
                        },
                    },
                },
                new PlateauCityModel
                {
                    SourcePath = "53394536_dem.gml",
                    FileTileId = Tile,
                    EpsgCode = 6677,
                    Features = new[] { Relief("dem-1", c, 6.25d) },
                },
            },
        };

        ContextImportPlan plan = new ContextGeometryBuilder(new CoordinateTransformer(new CrsRegistry())).BuildPlan(
            scan,
            IdentityReference(),
            new[] { PlateauFeatureType.Building },
            new[] { Tile },
            PlateauGeometryImportMode.LightweightMassOnRelief);

        ContextShapePlan building = Assert.Single(plan.Shapes);
        Assert.Equal(6.25d * MetersToFeet, building.BaseElevationFeet, 4);
        Assert.DoesNotContain(plan.WarningMessages, w => w.IndexOf("falling back", StringComparison.OrdinalIgnoreCase) >= 0);
    }

    [Fact]
    public void Detailed_shapes_reach_the_plan()
    {
        string root = CreateTempDirectory("ChoicesDetailed");
        try
        {
            WriteFixtureFolder(root, withDem: false);
            ContextImportPlan plan = PlateauImportTilesHandler.PlanLocalImport(
                root,
                new[] { Tile },
                Parse(PlateauGeometryImportMode.DetailedDirectShape, "Building"),
                IdentityReference(),
                new CoordinateTransformer(new CrsRegistry()),
                null);

            Assert.Equal(PlateauGeometryImportMode.DetailedDirectShape, plan.GeometryImportMode);
            Assert.NotEmpty(plan.Shapes);
            Assert.All(plan.Shapes, shape => Assert.Equal(PlateauGeometryImportMode.DetailedDirectShape, shape.GeometryMode));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    private static PlateauLocalImportChoices Parse(params string[] featureTypes) =>
        Parse(PlateauGeometryImportMode.LightweightExtrusion, featureTypes);

    private static PlateauLocalImportChoices Parse(PlateauGeometryImportMode mode, params string[] featureTypes) =>
        PlateauLocalImportChoices.Parse(new JObject
        {
            ["documentId"] = "doc-a",
            ["featureTypes"] = new JArray(featureTypes.Cast<object>().ToArray()),
            ["geometryMode"] = mode.ToString(),
        });

    private static string[] Describe(ContextImportPlan plan) =>
        plan.Shapes
            .Select(s => string.Join("|", s.TileId, s.FeatureType, s.SourceFeatureId, s.GeometryMode,
                s.BaseElevationFeet.ToString("R", CultureInfo.InvariantCulture),
                s.HeightFeet.ToString("R", CultureInfo.InvariantCulture),
                string.Join(";", s.FootprintPointsFeet.Select(p => p.XFeet.ToString("R", CultureInfo.InvariantCulture) + "," + p.YFeet.ToString("R", CultureInfo.InvariantCulture)))))
            .Concat(plan.SelectedFeatureTypes.Select(t => "type:" + t))
            .Concat(plan.WarningMessages.Select(w => "warn:" + w))
            .ToArray();

    internal static void WriteFixtureFolder(string root, bool withDem, double demElevationMeters = 15d)
    {
        ProjectedCoordinate c = TileCenter(Tile);
        WriteFeatureGml(Path.Combine(root, "udx", "bldg", "53394536_bldg_6697_op.gml"), "bldg", "bldg-1",
            c.Easting - 5, c.Northing - 5, c.Easting + 5, c.Northing + 5, 0, 12);
        WriteFeatureGml(Path.Combine(root, "udx", "tran", "53394536_tran_6697_op.gml"), "tran", "road-1",
            c.Easting - 30, c.Northing - 20, c.Easting + 30, c.Northing - 12, 0, 0);
        WriteFeatureGml(Path.Combine(root, "udx", "luse", "53394536_luse_6697_op.gml"), "luse", "luse-1",
            c.Easting + 10, c.Northing + 10, c.Easting + 40, c.Northing + 40, 0, 0);
        if (withDem)
        {
            WriteDemGml(Path.Combine(root, "udx", "dem", "533945_dem_6697_op.gml"), Tile, demElevationMeters);
        }
    }

    internal static PlateauImportReferenceContext IdentityReference() => new PlateauImportReferenceContext
    {
        ProjectCrs = new CrsReference { EpsgCode = 6677, NameSnapshot = "JGD2011 / Japan Plane Rectangular CS IX" },
        AnchorProjectedCoordinate = new ProjectedCoordinate(0d, 0d),
    };

    private static ProjectedCoordinate TileCenter(string tileId)
    {
        MeshBounds bounds = new JapanMeshCalculator().GetBounds(new MeshCode { Value = tileId });
        var transformer = new CoordinateTransformer(new CrsRegistry());
        return transformer.Project(
            new GeographicCoordinate((bounds.SouthLatitude + bounds.NorthLatitude) / 2d, (bounds.WestLongitude + bounds.EastLongitude) / 2d),
            new CrsReference { EpsgCode = 6677, NameSnapshot = "JGD2011 / Japan Plane Rectangular CS IX" });
    }

    private static PlateauCoordinate3D[] Rect(double minX, double minY, double maxX, double maxY, double z) => new[]
    {
        new PlateauCoordinate3D(minX, minY, z),
        new PlateauCoordinate3D(maxX, minY, z),
        new PlateauCoordinate3D(maxX, maxY, z),
        new PlateauCoordinate3D(minX, maxY, z),
        new PlateauCoordinate3D(minX, minY, z),
    };

    private static PlateauContextFeature Relief(string id, ProjectedCoordinate c, double z)
    {
        double minX = c.Easting - 50d, maxX = c.Easting + 50d, minY = c.Northing - 50d, maxY = c.Northing + 50d;
        return new PlateauContextFeature
        {
            FeatureType = PlateauFeatureType.Relief,
            Id = id,
            Name = id,
            TileId = Tile,
            ExteriorRing = Rect(minX, minY, maxX, maxY, z),
            GeometrySurfaces = new[]
            {
                new PlateauGeometrySurface
                {
                    SurfaceId = id + "-t1",
                    Lod = 1,
                    ExteriorRing = new[]
                    {
                        new PlateauCoordinate3D(minX, minY, z), new PlateauCoordinate3D(maxX, minY, z),
                        new PlateauCoordinate3D(maxX, maxY, z), new PlateauCoordinate3D(minX, minY, z),
                    },
                },
                new PlateauGeometrySurface
                {
                    SurfaceId = id + "-t2",
                    Lod = 1,
                    ExteriorRing = new[]
                    {
                        new PlateauCoordinate3D(minX, minY, z), new PlateauCoordinate3D(maxX, maxY, z),
                        new PlateauCoordinate3D(minX, maxY, z), new PlateauCoordinate3D(minX, minY, z),
                    },
                },
            },
        };
    }

    private static void WriteFeatureGml(string path, string theme, string id, double minX, double minY, double maxX, double maxY, double baseZ, double topZ)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string body = theme switch
        {
            "bldg" => $@"<bldg:Building gml:id=""{id}""><gml:name>{id}</gml:name>
      <bldg:boundedBy><bldg:GroundSurface><bldg:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{PosList(minX, minY, maxX, maxY, baseZ)}</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></bldg:lod2MultiSurface></bldg:GroundSurface></bldg:boundedBy>
      <bldg:boundedBy><bldg:RoofSurface><bldg:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{PosList(minX, minY, maxX, maxY, topZ)}</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></bldg:lod2MultiSurface></bldg:RoofSurface></bldg:boundedBy>
    </bldg:Building>",
            "tran" => $@"<tran:Road gml:id=""{id}""><gml:name>{id}</gml:name>
      <tran:lod1MultiSurface><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{PosList(minX, minY, maxX, maxY, baseZ)}</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></tran:lod1MultiSurface>
    </tran:Road>",
            "luse" => $@"<luse:LandUse gml:id=""{id}""><gml:name>{id}</gml:name>
      <luse:lod1MultiSurface><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{PosList(minX, minY, maxX, maxY, baseZ)}</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></luse:lod1MultiSurface>
    </luse:LandUse>",
            _ => throw new ArgumentOutOfRangeException(nameof(theme)),
        };

        File.WriteAllText(path, $@"<?xml version=""1.0"" encoding=""utf-8""?>
<core:CityModel xmlns:core=""{PlateauConstants.CoreNamespace.NamespaceName}"" xmlns:gml=""{PlateauConstants.GmlNamespace.NamespaceName}""
  xmlns:bldg=""{PlateauConstants.BuildingNamespace.NamespaceName}"" xmlns:tran=""{PlateauConstants.TransportationNamespace.NamespaceName}""
  xmlns:luse=""{PlateauConstants.LandUseNamespace.NamespaceName}"" srsName=""urn:ogc:def:crs:EPSG::6677"">
  <core:cityObjectMember>
    {body}
  </core:cityObjectMember>
</core:CityModel>");
    }

    private static void WriteDemGml(string path, string tileId, double z)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        ProjectedCoordinate c = TileCenter(tileId);
        string F(double v) => v.ToString("R", CultureInfo.InvariantCulture);
        string a = $"{F(c.Easting - 50)} {F(c.Northing - 50)} {F(z)}";
        string b = $"{F(c.Easting + 50)} {F(c.Northing - 50)} {F(z)}";
        string d = $"{F(c.Easting + 50)} {F(c.Northing + 50)} {F(z)}";
        string e = $"{F(c.Easting - 50)} {F(c.Northing + 50)} {F(z)}";
        File.WriteAllText(path, $@"<?xml version=""1.0"" encoding=""utf-8""?>
<core:CityModel xmlns:core=""{PlateauConstants.CoreNamespace.NamespaceName}"" xmlns:gml=""{PlateauConstants.GmlNamespace.NamespaceName}""
  xmlns:dem=""{PlateauConstants.ReliefNamespace.NamespaceName}"" srsName=""urn:ogc:def:crs:EPSG::6677"">
  <core:cityObjectMember>
    <dem:ReliefFeature gml:id=""dem-{tileId}""><gml:name>DEM {tileId}</gml:name>
      <dem:reliefComponent><dem:TINRelief gml:id=""tin-{tileId}""><dem:lod>1</dem:lod><dem:tin><gml:TriangulatedSurface><gml:trianglePatches>
        <gml:Triangle><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{a} {b} {d} {a}</gml:posList></gml:LinearRing></gml:exterior></gml:Triangle>
        <gml:Triangle><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{a} {d} {e} {a}</gml:posList></gml:LinearRing></gml:exterior></gml:Triangle>
      </gml:trianglePatches></gml:TriangulatedSurface></dem:tin></dem:TINRelief></dem:reliefComponent>
    </dem:ReliefFeature>
  </core:cityObjectMember>
</core:CityModel>");
    }

    private static string PosList(double minX, double minY, double maxX, double maxY, double z) => string.Format(
        CultureInfo.InvariantCulture,
        "{0} {1} {4} {2} {1} {4} {2} {3} {4} {0} {3} {4} {0} {1} {4}",
        minX, minY, maxX, maxY, z);

    private static string CreateTempDirectory(string prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), "RevitGeoSuite_" + prefix + "_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }
}
