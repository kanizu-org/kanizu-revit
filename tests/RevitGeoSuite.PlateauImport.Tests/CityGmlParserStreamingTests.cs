using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml;
using RevitGeoSuite.Core.Plateau.Schema;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

[CollectionDefinition(nameof(CityGmlParserMemoryCollection), DisableParallelization = true)]
public sealed class CityGmlParserMemoryCollection
{
}

public sealed class CityGmlParserStreamingTests : IDisposable
{
    private const string ProjectedSrs = "urn:ogc:def:crs:EPSG::6677";
    private const string GeographicSrs = "http://www.opengis.net/def/crs/EPSG/0/6697";

    private readonly string directory = Path.Combine(Path.GetTempPath(), "citygml-stream-" + Guid.NewGuid().ToString("N"));

    public CityGmlParserStreamingTests()
    {
        Directory.CreateDirectory(directory);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Late_envelope_sets_the_geographic_frame_for_features_read_before_it()
    {
        // The face is 1e-5 degrees wide and 1 m high: a 45 degree slope in metres,
        // but near vertical if the degrees were read as metres.
        string path = Write(CityModel(
            rootSrs: null,
            Member(GeographicSlopedTrafficArea("slope", 35.0, 139.0)),
            Member(Building("b1", 0, 0, 10)),
            Member(@"<frn:CityFurniture gml:id=""late""><gml:boundedBy><gml:Envelope srsName="" "" /></gml:boundedBy></frn:CityFurniture>"),
            Member(@$"<frn:CityFurniture gml:id=""later""><gml:boundedBy><gml:Envelope srsName=""{GeographicSrs}"" /></gml:boundedBy></frn:CityFurniture>")));

        PlateauCityModel model = new CityGmlParser().ParseFile(path);

        Assert.Equal(6697, model.EpsgCode);
        Assert.Equal(GeographicSrs, model.SrsName);
        Assert.Equal(new[] { "b1", "slope" }, model.Features.Select(feature => feature.Id).ToArray());
    }

    [Fact]
    public void Without_a_geographic_frame_the_same_face_is_dropped_as_vertical()
    {
        string path = Write(CityModel(rootSrs: null, Member(GeographicSlopedTrafficArea("slope", 35.0, 139.0))));

        PlateauCityModel model = new CityGmlParser().ParseFile(path);

        Assert.Null(model.EpsgCode);
        Assert.Equal(string.Empty, model.SrsName);
        Assert.Empty(model.Features);
        Assert.Contains(PlateauFeatureType.Road, model.RejectedFeatureTypes);
    }

    [Fact]
    public void Root_spatial_reference_wins_over_an_earlier_envelope()
    {
        string path = Write(CityModel(
            rootSrs: ProjectedSrs,
            @$"<gml:boundedBy><gml:Envelope srsName=""{GeographicSrs}"" /></gml:boundedBy>",
            Member(Building("b1", 0, 0, 10))));

        PlateauCityModel model = new CityGmlParser().ParseFile(path);

        Assert.Equal(6677, model.EpsgCode);
        Assert.Equal("b1", Assert.Single(model.Features).Id);
    }

    [Fact]
    public void Unwrapped_root_feature_is_parsed_with_its_own_spatial_reference()
    {
        string path = Write($@"<?xml version=""1.0"" encoding=""utf-8""?>
<bldg:Building {Namespaces} srsName=""{ProjectedSrs}"" gml:id=""root-building"">
{BuildingBody(0, 0, 12)}
</bldg:Building>");

        PlateauCityModel model = new CityGmlParser().ParseFile(path);

        Assert.Equal(6677, model.EpsgCode);
        Assert.Equal("root-building", Assert.Single(model.Features).Id);
    }

    [Fact]
    public void Features_without_city_object_members_and_mixed_themes_keep_descriptor_order()
    {
        string path = Write(CityModel(
            rootSrs: ProjectedSrs,
            RoadWithChildren("road-a", 0),
            Building("b1", 0, 0, 10),
            IgnoredSection(200),
            StandaloneTrafficArea("ta-free", 300),
            RoadWithChildren("road-b", 100),
            BridgeWithPart("bridge", 400),
            Member(Building("b2", 50, 0, 10))));

        PlateauCityModel model = new CityGmlParser().ParseFile(path);

        Assert.Equal(
            new[]
            {
                "b1", "b2",
                "bridge-part",
                "road-a:sidewalk", "road-b:sidewalk",
                "road-a-carriageway", "ta-free", "road-b-carriageway"
            },
            model.Features.Select(feature => feature.Id).ToArray());
        Assert.Equal(
            new[]
            {
                PlateauFeatureType.Building, PlateauFeatureType.Building,
                PlateauFeatureType.Bridge,
                PlateauFeatureType.Sidewalk, PlateauFeatureType.Sidewalk,
                PlateauFeatureType.Road, PlateauFeatureType.Road, PlateauFeatureType.Road
            },
            model.Features.Select(feature => feature.FeatureType).ToArray());
        Assert.Empty(model.RejectedFeatureTypes);
    }

    [Fact]
    public void Malformed_xml_after_a_bad_coordinate_reports_the_xml_error()
    {
        string xml = CityModel(rootSrs: ProjectedSrs, Member(Building("bad", 0, 0, 10).Replace("10 0 0", "10 0 0x")));
        string path = Write(xml.Replace("</core:CityModel>", "<core:cityObjectMember></core:CityModel>"));

        Assert.Throws<XmlException>(() => new CityGmlParser().ParseFile(path));
        AssertFileIsReleased(path);
    }

    [Fact]
    public void Interrupted_file_fails_instead_of_returning_the_features_read_so_far()
    {
        string xml = CityModel(rootSrs: ProjectedSrs, Member(Building("b1", 0, 0, 10)), Member(Building("b2", 50, 0, 10)));
        string path = Write(xml.Substring(0, xml.IndexOf("gml:id=\"b2\"", StringComparison.Ordinal)));

        Assert.Throws<XmlException>(() => new CityGmlParser().ParseFile(path));
        AssertFileIsReleased(path);
    }

    [Fact]
    public void Coordinate_failures_surface_in_descriptor_order_not_document_order()
    {
        string path = Write(CityModel(
            rootSrs: ProjectedSrs,
            Member(StandaloneTrafficArea("ta-bad", 0).Replace("10 0 0", "10 0 1e")),
            Member(Building("b-bad", 0, 0, 10).Replace("10 0 0", "10 0 0x"))));

        FormatException failure = Assert.Throws<FormatException>(() => new CityGmlParser().ParseFile(path));

        Assert.Contains("invalid character", failure.Message, StringComparison.Ordinal);
        AssertFileIsReleased(path);
    }

    [Fact]
    public void Rejected_kinds_keep_descriptor_order_not_document_order()
    {
        // ContextGeometryBuilder emits its protection warnings in this order.
        string verticalOnly = @"<tran:TrafficArea gml:id=""wall""><tran:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList>0 0 0 10 0 0 10 0 5 0 0 5 0 0 0</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></tran:lod2MultiSurface></tran:TrafficArea>";
        string degenerateBuilding = Building("b-partial", 0, 0, 10).Replace(
            "</gml:MultiSurface>",
            "<gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList>0 0 0 1 1 0</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface>");
        string path = Write(CityModel(rootSrs: ProjectedSrs, Member(verticalOnly), Member(degenerateBuilding)));

        PlateauCityModel model = new CityGmlParser().ParseFile(path);

        Assert.Equal("b-partial", Assert.Single(model.Features).Id);
        Assert.Equal(new[] { PlateauFeatureType.Building, PlateauFeatureType.Road }, model.RejectedFeatureTypes.ToArray());
    }

    [Fact]
    public void Successful_parse_releases_the_file()
    {
        string path = Write(CityModel(rootSrs: null, Member(Building("b1", 0, 0, 10))));

        new CityGmlParser().ParseFile(path);

        AssertFileIsReleased(path);
    }

    [Collection(nameof(CityGmlParserMemoryCollection))]
    public sealed class Memory : IDisposable
    {
        private readonly string path = Path.Combine(Path.GetTempPath(), "citygml-stream-" + Guid.NewGuid().ToString("N") + ".gml");

        public void Dispose()
        {
            File.Delete(path);
        }

        [Fact]
        public void Peak_live_memory_tracks_the_output_not_the_document()
        {
            StringBuilder members = new StringBuilder();
            for (int index = 0; index < 400; index++)
            {
                members.Append(Member(Building("b" + index.ToString(CultureInfo.InvariantCulture), index * 20, 0, 10)));
                if (index == 200)
                {
                    members.Append(IgnoredSection(60_000));
                }
            }

            File.WriteAllText(path, CityModel(rootSrs: null, members.ToString(), @$"<gml:boundedBy><gml:Envelope srsName=""{ProjectedSrs}"" /></gml:boundedBy>"));
            long fileLength = new FileInfo(path).Length;
            Assert.True(fileLength > 8_000_000, $"fixture is only {fileLength} bytes");
            CityGmlParser parser = new CityGmlParser();
            parser.ParseFile(path);

            long before = LiveBytes();
            long peak = before;
            bool parsing = true;
            Thread sampler = new Thread(() =>
            {
                while (Volatile.Read(ref parsing))
                {
                    peak = Math.Max(peak, LiveBytes());
                    Thread.Sleep(2);
                }
            });
            sampler.Start();
            PlateauCityModel model = parser.ParseFile(path);
            Volatile.Write(ref parsing, false);
            sampler.Join();
            long retained = LiveBytes() - before;
            GC.KeepAlive(model);

            Assert.Equal(400, model.Features.Count);
            long transient = peak - before - retained;
            Assert.True(
                transient < fileLength / 4,
                $"peak live growth {peak - before} bytes, retained output {retained} bytes, file {fileLength} bytes");
        }

        private static long LiveBytes()
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
            return GC.GetTotalMemory(forceFullCollection: false);
        }
    }

    private static void AssertFileIsReleased(string path)
    {
        using FileStream exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(exclusive.Length > 0);
    }

    [Fact]
    public void Document_type_declaration_is_rejected_before_any_external_entity_is_read()
    {
        string secret = Path.Combine(directory, "secret.txt");
        File.WriteAllText(secret, "synthetic-secret");
        string xml = CityModel(rootSrs: ProjectedSrs, Member(@"<bldg:Building gml:id=""b1""><gml:name>&ext;</gml:name></bldg:Building>"))
            .Replace("<core:CityModel", $"<!DOCTYPE core:CityModel [<!ENTITY ext SYSTEM \"{new Uri(secret).AbsoluteUri}\">]>\n<core:CityModel");

        XmlException error = Assert.Throws<XmlException>(() => new CityGmlParser().ParseFile(Write(xml)));

        Assert.DoesNotContain("synthetic-secret", error.Message);
    }

    [Fact]
    public void Nested_entity_expansion_is_rejected()
    {
        string xml = @"<?xml version=""1.0""?>
<!DOCTYPE lolz [<!ENTITY lol ""lol""><!ENTITY lol2 ""&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;""><!ENTITY lol3 ""&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;"">]>
<lolz>&lol3;</lolz>";

        Assert.Throws<XmlException>(() => new CityGmlParser().ParseFile(Write(xml)));
    }

    [Fact]
    public void Cancelled_parse_stops_instead_of_returning_a_partial_model()
    {
        string path = Write(CityModel(ProjectedSrs, Member(Building("b1", 0, 0, 10)), Member(Building("b2", 20, 0, 10))));
        using CancellationTokenSource cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => new CityGmlParser().ParseFile(path, cancelled.Token));
    }

