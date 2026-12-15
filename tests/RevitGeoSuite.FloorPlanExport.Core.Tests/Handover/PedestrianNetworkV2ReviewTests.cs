using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using RevitGeoSuite.Verticals.Handover;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Handover;

public sealed class PedestrianNetworkV2ReviewTests
{
    private static string ReadSampleHubResource(string name)
    {
        Assembly assembly = typeof(PedestrianNetworkV2ReviewTests).Assembly;
        using Stream stream = assembly.GetManifestResourceStream("SampleHub." + name)
            ?? throw new FileNotFoundException("Missing SampleHub test resource", name);
        using StreamReader reader = new(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static JObject CloneSampleNetwork() =>
        ProjectedHandoverV2Parser.ParseStrictJsonObject(ReadSampleHubResource("pedestrian-network.v2.json"));

    private static void RecomputeAllHashes(JObject root)
    {
        List<CanonicalFacetHasher.HandoverIdElement> idElements = new();

        void RehashCollection(string arrayName, string kind)
        {
            if (root[arrayName] is not JArray arr)
            {
                return;
            }

            foreach (JObject item in arr.OfType<JObject>())
            {
                JObject sync = (JObject)item["sync"]!;
                JObject facets = (JObject)sync["facets"]!;
                JObject hashes = new();
                Dictionary<string, string> hashDict = new(StringComparer.Ordinal);
                foreach (JProperty prop in facets.Properties().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    if (prop.Value is JObject facetObj)
                    {
                        string h = CanonicalFacetHasher.HashFacet(facetObj);
                        hashes[prop.Name] = h;
                        hashDict[prop.Name] = h;
                    }
                }

                sync["hashes"] = hashes;
                idElements.Add(new CanonicalFacetHasher.HandoverIdElement(
                    kind,
                    sync["key"]!.Value<string>()!,
                    hashDict));
            }
        }

        RehashCollection("levels", "level");
        RehashCollection("nodes", "node");
        RehashCollection("edges", "edge");

        List<string> suppressed = (root["suppressed"] as JArray)?
            .Select(t => t.Value<string>()!)
            .ToList() ?? new List<string>();

        string schema = root["schema"]!.Value<string>()!;
        string model = root["model"]!.Value<string>()!;
        ulong seq = root["seq"]!.Value<ulong>();
        uint epsg = root["frame"]!["epsg"]!.Value<uint>();

        root["handover_id"] = CanonicalFacetHasher.ComputeHandoverId(
            schema,
            model,
            seq,
            epsg,
            idElements,
            suppressed);
    }

    [Fact]
    public void SampleHubFixture_ParsesAndProducesReadOnlyReviewSummaryWithNoInferredDeletions()
    {
        string json = ReadSampleHubResource("pedestrian-network.v2.json");

        PedestrianNetworkV2ReviewSummary summary = PedestrianNetworkV2ReviewReader.ReviewJson(json);

        Assert.True(summary.IsReadOnly);
        Assert.Equal(0, summary.InferredDeletionCount);
        Assert.Equal(PedestrianNetworkV2Contract.Schema, summary.Document.Schema);
        Assert.Equal(2, summary.Document.SchemaVersion);
        Assert.Equal("SampleHub", summary.StationName);
        Assert.Equal("5a3c9e10-0000-4000-8000-00000000a017", summary.Model);
        Assert.Equal(1UL, summary.Seq);
        Assert.Equal(6677U, summary.Epsg);
        Assert.Equal("h:ad24606a45e04d1c", summary.HandoverId);
        Assert.Equal("h:0123456789abcdef", summary.ParentHandoverId);
        Assert.True(summary.ScopeComplete);
        Assert.Equal(new[] { "edge", "level", "node" }, summary.ScopeKinds);

        Assert.Equal(3, summary.LevelCount);
        Assert.Equal(5, summary.NodeCount);
        Assert.Equal(3, summary.EdgeCount);
        Assert.Equal(1, summary.SuppressedCount);
        Assert.Equal(new[] { "node:10000000-0000-4000-8000-000000000999" }, summary.SuppressedKeysNotDeleted);

        Assert.Equal(1, summary.NodeCountsByKind[PedestrianNetworkV2NodeKind.Walk]);
        Assert.Equal(3, summary.NodeCountsByKind[PedestrianNetworkV2NodeKind.ConnectorPortal]);
        Assert.Equal(1, summary.NodeCountsByKind[PedestrianNetworkV2NodeKind.LandingHub]);
        Assert.Equal(1, summary.PoiNodeCount);

        Assert.Equal(1, summary.EdgeCountsByConnector[PedestrianNetworkV2ConnectorKind.Walk]);
        Assert.Equal(1, summary.EdgeCountsByConnector[PedestrianNetworkV2ConnectorKind.Stairs]);
        Assert.Equal(1, summary.EdgeCountsByConnector[PedestrianNetworkV2ConnectorKind.Escalator]);

        Assert.Equal(2, summary.CrossFloorEdgeCount);
        Assert.Equal(1, summary.OneWayEdgeCount);
        Assert.Equal(1, summary.StepFreeEdgeCount);
        Assert.Equal(1, summary.PinnedEdgeCount);
        Assert.Equal(2, summary.RevitKeyedEdgeCount);
        Assert.Equal(1, summary.WaypointEdgeCount);
        Assert.Equal(3, summary.TotalViaWaypointCount);
        Assert.Equal(1, summary.LandingHubTraversalEdgeCount);
        Assert.Equal(1, summary.BlockedEdgeCount);

        // Full f64 precision is preserved on wire points (no f32/mm truncation).
        PedestrianNetworkV2Node walkNode = summary.Document.NodesBySyncKey["node:10000000-0000-4000-8000-000000000901"];
        Assert.Equal(-11990.1234567d, walkNode.At.EastingMeters, 10);
        Assert.Equal(-44345.6543219d, walkNode.At.NorthingMeters, 10);

        Assert.Single(summary.BlockedEdges);
        Assert.Equal(2, summary.BlockedEdges[0].BlockedBy.Count);
        Assert.Contains(summary.Notes, n => n.IndexOf("width_m", StringComparison.OrdinalIgnoreCase) >= 0);
        Assert.Contains(summary.Notes, n => n.IndexOf("suppressed", StringComparison.OrdinalIgnoreCase) >= 0);
    }

    [Fact]
    public void ReviewWithExplicitSiblings_AlignsSampleHubTrioAndClassifiesBlockers()
    {
        ProjectedHandoverV2Document shell = ProjectedHandoverV2Parser.ParseJson(
            ReadSampleHubResource("station-shell.v2.json"),
            ProjectedHandoverV2Contract.StationShellSchema);
        ProjectedHandoverV2Document vertical = ProjectedHandoverV2Parser.ParseJson(
            ReadSampleHubResource("vertical-circulation.v2.json"),
            ProjectedHandoverV2Contract.VerticalCirculationSchema);

        PedestrianNetworkV2ReviewContext context = new()
        {
            ExpectedStationName = "SampleHub",
            ExpectedModelId = "5a3c9e10-0000-4000-8000-00000000a017",
            ExpectedEpsg = 6677U,
            ExpectedRevitFrame = shell.Frame.RevitFrame,
            SiblingShell = shell,
            SiblingVertical = vertical,
        };

        PedestrianNetworkV2ReviewSummary summary = PedestrianNetworkV2ReviewReader.ReviewJson(
            ReadSampleHubResource("pedestrian-network.v2.json"),
            context);

        Assert.Equal(0, summary.InferredDeletionCount);
        Assert.Empty(summary.NetworkOnlyLevelIds);
        PedestrianNetworkV2BlockedEdgeFinding blocked = Assert.Single(summary.BlockedEdges);
        Assert.Equal(new[] { "gate:10000000-0000-4000-8000-0000000003ed" }, blocked.ResolvedSiblingBlockerKeys);
        Assert.Equal(new[] { "30000000-0000-4000-8000-000000000099" }, blocked.UnresolvedOrFeatureIdBlockers);
    }

    [Fact]
    public void ReviewFile_RequiresExplicitPathAndNeverDiscoversSiblingFiles()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "kanizu-netv2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string existingSibling = Path.Combine(tempDir, "pedestrian_network.json");
            File.WriteAllText(existingSibling, ReadSampleHubResource("pedestrian-network.v2.json"), Encoding.UTF8);
            string explicitMissing = Path.Combine(tempDir, "explicit-missing.json");

            Assert.Throws<ArgumentException>(() => PedestrianNetworkV2ReviewReader.Load("   "));
            Assert.Throws<FileNotFoundException>(() => PedestrianNetworkV2ReviewReader.ReviewFile(explicitMissing));

            PedestrianNetworkV2ReviewSummary summary = PedestrianNetworkV2ReviewReader.ReviewFile(existingSibling);
            Assert.Equal(3, summary.EdgeCount);
            Assert.Equal(Path.GetFullPath(existingSibling), summary.Document.SourcePath);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void RejectsGisNetworkV1OverlayExplicitly()
    {
        string gisNetworkV1 = """
        {
          "schema": "kanizu.gis-network",
          "version": 1,
          "model": "5a3c9e10-0000-4000-8000-00000000a017",
          "basedOn": "revit/sample/20261214T000000Z-12345678",
          "epsg": 6677,
          "levels": [],
          "links": [],
          "connectors": [],
          "findings": []
        }
        """;

        ProjectedHandoverV2ValidationException ex = Assert.Throws<ProjectedHandoverV2ValidationException>(
            () => PedestrianNetworkV2ReviewReader.ParseJson(gisNetworkV1));

        Assert.Equal("NET-V2-SCHEMA", ex.Code);
        Assert.Contains("kanizu.gis-network", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsStationShellOrWrongSchemaVersion()
    {
        ProjectedHandoverV2ValidationException shellEx = Assert.Throws<ProjectedHandoverV2ValidationException>(
            () => PedestrianNetworkV2ReviewReader.ParseJson(ReadSampleHubResource("station-shell.v2.json")));
        Assert.Equal("NET-V2-SCHEMA", shellEx.Code);

        JObject wrongVer = CloneSampleNetwork();
        wrongVer["schema_version"] = 1;
        ProjectedHandoverV2ValidationException verEx = Assert.Throws<ProjectedHandoverV2ValidationException>(
            () => PedestrianNetworkV2ReviewReader.ParseObject(wrongVer));
        Assert.Equal("NET-V2-VERSION", verEx.Code);
    }

    [Fact]
    public void RejectsDuplicateJsonKeysAndTrailingContent()
    {
        string dupKeyJson = """
        {
          "schema": "kanizu.pedestrian-network",
          "schema": "kanizu.pedestrian-network"
        }
        """;
        ProjectedHandoverV2ValidationException dupEx = Assert.Throws<ProjectedHandoverV2ValidationException>(
            () => PedestrianNetworkV2ReviewReader.ParseJson(dupKeyJson));
        Assert.Equal("V2-JSON-INVALID", dupEx.Code);

        string trailing = ReadSampleHubResource("pedestrian-network.v2.json") + "\n{}";
        ProjectedHandoverV2ValidationException trailEx = Assert.Throws<ProjectedHandoverV2ValidationException>(
            () => PedestrianNetworkV2ReviewReader.ParseJson(trailing));
        Assert.True(
            trailEx.Code == "V2-JSON-INVALID" || trailEx.Code == "V2-JSON-TRAILING",
            $"Unexpected code: {trailEx.Code}");

        JObject nonFinite = CloneSampleNetwork();
        nonFinite["origin"]!["elevation_tp_m"] = double.NaN;
        ProjectedHandoverV2ValidationException nanEx = Assert.Throws<ProjectedHandoverV2ValidationException>(
            () => PedestrianNetworkV2ReviewReader.ParseObject(nonFinite));
        Assert.Equal("NET-V2-NON-FINITE", nanEx.Code);
    }

    [Fact]
    public void MissingRevitFrameGuard_ProducesNoteByDefaultAndRejectsWhenRequired()
    {
        JObject noRevitFrame = CloneSampleNetwork();
        noRevitFrame["frame"]!["revit_frame"] = JValue.CreateNull();
        PedestrianNetworkV2Document doc = PedestrianNetworkV2ReviewReader.ParseObject(noRevitFrame);

        ProjectedHandoverRevitFrame expectedFrame = new(6677U, -39799.986d, -145667.646d, 10.498d, 0.4084d, "site-default");

        PedestrianNetworkV2ReviewSummary noted = PedestrianNetworkV2ReviewReader.Review(
            doc,
            new PedestrianNetworkV2ReviewContext
            {
                ExpectedEpsg = 6677U,
                ExpectedRevitFrame = expectedFrame,
                RequireRevitFrame = false,
            });
        Assert.Contains(noted.Notes, n => n.IndexOf("revit_frame", StringComparison.OrdinalIgnoreCase) >= 0);

        ProjectedHandoverV2ValidationException reqEx = Assert.Throws<ProjectedHandoverV2ValidationException>(
            () => PedestrianNetworkV2ReviewReader.Review(
                doc,
                new PedestrianNetworkV2ReviewContext
                {
                    ExpectedEpsg = 6677U,
                    ExpectedRevitFrame = expectedFrame,
                    RequireRevitFrame = true,
                }));
        Assert.Equal("NET-V2-REVIT-FRAME-MISMATCH", reqEx.Code);
    }

    [Fact]
    public void RejectsSelfLoopWrongBaseLevelFloorMismatchAndBadSteward()
    {
        // Self-loop edge
        JObject selfLoop = CloneSampleNetwork();
        string n0 = selfLoop["nodes"]![0]!["sync_key"]!.Value<string>()!;
        string n0Id = selfLoop["nodes"]![0]!["node_id"]!.Value<string>()!;
        selfLoop["edges"]![0]!["to"] = n0;
        selfLoop["edges"]![0]!["to_node_id"] = n0Id;
        selfLoop["edges"]![0]!["sync"]!["facets"]!["attrs"]!["to"] = n0;
        RecomputeAllHashes(selfLoop);
        Assert.Equal(
            "NET-V2-EDGE-SELF-LOOP",
            Assert.Throws<ProjectedHandoverV2ValidationException>(
                () => PedestrianNetworkV2ReviewReader.ParseObject(selfLoop)).Code);

        // Node floor_ordinal disagrees with its level's floor_ordinal
        JObject badNodeFloor = CloneSampleNetwork();
        badNodeFloor["nodes"]![0]!["floor_ordinal"] = 5;
        badNodeFloor["nodes"]![0]!["sync"]!["facets"]!["attrs"]!["floor_ordinal"] = 5;
        RecomputeAllHashes(badNodeFloor);
        Assert.Equal(
            "NET-V2-NODE-FLOOR",
            Assert.Throws<ProjectedHandoverV2ValidationException>(
                () => PedestrianNetworkV2ReviewReader.ParseObject(badNodeFloor)).Code);

        // Edge level_id uses upper floor instead of base (lower) floor endpoint
        JObject wrongEdgeLevel = CloneSampleNetwork();
        wrongEdgeLevel["edges"]![1]!["level_id"] = "1F"; // stairs B1F (-1) -> 1F (0) must use base B1F
        RecomputeAllHashes(wrongEdgeLevel);
        Assert.Equal(
            "NET-V2-EDGE-LEVEL",
            Assert.Throws<ProjectedHandoverV2ValidationException>(
                () => PedestrianNetworkV2ReviewReader.ParseObject(wrongEdgeLevel)).Code);

        // Wrong steward on level
        JObject badSteward = CloneSampleNetwork();
        badSteward["levels"]![0]!["sync"]!["steward"] = "kanizu";
        Assert.Equal(
            "NET-V2-SYNC-STEWARD",
            Assert.Throws<ProjectedHandoverV2ValidationException>(
                () => PedestrianNetworkV2ReviewReader.ParseObject(badSteward)).Code);
    }

    [Fact]
    public void RejectsSiblingSuppressedBlockerAndWrongSiblingSchema()
    {
        ProjectedHandoverV2Document shell = ProjectedHandoverV2Parser.ParseJson(
            ReadSampleHubResource("station-shell.v2.json"),
            ProjectedHandoverV2Contract.StationShellSchema);
        ProjectedHandoverV2Document vertical = ProjectedHandoverV2Parser.ParseJson(
            ReadSampleHubResource("vertical-circulation.v2.json"),
            ProjectedHandoverV2Contract.VerticalCirculationSchema);
        PedestrianNetworkV2Document net = PedestrianNetworkV2ReviewReader.ParseJson(
            ReadSampleHubResource("pedestrian-network.v2.json"));

        // Passing vertical document in SiblingShell slot is rejected.
        Assert.Equal(
            "NET-V2-SIBLING-SCHEMA",
            Assert.Throws<ProjectedHandoverV2ValidationException>(() => PedestrianNetworkV2ReviewReader.Review(
                net, new PedestrianNetworkV2ReviewContext { SiblingShell = vertical })).Code);

        // Sibling shell suppressing a blocker key referenced by edge.blocked_by is rejected.
        JObject shellObj = ProjectedHandoverV2Parser.ParseStrictJsonObject(ReadSampleHubResource("station-shell.v2.json"));
        JArray elements = (JArray)shellObj["elements"]!;
        JToken? gateEl = elements.FirstOrDefault(e => (string?)e["sync"]?["key"] == "gate:10000000-0000-4000-8000-0000000003ed");
        Assert.NotNull(gateEl);
        gateEl!.Remove();
        ((JArray)shellObj["suppressed"]!).Add("gate:10000000-0000-4000-8000-0000000003ed");
        List<CanonicalFacetHasher.HandoverIdElement> shellIdEls = elements
            .OfType<JObject>()
            .Select(el => new CanonicalFacetHasher.HandoverIdElement(
                el["kind"]!.Value<string>()!,
                el["sync"]!["key"]!.Value<string>()!,
                ((JObject)el["sync"]!["hashes"]!).Properties().ToDictionary(p => p.Name, p => p.Value.Value<string>()!, StringComparer.Ordinal)))
            .ToList();
        shellObj["handover_id"] = CanonicalFacetHasher.ComputeHandoverId(
            ProjectedHandoverV2Contract.StationShellSchema,
            shell.Model,
            shell.Seq,
            shell.Frame.Epsg,
            shellIdEls,
            ((JArray)shellObj["suppressed"]!).Select(t => t.Value<string>()!).ToList());
        ProjectedHandoverV2Document shellWithSuppressedGate = ProjectedHandoverV2Parser.ParseObject(
            shellObj,
            ProjectedHandoverV2Contract.StationShellSchema);

        Assert.Equal(
            "NET-V2-SIBLING-SUPPRESSED-BLOCKER",
            Assert.Throws<ProjectedHandoverV2ValidationException>(() => PedestrianNetworkV2ReviewReader.Review(
                net, new PedestrianNetworkV2ReviewContext { SiblingShell = shellWithSuppressedGate })).Code);
    }

    [Fact]
    public void RejectsSeqZeroAndSeqRegressionAndParentMismatch()
    {
        JObject zeroSeq = CloneSampleNetwork();
        zeroSeq["seq"] = 0;
        RecomputeAllHashes(zeroSeq);
        ProjectedHandoverV2ValidationException zeroEx = Assert.Throws<ProjectedHandoverV2ValidationException>(
            () => PedestrianNetworkV2ReviewReader.ParseObject(zeroSeq));
        Assert.Equal("NET-V2-SEQ", zeroEx.Code);

        JObject selfParent = CloneSampleNetwork();
        selfParent["parent_handover_id"] = selfParent["handover_id"]!.Value<string>();
        ProjectedHandoverV2ValidationException selfEx = Assert.Throws<ProjectedHandoverV2ValidationException>(
            () => PedestrianNetworkV2ReviewReader.ParseObject(selfParent));
        Assert.Equal("NET-V2-PARENT-HANDOVER-ID", selfEx.Code);

        PedestrianNetworkV2Document doc = PedestrianNetworkV2ReviewReader.ParseJson(
            ReadSampleHubResource("pedestrian-network.v2.json"));

        ProjectedHandoverV2ValidationException regEx = Assert.Throws<ProjectedHandoverV2ValidationException>(
            () => PedestrianNetworkV2ReviewReader.Review(doc, new PedestrianNetworkV2ReviewContext { PreviousSeq = 1UL }));
        Assert.Equal("NET-V2-SEQ-REGRESSION", regEx.Code);

        ProjectedHandoverV2ValidationException parentEx = Assert.Throws<ProjectedHandoverV2ValidationException>(
            () => PedestrianNetworkV2ReviewReader.Review(doc, new PedestrianNetworkV2ReviewContext
            {
                ExpectedParentHandoverId = "h:fedcba9876543210",
            }));
        Assert.Equal("NET-V2-PARENT-MISMATCH", parentEx.Code);
    }

    [Fact]
    public void RejectsMismatchedIdentityAndFrames()
    {
        PedestrianNetworkV2Document doc = PedestrianNetworkV2ReviewReader.ParseJson(
            ReadSampleHubResource("pedestrian-network.v2.json"));

        Assert.Equal(
            "NET-V2-STATION-MISMATCH",
            Assert.Throws<ProjectedHandoverV2ValidationException>(() => PedestrianNetworkV2ReviewReader.Review(
                doc, new PedestrianNetworkV2ReviewContext { ExpectedStationName = "OtherStation" })).Code);

        Assert.Equal(
            "NET-V2-MODEL-MISMATCH",
            Assert.Throws<ProjectedHandoverV2ValidationException>(() => PedestrianNetworkV2ReviewReader.Review(
                doc, new PedestrianNetworkV2ReviewContext { ExpectedModelId = "different-model-guid" })).Code);

        Assert.Equal(
            "NET-V2-FRAME-EPSG-MISMATCH",
            Assert.Throws<ProjectedHandoverV2ValidationException>(() => PedestrianNetworkV2ReviewReader.Review(
                doc, new PedestrianNetworkV2ReviewContext { ExpectedEpsg = 6678U })).Code);

        ProjectedHandoverRevitFrame wrongRevitFrame = new(6677U, -39799.986d, -145667.646d, 10.498d, 0.9999d, "site-default");
        Assert.Equal(
            "NET-V2-REVIT-FRAME-MISMATCH",
            Assert.Throws<ProjectedHandoverV2ValidationException>(() => PedestrianNetworkV2ReviewReader.Review(
                doc, new PedestrianNetworkV2ReviewContext { ExpectedRevitFrame = wrongRevitFrame })).Code);

        // Unbound model ("") is rejected when caller expects a specific model unless AllowUnboundModel is explicitly true.
        JObject unbound = CloneSampleNetwork();
        unbound["model"] = "";
        RecomputeAllHashes(unbound);
        PedestrianNetworkV2Document unboundDoc = PedestrianNetworkV2ReviewReader.ParseObject(unbound);
        Assert.Equal(
            "NET-V2-MODEL-MISMATCH",
            Assert.Throws<ProjectedHandoverV2ValidationException>(() => PedestrianNetworkV2ReviewReader.Review(
                unboundDoc, new PedestrianNetworkV2ReviewContext { ExpectedModelId = "5a3c9e10-0000-4000-8000-00000000a017" })).Code);

        PedestrianNetworkV2ReviewSummary allowedUnbound = PedestrianNetworkV2ReviewReader.Review(
            unboundDoc,
            new PedestrianNetworkV2ReviewContext
            {
                ExpectedModelId = "5a3c9e10-0000-4000-8000-00000000a017",
                AllowUnboundModel = true,
            });
        Assert.Equal(string.Empty, allowedUnbound.Model);
    }

    [Fact]
    public void RejectsBadFrameConstantsOriginAndRevitFrameEpsg()
    {
        JObject badHeightBasis = CloneSampleNetwork();
        badHeightBasis["frame"]!["height_basis"] = "tp";
        Assert.Equal(
            "NET-V2-FRAME-HEIGHT-BASIS",
            Assert.Throws<ProjectedHandoverV2ValidationException>(
                () => PedestrianNetworkV2ReviewReader.ParseObject(badHeightBasis)).Code);

        JObject badRevitEpsg = CloneSampleNetwork();
        badRevitEpsg["frame"]!["revit_frame"]!["epsg"] = 6678;
        Assert.Equal(
            "NET-V2-FRAME-REVIT",
            Assert.Throws<ProjectedHandoverV2ValidationException>(
                () => PedestrianNetworkV2ReviewReader.ParseObject(badRevitEpsg)).Code);

        JObject badOriginLat = CloneSampleNetwork();
        badOriginLat["origin"]!["wgs84"] = new JArray(139.7, 95.0);
        Assert.Equal(
            "NET-V2-ORIGIN",
            Assert.Throws<ProjectedHandoverV2ValidationException>(
                () => PedestrianNetworkV2ReviewReader.ParseObject(badOriginLat)).Code);
    }

    [Fact]
    public void RejectsBadFacetHashAndBadHandoverId()
    {
        JObject badNodeHash = CloneSampleNetwork();
        badNodeHash["nodes"]![0]!["sync"]!["hashes"]!["geometry"] = "0000000000000000";
        Assert.Equal(
            "NET-V2-HASH-MISMATCH",
            Assert.Throws<ProjectedHandoverV2ValidationException>(
                () => PedestrianNetworkV2ReviewReader.ParseObject(badNodeHash)).Code);

        JObject badEdgeHash = CloneSampleNetwork();
        badEdgeHash["edges"]![0]!["sync"]!["hashes"]!["attrs"] = "ffffffffffffffff";
        Assert.Equal(
            "NET-V2-HASH-MISMATCH",
            Assert.Throws<ProjectedHandoverV2ValidationException>(
                () => PedestrianNetworkV2ReviewReader.ParseObject(badEdgeHash)).Code);

        JObject badHandoverId = CloneSampleNetwork();
        badHandoverId["handover_id"] = "h:0000000000000000";
        Assert.Equal(
            "NET-V2-HANDOVER-ID-MISMATCH",
            Assert.Throws<ProjectedHandoverV2ValidationException>(
                () => PedestrianNetworkV2ReviewReader.ParseObject(badHandoverId)).Code);
    }

    [Fact]
    public void RejectsFacetDriftEvenWhenRehashed()
    {
        JObject driftedCost = CloneSampleNetwork();
        driftedCost["edges"]![1]!["sync"]!["facets"]!["attrs"]!["cost_permille"] = 1250; // wrong: 1.2505 rounds away from zero to 1251
        RecomputeAllHashes(driftedCost);
        Assert.Equal(
            "NET-V2-EDGE-FACET",
            Assert.Throws<ProjectedHandoverV2ValidationException>(
                () => PedestrianNetworkV2ReviewReader.ParseObject(driftedCost)).Code);

        JObject driftedNodeAt = CloneSampleNetwork();
        ((JArray)driftedNodeAt["nodes"]![0]!["sync"]!["facets"]!["geometry"]!["at"]!)[0] = -11990.5;
        RecomputeAllHashes(driftedNodeAt);
        Assert.Equal(
            "NET-V2-NODE-FACET",
            Assert.Throws<ProjectedHandoverV2ValidationException>(
                () => PedestrianNetworkV2ReviewReader.ParseObject(driftedNodeAt)).Code);

        JObject driftedEdgePts = CloneSampleNetwork();
        ((JArray)driftedEdgePts["edges"]![0]!["sync"]!["facets"]!["geometry"]!["pts"]![0]!)[0] = -11999.0;
        RecomputeAllHashes(driftedEdgePts);
        Assert.Equal(
            "NET-V2-EDGE-GEOM",
            Assert.Throws<ProjectedHandoverV2ValidationException>(
                () => PedestrianNetworkV2ReviewReader.ParseObject(driftedEdgePts)).Code);
    }

    [Fact]
    public void RejectsDuplicateKeysIdsAndSuppressedConflicts()
    {
        JObject dupNodeId = CloneSampleNetwork();
        dupNodeId["nodes"]![1]!["node_id"] = dupNodeId["nodes"]![0]!["node_id"]!.Value<string>();
        RecomputeAllHashes(dupNodeId);
        Assert.Equal(
            "NET-V2-DUPLICATE-NODE-ID",
            Assert.Throws<ProjectedHandoverV2ValidationException>(
                () => PedestrianNetworkV2ReviewReader.ParseObject(dupNodeId)).Code);

        JObject dupEdgeId = CloneSampleNetwork();
        dupEdgeId["edges"]![1]!["edge_id"] = 1;
        RecomputeAllHashes(dupEdgeId);
        Assert.Equal(
            "NET-V2-DUPLICATE-EDGE-ID",
            Assert.Throws<ProjectedHandoverV2ValidationException>(
                () => PedestrianNetworkV2ReviewReader.ParseObject(dupEdgeId)).Code);

        JObject badSuppressedKind = CloneSampleNetwork();
        ((JArray)badSuppressedKind["suppressed"]!).Add("wall:10000000-0000-4000-8000-000000000001");
        RecomputeAllHashes(badSuppressedKind);
        Assert.Equal(
            "NET-V2-SUPPRESSED",
            Assert.Throws<ProjectedHandoverV2ValidationException>(
                () => PedestrianNetworkV2ReviewReader.ParseObject(badSuppressedKind)).Code);

        JObject suppressedConflict = CloneSampleNetwork();
        ((JArray)suppressedConflict["suppressed"]!).Add("node:10000000-0000-4000-8000-000000000901");
        RecomputeAllHashes(suppressedConflict);
        Assert.Equal(
            "NET-V2-SUPPRESSED-CONFLICT",
            Assert.Throws<ProjectedHandoverV2ValidationException>(
                () => PedestrianNetworkV2ReviewReader.ParseObject(suppressedConflict)).Code);
    }

    [Fact]
    public void RejectsDanglingReferencesAndInvalidLandingHubs()
    {
        JObject danglingLevel = CloneSampleNetwork();
        danglingLevel["nodes"]![0]!["level_id"] = "99F";
        danglingLevel["nodes"]![0]!["sync"]!["facets"]!["attrs"]!["level_id"] = "99F";
        RecomputeAllHashes(danglingLevel);
        Assert.Equal(
            "NET-V2-LEVEL-REF",
            Assert.Throws<ProjectedHandoverV2ValidationException>(
                () => PedestrianNetworkV2ReviewReader.ParseObject(danglingLevel)).Code);

        JObject danglingTo = CloneSampleNetwork();
        danglingTo["edges"]![0]!["to"] = "node:10000000-0000-4000-8000-000000000888";
        danglingTo["edges"]![0]!["sync"]!["facets"]!["attrs"]!["to"] = "node:10000000-0000-4000-8000-000000000888";
        RecomputeAllHashes(danglingTo);
        Assert.Equal(
            "NET-V2-EDGE-NODE-REF",
            Assert.Throws<ProjectedHandoverV2ValidationException>(
                () => PedestrianNetworkV2ReviewReader.ParseObject(danglingTo)).Code);

        JObject nonHubLanding = CloneSampleNetwork();
        nonHubLanding["edges"]![1]!["landing_hubs"] = new JArray("node:10000000-0000-4000-8000-000000000901"); // walk node, not landing_hub
        nonHubLanding["edges"]![1]!["sync"]!["facets"]!["attrs"]!["landing_hubs"] = new JArray("node:10000000-0000-4000-8000-000000000901");
        RecomputeAllHashes(nonHubLanding);
        Assert.Equal(
            "NET-V2-LANDING-HUB-REF",
            Assert.Throws<ProjectedHandoverV2ValidationException>(
                () => PedestrianNetworkV2ReviewReader.ParseObject(nonHubLanding)).Code);

        JObject mismatchedNodeId = CloneSampleNetwork();
        mismatchedNodeId["edges"]![0]!["from_node_id"] = "999";
        RecomputeAllHashes(mismatchedNodeId);
        Assert.Equal(
            "NET-V2-EDGE-NODE-ID",
            Assert.Throws<ProjectedHandoverV2ValidationException>(
                () => PedestrianNetworkV2ReviewReader.ParseObject(mismatchedNodeId)).Code);
    }

    [Fact]
    public void RejectsInconsistentScopeAndSiblingMismatches()
    {
        JObject badCompleteScope = CloneSampleNetwork();
        badCompleteScope["scope"]!["kinds"] = new JArray("level", "node");
        Assert.Equal(
            "NET-V2-SCOPE-KIND",
            Assert.Throws<ProjectedHandoverV2ValidationException>(
                () => PedestrianNetworkV2ReviewReader.ParseObject(badCompleteScope)).Code);

        ProjectedHandoverV2Document shell = ProjectedHandoverV2Parser.ParseJson(
            ReadSampleHubResource("station-shell.v2.json"),
            ProjectedHandoverV2Contract.StationShellSchema);

        // Sibling seq mismatch
        JObject diffSeq = CloneSampleNetwork();
        diffSeq["seq"] = 2;
        RecomputeAllHashes(diffSeq);
        PedestrianNetworkV2Document diffSeqDoc = PedestrianNetworkV2ReviewReader.ParseObject(diffSeq);
        Assert.Equal(
            "NET-V2-SIBLING-SEQ-MISMATCH",
            Assert.Throws<ProjectedHandoverV2ValidationException>(() => PedestrianNetworkV2ReviewReader.Review(
                diffSeqDoc, new PedestrianNetworkV2ReviewContext { SiblingShell = shell })).Code);

        // Sibling scope.complete mismatch
        JObject partialNet = CloneSampleNetwork();
        partialNet["scope"]!["complete"] = false;
        PedestrianNetworkV2Document partialNetDoc = PedestrianNetworkV2ReviewReader.ParseObject(partialNet);
        Assert.Equal(
            "NET-V2-SIBLING-SCOPE-MISMATCH",
            Assert.Throws<ProjectedHandoverV2ValidationException>(() => PedestrianNetworkV2ReviewReader.Review(
                partialNetDoc, new PedestrianNetworkV2ReviewContext { SiblingShell = shell })).Code);

        // Sibling level elevation mismatch
        JObject badElev = CloneSampleNetwork();
        badElev["levels"]![1]!["elevation_m"] = 4.0;
        badElev["levels"]![1]!["sync"]!["facets"]!["geometry"]!["elevation_m"] = 4.0;
        // Adjust edge pts heights for 1F nodes so single-doc validation passes and sibling check catches it.
        ((JArray)badElev["edges"]![1]!["sync"]!["facets"]!["geometry"]!["pts"]![1]!)[2] = 5.3; // 4.0 - (-1.3)
        ((JArray)badElev["edges"]![2]!["sync"]!["facets"]!["geometry"]!["pts"]![1]!)[2] = 3.7; // 7.7 - 4.0
        RecomputeAllHashes(badElev);
        PedestrianNetworkV2Document badElevDoc = PedestrianNetworkV2ReviewReader.ParseObject(badElev);
        Assert.Equal(
            "NET-V2-SIBLING-LEVEL-MISMATCH",
            Assert.Throws<ProjectedHandoverV2ValidationException>(() => PedestrianNetworkV2ReviewReader.Review(
                badElevDoc, new PedestrianNetworkV2ReviewContext { SiblingShell = shell })).Code);
    }

    [Fact]
    public void AllowsNetworkOnlyLevelAndPartialScopeEmptyNetwork()
    {
        // Network-only floor B2F absent from SampleHub station-shell.v2.json is valid (matches Rust network_v2.rs).
        ProjectedHandoverV2Document shell = ProjectedHandoverV2Parser.ParseJson(
            ReadSampleHubResource("station-shell.v2.json"),
            ProjectedHandoverV2Contract.StationShellSchema);

        JObject withNetworkOnlyLevel = CloneSampleNetwork();
        JObject b2Geom = new() { ["elevation_m"] = -6.0 };
        JObject b2Level = new()
        {
            ["level_id"] = "B2F",
            ["name"] = "B2F",
            ["building_key"] = "main",
            ["floor_ordinal"] = -2,
            ["elevation_m"] = -6.0,
            ["sync_key"] = "level:B2F",
            ["sync"] = new JObject
            {
                ["key"] = "level:B2F",
                ["steward"] = "revit",
                ["facets"] = new JObject { ["geometry"] = b2Geom },
                ["hashes"] = new JObject { ["geometry"] = CanonicalFacetHasher.HashFacet(b2Geom) },
            },
        };
        ((JArray)withNetworkOnlyLevel["levels"]!).Insert(0, b2Level);
        RecomputeAllHashes(withNetworkOnlyLevel);

        PedestrianNetworkV2ReviewSummary withExtra = PedestrianNetworkV2ReviewReader.Review(
            PedestrianNetworkV2ReviewReader.ParseObject(withNetworkOnlyLevel),
            new PedestrianNetworkV2ReviewContext { SiblingShell = shell });

        Assert.Equal(new[] { "B2F" }, withExtra.NetworkOnlyLevelIds);
        Assert.True(withExtra.Levels.Single(l => l.LevelId == "B2F").IsNetworkOnlyLevel);

        // Partial scope empty network with only levels emitted (matches Rust opts.complete = false).
        JObject emptyPartial = CloneSampleNetwork();
        emptyPartial["scope"] = new JObject
        {
            ["complete"] = false,
            ["kinds"] = new JArray("level"),
        };
        emptyPartial["nodes"] = new JArray();
        emptyPartial["edges"] = new JArray();
        emptyPartial["suppressed"] = new JArray();
        RecomputeAllHashes(emptyPartial);

        PedestrianNetworkV2ReviewSummary emptySummary = PedestrianNetworkV2ReviewReader.Review(
            PedestrianNetworkV2ReviewReader.ParseObject(emptyPartial));
        Assert.False(emptySummary.ScopeComplete);
        Assert.Equal(3, emptySummary.LevelCount);
        Assert.Equal(0, emptySummary.NodeCount);
        Assert.Equal(0, emptySummary.EdgeCount);
        Assert.Equal(0, emptySummary.InferredDeletionCount);
    }
}
