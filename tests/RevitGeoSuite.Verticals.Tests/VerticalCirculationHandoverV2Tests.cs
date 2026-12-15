using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Verticals.Attributes;
using RevitGeoSuite.Verticals.Escalators;
using RevitGeoSuite.Verticals.Geometry;
using RevitGeoSuite.Verticals.Handover;
using RevitGeoSuite.Verticals.Mesh;
using RevitGeoSuite.Verticals.Specs;
using RevitGeoSuite.Verticals.Topology;
using Xunit;

namespace RevitGeoSuite.Verticals.Tests;

public sealed class VerticalCirculationHandoverV2Tests
{
    [Fact]
    public void CanonicalFacetHasher_MatchesCrossLanguageGoldenVectors()
    {
        // Cross-language golden vectors matching kanizu-core/src/revit/sync/canon.rs 1:1.
        JObject wallFacet = JObject.Parse("""
            {
                "pts": [[-12072.5311, -44367.0042, 0.0], [-11952.5436, -44367.0042, 0.0]],
                "height_m": 4.5,
                "thickness_m": 0.25
            }
            """);
        Assert.Equal(
            """{"height_m":45000,"pts":[[-120725311,-443670042,0],[-119525436,-443670042,0]],"thickness_m":2500}""",
            CanonicalFacetHasher.Canonicalize(wallFacet));
        Assert.Equal("2d8342b620e96549", CanonicalFacetHasher.HashFacet(wallFacet));

        JObject asmTAttrs = JObject.Parse("""
            {
                "flights": {
                    "u-hi": {"from": "L:mid", "to": "F:2"},
                    "u-lo-a": {"from": "F:0", "to": "L:mid"},
                    "u-lo-b": {"from": "F:0", "to": "L:mid"}
                },
                "landings": {"mid": {"branch_floor": ""}}
            }
            """);
        Assert.Equal("4915c82078c07729", CanonicalFacetHasher.HashFacet(asmTAttrs));

        JObject asmTGeom = JObject.Parse("""
            {
                "flights": {
                    "u-hi": {
                        "path": [
                            [-12054.811445828995, -44349.5361011205, 2.25],
                            [-12050.611888472104, -44349.54179013491, 4.5]
                        ],
                        "riser_m": 0.15,
                        "tread_m": 0.3,
                        "width_m": 2.0
                    },
                    "u-lo-a": {
                        "path": [
                            [-12061.010792410698, -44349.52770305166, 0.0],
                            [-12056.811235048399, -44349.53339206677, 2.25]
                        ],
                        "riser_m": 0.15,
                        "tread_m": 0.3,
                        "width_m": 2.0
                    },
                    "u-lo-b": {
                        "path": [
                            [-12055.81671790976, -44353.50432808192, 0.0],
                            [-12055.812694962417, -44350.53464117391, 2.25]
                        ],
                        "riser_m": 0.1875,
                        "tread_m": 0.27,
                        "width_m": 1.6
                    }
                },
                "landings": {
                    "mid": {
                        "ring": [
                            [-12056.812589576022, -44350.53328664775, 2.25],
                            [-12054.812800356032, -44350.535995702194, 2.25],
                            [-12054.810091301664, -44348.53620653882, 2.25],
                            [-12056.809880518173, -44348.533497483666, 2.25]
                        ]
                    }
                }
            }
            """);
        Assert.Equal("ac4e43945abb9257", CanonicalFacetHasher.HashFacet(asmTGeom));

        JObject asmTRails = JObject.Parse("""
            {
                "u-hi": {"left": "on", "right": "on"},
                "u-lo-a": {"left": "off", "right": "on"},
                "u-lo-b": {"left": "on", "right": "on"}
            }
            """);
        Assert.Equal("6d25165582f1554a", CanonicalFacetHasher.HashFacet(asmTRails));

        JObject escAttrs = JObject.Parse("""{"direction": "up", "upper_level": "2F"}""");
        Assert.Equal("2969bdd097f438aa", CanonicalFacetHasher.HashFacet(escAttrs));

        JObject escGeom = JObject.Parse("""
            {
                "path": [
                    [-12031.013954220492, -44349.56833887114, 0.0],
                    [-12019.755141020687, -44349.58359084817, 4.5]
                ],
                "width_m": 1.2
            }
            """);
        Assert.Equal("fbd188d30c57dae8", CanonicalFacetHasher.HashFacet(escGeom));

        JObject shaftAttrs = JObject.Parse("""{"door_facing": "south", "stops": ["B1F", "1F", "2F"]}""");
        Assert.Equal("8fd4b80940c44873", CanonicalFacetHasher.HashFacet(shaftAttrs));
    }

    [Fact]
    public void CanonicalFacetHasher_RejectsNonIntegerNonLengthAndNonFiniteNumbers()
    {
        Assert.Throws<InvalidOperationException>(() =>
            CanonicalFacetHasher.HashFacet(JObject.Parse("""{"count": 1.5}""")));
        Assert.Throws<InvalidOperationException>(() =>
            CanonicalFacetHasher.QuantizeLengthMeters(double.NaN, "width_m"));
        Assert.Throws<InvalidOperationException>(() =>
            CanonicalFacetHasher.QuantizeLengthMeters(double.PositiveInfinity, "width_m"));
    }