    [Fact]
    public void Coordinate_list_over_the_size_limit_fails_the_file()
    {
        // One million and one 3D points: past the per-list limit of three million numbers.
        StringBuilder posList = new StringBuilder();
        for (int i = 0; i < 1_000_001; i++)
        {
            posList.Append("0 0 0 ");
        }

        string polygon = $@"<gml:Polygon><gml:exterior><gml:LinearRing><gml:posList>{posList}</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon>";
        string building = $@"<bldg:Building gml:id=""huge""><bldg:lod0FootPrint><gml:MultiSurface><gml:surfaceMember>{polygon}</gml:surfaceMember></gml:MultiSurface></bldg:lod0FootPrint></bldg:Building>";
        string path = Write(CityModel(ProjectedSrs, Member(Building("b1", 0, 0, 10)), Member(building)));

        Assert.Throws<InvalidDataException>(() => new CityGmlParser().ParseFile(path));
    }

    [Fact]
    public void Comments_and_processing_instructions_do_not_change_the_parsed_features()
    {
        string plain = Write(CityModel(ProjectedSrs, Member(Building("b1", 0, 0, 10)), Member(Building("b2", 20, 0, 10))));
        string annotated = Write(CityModel(
            ProjectedSrs,
            "<!-- exported by a synthetic tool -->",
            Member(Building("b1", 0, 0, 10).Replace("<bldg:lod0FootPrint>", "<?synthetic hint?><!-- footprint --><bldg:lod0FootPrint>")),
            Member(Building("b2", 20, 0, 10))));

        PlateauCityModel expected = new CityGmlParser().ParseFile(plain);
        PlateauCityModel actual = new CityGmlParser().ParseFile(annotated);

        Assert.Equal(new[] { "b1", "b2" }, actual.Features.Select(feature => feature.Id));
        Assert.Equal(expected.Features.Select(feature => feature.Id), actual.Features.Select(feature => feature.Id));
        Assert.Equal(
            expected.Features.SelectMany(feature => feature.ExteriorRing),
            actual.Features.SelectMany(feature => feature.ExteriorRing));
    }

