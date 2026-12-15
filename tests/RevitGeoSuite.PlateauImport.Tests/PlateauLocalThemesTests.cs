using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.Mesh;
using RevitGeoSuite.Core.Plateau.Schema;
using RevitGeoSuite.SharedUI.Web.Contracts;
using RevitGeoSuite.Shell.Handlers;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

/// <summary>
/// Offline synthetic regressions for the four opt-in local 3D themes:
/// Railway (rwy), WaterBody (wtr), Square (squr), and CityFurniture (frn).
/// </summary>
public sealed class PlateauLocalThemesTests : IDisposable
{
    private const double MetersToFeet = 1.0 / 0.3048d;
    private const string Tile = "53394536";
    private const string SiblingTile = "53394537";
    private const string ParentTile = "533945";
    private const string ProjectedSrs = "urn:ogc:def:crs:EPSG::6677";

    private readonly string tempRoot = Path.Combine(
        Path.GetTempPath(),
        "RevitGeoSuite_LocalThemes_" + Guid.NewGuid().ToString("N"));

    public PlateauLocalThemesTests()
    {
        Directory.CreateDirectory(tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData(30, 1)]
    [InlineData(20, 4)]
    public void A_shared_bed_sets_the_depth_of_each_reach_it_overlaps_without_duplicating_the_detailed_face(
        double bedEnd, double lowerBase)
    {
        string path = Path.Combine(tempRoot, $"{Tile}_wtr_6697_op.gml");
        WriteGml(path, $@"
  <core:cityObjectMember>
    <wtr:WaterBody gml:id=""river"">
      <wtr:boundedBy><wtr:WaterSurface><wtr:lod2Surface>
        {PolygonXml("upper", 10, 10, 20, 20, 5)}
      </wtr:lod2Surface></wtr:WaterSurface></wtr:boundedBy>
      <wtr:boundedBy><wtr:WaterSurface><wtr:lod2Surface>
        {PolygonXml("lower", 20, 10, 30, 20, 4)}
      </wtr:lod2Surface></wtr:WaterSurface></wtr:boundedBy>
      <wtr:boundedBy><wtr:WaterGroundSurface><wtr:lod2Surface>
        {PolygonXml("bed", 10, 10, bedEnd, 20, 1)}
      </wtr:lod2Surface></wtr:WaterGroundSurface></wtr:boundedBy>
    </wtr:WaterBody>
  </core:cityObjectMember>");

        PlateauCityModel model = new CityGmlParser().ParseFile(path);
        Assert.Empty(model.RejectedFeatureTypes);
        Assert.Equal(3, model.Features.Sum(f => f.GeometrySurfaces.Count));
        var builder = new ContextGeometryBuilder(Transformer());
        var plan = builder.BuildPlan(model, IdentityReference(), PlateauGeometryImportMode.LightweightExtrusion);
        var reaches = plan.Shapes.OrderBy(s => s.FootprintPointsFeet.Min(p => p.XFeet)).ToArray();
        Assert.Equal(2, reaches.Length);
        Assert.Equal(1, reaches[0].BaseElevationFeet / MetersToFeet, 4);
        Assert.Equal(4, reaches[0].HeightFeet / MetersToFeet, 4);
        Assert.Equal(lowerBase, reaches[1].BaseElevationFeet / MetersToFeet, 4);
        if (bedEnd == 30) Assert.Equal(3, reaches[1].HeightFeet / MetersToFeet, 4);
    }

    [Fact]
    public void Enum_values_capabilities_labels_layers_and_categories_preserve_existing_and_add_four_themes()
    {
        // Existing numeric enum values must never shift.
        Assert.Equal(0, (int)PlateauFeatureType.Building);
        Assert.Equal(1, (int)PlateauFeatureType.Bridge);
        Assert.Equal(2, (int)PlateauFeatureType.Road);
        Assert.Equal(3, (int)PlateauFeatureType.Sidewalk);
        Assert.Equal(4, (int)PlateauFeatureType.Vegetation);
        Assert.Equal(5, (int)PlateauFeatureType.Relief);
        Assert.Equal(6, (int)PlateauFeatureType.LandUse);
        Assert.Equal(7, (int)PlateauFeatureType.Railway);
        Assert.Equal(8, (int)PlateauFeatureType.WaterBody);
        Assert.Equal(9, (int)PlateauFeatureType.Square);
        Assert.Equal(10, (int)PlateauFeatureType.CityFurniture);

        string[] expectedCapabilities =
        {
            "Building", "Bridge", "Road", "Sidewalk", "Vegetation", "LandUse",
            "Railway", "WaterBody", "Square", "CityFurniture",
        };
        Assert.Equal(expectedCapabilities, PlateauLocalImportChoices.FeatureTypeCodes);

        // Selection context exposes the exact additional local solids capabilities.
        var host = new StubSelectionHost("doc-themes");
        PlateauSelectionContextResponse context = PlateauSelectionContextReader.Read(host.Document, "doc-themes", host);
        Assert.Equal(expectedCapabilities, context.FeatureTypes);

        // Display names align with the client / Manage drawer labels.
        Assert.Equal("Railway", PlateauFeatureType.Railway.GetDisplayName());
        Assert.Equal("Railways", PlateauFeatureType.Railway.GetPluralDisplayName());
        Assert.Equal("Water body", PlateauFeatureType.WaterBody.GetDisplayName());
        Assert.Equal("Water bodies", PlateauFeatureType.WaterBody.GetPluralDisplayName());
        Assert.Equal("Square", PlateauFeatureType.Square.GetDisplayName());
        Assert.Equal("Squares", PlateauFeatureType.Square.GetPluralDisplayName());
        Assert.Equal("City furniture", PlateauFeatureType.CityFurniture.GetDisplayName());
        Assert.Equal("City furniture", PlateauFeatureType.CityFurniture.GetPluralDisplayName());

        // Ownership layers and inventory round-trip for all four new themes.
        Assert.Equal("railway", PlateauClayGrid.LayerOf(PlateauFeatureType.Railway));
        Assert.Equal("waterBody", PlateauClayGrid.LayerOf(PlateauFeatureType.WaterBody));
        Assert.Equal("square", PlateauClayGrid.LayerOf(PlateauFeatureType.Square));
        Assert.Equal("cityFurniture", PlateauClayGrid.LayerOf(PlateauFeatureType.CityFurniture));

        foreach (PlateauFeatureType type in new[]
        {
            PlateauFeatureType.Railway,
            PlateauFeatureType.WaterBody,
            PlateauFeatureType.Square,
            PlateauFeatureType.CityFurniture,
        })
        {
            string layer = PlateauClayGrid.LayerOf(type);
            Assert.True(PlateauContextOwnership.IsKnownLayer(layer));
            Assert.True(PlateauClayGrid.TryFeatureTypeOf(layer, out PlateauFeatureType roundTrip));
            Assert.Equal(type, roundTrip);

            var key = new PlateauContextLinkKey("uid-" + layer, new PlateauContextIdentity("local", layer, "53394536/200m/0_0"), new string('a', 64));
            Assert.True(PlateauContextLinkKey.TryParse(key.ToJson(), out PlateauContextLinkKey? parsed));
            Assert.Equal(layer, parsed!.Identity.Layer);

            var inventory = PlateauContextInventoryReader.Build("doc-themes", 1, new[]
            {
                new PlateauContextInventoryElementFacts(10 + (int)type, "uid-" + layer, PlateauContextOwnership.OwnerApplicationId, key.ToJson()),
            });
            PlateauContextInventoryEntry entry = Assert.Single(inventory.Entries);
            Assert.Equal(layer, entry.Layer);
            Assert.Equal(PlateauContextInventoryReader.StatusOriginal, entry.Status);
        }

        // Categories avoid wrong Revit categories (never OST_Roads for Railway/Square, never OST_Topography for WaterBody, never OST_Furniture for CityFurniture).
        Assert.Equal("OST_GenericModel", PlateauContextImporter.PreferredCategoryNameOf(PlateauFeatureType.Building));
        Assert.Equal("OST_Roads", PlateauContextImporter.PreferredCategoryNameOf(PlateauFeatureType.Bridge));
        Assert.Equal("OST_Roads", PlateauContextImporter.PreferredCategoryNameOf(PlateauFeatureType.Road));
        Assert.Equal("OST_Roads", PlateauContextImporter.PreferredCategoryNameOf(PlateauFeatureType.Sidewalk));
        Assert.Equal("OST_Planting", PlateauContextImporter.PreferredCategoryNameOf(PlateauFeatureType.Vegetation));
        Assert.Equal("OST_Topography", PlateauContextImporter.PreferredCategoryNameOf(PlateauFeatureType.Relief));
        Assert.Equal("OST_GenericModel", PlateauContextImporter.PreferredCategoryNameOf(PlateauFeatureType.LandUse));
        Assert.Equal("OST_GenericModel", PlateauContextImporter.PreferredCategoryNameOf(PlateauFeatureType.Railway));
        Assert.Equal("OST_GenericModel", PlateauContextImporter.PreferredCategoryNameOf(PlateauFeatureType.WaterBody));
        Assert.Equal("OST_GenericModel", PlateauContextImporter.PreferredCategoryNameOf(PlateauFeatureType.Square));
        Assert.Equal("OST_GenericModel", PlateauContextImporter.PreferredCategoryNameOf(PlateauFeatureType.CityFurniture));

        // 3D material styles stay distinct from generic OTHER and preserve existing layer mappings.
        Assert.Equal("RAILWAY", PlateauLayerStyle.ForFeatureType(PlateauFeatureType.Railway).Type);
        Assert.Equal("WATER", PlateauLayerStyle.ForFeatureType(PlateauFeatureType.WaterBody).Type);
        Assert.Equal("SQUARE", PlateauLayerStyle.ForFeatureType(PlateauFeatureType.Square).Type);
        Assert.Equal("CITYFURNITURE", PlateauLayerStyle.ForFeatureType(PlateauFeatureType.CityFurniture).Type);

        // CityFurniture stays whole in one clay cell; Railway/WaterBody/Square are area surfaces clipped across cells.
        Assert.True(PlateauClayGrid.KeepsWhole(PlateauFeatureType.CityFurniture));
        Assert.False(PlateauClayGrid.KeepsWhole(PlateauFeatureType.Railway));
        Assert.False(PlateauClayGrid.KeepsWhole(PlateauFeatureType.WaterBody));
        Assert.False(PlateauClayGrid.KeepsWhole(PlateauFeatureType.Square));
    }

    [Fact]
    public void Legacy_requests_and_omitted_feature_types_keep_new_themes_opt_in_and_never_scan_new_theme_folders()
    {
        PlateauFeatureType[] legacySix =
        {
            PlateauFeatureType.Building,
            PlateauFeatureType.Bridge,
            PlateauFeatureType.Road,
            PlateauFeatureType.Sidewalk,
            PlateauFeatureType.Vegetation,
            PlateauFeatureType.LandUse,
        };

        foreach (JObject payload in new[]
        {
            new JObject(),
            new JObject { ["mode"] = "solids" },
            new JObject { ["mode"] = "dxf" },
            new JObject { ["documentId"] = "doc-a", ["geometryMode"] = "DetailedDirectShape" },
            new JObject { ["documentId"] = "doc-a", ["geometryMode"] = "LightweightMassOnRelief" },
        })
        {
            PlateauLocalImportChoices parsed = PlateauLocalImportChoices.Parse(payload);
            Assert.Equal(legacySix, parsed.FeatureTypes);
        }

        // Populate a package with a valid Building AND corrupt rwy/wtr/squr/frn files.
        string pkg = CreateSubdir("opt-in-legacy");
        ProjectedCoordinate c = TileCenter(Tile);
        WriteGml(Path.Combine(pkg, "udx", "bldg", $"{Tile}_bldg_6697_op.gml"),
            BuildingXml("bldg-1", c.Easting - 5, c.Northing - 5, c.Easting + 5, c.Northing + 5, 0, 12));
        WriteRaw(Path.Combine(pkg, "udx", "rwy", $"{Tile}_rwy_6697_op.gml"), "<not-valid-xml");
        WriteRaw(Path.Combine(pkg, "udx", "wtr", $"{Tile}_wtr_6697_op.gml"), "<not-valid-xml");
        WriteRaw(Path.Combine(pkg, "udx", "squr", $"{Tile}_squr_6697_op.gml"), "<not-valid-xml");
        WriteRaw(Path.Combine(pkg, "udx", "frn", $"{Tile}_frn_6697_op.gml"), "<not-valid-xml");

        ContextImportPlan legacyPlan = PlateauImportTilesHandler.PlanLocalImport(
            pkg, new[] { Tile }, PlateauLocalImportChoices.Parse(new JObject()), IdentityReference(), Transformer(), null);

        Assert.False(legacyPlan.IncompleteScan);
        Assert.Empty(legacyPlan.WarningMessages);
        Assert.Empty(legacyPlan.UnreadableFilePaths);
        ContextShapePlan onlyBuilding = Assert.Single(legacyPlan.Shapes);
        Assert.Equal(PlateauFeatureType.Building, onlyBuilding.FeatureType);
        Assert.Equal("bldg-1", onlyBuilding.SourceFeatureId);
    }

    [Theory]
    [InlineData("Railway", PlateauFeatureType.Railway, "rwy")]
    [InlineData("WaterBody", PlateauFeatureType.WaterBody, "wtr")]
    [InlineData("Square", PlateauFeatureType.Square, "squr")]
    [InlineData("CityFurniture", PlateauFeatureType.CityFurniture, "frn")]
    public void Explicit_selection_of_a_single_new_theme_alone_works_without_touching_other_folders(
        string code, PlateauFeatureType expectedType, string folder)
    {
        string pkg = CreateSubdir("single-" + folder);
        ProjectedCoordinate c = TileCenter(Tile);
        // Corrupt building folder proves selecting only a new theme does not scan legacy folders.
        WriteRaw(Path.Combine(pkg, "udx", "bldg", $"{Tile}_bldg_6697_op.gml"), "<corrupt-bldg");

        string xml = folder switch
        {
            "rwy" => RailwayXml("rwy-only", c.Easting - 20, c.Northing - 4, c.Easting + 20, c.Northing + 4, 2.0),
            "wtr" => WaterBodySurfaceXml("wtr-only", c.Easting - 20, c.Northing - 10, c.Easting + 20, c.Northing + 10, 1.5),
            "squr" => SquareXml("squr-only", c.Easting - 15, c.Northing - 15, c.Easting + 15, c.Northing + 15, 3.0),
            "frn" => CityFurnitureSolidXml("frn-only", c.Easting - 1, c.Northing - 1, c.Easting + 1, c.Northing + 1, 0.0, 2.4),
            _ => throw new ArgumentOutOfRangeException(nameof(folder)),
        };
        WriteGml(Path.Combine(pkg, "udx", folder, $"{Tile}_{folder}_6697_op.gml"), xml);

        PlateauLocalImportChoices choices = ParseChoices(PlateauGeometryImportMode.LightweightExtrusion, code);
        ContextImportPlan plan = PlateauImportTilesHandler.PlanLocalImport(
            pkg, new[] { Tile }, choices, IdentityReference(), Transformer(), null);

        Assert.False(plan.IncompleteScan);
        Assert.Empty(plan.WarningMessages);
        Assert.Equal(new[] { expectedType }, plan.SelectedFeatureTypes);
        ContextShapePlan shape = Assert.Single(plan.Shapes);
        Assert.Equal(expectedType, shape.FeatureType);
        Assert.Equal(folder + "-only", shape.SourceFeatureId);
        Assert.Equal(Tile, shape.TileId);
    }

    [Fact]
    public void Parser_resolves_by_namespace_and_local_name_and_ignores_wrong_namespaces()
    {
        string path = Path.Combine(tempRoot, $"{Tile}_mixed_ns.gml");
        File.WriteAllText(path, $@"<?xml version=""1.0"" encoding=""utf-8""?>
<c:CityModel xmlns:c=""http://www.opengis.net/citygml/2.0""
             xmlns:g=""http://www.opengis.net/gml""
             xmlns:t=""http://www.opengis.net/citygml/transportation/2.0""
             xmlns:wb=""http://www.opengis.net/citygml/waterbody/2.0""
             xmlns:cf=""http://www.opengis.net/citygml/cityfurniture/2.0""
             xmlns:wrong=""http://www.opengis.net/citygml/transportation/3.0""
             xmlns:fakewtr=""http://example.invalid/waterbody/2.0""
             srsName=""{ProjectedSrs}"">
  <c:cityObjectMember>
    <t:Railway g:id=""rwy-custom-prefix"">
      <t:lod1MultiSurface><g:MultiSurface><g:surfaceMember><g:Polygon><g:exterior><g:LinearRing><g:posList srsDimension=""3"">{RectPos(0, 0, 20, 4, 1)}</g:posList></g:LinearRing></g:exterior></g:Polygon></g:surfaceMember></g:MultiSurface></t:lod1MultiSurface>
    </t:Railway>
  </c:cityObjectMember>
  <c:cityObjectMember>
    <wb:WaterBody g:id=""wtr-custom-prefix"">
      <wb:lod1MultiSurface><g:MultiSurface><g:surfaceMember><g:Polygon><g:exterior><g:LinearRing><g:posList srsDimension=""3"">{RectPos(0, 10, 20, 20, 0)}</g:posList></g:LinearRing></g:exterior></g:Polygon></g:surfaceMember></g:MultiSurface></wb:lod1MultiSurface>
    </wb:WaterBody>
  </c:cityObjectMember>
  <c:cityObjectMember>
    <t:Square g:id=""squr-custom-prefix"">
      <t:lod1MultiSurface><g:MultiSurface><g:surfaceMember><g:Polygon><g:exterior><g:LinearRing><g:posList srsDimension=""3"">{RectPos(30, 0, 50, 20, 2)}</g:posList></g:LinearRing></g:exterior></g:Polygon></g:surfaceMember></g:MultiSurface></t:lod1MultiSurface>
    </t:Square>
  </c:cityObjectMember>
  <c:cityObjectMember>
    <cf:CityFurniture g:id=""frn-custom-prefix"">
      <cf:lod1Geometry><g:MultiSurface><g:surfaceMember><g:Polygon><g:exterior><g:LinearRing><g:posList srsDimension=""3"">{RectPos(60, 0, 62, 2, 0)}</g:posList></g:LinearRing></g:exterior></g:Polygon></g:surfaceMember></g:MultiSurface></cf:lod1Geometry>
    </cf:CityFurniture>
  </c:cityObjectMember>
  <c:cityObjectMember>
    <wrong:Railway g:id=""rwy-v3-ignored"">
      <wrong:lod1MultiSurface><g:MultiSurface><g:surfaceMember><g:Polygon><g:exterior><g:LinearRing><g:posList srsDimension=""3"">{RectPos(100, 0, 120, 4, 1)}</g:posList></g:LinearRing></g:exterior></g:Polygon></g:surfaceMember></g:MultiSurface></wrong:lod1MultiSurface>
    </wrong:Railway>
  </c:cityObjectMember>
  <c:cityObjectMember>
    <fakewtr:WaterBody g:id=""wtr-wrong-ns-ignored"">
      <fakewtr:lod1MultiSurface><g:MultiSurface><g:surfaceMember><g:Polygon><g:exterior><g:LinearRing><g:posList srsDimension=""3"">{RectPos(100, 10, 120, 20, 0)}</g:posList></g:LinearRing></g:exterior></g:Polygon></g:surfaceMember></g:MultiSurface></fakewtr:lod1MultiSurface>
    </fakewtr:WaterBody>
  </c:cityObjectMember>
</c:CityModel>");

        PlateauCityModel model = new CityGmlParser().ParseFile(path);

        Assert.Empty(model.RejectedFeatureTypes);
        Assert.Equal(
            new[]
            {
                ("rwy-custom-prefix", PlateauFeatureType.Railway),
                ("wtr-custom-prefix", PlateauFeatureType.WaterBody),
                ("squr-custom-prefix", PlateauFeatureType.Square),
                ("frn-custom-prefix", PlateauFeatureType.CityFurniture),
            },
            model.Features.Select(f => (f.Id, f.FeatureType)).ToArray());
    }

    [Fact]
    public void Nested_traffic_areas_under_railway_and_square_preserve_parent_feature_and_layer_without_bleeding_into_road_or_sidewalk()
    {
        string path = Path.Combine(tempRoot, $"{Tile}_nested_tran.gml");
        WriteGml(path, $@"
  <core:cityObjectMember>
    <tran:Road gml:id=""road-1"">
      <tran:trafficArea>
        <tran:TrafficArea gml:id=""road-walk"">
          <tran:function>2000</tran:function>
          <tran:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember>{PolygonXml("p-rw", 0, 0, 10, 3, 0)}</gml:surfaceMember></gml:MultiSurface></tran:lod2MultiSurface>
        </tran:TrafficArea>
      </tran:trafficArea>
      <tran:trafficArea>
        <tran:TrafficArea gml:id=""road-lane"">
          <tran:function>1000</tran:function>
          <tran:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember>{PolygonXml("p-rl", 0, 3, 10, 10, 0)}</gml:surfaceMember></gml:MultiSurface></tran:lod2MultiSurface>
        </tran:TrafficArea>
      </tran:trafficArea>
    </tran:Road>
  </core:cityObjectMember>
  <core:cityObjectMember>
    <tran:Railway gml:id=""rwy-1"">
      <gml:name>Chuo Line</gml:name>
      <tran:lod1MultiSurface><gml:MultiSurface><gml:surfaceMember>{PolygonXml("p-rwy-lod1", 0, 20, 40, 30, 5)}</gml:surfaceMember></gml:MultiSurface></tran:lod1MultiSurface>
      <tran:trafficArea>
        <tran:TrafficArea gml:id=""rwy-platform-ped"">
          <tran:function>2000</tran:function>
          <tran:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember>{PolygonXml("p-rwy-ta", 0, 20, 20, 26, 5)}</gml:surfaceMember></gml:MultiSurface></tran:lod2MultiSurface>
        </tran:TrafficArea>
      </tran:trafficArea>
      <tran:auxiliaryTrafficArea>
        <tran:AuxiliaryTrafficArea gml:id=""rwy-ballast"">
          <tran:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember>{PolygonXml("p-rwy-ata", 20, 20, 40, 26, 5)}</gml:surfaceMember></gml:MultiSurface></tran:lod2MultiSurface>
        </tran:AuxiliaryTrafficArea>
      </tran:auxiliaryTrafficArea>
    </tran:Railway>
  </core:cityObjectMember>
  <core:cityObjectMember>
    <tran:Square gml:id=""squr-1"">
      <gml:name>Station Plaza</gml:name>
      <tran:trafficArea>
        <tran:TrafficArea gml:id=""squr-ped"">
          <tran:function>2000</tran:function>
          <tran:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember>{PolygonWithHoleXml("p-squr-ta", 0, 40, 20, 60, 6, 46, 14, 54, 1.5)}</gml:surfaceMember></gml:MultiSurface></tran:lod2MultiSurface>
        </tran:TrafficArea>
      </tran:trafficArea>
      <tran:auxiliaryTrafficArea>
        <tran:AuxiliaryTrafficArea gml:id=""squr-curb"">
          <tran:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember>{VerticalWallXml("p-squr-wall", 0, 40, 20, 40, 1.5, 2.0)}</gml:surfaceMember></gml:MultiSurface></tran:lod2MultiSurface>
        </tran:AuxiliaryTrafficArea>
      </tran:auxiliaryTrafficArea>
    </tran:Square>
  </core:cityObjectMember>");

        PlateauCityModel model = new CityGmlParser().ParseFile(path);

        Assert.Empty(model.RejectedFeatureTypes);
        // Road and Sidewalk keep their exact original behavior and never capture railway/square children.
        Assert.Equal(new[] { "road-lane" }, model.Features.Where(f => f.FeatureType == PlateauFeatureType.Road).Select(f => f.Id).ToArray());
        Assert.Equal(new[] { "road-1:sidewalk" }, model.Features.Where(f => f.FeatureType == PlateauFeatureType.Sidewalk).Select(f => f.Id).ToArray());

        // Railway preserves parent ID, layer, and picks LOD2 over LOD1 (2 LOD2 surfaces, not 3).
        PlateauContextFeature railway = Assert.Single(model.Features, f => f.FeatureType == PlateauFeatureType.Railway);
        Assert.Equal("rwy-1", railway.Id);
        Assert.Equal("Chuo Line", railway.Name);
        Assert.Equal(2, railway.HighestLod);
        Assert.Equal(2, railway.GeometrySurfaces.Count);
        Assert.DoesNotContain(railway.GeometrySurfaces, s => s.SurfaceId == "p-rwy-lod1");

        // Square preserves parent ID, layer, hole, and vertical curb surface in detailed GeometrySurfaces.
        PlateauContextFeature square = Assert.Single(model.Features, f => f.FeatureType == PlateauFeatureType.Square);
        Assert.Equal("squr-1", square.Id);
        Assert.Equal("Station Plaza", square.Name);
        Assert.Single(square.InteriorRings);
        Assert.Equal(2, square.GeometrySurfaces.Count);

        // Both Lightweight and Detailed plans build cleanly without duplicating surfaces.
        var builder = new ContextGeometryBuilder(Transformer());
        ContextImportPlan light = builder.BuildPlan(model, IdentityReference(), PlateauGeometryImportMode.LightweightExtrusion);
        ContextShapePlan lightSquare = Assert.Single(light.Shapes, s => s.FeatureType == PlateauFeatureType.Square);
        Assert.Single(lightSquare.InteriorFootprintRingsFeet);

        ContextImportPlan detailed = builder.BuildPlan(model, IdentityReference(), PlateauGeometryImportMode.DetailedDirectShape);
        ContextShapePlan detailedRwy = Assert.Single(detailed.Shapes, s => s.FeatureType == PlateauFeatureType.Railway);
        Assert.Equal(2, detailedRwy.SurfaceCount);
        ContextShapePlan detailedSquare = Assert.Single(detailed.Shapes, s => s.FeatureType == PlateauFeatureType.Square);
        Assert.Equal(2, detailedSquare.SurfaceCount);
    }

    [Fact]
    public void WaterBody_keeps_water_surfaces_boundaries_holes_polygon_patches_and_distinct_levels()
    {
        string path = Path.Combine(tempRoot, $"{Tile}_wtr_6697_op.gml");
        WriteGml(path, $@"
  <core:cityObjectMember>
    <wtr:WaterBody gml:id=""wtr-bounded"">
      <gml:name>Canal Reach</gml:name>
      <wtr:boundedBy>
        <wtr:WaterSurface gml:id=""ws-1"">
          <wtr:lod2Surface>
            <gml:Surface>
              <gml:patches>
                <gml:PolygonPatch>
                  <gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{RectPos(0, 0, 30, 20, 5.0)}</gml:posList></gml:LinearRing></gml:exterior>
                  <gml:interior><gml:LinearRing><gml:posList srsDimension=""3"">{RectPos(10, 5, 16, 11, 5.0)}</gml:posList></gml:LinearRing></gml:interior>
                </gml:PolygonPatch>
              </gml:patches>
            </gml:Surface>
          </wtr:lod2Surface>
        </wtr:WaterSurface>
      </wtr:boundedBy>
      <wtr:boundedBy>
        <wtr:WaterGroundSurface gml:id=""wgs-1"">
          <wtr:lod2Surface>{PolygonXml("p-bed", 0, 0, 30, 20, 2.0)}</wtr:lod2Surface>
        </wtr:WaterGroundSurface>
      </wtr:boundedBy>
      <wtr:boundedBy>
        <wtr:WaterClosureSurface gml:id=""wcs-1"">
          <wtr:lod2Surface>{VerticalWallXml("p-close", 0, 0, 30, 0, 2.0, 5.0)}</wtr:lod2Surface>
        </wtr:WaterClosureSurface>
      </wtr:boundedBy>
    </wtr:WaterBody>
  </core:cityObjectMember>
  <core:cityObjectMember>
    <wtr:WaterBody gml:id=""wtr-stepped"">
      <gml:name>Stepped Weir</gml:name>
      <wtr:lod1MultiSurface>
        <gml:MultiSurface>
          <gml:surfaceMember>{PolygonXml("p-upper", 50, 0, 70, 20, 10.0)}</gml:surfaceMember>
          <gml:surfaceMember>{PolygonXml("p-mid", 70, 0, 90, 20, 9.6)}</gml:surfaceMember>
          <gml:surfaceMember>{PolygonXml("p-lower", 90, 0, 110, 20, 4.0)}</gml:surfaceMember>
        </gml:MultiSurface>
      </wtr:lod1MultiSurface>
    </wtr:WaterBody>
  </core:cityObjectMember>");

        PlateauCityModel model = new CityGmlParser().ParseFile(path);

        Assert.Empty(model.RejectedFeatureTypes);

        // Bounded water body preserves WaterSurface, WaterGroundSurface, WaterClosureSurface, island hole, and depth (2..5 m).
        PlateauContextFeature bounded = Assert.Single(model.Features, f => f.Id == "wtr-bounded");
        Assert.Equal(PlateauFeatureType.WaterBody, bounded.FeatureType);
        Assert.Single(bounded.InteriorRings);
        Assert.Equal(3, bounded.GeometrySurfaces.Count);
        Assert.Contains(bounded.GeometrySurfaces, s => s.SemanticSurfaceType == "WaterSurface" && s.InteriorRings.Count == 1);
        Assert.Contains(bounded.GeometrySurfaces, s => s.SemanticSurfaceType == "WaterGroundSurface");
        Assert.Contains(bounded.GeometrySurfaces, s => s.SemanticSurfaceType == "WaterClosureSurface");

        // Stepped water body keeps all 3 distinct levels (including 0.4 m step) with disjoint GeometrySurfaces (no duplication).
        PlateauContextFeature[] stepped = model.Features.Where(f => f.Id.StartsWith("wtr-stepped", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, stepped.Length);
        Assert.Equal(3, stepped.Sum(f => f.GeometrySurfaces.Count));
        Assert.Equal(new[] { 4.0, 9.6, 10.0 }, stepped.Select(f => f.ExteriorRing.First().Z).OrderBy(z => z).ToArray());

        // Lightweight plan: bounded water uses actual depth (base=2m, height=3m) with hole; stepped water keeps 3 distinct base elevations.
        var builder = new ContextGeometryBuilder(Transformer());
        ContextImportPlan light = builder.BuildPlan(model, IdentityReference(), PlateauGeometryImportMode.LightweightExtrusion);
        ContextShapePlan lightBounded = Assert.Single(light.Shapes, s => s.SourceFeatureId == "wtr-bounded");
        Assert.Single(lightBounded.InteriorFootprintRingsFeet);
        Assert.Equal(2.0 * MetersToFeet, lightBounded.BaseElevationFeet, 4);
        Assert.Equal(3.0 * MetersToFeet, lightBounded.HeightFeet, 4);

        double[] steppedBasesMeters = light.Shapes
            .Where(s => s.SourceFeatureId.StartsWith("wtr-stepped", StringComparison.Ordinal))
            .Select(s => s.BaseElevationFeet * 0.3048d)
            .OrderBy(z => z)
            .ToArray();
        Assert.Equal(3, steppedBasesMeters.Length);
        Assert.Equal(4.0, steppedBasesMeters[0], 3);
        Assert.Equal(9.6, steppedBasesMeters[1], 3);
        Assert.Equal(10.0, steppedBasesMeters[2], 3);

        // Detailed plan: all 6 surfaces across both water bodies are triangulated with zero duplication.
        ContextImportPlan detailed = builder.BuildPlan(model, IdentityReference(), PlateauGeometryImportMode.DetailedDirectShape);
        Assert.Equal(6, detailed.PreparedSurfaceCount);
        Assert.Equal(3, Assert.Single(detailed.Shapes, s => s.SourceFeatureId == "wtr-bounded").SurfaceCount);
    }

    [Fact]
    public void CityFurniture_uses_available_measured_surfaces_ignores_implicit_templates_and_never_fabricates_blocks()
    {
        string path = Path.Combine(tempRoot, $"{Tile}_frn_6697_op.gml");
        WriteGml(path, $@"
  <core:cityObjectMember>
    <frn:CityFurniture gml:id=""frn-shelter"">
      <gml:name>Bus Shelter</gml:name>
      <frn:lod1Geometry>
        <gml:Solid>
          <gml:exterior>
            <gml:CompositeSurface>
              <gml:surfaceMember>{PolygonXml("fs-bot", 10, 10, 14, 12, 1.0)}</gml:surfaceMember>
              <gml:surfaceMember>{PolygonXml("fs-top", 10, 10, 14, 12, 3.6)}</gml:surfaceMember>
              <gml:surfaceMember>{VerticalWallXml("fs-w1", 10, 10, 14, 10, 1.0, 3.6)}</gml:surfaceMember>
              <gml:surfaceMember>{VerticalWallXml("fs-w2", 14, 10, 14, 12, 1.0, 3.6)}</gml:surfaceMember>
              <gml:surfaceMember>{VerticalWallXml("fs-w3", 14, 12, 10, 12, 1.0, 3.6)}</gml:surfaceMember>
              <gml:surfaceMember>{VerticalWallXml("fs-w4", 10, 12, 10, 10, 1.0, 3.6)}</gml:surfaceMember>
            </gml:CompositeSurface>
          </gml:exterior>
        </gml:Solid>
      </frn:lod1Geometry>
      <frn:lod2ImplicitRepresentation>
        <core:ImplicitGeometry>
          <core:referencePoint><gml:Point><gml:pos>12 11 1</gml:pos></gml:Point></core:referencePoint>
          <core:relativeGMLGeometry>
            <gml:MultiSurface><gml:surfaceMember>{PolygonXml("implicit-template", 0, 0, 1, 1, 0)}</gml:surfaceMember></gml:MultiSurface>
          </core:relativeGMLGeometry>
        </core:ImplicitGeometry>
      </frn:lod2ImplicitRepresentation>
    </frn:CityFurniture>
  </core:cityObjectMember>
  <core:cityObjectMember>
    <frn:CityFurniture gml:id=""frn-sign-vertical"">
      <gml:name>Vertical Sign</gml:name>
      <frn:lod2Geometry>
        <gml:MultiSurface>
          <gml:surfaceMember>{VerticalWallXml("sign-face", 20, 10, 22, 10, 1.0, 3.0)}</gml:surfaceMember>
        </gml:MultiSurface>
      </frn:lod2Geometry>
    </frn:CityFurniture>
  </core:cityObjectMember>
  <core:cityObjectMember>
    <frn:CityFurniture gml:id=""frn-implicit-only"">
      <gml:name>Implicit Lamp</gml:name>
      <frn:lod1ImplicitRepresentation>
        <core:ImplicitGeometry>
          <core:referencePoint><gml:Point><gml:pos>30 10 0</gml:pos></gml:Point></core:referencePoint>
          <core:relativeGMLGeometry>
            <gml:MultiSurface><gml:surfaceMember>{PolygonXml("implicit-only-poly", 0, 0, 1, 1, 0)}</gml:surfaceMember></gml:MultiSurface>
          </core:relativeGMLGeometry>
        </core:ImplicitGeometry>
      </frn:lod1ImplicitRepresentation>
    </frn:CityFurniture>
  </core:cityObjectMember>
  <core:cityObjectMember>
    <frn:CityFurniture gml:id=""frn-point-only"">
      <frn:lod1Geometry><gml:Point><gml:pos>40 10 0</gml:pos></gml:Point></frn:lod1Geometry>
    </frn:CityFurniture>
  </core:cityObjectMember>");

        PlateauCityModel model = new CityGmlParser().ParseFile(path);

        // Implicit-only and point-only furniture are rejected, never fabricated or placed at (0,0,0).
        Assert.Contains(PlateauFeatureType.CityFurniture, model.RejectedFeatureTypes);
        Assert.Equal(new[] { "frn-shelter", "frn-sign-vertical" }, model.Features.Select(f => f.Id).ToArray());

        // Shelter used explicit measured lod1Geometry (6 faces), ignoring lod2ImplicitRepresentation.
        PlateauContextFeature shelter = model.Features.Single(f => f.Id == "frn-shelter");
        Assert.Equal(1, shelter.HighestLod);
        Assert.Equal(6, shelter.GeometrySurfaces.Count);
        Assert.DoesNotContain(shelter.GeometrySurfaces, s => s.SurfaceId == "implicit-template");

        // Detailed mode builds both the 3D shelter and the vertical sign.
        var builder = new ContextGeometryBuilder(Transformer());
        ContextImportPlan detailed = builder.BuildPlan(model, IdentityReference(), PlateauGeometryImportMode.DetailedDirectShape);
        Assert.Equal(new[] { "frn-shelter", "frn-sign-vertical" }, detailed.Shapes.Select(s => s.SourceFeatureId).ToArray());
        Assert.Contains((Tile, PlateauFeatureType.CityFurniture), detailed.SkippedFeatures); // from rejected implicit/point features

        // Lightweight mode builds the shelter with its exact measured height (2.6 m, base 1.0 m), skips vertical-only sign without fabricating a block.
        ContextImportPlan light = builder.BuildPlan(model, IdentityReference(), PlateauGeometryImportMode.LightweightExtrusion);
        ContextShapePlan lightShelter = Assert.Single(light.Shapes);
        Assert.Equal("frn-shelter", lightShelter.SourceFeatureId);
        Assert.Equal(1.0 * MetersToFeet, lightShelter.BaseElevationFeet, 4);
        Assert.Equal(2.6 * MetersToFeet, lightShelter.HeightFeet, 4);
        Assert.Contains((Tile, PlateauFeatureType.CityFurniture), light.SkippedFeatures);
        Assert.Contains(light.WarningMessages, w => w.Contains("frn-sign-vertical") || w.Contains("Vertical Sign"));
    }

    [Fact]
    public void Missing_geometry_and_partial_replacement_preserve_prior_shapes_while_complete_themes_refresh()
    {
        string pkg = CreateSubdir("partial-replace");
        ProjectedCoordinate c = TileCenter(Tile);

        // Building is complete; Railway has 1 valid + 1 missing-geometry (lod0Network only) feature.
        WriteGml(Path.Combine(pkg, "udx", "bldg", $"{Tile}_bldg_6697_op.gml"),
            BuildingXml("bldg-ok", c.Easting - 5, c.Northing - 5, c.Easting + 5, c.Northing + 5, 0, 12));
        WriteGml(Path.Combine(pkg, "udx", "rwy", $"{Tile}_rwy_6697_op.gml"), $@"
  {RailwayXml("rwy-ok", c.Easting - 20, c.Northing - 4, c.Easting + 20, c.Northing + 4, 2.0)}
  <core:cityObjectMember>
    <tran:Railway gml:id=""rwy-missing-geom"">
      <tran:lod0Network><gml:LineString><gml:posList srsDimension=""3"">{c.Easting} {c.Northing} 0 {c.Easting + 10} {c.Northing} 0</gml:posList></gml:LineString></tran:lod0Network>
    </tran:Railway>
  </core:cityObjectMember>");

        PlateauLocalImportChoices choices = ParseChoices(PlateauGeometryImportMode.LightweightExtrusion, "Building", "Railway");
        ContextImportPlan plan = PlateauImportTilesHandler.PlanLocalImport(
            pkg, new[] { Tile }, choices, IdentityReference(), Transformer(), null);

        Assert.Contains((Tile, PlateauFeatureType.Railway), plan.SkippedFeatures);
        Assert.DoesNotContain((Tile, PlateauFeatureType.Building), plan.SkippedFeatures);

        // Clay cell planner: Building scope is complete (can refresh), Railway scope is incomplete (must keep earlier shapes).
        PlateauClayCellPlan cells = PlateauClayCellPlanner.Plan(plan, ClayFixtures.Tolerance);
        PlateauClayScope buildingScope = Assert.Single(cells.Scopes, s => s.FeatureType == PlateauFeatureType.Building);
        PlateauClayScope railwayScope = Assert.Single(cells.Scopes, s => s.FeatureType == PlateauFeatureType.Railway);
        Assert.True(buildingScope.IsComplete);
        Assert.False(railwayScope.IsComplete);

        // Per-feature replacement ledger: Building supersedes old building; Railway keeps old railway intact.
        PlateauReplacementLedger ledger = PlateauContextImporter.PlanLedger(plan);
        foreach (ContextShapePlan shape in plan.Shapes)
        {
            ledger.Built(PlateauContextImporter.PartitionOf(shape), string.Empty);
        }

        var existing = new (long ElementId, PlateauImportedElementMetadata Metadata)[]
        {
            (101, new PlateauImportedElementMetadata { TileId = Tile, FeatureType = PlateauFeatureType.Building, SourceFeatureId = "old-bldg" }),
            (202, new PlateauImportedElementMetadata { TileId = Tile, FeatureType = PlateauFeatureType.Railway, SourceFeatureId = "old-rwy" }),
            (303, new PlateauImportedElementMetadata { TileId = Tile, FeatureType = PlateauFeatureType.WaterBody, SourceFeatureId = "old-wtr" }),
        };

        PlateauReplacementDecision decision = PlateauReplacementPolicy.Decide(
            PlateauContextImporter.ClassifyExisting(existing, ledger), ledger);
        Assert.Equal(new long[] { 101 }, decision.SupersededElementIds);
    }

    [Fact]
    public void Parent_mesh_fallback_clips_railway_water_and_square_and_assigns_city_furniture_whole()
    {
        string pkg = CreateSubdir("parent-fallback");
        ProjectedCoordinate c36 = TileCenter(Tile);
        ProjectedCoordinate c37 = TileCenter(SiblingTile);

        double minX = Math.Min(c36.Easting, c37.Easting) - 100;
        double maxX = Math.Max(c36.Easting, c37.Easting) + 100;
        double minY = Math.Min(c36.Northing, c37.Northing) - 100;
        double maxY = Math.Max(c36.Northing, c37.Northing) + 100;

        // 6-digit parent files spanning both 53394536 and 53394537.
        WriteGml(Path.Combine(pkg, "udx", "rwy", $"{ParentTile}_rwy_6697_op.gml"),
            RailwayXml("rwy-corridor", minX, minY, maxX, maxY, 2.0));
        WriteGml(Path.Combine(pkg, "udx", "wtr", $"{ParentTile}_wtr_6697_op.gml"),
            WaterBodySurfaceXml("wtr-river", minX, minY, maxX, maxY, 1.0));
        WriteGml(Path.Combine(pkg, "udx", "squr", $"{ParentTile}_squr_6697_op.gml"),
            SquareXml("squr-plaza", minX, minY, maxX, maxY, 3.0));
        WriteGml(Path.Combine(pkg, "udx", "frn", $"{ParentTile}_frn_6697_op.gml"),
            CityFurnitureSolidXml("frn-in-36", c36.Easting - 1, c36.Northing - 1, c36.Easting + 1, c36.Northing + 1, 0.0, 2.0)
            + CityFurnitureSolidXml("frn-in-37", c37.Easting - 1, c37.Northing - 1, c37.Easting + 1, c37.Northing + 1, 0.0, 2.0));

        PlateauLocalImportChoices choices = ParseChoices(
            PlateauGeometryImportMode.LightweightExtrusion, "Railway", "WaterBody", "Square", "CityFurniture");
        ContextImportPlan plan = PlateauImportTilesHandler.PlanLocalImport(
            pkg, new[] { Tile }, choices, IdentityReference(), Transformer(), null);

        Assert.False(plan.IncompleteScan);
        Assert.All(plan.Shapes, shape => Assert.Equal(Tile, shape.TileId));
        Assert.Single(plan.Shapes, s => s.FeatureType == PlateauFeatureType.Railway);
        Assert.Single(plan.Shapes, s => s.FeatureType == PlateauFeatureType.WaterBody);
        Assert.Single(plan.Shapes, s => s.FeatureType == PlateauFeatureType.Square);
        ContextShapePlan onlyFurniture = Assert.Single(plan.Shapes, s => s.FeatureType == PlateauFeatureType.CityFurniture);
        Assert.Equal("frn-in-36", onlyFurniture.SourceFeatureId);
    }

    [Fact]
    public void Valid_empty_selection_is_distinguished_from_a_failed_read_and_unusable_geometry()
    {
        // 1) Valid empty selection: folder has buildings, no railway files at all.
        string emptyPkg = CreateSubdir("valid-empty");
        ProjectedCoordinate c = TileCenter(Tile);
        WriteGml(Path.Combine(emptyPkg, "udx", "bldg", $"{Tile}_bldg_6697_op.gml"),
            BuildingXml("bldg-1", c.Easting - 5, c.Northing - 5, c.Easting + 5, c.Northing + 5, 0, 10));

        ContextImportPlan emptyPlan = PlateauImportTilesHandler.PlanLocalImport(
            emptyPkg, new[] { Tile }, ParseChoices(PlateauGeometryImportMode.LightweightExtrusion, "Railway"),
            IdentityReference(), Transformer(), null);

        Assert.Empty(emptyPlan.Shapes);
        Assert.Empty(emptyPlan.UnreadableFilePaths);
        Assert.Empty(emptyPlan.SkippedFeatures);
        Assert.Equal(PlateauEmptyPlanKind.ValidEmpty, PlateauImportCoordinator.ClassifyEmptyPlan(emptyPlan));
        PlateauImportResult emptyResult = PlateauImportCoordinator.HandleEmptyPlan(emptyPlan, existingState: null);
        Assert.Equal(0, emptyResult.ImportedElementCount);
        Assert.Empty(emptyResult.ImportedTileIds);
        Assert.Contains("not modified", emptyResult.SummaryMessage, StringComparison.OrdinalIgnoreCase);

        // 2) Valid empty CityGML file (parses cleanly, 0 features, 0 rejected).
        string validBlankPkg = CreateSubdir("valid-blank-gml");
        WriteGml(Path.Combine(validBlankPkg, "udx", "rwy", $"{Tile}_rwy_6697_op.gml"), string.Empty);

        ContextImportPlan blankPlan = PlateauImportTilesHandler.PlanLocalImport(
            validBlankPkg, new[] { Tile }, ParseChoices(PlateauGeometryImportMode.LightweightExtrusion, "Railway"),
            IdentityReference(), Transformer(), null);

        Assert.Empty(blankPlan.Shapes);
        Assert.Empty(blankPlan.UnreadableFilePaths);
        Assert.Equal(PlateauEmptyPlanKind.ValidEmpty, PlateauImportCoordinator.ClassifyEmptyPlan(blankPlan));

        // 3) Failed read: corrupt XML file in udx/rwy.
        string corruptPkg = CreateSubdir("failed-read-corrupt");
        WriteRaw(Path.Combine(corruptPkg, "udx", "rwy", $"{Tile}_rwy_6697_op.gml"), "<not-valid-xml");

        ContextImportPlan corruptPlan = PlateauImportTilesHandler.PlanLocalImport(
            corruptPkg, new[] { Tile }, ParseChoices(PlateauGeometryImportMode.LightweightExtrusion, "Railway"),
            IdentityReference(), Transformer(), null);

        Assert.Empty(corruptPlan.Shapes);
        Assert.NotEmpty(corruptPlan.UnreadableFilePaths);
        Assert.Equal(PlateauEmptyPlanKind.FailedRead, PlateauImportCoordinator.ClassifyEmptyPlan(corruptPlan));
        InvalidOperationException readError = Assert.Throws<InvalidOperationException>(() =>
            PlateauImportCoordinator.HandleEmptyPlan(corruptPlan, existingState: null));
        Assert.Contains("read", readError.Message, StringComparison.OrdinalIgnoreCase);

        // 4) Failed read: CityGML file whose only feature has missing/unusable geometry (curves only).
        string missingGeomPkg = CreateSubdir("failed-read-missing-geom");
        WriteGml(Path.Combine(missingGeomPkg, "udx", "wtr", $"{Tile}_wtr_6697_op.gml"), $@"
  <core:cityObjectMember>
    <wtr:WaterBody gml:id=""wtr-curve-only"">
      <wtr:lod0MultiCurve><gml:MultiCurve><gml:curveMember><gml:LineString><gml:posList srsDimension=""3"">{c.Easting} {c.Northing} 0 {c.Easting + 10} {c.Northing} 0</gml:posList></gml:LineString></gml:curveMember></gml:MultiCurve></wtr:lod0MultiCurve>
    </wtr:WaterBody>
  </core:cityObjectMember>");

        ContextImportPlan missingGeomPlan = PlateauImportTilesHandler.PlanLocalImport(
            missingGeomPkg, new[] { Tile }, ParseChoices(PlateauGeometryImportMode.LightweightExtrusion, "WaterBody"),
            IdentityReference(), Transformer(), null);

        Assert.Empty(missingGeomPlan.Shapes);
        Assert.NotEmpty(missingGeomPlan.UnreadableFilePaths);
        Assert.Equal(PlateauEmptyPlanKind.FailedRead, PlateauImportCoordinator.ClassifyEmptyPlan(missingGeomPlan));
        Assert.Throws<InvalidOperationException>(() => PlateauImportCoordinator.HandleEmptyPlan(missingGeomPlan, existingState: null));

        // 5) Unusable geometry for Lightweight mode (vertical-only CityFurniture).
        string verticalFrnPkg = CreateSubdir("unusable-lightweight");
        WriteGml(Path.Combine(verticalFrnPkg, "udx", "frn", $"{Tile}_frn_6697_op.gml"), $@"
  <core:cityObjectMember>
    <frn:CityFurniture gml:id=""frn-wall"">
      <frn:lod2Geometry><gml:MultiSurface><gml:surfaceMember>{VerticalWallXml("fw", c.Easting, c.Northing, c.Easting + 2, c.Northing, 0, 2)}</gml:surfaceMember></gml:MultiSurface></frn:lod2Geometry>
    </frn:CityFurniture>
  </core:cityObjectMember>");

        ContextImportPlan verticalLightPlan = PlateauImportTilesHandler.PlanLocalImport(
            verticalFrnPkg, new[] { Tile }, ParseChoices(PlateauGeometryImportMode.LightweightExtrusion, "CityFurniture"),
            IdentityReference(), Transformer(), null);

        Assert.Empty(verticalLightPlan.Shapes);
        Assert.NotEmpty(verticalLightPlan.SkippedFeatures);
        Assert.Equal(PlateauEmptyPlanKind.UnusableGeometry, PlateauImportCoordinator.ClassifyEmptyPlan(verticalLightPlan));
        Assert.Throws<InvalidOperationException>(() => PlateauImportCoordinator.HandleEmptyPlan(verticalLightPlan, existingState: null));

        // Same file in Detailed mode succeeds!
        ContextImportPlan verticalDetailedPlan = PlateauImportTilesHandler.PlanLocalImport(
            verticalFrnPkg, new[] { Tile }, ParseChoices(PlateauGeometryImportMode.DetailedDirectShape, "CityFurniture"),
            IdentityReference(), Transformer(), null);
        Assert.Single(verticalDetailedPlan.Shapes);
        Assert.Empty(verticalDetailedPlan.SkippedFeatures);
    }

    [Fact]
    public void Nested_empty_child_surface_under_railway_square_or_water_body_marks_theme_rejected_and_preserves_prior_shapes()
    {
        string path = Path.Combine(tempRoot, $"{Tile}_partial_children.gml");
        WriteGml(path, $@"
  <core:cityObjectMember>
    <tran:Railway gml:id=""rwy-partial"">
      <tran:trafficArea>
        <tran:TrafficArea gml:id=""rwy-ta-ok"">
          <tran:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember>{PolygonXml("p1", 0, 0, 10, 4, 1)}</gml:surfaceMember></gml:MultiSurface></tran:lod2MultiSurface>
        </tran:TrafficArea>
      </tran:trafficArea>
      <tran:trafficArea>
        <tran:TrafficArea gml:id=""rwy-ta-empty"" />
      </tran:trafficArea>
    </tran:Railway>
  </core:cityObjectMember>
  <core:cityObjectMember>
    <tran:Square gml:id=""squr-partial"">
      <tran:trafficArea>
        <tran:TrafficArea gml:id=""squr-ta-ok"">
          <tran:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember>{PolygonXml("p2", 20, 0, 30, 10, 1)}</gml:surfaceMember></gml:MultiSurface></tran:lod2MultiSurface>
        </tran:TrafficArea>
      </tran:trafficArea>
      <tran:auxiliaryTrafficArea>
        <tran:AuxiliaryTrafficArea gml:id=""squr-ata-empty"" />
      </tran:auxiliaryTrafficArea>
    </tran:Square>
  </core:cityObjectMember>
  <core:cityObjectMember>
    <wtr:WaterBody gml:id=""wtr-partial"">
      <wtr:boundedBy>
        <wtr:WaterSurface gml:id=""ws-ok"">
          <wtr:lod2Surface>{PolygonXml("p3", 40, 0, 50, 10, 2)}</wtr:lod2Surface>
        </wtr:WaterSurface>
      </wtr:boundedBy>
      <wtr:boundedBy>
        <wtr:WaterGroundSurface gml:id=""wgs-empty"" />
      </wtr:boundedBy>
    </wtr:WaterBody>
  </core:cityObjectMember>");

        PlateauCityModel model = new CityGmlParser().ParseFile(path);

        Assert.Contains(PlateauFeatureType.Railway, model.RejectedFeatureTypes);
        Assert.Contains(PlateauFeatureType.Square, model.RejectedFeatureTypes);
        Assert.Contains(PlateauFeatureType.WaterBody, model.RejectedFeatureTypes);
        // Valid siblings still parse, while SkippedFeatures protects prior shapes during replacement.
        ContextImportPlan plan = new ContextGeometryBuilder(Transformer()).BuildPlan(model, IdentityReference());
        Assert.Contains((Tile, PlateauFeatureType.Railway), plan.SkippedFeatures);
        Assert.Contains((Tile, PlateauFeatureType.Square), plan.SkippedFeatures);
        Assert.Contains((Tile, PlateauFeatureType.WaterBody), plan.SkippedFeatures);
    }

    [Fact]
    public void Adjacent_water_levels_pair_with_their_own_riverbed_surfaces_and_unwrapped_water_surface_parses()
    {
        string path = Path.Combine(tempRoot, $"{Tile}_wtr_adjacent_beds.gml");
        WriteGml(path, $@"
  <core:cityObjectMember>
    <wtr:WaterBody gml:id=""wtr-canal-lock"">
      <wtr:boundedBy>
        <wtr:WaterSurface gml:id=""ws-upper"">
          <wtr:lod2Surface>{PolygonXml("p-ws-up", 0, 0, 20, 20, 10.0)}</wtr:lod2Surface>
        </wtr:WaterSurface>
      </wtr:boundedBy>
      <wtr:boundedBy>
        <wtr:WaterGroundSurface gml:id=""wgs-upper"">
          <wtr:lod2Surface>{PolygonXml("p-wgs-up", 0, 0, 20, 20, 7.0)}</wtr:lod2Surface>
        </wtr:WaterGroundSurface>
      </wtr:boundedBy>
      <wtr:boundedBy>
        <wtr:WaterSurface gml:id=""ws-lower"">
          <wtr:lod2Surface>{PolygonXml("p-ws-lo", 20, 0, 40, 20, 5.0)}</wtr:lod2Surface>
        </wtr:WaterSurface>
      </wtr:boundedBy>
      <wtr:boundedBy>
        <wtr:WaterGroundSurface gml:id=""wgs-lower"">
          <wtr:lod2Surface>{PolygonXml("p-wgs-lo", 20, 0, 40, 20, 3.0)}</wtr:lod2Surface>
        </wtr:WaterGroundSurface>
      </wtr:boundedBy>
    </wtr:WaterBody>
  </core:cityObjectMember>
  <core:cityObjectMember>
    <wtr:WaterSurface gml:id=""ws-unwrapped"">
      <wtr:lod2Surface>{PolygonXml("p-ws-free", 60, 0, 70, 10, 1.5)}</wtr:lod2Surface>
    </wtr:WaterSurface>
  </core:cityObjectMember>");

        PlateauCityModel model = new CityGmlParser().ParseFile(path);

        Assert.Empty(model.RejectedFeatureTypes);
        ContextImportPlan light = new ContextGeometryBuilder(Transformer()).BuildPlan(model, IdentityReference());
        ContextShapePlan[] lockParts = light.Shapes
            .Where(s => s.SourceFeatureId.StartsWith("wtr-canal-lock", StringComparison.Ordinal))
            .OrderBy(s => s.BaseElevationFeet)
            .ToArray();
        Assert.Equal(2, lockParts.Length);
        // Lower pool: bed 3.0 m -> surface 5.0 m (height 2.0 m)
        Assert.Equal(3.0 * MetersToFeet, lockParts[0].BaseElevationFeet, 4);
        Assert.Equal(2.0 * MetersToFeet, lockParts[0].HeightFeet, 4);
        // Upper pool: bed 7.0 m -> surface 10.0 m (height 3.0 m) — matched by XY overlap even though Z=7 is closer to 5 than 10!
        Assert.Equal(7.0 * MetersToFeet, lockParts[1].BaseElevationFeet, 4);
        Assert.Equal(3.0 * MetersToFeet, lockParts[1].HeightFeet, 4);

        // Unwrapped WaterSurface parses cleanly as WaterBody.
        ContextShapePlan freeSurface = Assert.Single(light.Shapes, s => s.SourceFeatureId == "ws-unwrapped");
        Assert.Equal(PlateauFeatureType.WaterBody, freeSurface.FeatureType);
    }

    [Fact]
    public void Dxf_import_and_ground_scan_remain_unaffected_by_new_theme_folders()
    {
        string pkg = CreateSubdir("dxf-ground-isolation");
        ProjectedCoordinate c = TileCenter(Tile);
        WriteGml(Path.Combine(pkg, "udx", "bldg", $"{Tile}_bldg_6697_op.gml"),
            BuildingXml("bldg-1", c.Easting - 5, c.Northing - 5, c.Easting + 5, c.Northing + 5, 0, 10));
        WriteGml(Path.Combine(pkg, "udx", "rwy", $"{Tile}_rwy_6697_op.gml"),
            RailwayXml("rwy-1", c.Easting - 20, c.Northing - 4, c.Easting + 20, c.Northing + 4, 2));
        WriteRaw(Path.Combine(pkg, "udx", "frn", $"{Tile}_frn_6697_op.gml"), "<corrupt-frn");
        PlateauP0CoverageAndGeometryTests.WriteDemGmlInTile(
            Path.Combine(pkg, "udx", "dem", $"{ParentTile}_dem_6697_op.gml"), Tile, elevationMeters: 15d);

        // DXF request omits featureTypes -> stays on legacy 6 themes, never scans rwy/frn.
        PlateauLocalImportChoices dxfChoices = PlateauLocalImportChoices.Parse(new JObject { ["mode"] = "dxf" });
        ContextImportPlan dxfPlan = PlateauImportTilesHandler.PlanLocalImport(
            pkg, new[] { Tile }, dxfChoices, IdentityReference(), Transformer(), null);
        Assert.False(dxfPlan.IncompleteScan);
        Assert.Equal(new[] { "bldg-1" }, dxfPlan.Shapes.Select(s => s.SourceFeatureId).ToArray());

        string dxfPath = Path.Combine(pkg, "out.dxf");
        PlateauContextDxfImporter.DxfBuildResult dxfResult = new PlateauContextDxfImporter().WriteModelDxf(dxfPlan, dxfPath);
        Assert.Equal(1, dxfResult.OutlineCount);
        Assert.Empty(dxfResult.Warnings);

        // Ground scan only touches dem, never rwy/frn.
        PlateauFolderScanResult groundScan = PlateauGroundImportHandler.ScanLocalGroundFolder(pkg, new[] { Tile });
        Assert.Empty(groundScan.WarningMessages);
        Assert.Equal(new[] { $"{ParentTile}_dem_6697_op.gml" }, groundScan.SupportedFilePaths.Select(Path.GetFileName).ToArray());
    }

    [Theory]
    [InlineData(PlateauGeometryImportMode.LightweightExtrusion)]
    [InlineData(PlateauGeometryImportMode.DetailedDirectShape)]
    public void Each_theme_reads_the_same_folders_whatever_other_themes_are_selected(PlateauGeometryImportMode mode)
    {
        string pkg = CreateSubdir("scope-mixed-" + mode);
        ProjectedCoordinate c = TileCenter(Tile);
        double x = c.Easting;
        double y = c.Northing;
        WriteGml(Path.Combine(pkg, "udx", "bldg", $"{Tile}_bldg_6697_op.gml"),
            BuildingXml("bldg-main", x - 40, y - 40, x - 30, y - 30, 1, 10));
        WriteGml(Path.Combine(pkg, "udx", "tran", $"{Tile}_tran_6697_op.gml"),
            RailwayXml("rwy-extra", x - 20, y - 20, x - 10, y - 10, 1));
        // A building inside a railway file must never become a Building shape: Building-only would then delete it.
        WriteGml(Path.Combine(pkg, "udx", "rwy", $"{Tile}_rwy_6697_op.gml"),
            RailwayXml("rwy-main", x, y, x + 10, y + 10, 1) + BuildingXml("bldg-extra", x + 20, y + 20, x + 30, y + 30, 1, 10));

        foreach (string[] combination in new[]
        {
            new[] { "Building" },
            new[] { "Railway" },
            new[] { "Building", "Railway" },
            new[] { "Road", "Railway" },
        })
        {
            ContextImportPlan plan = PlateauImportTilesHandler.PlanLocalImport(
                pkg, new[] { Tile }, ParseChoices(mode, combination), IdentityReference(), Transformer(), null);

            string label = string.Join("+", combination);
            Assert.False(plan.IncompleteScan, label);
            Assert.Empty(plan.SkippedFeatures);
            Assert.Equal(
                combination.Contains("Building") ? new[] { "bldg-main" } : Array.Empty<string>(),
                ShapeIds(plan, PlateauFeatureType.Building));
            Assert.Equal(
                combination.Contains("Railway") ? new[] { "rwy-extra", "rwy-main" } : Array.Empty<string>(),
                ShapeIds(plan, PlateauFeatureType.Railway));
        }
    }

    [Fact]
    public void Railway_and_square_stored_only_in_transport_files_are_found_when_chosen_alone()
    {
        string pkg = CreateSubdir("scope-transport");
        ProjectedCoordinate c36 = TileCenter(Tile);
        ProjectedCoordinate c37 = TileCenter(SiblingTile);
        double minX = Math.Min(c36.Easting, c37.Easting) - 100;
        double maxX = Math.Max(c36.Easting, c37.Easting) + 100;
        double minY = Math.Min(c36.Northing, c37.Northing) - 100;
        double maxY = Math.Max(c36.Northing, c37.Northing) + 100;

        // No rwy or squr folder: the exact mesh's transport file holds a railway, and the 6-digit
        // parent transport file holds a square that spans the selected mesh and its sibling.
        WriteGml(Path.Combine(pkg, "udx", "tran", $"{Tile}_tran_6697_op.gml"),
            RailwayXml("rwy-exact", c36.Easting - 20, c36.Northing - 4, c36.Easting + 20, c36.Northing + 4, 2.0));
        WriteGml(Path.Combine(pkg, "udx", "tran", $"{ParentTile}_tran_6697_op.gml"),
            SquareXml("squr-parent", minX, minY, maxX, maxY, 3.0));

        foreach (string[] combination in new[]
        {
            new[] { "Railway" },
            new[] { "Square" },
            new[] { "Railway", "Square" },
            new[] { "Road", "Railway", "Square" },
        })
        {
            ContextImportPlan plan = PlateauImportTilesHandler.PlanLocalImport(
                pkg, new[] { Tile }, ParseChoices(PlateauGeometryImportMode.LightweightExtrusion, combination), IdentityReference(), Transformer(), null);

            string label = string.Join("+", combination);
            Assert.False(plan.IncompleteScan, label);
            Assert.Empty(plan.SkippedFeatures);
            Assert.All(plan.Shapes, shape => Assert.Equal(Tile, shape.TileId));
            Assert.Equal(
                combination.Contains("Railway") ? new[] { "rwy-exact" } : Array.Empty<string>(),
                ShapeIds(plan, PlateauFeatureType.Railway));
            Assert.Equal(combination.Contains("Square") ? 1 : 0, plan.Shapes.Count(s => s.FeatureType == PlateauFeatureType.Square));
        }
    }

    [Theory]
    [InlineData("two-point-hole", PlateauGeometryImportMode.LightweightExtrusion)]
    [InlineData("two-point-hole", PlateauGeometryImportMode.DetailedDirectShape)]
    [InlineData("closed-two-point-hole", PlateauGeometryImportMode.LightweightExtrusion)]
    [InlineData("closed-two-point-hole", PlateauGeometryImportMode.DetailedDirectShape)]
    [InlineData("unresolved-member", PlateauGeometryImportMode.LightweightExtrusion)]
    [InlineData("unresolved-member", PlateauGeometryImportMode.DetailedDirectShape)]
    public void Damaged_or_unresolved_water_geometry_keeps_prior_water_while_good_layers_refresh(string damage, PlateauGeometryImportMode mode)
    {
        string pkg = CreateSubdir("water-" + damage + "-" + mode);
        ProjectedCoordinate c = TileCenter(Tile);
        string goodHole = LakeHolePos(c, 20.0);
        string lake = damage switch
        {
            "two-point-hole" => LakeXml(c, goodHole).Replace(goodHole, Pos(c.Easting - 10, c.Northing - 10, c.Easting - 10, c.Northing)),
            "closed-two-point-hole" => LakeXml(c, goodHole).Replace(goodHole, Pos(c.Easting - 10, c.Northing - 10, c.Easting - 10, c.Northing, c.Easting - 10, c.Northing - 10)),
            "unresolved-member" => LakeXml(c, goodHole).Replace(
                "</gml:MultiSurface>",
                "<gml:surfaceMember xmlns:xlink=\"http://www.w3.org/1999/xlink\" xlink:href=\"#lost\"/></gml:MultiSurface>"),
            _ => throw new ArgumentOutOfRangeException(nameof(damage)),
        };
        WriteGml(Path.Combine(pkg, "udx", "wtr", $"{Tile}_wtr_6697_op.gml"), lake);
        WriteGml(Path.Combine(pkg, "udx", "rwy", $"{Tile}_rwy_6697_op.gml"),
            RailwayXml("rwy-ok", c.Easting + 40, c.Northing - 4, c.Easting + 80, c.Northing + 4, 2.0));

        ContextImportPlan plan = PlateauImportTilesHandler.PlanLocalImport(
            pkg, new[] { Tile }, ParseChoices(mode, "Railway", "WaterBody"), IdentityReference(), Transformer(), null);

        Assert.Contains((Tile, PlateauFeatureType.WaterBody), plan.SkippedFeatures);
        Assert.DoesNotContain((Tile, PlateauFeatureType.Railway), plan.SkippedFeatures);
        Assert.Equal(new[] { "rwy-ok" }, ShapeIds(plan, PlateauFeatureType.Railway));
        Assert.Equal(new long[] { 202 }, SupersededAfterBuildingEveryShape(plan, _ => true));

        PlateauClayCellPlan cells = PlateauClayCellPlanner.Plan(plan, ClayFixtures.Tolerance);
        Assert.False(Assert.Single(cells.Scopes, s => s.FeatureType == PlateauFeatureType.WaterBody).IsComplete);
        Assert.True(Assert.Single(cells.Scopes, s => s.FeatureType == PlateauFeatureType.Railway).IsComplete);
    }

    [Fact]
    public void Water_hole_narrower_than_revit_tolerance_keeps_prior_water_in_clay_and_detailed_modes()
    {
        foreach (bool narrow in new[] { false, true })
        {
            string pkg = CreateSubdir(narrow ? "water-narrow-hole" : "water-good-hole");
            ProjectedCoordinate c = TileCenter(Tile);
            // A 0.2 mm wide hole parses and plans, but every one of its short edges is below Revit's short-curve tolerance.
            string hole = narrow
                ? Pos(c.Easting - 10, c.Northing - 10, c.Easting - 10, c.Northing, c.Easting - 9.9998, c.Northing, c.Easting - 9.9998, c.Northing - 10, c.Easting - 10, c.Northing - 10)
                : LakeHolePos(c, 20.0);
            WriteGml(Path.Combine(pkg, "udx", "wtr", $"{Tile}_wtr_6697_op.gml"), LakeXml(c, hole));
            WriteGml(Path.Combine(pkg, "udx", "rwy", $"{Tile}_rwy_6697_op.gml"),
                RailwayXml("rwy-ok", c.Easting + 40, c.Northing - 4, c.Easting + 80, c.Northing + 4, 2.0));
            long[] expected = narrow ? new long[] { 202 } : new long[] { 202, 303 };

            ContextImportPlan lightweight = PlateauImportTilesHandler.PlanLocalImport(
                pkg, new[] { Tile }, ParseChoices(PlateauGeometryImportMode.LightweightExtrusion, "Railway", "WaterBody"), IdentityReference(), Transformer(), null);
            Assert.Empty(lightweight.SkippedFeatures);
            Assert.Single(Assert.Single(lightweight.Shapes, s => s.FeatureType == PlateauFeatureType.WaterBody).InteriorFootprintRingsFeet);
            PlateauClayCellPlan cells = PlateauClayCellPlanner.Plan(lightweight, ClayFixtures.Tolerance);
            PlateauClayScope water = Assert.Single(cells.Scopes, s => s.FeatureType == PlateauFeatureType.WaterBody);
            Assert.Equal(!narrow, water.IsComplete);
            Assert.True(Assert.Single(cells.Scopes, s => s.FeatureType == PlateauFeatureType.Railway).IsComplete);
            Assert.Equal(!narrow, water.Cells.SelectMany(cell => cell.Members).Sum(member => member.Profile.InteriorRingsFeet.Count) == 1);

            ContextImportPlan detailed = PlateauImportTilesHandler.PlanLocalImport(
                pkg, new[] { Tile }, ParseChoices(PlateauGeometryImportMode.DetailedDirectShape, "Railway", "WaterBody"), IdentityReference(), Transformer(), null);
            Assert.Empty(detailed.SkippedFeatures);
            ContextShapePlan lake = Assert.Single(detailed.Shapes, s => s.FeatureType == PlateauFeatureType.WaterBody);
            Assert.Equal(narrow, PlateauContextImporter.HasFacesBelowTolerance(lake, ClayFixtures.Tolerance));
            Assert.False(PlateauContextImporter.HasFacesBelowTolerance(
                Assert.Single(detailed.Shapes, s => s.FeatureType == PlateauFeatureType.Railway), ClayFixtures.Tolerance));
            // The importer builds only shapes that pass the check, so a refused lake leaves its partition incomplete.
            Assert.Equal(expected, SupersededAfterBuildingEveryShape(
                detailed, shape => !PlateauContextImporter.HasFacesBelowTolerance(shape, ClayFixtures.Tolerance)));
        }
    }

    [Fact]
    public void Context_export_keeps_to_the_legacy_themes_even_when_a_new_theme_is_requested()
    {
        string pkg = CreateSubdir("export-legacy-only");
        ProjectedCoordinate c = TileCenter(Tile);
        WriteGml(Path.Combine(pkg, "udx", "bldg", $"{Tile}_bldg_6697_op.gml"),
            BuildingXml("bldg-1", c.Easting - 5, c.Northing - 5, c.Easting + 5, c.Northing + 5, 0, 12));
        WriteGml(Path.Combine(pkg, "udx", "tran", $"{Tile}_tran_6697_op.gml"),
            RailwayXml("rwy-in-tran", c.Easting - 20, c.Northing + 20, c.Easting + 20, c.Northing + 28, 2.0));
        var inputs = new PlateauExportRevitInputs(
            new RevitGeoSuite.RevitInterop.GeoPlacement.CurrentProjectStateSummary(), IdentityReference(), null!, null!, "Synthetic");
        PlateauContextExportExecutionContext Context(params string[] types) => PlateauExportContextSupport.BuildExecutionContext(
            PlateauExportContextSupport.ReadPayload(new JObject
            {
                ["folderPath"] = pkg,
                ["tileIds"] = new JArray(Tile),
                ["selectedFeatureTypes"] = new JArray(types.Cast<object>().ToArray()),
            }),
            inputs);

        foreach (string newTheme in new[] { "Railway", "Railways", "WaterBody", "Square", "CityFurniture" })
        {
            Assert.Throws<InvalidOperationException>(() => Context(newTheme));
        }

        foreach (string[] types in new[] { new[] { "Building", "Railway" }, Array.Empty<string>() })
        {
            PlateauContextExportExecutionContext export = Context(types);
            Assert.Equal(new[] { PlateauFeatureType.Building }, export.Request.SelectedFeatureTypes);
            PlateauOutlineDxfExportPackage dxf = export.Pipeline.BuildOutlineDxfExportPackage(export.Request, null, null, null, out _);
            Assert.NotEmpty(dxf.Features);
            Assert.All(dxf.Features, feature => Assert.Equal("PLATEAU_BUILDINGS", feature.Layer));
        }
    }

    private static string[] ShapeIds(ContextImportPlan plan, PlateauFeatureType type) =>
        plan.Shapes.Where(s => s.FeatureType == type).Select(s => s.SourceFeatureId).OrderBy(id => id, StringComparer.Ordinal).ToArray();

    /// <summary>Replays the per-feature ledger: <paramref name="built"/> shapes are created, the rest fail.</summary>
    private static long[] SupersededAfterBuildingEveryShape(ContextImportPlan plan, Func<ContextShapePlan, bool> built)
    {
        PlateauReplacementLedger ledger = PlateauContextImporter.PlanLedger(plan);
        foreach (ContextShapePlan shape in plan.Shapes.Where(built))
        {
            ledger.Built(PlateauContextImporter.PartitionOf(shape), string.Empty);
        }

        var existing = new (long ElementId, PlateauImportedElementMetadata Metadata)[]
        {
            (202, new PlateauImportedElementMetadata { TileId = Tile, FeatureType = PlateauFeatureType.Railway, SourceFeatureId = "old-rwy" }),
            (303, new PlateauImportedElementMetadata { TileId = Tile, FeatureType = PlateauFeatureType.WaterBody, SourceFeatureId = "old-wtr" }),
        };
        return PlateauReplacementPolicy.Decide(PlateauContextImporter.ClassifyExisting(existing, ledger), ledger)
            .SupersededElementIds.OrderBy(id => id).ToArray();
    }

    private static string Pos(params double[] xy)
    {
        var parts = new List<string>();
        for (int index = 0; index + 1 < xy.Length; index += 2)
        {
            parts.Add(string.Format(CultureInfo.InvariantCulture, "{0} {1} 1", xy[index], xy[index + 1]));
        }

        return string.Join(" ", parts);
    }

    private static string LakeHolePos(ProjectedCoordinate c, double size) =>
        Pos(c.Easting - 10, c.Northing - 10, c.Easting - 10, c.Northing - 10 + size, c.Easting - 10 + size, c.Northing - 10 + size, c.Easting - 10 + size, c.Northing - 10, c.Easting - 10, c.Northing - 10);

    private static string LakeXml(ProjectedCoordinate c, string holePos) =>
        WaterBodySurfaceXml("lake", c.Easting - 30, c.Northing - 30, c.Easting + 30, c.Northing + 30, 1).Replace(
            "</gml:exterior>",
            $"</gml:exterior><gml:interior><gml:LinearRing><gml:posList srsDimension=\"3\">{holePos}</gml:posList></gml:LinearRing></gml:interior>");

    private string CreateSubdir(string name)
    {
        string dir = Path.Combine(tempRoot, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static ICoordinateTransformer Transformer() => new CoordinateTransformer(new CrsRegistry());

    private static PlateauLocalImportChoices ParseChoices(PlateauGeometryImportMode mode, params string[] featureTypes) =>
        PlateauLocalImportChoices.Parse(new JObject
        {
            ["documentId"] = "doc-a",
            ["featureTypes"] = new JArray(featureTypes.Cast<object>().ToArray()),
            ["geometryMode"] = mode.ToString(),
        });

    private static PlateauImportReferenceContext IdentityReference() => new PlateauImportReferenceContext
    {
        ProjectCrs = new CrsReference { EpsgCode = 6677, NameSnapshot = "JGD2011 / Japan Plane Rectangular CS IX" },
        AnchorProjectedCoordinate = new ProjectedCoordinate(0d, 0d),
    };

    private static ProjectedCoordinate TileCenter(string tileId)
    {
        MeshBounds bounds = new JapanMeshCalculator().GetBounds(new MeshCode { Value = tileId });
        return Transformer().Project(
            new GeographicCoordinate((bounds.SouthLatitude + bounds.NorthLatitude) / 2d, (bounds.WestLongitude + bounds.EastLongitude) / 2d),
            new CrsReference { EpsgCode = 6677, NameSnapshot = "JGD2011 / Japan Plane Rectangular CS IX" });
    }

    private static void WriteRaw(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static void WriteGml(string path, string membersXml)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $@"<?xml version=""1.0"" encoding=""utf-8""?>
<core:CityModel xmlns:core=""{PlateauConstants.CoreNamespace.NamespaceName}""
                xmlns:gml=""{PlateauConstants.GmlNamespace.NamespaceName}""
                xmlns:bldg=""{PlateauConstants.BuildingNamespace.NamespaceName}""
                xmlns:tran=""{PlateauConstants.TransportationNamespace.NamespaceName}""
                xmlns:wtr=""http://www.opengis.net/citygml/waterbody/2.0""
                xmlns:frn=""http://www.opengis.net/citygml/cityfurniture/2.0""
                srsName=""{ProjectedSrs}"">
{membersXml}
</core:CityModel>");
    }

    private static string RectPos(double x0, double y0, double x1, double y1, double z) =>
        string.Format(CultureInfo.InvariantCulture, "{0} {1} {4} {2} {1} {4} {2} {3} {4} {0} {3} {4} {0} {1} {4}", x0, y0, x1, y1, z);

    private static string PolygonXml(string id, double x0, double y0, double x1, double y1, double z) =>
        $@"<gml:Polygon gml:id=""{id}""><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{RectPos(x0, y0, x1, y1, z)}</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon>";

    private static string PolygonWithHoleXml(string id, double x0, double y0, double x1, double y1, double hx0, double hy0, double hx1, double hy1, double z) =>
        $@"<gml:Polygon gml:id=""{id}""><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{RectPos(x0, y0, x1, y1, z)}</gml:posList></gml:LinearRing></gml:exterior><gml:interior><gml:LinearRing><gml:posList srsDimension=""3"">{RectPos(hx0, hy0, hx1, hy1, z)}</gml:posList></gml:LinearRing></gml:interior></gml:Polygon>";

    private static string VerticalWallXml(string id, double x0, double y0, double x1, double y1, double z0, double z1) =>
        string.Format(
            CultureInfo.InvariantCulture,
            @"<gml:Polygon gml:id=""{0}""><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{1} {2} {5} {3} {4} {5} {3} {4} {6} {1} {2} {6} {1} {2} {5}</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon>",
            id, x0, y0, x1, y1, z0, z1);

    private static string BuildingXml(string id, double x0, double y0, double x1, double y1, double z0, double z1) => $@"
  <core:cityObjectMember>
    <bldg:Building gml:id=""{id}""><gml:name>{id}</gml:name>
      <bldg:boundedBy><bldg:GroundSurface><bldg:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember>{PolygonXml(id + "-g", x0, y0, x1, y1, z0)}</gml:surfaceMember></gml:MultiSurface></bldg:lod2MultiSurface></bldg:GroundSurface></bldg:boundedBy>
      <bldg:boundedBy><bldg:RoofSurface><bldg:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember>{PolygonXml(id + "-r", x0, y0, x1, y1, z1)}</gml:surfaceMember></gml:MultiSurface></bldg:lod2MultiSurface></bldg:RoofSurface></bldg:boundedBy>
    </bldg:Building>
  </core:cityObjectMember>";

    private static string RailwayXml(string id, double x0, double y0, double x1, double y1, double z) => $@"
  <core:cityObjectMember>
    <tran:Railway gml:id=""{id}""><gml:name>{id}</gml:name>
      <tran:lod1MultiSurface><gml:MultiSurface><gml:surfaceMember>{PolygonXml(id + "-p", x0, y0, x1, y1, z)}</gml:surfaceMember></gml:MultiSurface></tran:lod1MultiSurface>
    </tran:Railway>
  </core:cityObjectMember>";

    private static string WaterBodySurfaceXml(string id, double x0, double y0, double x1, double y1, double z) => $@"
  <core:cityObjectMember>
    <wtr:WaterBody gml:id=""{id}""><gml:name>{id}</gml:name>
      <wtr:lod1MultiSurface><gml:MultiSurface><gml:surfaceMember>{PolygonXml(id + "-p", x0, y0, x1, y1, z)}</gml:surfaceMember></gml:MultiSurface></wtr:lod1MultiSurface>
    </wtr:WaterBody>
  </core:cityObjectMember>";

    private static string SquareXml(string id, double x0, double y0, double x1, double y1, double z) => $@"
  <core:cityObjectMember>
    <tran:Square gml:id=""{id}""><gml:name>{id}</gml:name>
      <tran:lod1MultiSurface><gml:MultiSurface><gml:surfaceMember>{PolygonXml(id + "-p", x0, y0, x1, y1, z)}</gml:surfaceMember></gml:MultiSurface></tran:lod1MultiSurface>
    </tran:Square>
  </core:cityObjectMember>";

    private static string CityFurnitureSolidXml(string id, double x0, double y0, double x1, double y1, double z0, double z1) => $@"
  <core:cityObjectMember>
    <frn:CityFurniture gml:id=""{id}""><gml:name>{id}</gml:name>
      <frn:lod1Geometry>
        <gml:Solid><gml:exterior><gml:CompositeSurface>
          <gml:surfaceMember>{PolygonXml(id + "-b", x0, y0, x1, y1, z0)}</gml:surfaceMember>
          <gml:surfaceMember>{PolygonXml(id + "-t", x0, y0, x1, y1, z1)}</gml:surfaceMember>
          <gml:surfaceMember>{VerticalWallXml(id + "-w1", x0, y0, x1, y0, z0, z1)}</gml:surfaceMember>
          <gml:surfaceMember>{VerticalWallXml(id + "-w2", x1, y0, x1, y1, z0, z1)}</gml:surfaceMember>
          <gml:surfaceMember>{VerticalWallXml(id + "-w3", x1, y1, x0, y1, z0, z1)}</gml:surfaceMember>
          <gml:surfaceMember>{VerticalWallXml(id + "-w4", x0, y1, x0, y0, z0, z1)}</gml:surfaceMember>
        </gml:CompositeSurface></gml:exterior></gml:Solid>
      </frn:lod1Geometry>
    </frn:CityFurniture>
  </core:cityObjectMember>";

    private sealed class StubSelectionHost : IPlateauSelectionContextHost<object>
    {
        private readonly string id;

        public StubSelectionHost(string id)
        {
            this.id = id;
        }

        public object Document { get; } = new object();

        public string Identify(object document) => id;

        public PlateauImportReferenceContext? ResolveReference(object document) => null;

        public ModelFootprintOverlayResult BuildFootprint(object document, PlateauImportReferenceContext reference) =>
            new ModelFootprintOverlayResult();
    }
}