    [Fact]
    public void BuildAndSerialize_FullMultiFloorVerticalCirculationDocument_MatchesV2ContractAndRoundTrips()
    {
        StairSpec tStair = StairTestFixtures.CreateTShapedBranchingStair("stair-t-01");
        StairSpec uStair = StairTestFixtures.CreateUShapedStair("stair-u-01", baseZ: -4.0d, topZ: 0d);

        EscalatorEnvelopeResult escUp = SolveSampleEscalator(
            key: "esc-up-01",
            center: new VerticalPoint2D(20d, 10d),
            axis: new VerticalPoint2D(1d, 0d),
            lengthM: 10.0d,
            widthM: 1.2d,
            baseZ: 0d,
            topZ: 4.0d,
            kind: MovingCirculationKind.Escalator,
            direction: "up");
        EscalatorEnvelopeResult walkwayFlat = SolveSampleEscalator(
            key: "mw-flat-01",
            center: new VerticalPoint2D(40d, 10d),
            axis: new VerticalPoint2D(0d, 1d),
            lengthM: 18.0d,
            widthM: 1.4d,
            baseZ: 0d,
            topZ: 0d,
            kind: MovingCirculationKind.MovingWalkway,
            direction: "both");

        VerticalHandoverShaftInput shaft = new VerticalHandoverShaftInput(
            groupKey: "ev-shaft-01",
            baseLevelLabel: "B1F",
            baseElevationMeters: -4.0d,
            heightMeters: 8.0d,
            ring: new[]
            {
                new VerticalPoint2D(50d, 0d),
                new VerticalPoint2D(52.5d, 0d),
                new VerticalPoint2D(52.5d, 2.5d),
                new VerticalPoint2D(50d, 2.5d),
                new VerticalPoint2D(50d, 0d),
            },
            stops: new[] { "B1F", "1F", "2F" },
            doorFacing: "south",
            stopDoors: new Dictionary<string, string>
            {
                ["B1F"] = "south",
                ["1F"] = "south",
                ["2F"] = "north",
            });

        VerticalHandoverV2Options options = new VerticalHandoverV2Options
        {
            Epsg = 6677,
            StationName = "SampleStation",
            Model = "model-001",
            Seq = 3,
            Complete = true,
        };

        VerticalHandoverV2Document doc = VerticalCirculationHandoverV2Exporter.Build(
            options,
            stairs: new[]
            {
                new VerticalHandoverStairInput(
                    "stair-t-01",
                    tStair,
                    "1F",
                    "2F",
                    railOverrides: new Dictionary<string, VerticalHandoverRailState>
                    {
                        ["run-lower"] = new VerticalHandoverRailState(left: false, right: true),
                    }),
                new VerticalHandoverStairInput("stair-u-01", uStair, "B1F", "1F"),
            },
            escalators: new[]
            {
                new VerticalHandoverEscalatorInput("esc-up-01", escUp, "1F", "2F"),
                new VerticalHandoverEscalatorInput("mw-flat-01", walkwayFlat, "1F", "1F"),
            },
            shafts: new[] { shaft });

        // Top-level contract assertions matching kanizu-core handover_v2.rs
        Assert.Equal("kanizu.vertical-circulation", doc.Schema);
        Assert.Equal(2u, doc.SchemaVersion);
        Assert.Equal("revit", doc.Source);
        Assert.Equal("SampleStation", doc.StationName);
        Assert.Equal("model-001", doc.Model);
        Assert.Equal(3UL, doc.Seq);
        Assert.StartsWith("h:", doc.HandoverId);
        Assert.Equal(18, doc.HandoverId.Length);
        Assert.True(doc.Scope.Complete);
        Assert.Equal(new[] { "assembly", "escalator", "shaft", "void" }, doc.Scope.Kinds);
        Assert.Equal("grid", doc.Frame.Kind);
        Assert.Equal(6677u, doc.Frame.Epsg);
        Assert.Equal(0.0001d, doc.Frame.QuantumMeters);
        Assert.Equal(0.0005d, doc.Frame.EqTolMeters);
        Assert.Equal("level", doc.Frame.HeightBasis);
        Assert.Null(doc.Frame.RevitFrame);
        Assert.Equal(5, doc.Elements.Count);

        // Elements must be sorted by (kind, sync.key, id)
        Assert.Equal(
            new[]
            {
                "assembly:stair-t-01",
                "assembly:stair-u-01",
                "escalator:esc-up-01",
                "escalator:mw-flat-01",
                "shaft:ev-shaft-01",
            },
            doc.Elements.Select(e => e.Sync.Key).ToArray());

        // Validate T-stair assembly facets and hash reproduction
        VerticalHandoverV2Element tElem = doc.Elements[0];
        Assert.Equal("assembly", tElem.Kind);
        Assert.Equal("1F", tElem.Level);
        Assert.Equal("revit", tElem.Sync.Steward);
        Assert.Equal("T", tElem.Sync.Facets.Type!["stair_kind"]!.Value<string>());
        Assert.Equal("T", tElem.Sync.Facets.Attrs!["stair_kind"]!.Value<string>());
        Assert.Equal(3, ((JObject)tElem.Sync.Facets.Geometry["flights"]!).Count);
        Assert.Single((JObject)tElem.Sync.Facets.Geometry["landings"]!);
        Assert.Equal("off", tElem.Sync.Facets.Rails!["run-lower"]!["left"]!.Value<string>());
        Assert.Equal("on", tElem.Sync.Facets.Rails!["run-lower"]!["right"]!.Value<string>());
        Assert.Equal("F:1F", tElem.Sync.Facets.Attrs!["flights"]!["run-lower"]!["from"]!.Value<string>());
        Assert.Equal("L:landing-mid", tElem.Sync.Facets.Attrs!["flights"]!["run-lower"]!["to"]!.Value<string>());
        Assert.Equal(3, ((JArray)tElem.Sync.Facets.Attrs!["mouths"]!).Count);

        // Validate escalator & flat moving walkway canonical facets and supplementary preservation
        VerticalHandoverV2Element escElem = doc.Elements[2];
        Assert.Equal("escalator", escElem.Kind);
        Assert.Equal(new[] { "path", "width_m" }, escElem.Sync.Facets.Geometry.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Equal(new[] { "family" }, escElem.Sync.Facets.Type!.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Equal("KNZ_CIRC_Escalator", escElem.Sync.Facets.Type!["family"]!.Value<string>());
        Assert.Equal(new[] { "direction", "upper_level" }, escElem.Sync.Facets.Attrs!.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Equal("up", escElem.Sync.Facets.Attrs!["direction"]!.Value<string>());
        Assert.Equal("2F", escElem.Sync.Facets.Attrs!["upper_level"]!.Value<string>());
        Assert.Equal(1.2d, escElem.Sync.Facets.Geometry["width_m"]!.Value<double>(), 3);
        Assert.Equal(0.0d, escElem.Sync.Facets.Geometry["path"]![0]![2]!.Value<double>(), 3);
        Assert.Equal(4.0d, escElem.Sync.Facets.Geometry["path"]![1]![2]!.Value<double>(), 3);
        Assert.Null(escElem.Sync.Facets.Rails);
        Assert.NotNull(escElem.Supplementary);
        Assert.Equal("escalator", escElem.Supplementary!["kind"]!.Value<string>());
        Assert.Equal(10.0d, escElem.Supplementary!["length_m"]!.Value<double>(), 3);
        Assert.Equal(4.0d, escElem.Supplementary!["rise_m"]!.Value<double>(), 3);
        Assert.Equal(0.0d, escElem.Supplementary!["base_elevation_m"]!.Value<double>(), 3);
        Assert.Equal(4.0d, escElem.Supplementary!["top_elevation_m"]!.Value<double>(), 3);
        Assert.False(escElem.Supplementary!["is_flat_walkway"]!.Value<bool>());
        Assert.Equal(2, ((JArray)escElem.Supplementary!["mouths"]!).Count);

        VerticalHandoverV2Element mwElem = doc.Elements[3];
        Assert.Equal("escalator", mwElem.Kind);
        Assert.Equal(new[] { "path", "width_m" }, mwElem.Sync.Facets.Geometry.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Equal(new[] { "family" }, mwElem.Sync.Facets.Type!.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Equal("KNZ_CIRC_MovingWalkway", mwElem.Sync.Facets.Type!["family"]!.Value<string>());
        Assert.Equal(new[] { "direction", "upper_level" }, mwElem.Sync.Facets.Attrs!.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Equal("bidirectional", mwElem.Sync.Facets.Attrs!["direction"]!.Value<string>());
        Assert.Equal(string.Empty, mwElem.Sync.Facets.Attrs!["upper_level"]!.Value<string>());
        Assert.Equal(0.0d, mwElem.Sync.Facets.Geometry["path"]![0]![2]!.Value<double>(), 3);
        Assert.Equal(0.0d, mwElem.Sync.Facets.Geometry["path"]![1]![2]!.Value<double>(), 3);
        Assert.Null(mwElem.Sync.Facets.Rails);
        Assert.NotNull(mwElem.Supplementary);
        Assert.Equal("moving_walkway", mwElem.Supplementary!["kind"]!.Value<string>());
        Assert.True(mwElem.Supplementary!["is_flat_walkway"]!.Value<bool>());
        Assert.Equal(0.0d, mwElem.Supplementary!["rise_m"]!.Value<double>(), 3);
        Assert.Equal(18.0d, mwElem.Supplementary!["length_m"]!.Value<double>(), 3);
        Assert.Null(tElem.Supplementary);
        Assert.Null(doc.Elements[4].Supplementary);

        // Validate elevator shaft
        VerticalHandoverV2Element shaftElem = doc.Elements[4];
        Assert.Equal("shaft", shaftElem.Kind);
        Assert.Equal("B1F", shaftElem.Level);
        Assert.Equal(4, ((JArray)shaftElem.Sync.Facets.Geometry["ring"]!).Count); // Open ring (no closing duplicate)
        Assert.Equal(8.0d, shaftElem.Sync.Facets.Geometry["height_m"]!.Value<double>(), 3);
        Assert.Equal("matte_white", shaftElem.Sync.Facets.Type!["enclosure"]!.Value<string>());
        Assert.False(shaftElem.Sync.Facets.Type!["glass"]!.Value<bool>());
        Assert.Equal(new[] { "B1F", "1F", "2F" }, shaftElem.Sync.Facets.Attrs!["stops"]!.Values<string>().ToArray());
        Assert.Equal("north", shaftElem.Sync.Facets.Attrs!["stop_doors"]!["2F"]!.Value<string>());

        // Verify every facet hash reproduces via CanonicalFacetHasher
        foreach (VerticalHandoverV2Element el in doc.Elements)
        {
            Assert.Equal(CanonicalFacetHasher.HashFacet(el.Sync.Facets.Geometry), el.Sync.Hashes["geometry"]);
            if (el.Sync.Facets.Type != null)
            {
                Assert.Equal(CanonicalFacetHasher.HashFacet(el.Sync.Facets.Type), el.Sync.Hashes["type"]);
            }

            if (el.Sync.Facets.Attrs != null)
            {
                Assert.Equal(CanonicalFacetHasher.HashFacet(el.Sync.Facets.Attrs), el.Sync.Hashes["attrs"]);
            }

            if (el.Sync.Facets.Rails != null)
            {
                Assert.Equal(CanonicalFacetHasher.HashFacet(el.Sync.Facets.Rails), el.Sync.Hashes["rails"]);
            }
        }

        // Round-trip serialization and file write (UTF-8 without BOM)
        string json = VerticalCirculationHandoverV2Exporter.Serialize(doc);
        VerticalHandoverV2Document reparsed = VerticalCirculationHandoverV2Exporter.Deserialize(json);
        string reserialized = VerticalCirculationHandoverV2Exporter.Serialize(reparsed);
        Assert.Equal(json, reserialized);

        string tempDir = Path.Combine(Path.GetTempPath(), $"rgs-v2-test-{Guid.NewGuid():N}");
        try
        {
            string outFile = Path.Combine(tempDir, VerticalCirculationHandoverV2Exporter.DefaultFileName);
            VerticalCirculationHandoverV2Exporter.WriteToFile(outFile, doc);
            byte[] bytes = File.ReadAllBytes(outFile);
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
            Assert.Equal(json, Encoding.UTF8.GetString(bytes));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Build_AllSixStairKinds_MapOneToOneAndRemainDeterministicUnderPermutedOrder()
    {
        StairSpec straight = StairTestFixtures.CreateStraightStair("s-straight");
        StairSpec lStair = StairTestFixtures.CreateLShapedStair("s-l");
        StairSpec uStair = StairTestFixtures.CreateUShapedStair("s-u");
        StairSpec tStair = StairTestFixtures.CreateTShapedBranchingStair("s-t");
        StairSpec irregular = StairTestFixtures.CreateSpiralStair("s-irregular");
        StairSpec assembly3 = new StairSpec(
            "s-assembly",
            "1F",
            0d,
            "2F",
            4.5d,
            new[]
            {
                new StairRunSpec("r1", new[] { new VerticalPoint2D(0, 0.75), new VerticalPoint2D(3, 0.75) }, StairTestFixtures.Rect(0, 0, 3, 1.5), 1.5, 0, 1.5, 8, 0.30),
                new StairRunSpec("r2", new[] { new VerticalPoint2D(3.75, 1.5), new VerticalPoint2D(3.75, 4.5) }, StairTestFixtures.Rect(3, 1.5, 4.5, 4.5), 1.5, 1.5, 3.0, 8, 0.30),
                new StairRunSpec("r3", new[] { new VerticalPoint2D(3, 5.25), new VerticalPoint2D(0, 5.25) }, StairTestFixtures.Rect(0, 4.5, 3, 6.0), 1.5, 3.0, 4.5, 8, 0.30),
            },
            new[]
            {
                new StairLandingSpec("l1", StairTestFixtures.Rect(3, 0, 4.5, 1.5), 1.5),
                new StairLandingSpec("l2", StairTestFixtures.Rect(3, 4.5, 4.5, 6.0), 3.0),
            });

        VerticalHandoverStairInput[] forward =
        {
            new VerticalHandoverStairInput("s-straight", straight, "1F", "2F"),
            new VerticalHandoverStairInput("s-l", lStair, "1F", "2F"),
            new VerticalHandoverStairInput("s-u", uStair, "1F", "2F"),
            new VerticalHandoverStairInput("s-t", tStair, "1F", "2F"),
            new VerticalHandoverStairInput("s-assembly", assembly3, "1F", "2F"),
            new VerticalHandoverStairInput("s-irregular", irregular, "1F", "2F"),
        };

        VerticalHandoverV2Options opts = new VerticalHandoverV2Options { Epsg = 6677, Model = "model-002", Complete = false };
        VerticalHandoverV2Document docA = VerticalCirculationHandoverV2Exporter.Build(opts, stairs: forward);
        VerticalHandoverV2Document docB = VerticalCirculationHandoverV2Exporter.Build(opts, stairs: forward.Reverse().ToArray());

        Assert.Equal(VerticalCirculationHandoverV2Exporter.Serialize(docA), VerticalCirculationHandoverV2Exporter.Serialize(docB));
        Assert.Equal(docA.HandoverId, docB.HandoverId);
        Assert.Equal(new[] { "assembly" }, docA.Scope.Kinds);

        Dictionary<string, string> kindsById = docA.Elements.ToDictionary(
            e => e.Id,
            e => e.Sync.Facets.Type!["stair_kind"]!.Value<string>()!,
            StringComparer.Ordinal);
        Assert.Equal("Straight", kindsById["s-straight"]);
        Assert.Equal("L", kindsById["s-l"]);
        Assert.Equal("U", kindsById["s-u"]);
        Assert.Equal("T", kindsById["s-t"]);
        Assert.Equal("Assembly", kindsById["s-assembly"]);
        Assert.Equal("Irregular", kindsById["s-irregular"]);

        // Spiral curved run preserves intermediate waypoints under `via` while keeping 2-point `path`
        VerticalHandoverV2Element spiralElem = docA.Elements.Single(e => e.Id == "s-irregular");
        JObject spiralFlights = (JObject)spiralElem.Sync.Facets.Geometry["flights"]!;
        JObject spiralFlight = (JObject)spiralFlights.Properties().First().Value;
        Assert.Equal(2, ((JArray)spiralFlight["path"]!).Count);
        Assert.True(((JArray)spiralFlight["via"]!).Count > 0);
    }

    [Fact]
    public void Build_AppliesProjectedCrsPointTransformAndRejectsInvalidEpsg()
    {
        StairSpec straight = StairTestFixtures.CreateStraightStair("s-shift", length: 6d, width: 2d);
        VerticalHandoverV2Document doc = VerticalCirculationHandoverV2Exporter.Build(
            new VerticalHandoverV2Options
            {
                Epsg = 6676,
                PointTransform = p => new VerticalPoint2D(p.X + 1000.0d, p.Y - 2000.0d),
            },
            stairs: new[] { new VerticalHandoverStairInput("s-shift", straight, "1F", "2F") });

        Assert.Equal(6676u, doc.Frame.Epsg);
        JArray path = (JArray)doc.Elements[0].Sync.Facets.Geometry["flights"]!["s-shift-run1"]!["path"]!;
        Assert.Equal(1000.0d, path[0]![0]!.Value<double>(), 6);
        Assert.Equal(-1999.0d, path[0]![1]!.Value<double>(), 6);
        Assert.Equal(1006.0d, path[1]![0]!.Value<double>(), 6);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VerticalCirculationHandoverV2Exporter.Build(new VerticalHandoverV2Options { Epsg = 0 }));
    }

    private static EscalatorEnvelopeResult SolveSampleEscalator(
        string key,
        VerticalPoint2D center,
        VerticalPoint2D axis,
        double lengthM,
        double widthM,
        double baseZ,
        double topZ,
        MovingCirculationKind kind,
        string? direction)
    {
        EscalatorEnvelopeSpec spec = new EscalatorEnvelopeSpec(
            elementKey: key,
            center: center,
            longitudinalAxis: axis,
            lengthMeters: lengthM,
            widthMeters: widthM,
            baseElevationMeters: baseZ,
            topElevationMeters: topZ,
            kind: kind,
            direction: direction,
            sourceKind: EscalatorSolverSourceKind.StarterKitFootprint);
        KnownLevelElevation[] levels =
        {
            new KnownLevelElevation("L:1F", 0d),
            new KnownLevelElevation("L:2F", 4.0d),
        };
        return EscalatorEnvelopeSolver.SolveFromEnvelopeSpec(spec, levels);
    }

    [Fact]
    public void Build_EmptyModelForUnprovisionedDocument_SerializesEmptyStringAndDeterministicHandoverId()
    {
        StairSpec stair = StairTestFixtures.CreateStraightStair("m|st-unprov|0", length: 6d, width: 2d);

        VerticalHandoverV2Document emptyModelDoc = VerticalCirculationHandoverV2Exporter.Build(
            new VerticalHandoverV2Options
            {
                Model = string.Empty,
                Epsg = 6677,
                Complete = false,
            },
            stairs: new[] { new VerticalHandoverStairInput("m|st-unprov|0", stair, "1F", "2F") });

        VerticalHandoverV2Document guidModelDoc = VerticalCirculationHandoverV2Exporter.Build(
            new VerticalHandoverV2Options
            {
                Model = "8d7f3c1e-2b4a-4f1e-9a51-0d3c2e1f4b6a",
                Epsg = 6677,
                Complete = false,
            },
            stairs: new[] { new VerticalHandoverStairInput("m|st-unprov|0", stair, "1F", "2F") });

        string json = VerticalCirculationHandoverV2Exporter.Serialize(emptyModelDoc);
        Assert.Equal(string.Empty, emptyModelDoc.Model);
        Assert.Contains("\"model\": \"\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("doc:", json, StringComparison.Ordinal);
        Assert.StartsWith("h:", emptyModelDoc.HandoverId, StringComparison.Ordinal);
        Assert.NotEqual(emptyModelDoc.HandoverId, guidModelDoc.HandoverId);
    }

    [Fact]
    public void Build_Escalator_ReproducesExactRustCanonGoldenHashes()
    {
        // Exact coordinates and attributes from kanizu-core/src/revit/sync/canon.rs lines 838-858.
        VerticalPoint2D p0 = new VerticalPoint2D(-12031.013954220492d, -44349.56833887114d);
        VerticalPoint2D p1 = new VerticalPoint2D(-12019.755141020687d, -44349.58359084817d);
        VerticalPoint2D delta = p1 - p0;
        double lengthM = delta.Length;
        VerticalPoint2D axis = delta.Normalized();
        VerticalPoint2D center = new VerticalPoint2D((p0.X + p1.X) * 0.5d, (p0.Y + p1.Y) * 0.5d);

        EscalatorEnvelopeSpec spec = new EscalatorEnvelopeSpec(
            elementKey: "es1",
            center: center,
            longitudinalAxis: axis,
            lengthMeters: lengthM,
            widthMeters: 1.2d,
            baseElevationMeters: 3.2d,
            topElevationMeters: 7.7d,
            kind: MovingCirculationKind.Escalator,
            direction: "up",
            sourceKind: EscalatorSolverSourceKind.StarterKitFootprint);
        EscalatorEnvelopeResult env = EscalatorEnvelopeSolver.SolveFromEnvelopeSpec(
            spec,
            new[]
            {
                new KnownLevelElevation("1F", 3.2d),
                new KnownLevelElevation("2F", 7.7d),
            });

        VerticalHandoverV2Document doc = VerticalCirculationHandoverV2Exporter.Build(
            new VerticalHandoverV2Options
            {
                Epsg = 6677,
                StationName = "SampleInterchange",
                Model = "5a3c9e10-0000-4000-8000-00000000e5c1",
                Seq = 1,
                Complete = false,
            },
            escalators: new[] { new VerticalHandoverEscalatorInput("es1", env, "1F", "2F") });

        VerticalHandoverV2Element el = Assert.Single(doc.Elements);
        Assert.Equal("escalator:es1", el.Sync.Key);
        Assert.Equal("fbd188d30c57dae8", el.Sync.Hashes["geometry"]);
        Assert.Equal("f29fc16cd26929d7", el.Sync.Hashes["type"]);
        Assert.Equal("2969bdd097f438aa", el.Sync.Hashes["attrs"]);
    }

    [Fact]
    public void Build_CustomRevitFamilyNames_EmitCanonicalFamiliesForEscalatorAndMovingWalkway()
    {
        EscalatorEnvelopeResult esc = SolveSampleEscalator(
            key: "esc-custom",
            center: new VerticalPoint2D(10d, 5d),
            axis: new VerticalPoint2D(1d, 0d),
            lengthM: 10d,
            widthM: 1.2d,
            baseZ: 0d,
            topZ: 4d,
            kind: MovingCirculationKind.Escalator,
            direction: "up");
        EscalatorEnvelopeResult mw = SolveSampleEscalator(
            key: "mw-custom",
            center: new VerticalPoint2D(30d, 5d),
            axis: new VerticalPoint2D(1d, 0d),
            lengthM: 16d,
            widthM: 1.4d,
            baseZ: 0d,
            topZ: 0d,
            kind: MovingCirculationKind.MovingWalkway,
            direction: "bidirectional");

        VerticalHandoverV2Document doc = VerticalCirculationHandoverV2Exporter.Build(
            new VerticalHandoverV2Options { Epsg = 6677, Model = "m-1", Complete = false },
            escalators: new[]
            {
                new VerticalHandoverEscalatorInput("esc-custom", esc, "1F", "2F", familyName: "Mitsubishi_Escalator_S1200"),
                new VerticalHandoverEscalatorInput("mw-custom", mw, "1F", "1F", familyName: "Otis_AutoWalk_1400"),
            });

        VerticalHandoverV2Element escEl = doc.Elements.Single(e => e.Id == "esc-custom");
        VerticalHandoverV2Element mwEl = doc.Elements.Single(e => e.Id == "mw-custom");

        Assert.Equal("KNZ_CIRC_Escalator", escEl.Sync.Facets.Type!["family"]!.Value<string>());
        Assert.Equal("f29fc16cd26929d7", escEl.Sync.Hashes["type"]);
        Assert.Equal("Mitsubishi_Escalator_S1200", escEl.Supplementary!["source_family"]!.Value<string>());
        Assert.Equal("KNZ_CIRC_MovingWalkway", mwEl.Sync.Facets.Type!["family"]!.Value<string>());
        Assert.Equal("Otis_AutoWalk_1400", mwEl.Supplementary!["source_family"]!.Value<string>());
        Assert.Equal("bidirectional", mwEl.Sync.Facets.Attrs!["direction"]!.Value<string>());
        Assert.Equal(string.Empty, mwEl.Sync.Facets.Attrs!["upper_level"]!.Value<string>());
    }

    [Fact]
    public void Build_Escalator_ReproducesSampleHubRustFixtureHashes()
    {
        VerticalPoint2D p0 = new VerticalPoint2D(-11977.99868278004d, -44347.42985771914d);
        VerticalPoint2D p1 = new VerticalPoint2D(-11969.99947589287d, -44347.44062134809d);
        VerticalPoint2D delta = p1 - p0;
        EscalatorEnvelopeSpec spec = new EscalatorEnvelopeSpec(
            elementKey: "sample-es",
            center: new VerticalPoint2D((p0.X + p1.X) * 0.5d, (p0.Y + p1.Y) * 0.5d),
            longitudinalAxis: delta.Normalized(),
            lengthMeters: delta.Length,
            widthMeters: 1.2d,
            baseElevationMeters: 3.2d,
            topElevationMeters: 7.7d,
            kind: MovingCirculationKind.Escalator,
            direction: "up",
            sourceKind: EscalatorSolverSourceKind.StarterKitFootprint);
        EscalatorEnvelopeResult env = EscalatorEnvelopeSolver.SolveFromEnvelopeSpec(
            spec,
            new[]
            {
                new KnownLevelElevation("1F", 3.2d),
                new KnownLevelElevation("2F", 7.7d),
            });

        VerticalHandoverV2Document doc = VerticalCirculationHandoverV2Exporter.Build(
            new VerticalHandoverV2Options { Epsg = 6677, StationName = "SampleHub", Model = "m-sample", Seq = 1, Complete = false },
            escalators: new[] { new VerticalHandoverEscalatorInput("10000000-0000-4000-8000-0000000003e9", env, "1F", "2F", baseLevelElevationMeters: 3.2d) });

        VerticalHandoverV2Element el = Assert.Single(doc.Elements);
        Assert.Equal("30e211760132cea2", el.Sync.Hashes["geometry"]);
        Assert.Equal("f29fc16cd26929d7", el.Sync.Hashes["type"]);
        Assert.Equal("2969bdd097f438aa", el.Sync.Hashes["attrs"]);
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData(0.0d, false, false)]
    [InlineData(0.015d, false, true)]
    [InlineData(0.0199d, false, true)]
    [InlineData(0.02d, false, true)]
    [InlineData(0.0000001d, false, true)]
    [InlineData(0.0200001d, true, false)]
    [InlineData(0.0200501d, true, false)]
    [InlineData(0.020001d, true, false)]
    [InlineData(0.02004d, true, false)]
    [InlineData(0.02005d, true, false)]
    [InlineData(0.0201d, true, false)]
    [InlineData(1.25d, true, false)]
    public void Build_Escalator_UpperBridgeThresholdBoundaries_MatchRustExactGreaterThan20Mm(
        double? bridgeMeters,
        bool expectedInAttrs,
        bool expectedInSupplementary)
    {
        EscalatorEnvelopeResult env = SolveSampleEscalator(
            key: "esc-bridge",
            center: new VerticalPoint2D(20d, 10d),
            axis: new VerticalPoint2D(1d, 0d),
            lengthM: 10d,
            widthM: 1.2d,
            baseZ: 0d,
            topZ: 4d,
            kind: MovingCirculationKind.Escalator,
            direction: "up");

        VerticalHandoverV2Document doc = VerticalCirculationHandoverV2Exporter.Build(
            new VerticalHandoverV2Options { Epsg = 6677, Model = "m-bridge", Complete = false },
            escalators: new[]
            {
                new VerticalHandoverEscalatorInput("esc-bridge", env, "1F", "2F", upperBridgeMeters: bridgeMeters),
            });

        VerticalHandoverV2Element el = Assert.Single(doc.Elements);
        JObject attrs = el.Sync.Facets.Attrs!;
        Assert.Equal(expectedInAttrs, attrs.ContainsKey("upper_bridge_s_m"));
        if (expectedInAttrs)
        {
            double emitted = attrs["upper_bridge_s_m"]!.Value<double>();
            Assert.True(emitted > VerticalCirculationHandoverV2Exporter.UpperBridgeEmitThresholdMeters);
            Assert.Equal(bridgeMeters!.Value, emitted);
            var expected = (JObject)attrs.DeepClone();
            expected["upper_bridge_s_m"] = bridgeMeters.Value;
            Assert.Equal(CanonicalFacetHasher.HashFacet(expected), el.Sync.Hashes["attrs"]);
            Assert.NotEqual("2969bdd097f438aa", el.Sync.Hashes["attrs"]);
        }
        else
        {
            Assert.Equal("2969bdd097f438aa", el.Sync.Hashes["attrs"]);
        }

        Assert.Equal(expectedInSupplementary, el.Supplementary!.ContainsKey("upper_bridge_s_m"));
        if (expectedInSupplementary)
        {
            Assert.Equal(bridgeMeters!.Value, el.Supplementary!["upper_bridge_s_m"]!.Value<double>());
        }
    }

    [Fact]
    public void Build_Escalator_UpperBridgeQuantization_DiffersAtHalfQuantumBoundary()
    {
        EscalatorEnvelopeResult env = SolveSampleEscalator(
            key: "esc-q",
            center: new VerticalPoint2D(20d, 10d),
            axis: new VerticalPoint2D(1d, 0d),
            lengthM: 10d,
            widthM: 1.2d,
            baseZ: 0d,
            topZ: 4d,
            kind: MovingCirculationKind.Escalator,
            direction: "up");

        VerticalHandoverV2Options opts = new VerticalHandoverV2Options { Epsg = 6677, Model = "m-q", Complete = false };
        VerticalHandoverV2Document doc200a = VerticalCirculationHandoverV2Exporter.Build(
            opts,
            escalators: new[] { new VerticalHandoverEscalatorInput("esc-q", env, "1F", "2F", upperBridgeMeters: 0.02004d) });
        VerticalHandoverV2Document doc200b = VerticalCirculationHandoverV2Exporter.Build(
            opts,
            escalators: new[] { new VerticalHandoverEscalatorInput("esc-q", env, "1F", "2F", upperBridgeMeters: 0.02005d) });
        VerticalHandoverV2Document doc201 = VerticalCirculationHandoverV2Exporter.Build(
            opts,
            escalators: new[] { new VerticalHandoverEscalatorInput("esc-q", env, "1F", "2F", upperBridgeMeters: 0.020051d) });

        // IEEE-754 double: 0.02005 / 1e-4 = 200.49999999999997 -> floor(+0.5) = 200 (identical in Rust & C#);
        // 0.020051 / 1e-4 = 200.51 -> floor(+0.5) = 201.
        Assert.Equal(200L, CanonicalFacetHasher.QuantizeLengthMeters(0.02004d, "upper_bridge_s_m"));
        Assert.Equal(200L, CanonicalFacetHasher.QuantizeLengthMeters(0.02005d, "upper_bridge_s_m"));
        Assert.Equal(201L, CanonicalFacetHasher.QuantizeLengthMeters(0.020051d, "upper_bridge_s_m"));
        Assert.Equal(doc200a.Elements[0].Sync.Hashes["attrs"], doc200b.Elements[0].Sync.Hashes["attrs"]);
        Assert.NotEqual(doc200a.Elements[0].Sync.Hashes["attrs"], doc201.Elements[0].Sync.Hashes["attrs"]);
    }

    [Fact]
    public void EscalatorInput_RejectsNegativeOrNonFiniteUpperBridgeAndNonFiniteBaseLevelElevation()
    {
        EscalatorEnvelopeResult env = SolveSampleEscalator(
            key: "esc-neg",
            center: new VerticalPoint2D(20d, 10d),
            axis: new VerticalPoint2D(1d, 0d),
            lengthM: 10d,
            widthM: 1.2d,
            baseZ: 0d,
            topZ: 4d,
            kind: MovingCirculationKind.Escalator,
            direction: "up");

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new VerticalHandoverEscalatorInput("esc-neg", env, "1F", "2F", upperBridgeMeters: -0.01d));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new VerticalHandoverEscalatorInput("esc-neg", env, "1F", "2F", upperBridgeMeters: double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new VerticalHandoverEscalatorInput("esc-neg", env, "1F", "2F", upperBridgeMeters: double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new VerticalHandoverEscalatorInput("esc-neg", env, "1F", "2F", baseLevelElevationMeters: double.NaN));
    }

    [Fact]
    public void Build_EscalatorAndInclinedWalkway_UsesLevelRelativePathAndPreservesSupplementaryOutsideHashes()
    {
        // Escalator starts 0.25 m above 1F (levelZ = 3.20 m, baseZ = 3.45 m, topZ = 7.70 m -> h0 = 0.25, h1 = 4.50).
        EscalatorEnvelopeSpec escSpec = new EscalatorEnvelopeSpec(
            elementKey: "esc-offset",
            center: new VerticalPoint2D(15d, 10d),
            longitudinalAxis: new VerticalPoint2D(1d, 0d),
            lengthMeters: 10d,
            widthMeters: 1.2d,
            baseElevationMeters: 3.45d,
            topElevationMeters: 7.70d,
            kind: MovingCirculationKind.Escalator,
            direction: null,
            sourceKind: EscalatorSolverSourceKind.StarterKitFootprint);
        EscalatorEnvelopeResult escEnv = EscalatorEnvelopeSolver.SolveFromEnvelopeSpec(escSpec, knownLevels: null);

        // Inclined moving walkway from 1F (3.20 m) to 2F (7.70 m) with custom Revit family.
        EscalatorEnvelopeSpec walkSpec = new EscalatorEnvelopeSpec(
            elementKey: "mw-inclined",
            center: new VerticalPoint2D(40d, 10d),
            longitudinalAxis: new VerticalPoint2D(1d, 0d),
            lengthMeters: 24d,
            widthMeters: 1.4d,
            baseElevationMeters: 3.20d,
            topElevationMeters: 7.70d,
            kind: MovingCirculationKind.MovingWalkway,
            direction: "bidirectional",
            sourceKind: EscalatorSolverSourceKind.StarterKitFootprint);
        EscalatorEnvelopeResult walkEnv = EscalatorEnvelopeSolver.SolveFromEnvelopeSpec(
            walkSpec,
            new[]
            {
                new KnownLevelElevation("1F", 3.20d),
                new KnownLevelElevation("2F", 7.70d),
            });

        VerticalHandoverV2Options opts = new VerticalHandoverV2Options
        {
            Epsg = 6677,
            StationName = "OffsetStation",
            Model = "5a3c9e10-0000-4000-8000-00000000e5c1",
            Seq = 2,
            Complete = false,
        };

        VerticalHandoverV2Document doc = VerticalCirculationHandoverV2Exporter.Build(
            opts,
            escalators: new[]
            {
                new VerticalHandoverEscalatorInput(
                    groupKey: "esc-offset",
                    envelope: escEnv,
                    baseLevelLabel: "1F",
                    upperLevelLabel: "2F",
                    familyName: "Mitsubishi_ESC_Custom",
                    baseLevelElevationMeters: 3.20d,
                    directionOverride: "上り"),
                new VerticalHandoverEscalatorInput(
                    groupKey: "mw-inclined",
                    envelope: walkEnv,
                    baseLevelLabel: "1F",
                    upperLevelLabel: "2F",
                    familyName: "Hitachi_RampWalk_1400",
                    baseLevelElevationMeters: 3.20d),
            });

        VerticalHandoverV2Element escEl = doc.Elements.Single(e => e.Id == "esc-offset");
        JArray escPath = (JArray)escEl.Sync.Facets.Geometry["path"]!;
        Assert.Equal(0.25d, escPath[0]![2]!.Value<double>(), 6);
        Assert.Equal(4.50d, escPath[1]![2]!.Value<double>(), 6);
        Assert.Equal("up", escEl.Sync.Facets.Attrs!["direction"]!.Value<string>());
        Assert.Equal("2F", escEl.Sync.Facets.Attrs!["upper_level"]!.Value<string>());
        Assert.Equal("KNZ_CIRC_Escalator", escEl.Sync.Facets.Type!["family"]!.Value<string>());
        Assert.Equal(3.20d, escEl.Supplementary!["base_level_elevation_m"]!.Value<double>(), 6);
        Assert.Equal(3.45d, escEl.Supplementary!["base_elevation_m"]!.Value<double>(), 6);
        Assert.Equal(7.70d, escEl.Supplementary!["top_elevation_m"]!.Value<double>(), 6);
        Assert.Equal("Mitsubishi_ESC_Custom", escEl.Supplementary!["source_family"]!.Value<string>());
        JArray escMouths = (JArray)escEl.Supplementary!["mouths"]!;
        Assert.Equal(2, escMouths.Count);
        Assert.Equal(0.25d, escMouths[0]!["pts"]![0]![2]!.Value<double>(), 6);
        Assert.Equal(4.50d, escMouths[1]!["pts"]![0]![2]!.Value<double>(), 6);

        VerticalHandoverV2Element walkEl = doc.Elements.Single(e => e.Id == "mw-inclined");
        Assert.Equal("KNZ_CIRC_MovingWalkway", walkEl.Sync.Facets.Type!["family"]!.Value<string>());
        Assert.Equal("bidirectional", walkEl.Sync.Facets.Attrs!["direction"]!.Value<string>());
        Assert.Equal("2F", walkEl.Sync.Facets.Attrs!["upper_level"]!.Value<string>());
        Assert.False(walkEl.Supplementary!["is_flat_walkway"]!.Value<bool>());
        Assert.Equal("moving_walkway", walkEl.Supplementary!["kind"]!.Value<string>());
        Assert.Equal("Hitachi_RampWalk_1400", walkEl.Supplementary!["source_family"]!.Value<string>());

        // Supplementary metadata is outside sync.facets and never alters hashes or handover_id.
        string expectedHandoverId = doc.HandoverId;
        VerticalHandoverV2Document docWithoutCustomSource = VerticalCirculationHandoverV2Exporter.Build(
            opts,
            escalators: new[]
            {
                new VerticalHandoverEscalatorInput("esc-offset", escEnv, "1F", "2F", baseLevelElevationMeters: 3.20d, directionOverride: "up"),
                new VerticalHandoverEscalatorInput("mw-inclined", walkEnv, "1F", "2F", baseLevelElevationMeters: 3.20d),
            });
        Assert.Equal(expectedHandoverId, docWithoutCustomSource.HandoverId);
        Assert.Equal(escEl.Sync.Hashes, docWithoutCustomSource.Elements.Single(e => e.Id == "esc-offset").Sync.Hashes);
        Assert.Equal(walkEl.Sync.Hashes, docWithoutCustomSource.Elements.Single(e => e.Id == "mw-inclined").Sync.Hashes);

        // EscalatorEnvelopeSolver also normalizes "bidirectional" to "both".
        Assert.Equal("both", EscalatorEnvelopeSolver.NormalizeDirection("bidirectional"));
    }

    [Theory]
    [InlineData("up", "up")]
    [InlineData("上り", "up")]
    [InlineData("上", "up")]
    [InlineData("down", "down")]
    [InlineData("下り", "down")]
    [InlineData("下", "down")]
    [InlineData("both", "bidirectional")]
    [InlineData("bidirectional", "bidirectional")]
    [InlineData("両方向", "bidirectional")]
    [InlineData("双方向", "bidirectional")]
    [InlineData("reversible", "bidirectional")]
    [InlineData("", "unknown")]
    [InlineData(null, "unknown")]
    [InlineData("sideways", "unknown")]
    public void NormalizeHandoverDirection_MapsAllSupportedTokens(string? raw, string expected)
    {
        Assert.Equal(expected, VerticalCirculationHandoverV2Exporter.NormalizeHandoverDirection(raw));
    }

    [Fact]
    public void Build_Escalator_RejectsNonFiniteAndNonPositiveWidthWithExactContext()
    {
        VerticalPolygon2D rect = new VerticalPolygon2D(new[]
        {
            new VerticalPoint2D(0d, 0d),
            new VerticalPoint2D(8d, 0d),
            new VerticalPoint2D(8d, 1.2d),
            new VerticalPoint2D(0d, 1.2d),
            new VerticalPoint2D(0d, 0d),
        });
        EscalatorObb2D negInfWidthObb = new EscalatorObb2D(
            new VerticalPoint2D(4d, 0.6d),
            new VerticalPoint2D(1d, 0d),
            8d,
            double.NegativeInfinity,
            rect);
        EscalatorEnvelopeResult badEnv = new EscalatorEnvelopeResult(
            elementKey: "esc-bad-w",
            kind: MovingCirculationKind.Escalator,
            isFlatMovingWalkway: false,
            sourceKind: EscalatorSolverSourceKind.StarterKitFootprint,
            direction: "up",
            obb: negInfWidthObb,
            baseElevationMeters: 0d,
            topElevationMeters: 4d,
            baseLevelId: "1F",
            topLevelId: "2F",
            baseSnapStatus: EscalatorLevelSnapStatus.Snapped,
            topSnapStatus: EscalatorLevelSnapStatus.Snapped,
            hasDetectedBottomComb: true,
            hasDetectedTopComb: true,
            suppressedIntermediateLevelIds: Array.Empty<string>(),
            floorProjections: Array.Empty<EscalatorFloorProjection>(),
            totalTriangleCount: 0,
            walkableTriangleCount: 0,
            filteredPitTriangleCount: 0,
            diagnostics: Array.Empty<RevitGeoSuite.Verticals.Diagnostics.VerticalDiagnostic>());

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            VerticalCirculationHandoverV2Exporter.Build(
                new VerticalHandoverV2Options { Epsg = 6677, Complete = false },
                escalators: new[] { new VerticalHandoverEscalatorInput("esc-bad-w", badEnv, "1F", "2F") }));
        Assert.Contains("escalator:esc-bad-w/width_m", ex.Message, StringComparison.Ordinal);
    }
}