    private string Write(string xml)
    {
        string path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".gml");
        File.WriteAllText(path, xml);
        return path;
    }

    private static readonly string Namespaces = $@"xmlns:core=""{PlateauConstants.CoreNamespace.NamespaceName}""
    xmlns:gml=""{PlateauConstants.GmlNamespace.NamespaceName}""
    xmlns:bldg=""{PlateauConstants.BuildingNamespace.NamespaceName}""
    xmlns:brid=""{PlateauConstants.BridgeNamespace.NamespaceName}""
    xmlns:tran=""{PlateauConstants.TransportationNamespace.NamespaceName}""
    xmlns:app=""http://www.opengis.net/citygml/appearance/2.0""
    xmlns:frn=""http://www.opengis.net/citygml/cityfurniture/2.0""
    xmlns:tun=""http://www.opengis.net/citygml/tunnel/2.0""";

    private static string CityModel(string? rootSrs, params string[] content)
    {
        string srs = rootSrs is null ? string.Empty : $@" srsName=""{rootSrs}""";
        return $@"<?xml version=""1.0"" encoding=""utf-8""?>
<core:CityModel {Namespaces}{srs}>
{string.Concat(content)}
</core:CityModel>";
    }

    private static string Member(string feature) => $"<core:cityObjectMember>{feature}</core:cityObjectMember>\n";

    private static string Square(string id, double x, double y, double size, double z) =>
        string.Format(
            CultureInfo.InvariantCulture,
            @"<gml:Polygon gml:id=""{0}""><gml:exterior><gml:LinearRing><gml:posList>{1} {2} {5} {3} {2} {5} {3} {4} {5} {1} {4} {5} {1} {2} {5}</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon>",
            id, x, y, x + size, y + size, z);

    private static string BuildingBody(double x, double y, double size) =>
        $"<bldg:lod0FootPrint><gml:MultiSurface><gml:surfaceMember>{Square("p-" + x.ToString(CultureInfo.InvariantCulture), x, y, size, 0)}</gml:surfaceMember></gml:MultiSurface></bldg:lod0FootPrint>";

    private static string Building(string id, double x, double y, double size) =>
        $@"<bldg:Building gml:id=""{id}"">{BuildingBody(x, y, size)}</bldg:Building>";

    private static string TrafficArea(string id, string function, double x) =>
        $@"<tran:trafficArea><tran:TrafficArea gml:id=""{id}""><tran:function>{function}</tran:function><tran:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember>{Square(id + "-p", x, 0, 10, 0)}</gml:surfaceMember></gml:MultiSurface></tran:lod2MultiSurface></tran:TrafficArea></tran:trafficArea>";

    private static string RoadWithChildren(string id, double x) =>
        $@"<tran:Road gml:id=""{id}"">{TrafficArea(id + "-sidewalk", "2000", x)}{TrafficArea(id + "-carriageway", "1000", x + 20)}</tran:Road>";

    private static string StandaloneTrafficArea(string id, double x) =>
        $@"<tran:TrafficArea gml:id=""{id}""><tran:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember>{Square(id + "-p", x, 0, 10, 0)}</gml:surfaceMember></gml:MultiSurface></tran:lod2MultiSurface></tran:TrafficArea>";

    private static string BridgeWithPart(string id, double x) =>
        $@"<brid:Bridge gml:id=""{id}""><brid:lod1MultiSurface><gml:MultiSurface><gml:surfaceMember>{Square(id + "-p", x, 0, 30, 0)}</gml:surfaceMember></gml:MultiSurface></brid:lod1MultiSurface><brid:consistsOfBridgePart><brid:BridgePart gml:id=""{id}-part""><brid:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember>{Square(id + "-part-p", x, 0, 20, 5)}</gml:surfaceMember></gml:MultiSurface></brid:lod2MultiSurface></brid:BridgePart></brid:consistsOfBridgePart></brid:Bridge>";

    private static string GeographicSlopedTrafficArea(string id, double latitude, double longitude) =>
        string.Format(
            CultureInfo.InvariantCulture,
            @"<tran:TrafficArea gml:id=""{0}""><tran:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList>{1} {2} 0 {1} {3} 1 {4} {3} 1 {4} {2} 0 {1} {2} 0</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></tran:lod2MultiSurface></tran:TrafficArea>",
            id, latitude, longitude, longitude + 0.0000110, latitude + 0.0000090);

    // Appearance and an unsupported theme with surfaces: read but never turned into features.
    private static string IgnoredSection(int surfaces)
    {
        StringBuilder builder = new StringBuilder("<app:appearanceMember><app:Appearance><app:surfaceDataMember><app:ParameterizedTexture>");
        for (int index = 0; index < surfaces; index++)
        {
            builder.Append(string.Format(CultureInfo.InvariantCulture,
                @"<app:target uri=""#s{0}""><app:TexCoordList><app:textureCoordinates ring=""#r{0}"">0.1 0.2 0.3 0.4 0.5 0.6 0.1 0.2</app:textureCoordinates></app:TexCoordList></app:target>",
                index));
        }

        builder.Append("</app:ParameterizedTexture></app:surfaceDataMember></app:Appearance></app:appearanceMember>");
        builder.Append(@"<core:cityObjectMember><tun:Tunnel gml:id=""ignored-tunnel""><tun:lod1MultiSurface><gml:MultiSurface><gml:surfaceMember>");
        builder.Append(Square("tunnel-p", 0, 0, 1, 0));
        builder.Append("</gml:surfaceMember></gml:MultiSurface></tun:lod1MultiSurface></tun:Tunnel></core:cityObjectMember>");
        return builder.ToString();
    }
}
