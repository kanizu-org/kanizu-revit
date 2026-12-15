using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Verticals.Geometry;
using RevitGeoSuite.Verticals.Handover;
using RevitGeoSuite.Verticals.Specs;
using Xunit;

namespace RevitGeoSuite.Verticals.Tests;

/// <summary>
/// The reverse (Revit to Kanizu) sequence of <c>vertical_circulation.v2.json</c>: honest partial scope,
/// a monotonic seq bound to its parent, byte-identical reuse when nothing changed, and no stale file
/// left behind when an export cannot write a verified document.
/// </summary>
public sealed class VerticalHandoverV2LineageTests : IDisposable
{
    private const string ModelId = "8d7f3c1e-2b4a-4f1e-9a51-0d3c2e1f4b6a";
    private const uint Epsg = 6677;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vc-lineage-tests", Guid.NewGuid().ToString("N"));

    public VerticalHandoverV2LineageTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string SidecarPath => Path.Combine(_root, VerticalCirculationHandoverV2Exporter.DefaultFileName);

    private static VerticalHandoverV2Options Options(string model = ModelId) => new()
    {
        Epsg = Epsg,
        StationName = "Synthetic Station",
        Model = model,
    };

    private static VerticalHandoverStairInput[] Stairs(double length = 6d) => new[]
    {
        new VerticalHandoverStairInput("m|st-1|0", StairTestFixtures.CreateStraightStair("m|st-1|0", length: length, width: 2d), "1F", "2F"),
    };

    private string? Write(ICollection<string> warnings, double length = 6d, string model = ModelId) =>
        VerticalHandoverV2SidecarWriter.WriteStandalone(SidecarPath, Options(model), warnings, stairs: Stairs(length));

    private string Id() => (string)JObject.Parse(File.ReadAllText(SidecarPath))["handover_id"]!;

    private (ulong Seq, string? Parent) SeqAndParent()
    {
        JObject json = JObject.Parse(File.ReadAllText(SidecarPath));
        return ((ulong)json["seq"]!, (string?)json["parent_handover_id"]);
    }

    private static VerticalHandoverV2Document Draft(double length = 6d, string model = ModelId) =>
        VerticalCirculationHandoverV2Exporter.Build(
            new VerticalHandoverV2Options { Epsg = Epsg, Model = model, Complete = false },
            stairs: Stairs(length));

    [Fact]
    public void Build_RejectsSeqZero()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => VerticalCirculationHandoverV2Exporter.Build(
            new VerticalHandoverV2Options { Epsg = Epsg, Model = ModelId, Seq = 0 },
            stairs: Stairs()));
    }

    [Fact]
    public void Sequence_WithoutPredecessor_StartsAtOneWithoutParent()
    {
        VerticalHandoverV2Document doc = VerticalHandoverV2Lineage.Sequence(Draft(), predecessor: null);

        Assert.Equal(1UL, doc.Seq);
        Assert.Null(doc.ParentHandoverId);
        Assert.Null(VerticalHandoverV2Lineage.Verify(doc));
    }

    [Fact]
    public void Sequence_ChangedContent_BumpsSeqBindsParentAndRecomputesHandoverId()
    {
        VerticalHandoverV2Document first = VerticalHandoverV2Lineage.Sequence(Draft(), null);
        VerticalHandoverV2Document second = VerticalHandoverV2Lineage.Sequence(Draft(length: 7d), first);

        Assert.Equal(2UL, second.Seq);
        Assert.Equal(first.HandoverId, second.ParentHandoverId);
        Assert.NotEqual(first.HandoverId, second.HandoverId);
        Assert.Equal(
            CanonicalFacetHasher.ComputeHandoverId(second.Schema, second.Model, second.Seq, second.Frame.Epsg, second.Elements, second.Suppressed),
            second.HandoverId);
        Assert.Null(VerticalHandoverV2Lineage.Verify(second));
    }

    [Fact]
    public void Sequence_UnchangedContent_ReusesThePredecessorExactly()
    {
        VerticalHandoverV2Document first = VerticalHandoverV2Lineage.Sequence(Draft(), null);
        VerticalHandoverV2Document second = VerticalHandoverV2Lineage.Sequence(Draft(length: 7d), first);
        VerticalHandoverV2Document again = VerticalHandoverV2Lineage.Sequence(Draft(length: 7d), second);

        Assert.Equal(VerticalCirculationHandoverV2Exporter.Serialize(second), VerticalCirculationHandoverV2Exporter.Serialize(again));
        Assert.Equal(2UL, again.Seq);
        Assert.Equal(first.HandoverId, again.ParentHandoverId);
    }

    [Fact]
    public void Sequence_RefusesAPredecessorOfAnotherModel()
    {
        VerticalHandoverV2Document other = VerticalHandoverV2Lineage.Sequence(Draft(model: "other-model"), null);

        Assert.Throws<InvalidDataException>(() => VerticalHandoverV2Lineage.Sequence(Draft(), other));
    }

    [Theory]
    [InlineData("facet")]
    [InlineData("handover_id")]
    [InlineData("seq")]
    [InlineData("source")]
    [InlineData("duplicate")]
    [InlineData("duplicate-key")]
    public void Verify_RejectsInconsistentDocuments(string tamper)
    {
        VerticalHandoverV2Document doc = VerticalCirculationHandoverV2Exporter.Deserialize(
            VerticalCirculationHandoverV2Exporter.Serialize(VerticalHandoverV2Lineage.Sequence(Draft(), null)));
        switch (tamper)
        {
            case "facet":
                doc.Elements[0].Sync.Facets.Attrs!["top_level"] = "9F";
                break;
            case "handover_id":
                doc.HandoverId = "h:0000000000000000";
                break;
            case "seq":
                doc.Seq = 0;
                break;
            case "source":
                doc.Source = "kanizu";
                break;
            case "duplicate":
                doc.Elements.Add(doc.Elements[0]);
                doc.HandoverId = CanonicalFacetHasher.ComputeHandoverId(doc.Schema, doc.Model, doc.Seq, doc.Frame.Epsg, doc.Elements, doc.Suppressed);
                break;
            case "duplicate-key":
                VerticalHandoverV2Element twin = VerticalCirculationHandoverV2Exporter.Deserialize(
                    VerticalCirculationHandoverV2Exporter.Serialize(doc)).Elements[0];
                twin.Id += "-twin";
                doc.Elements.Add(twin);
                doc.HandoverId = CanonicalFacetHasher.ComputeHandoverId(doc.Schema, doc.Model, doc.Seq, doc.Frame.Epsg, doc.Elements, doc.Suppressed);
                break;
        }

        Assert.NotNull(VerticalHandoverV2Lineage.Verify(doc));
    }

    [Fact]
    public void WriteStandalone_FirstExport_WritesPartialScopeSeqOneAndNoTempFiles()
    {
        var warnings = new List<string>();

        Assert.Equal(SidecarPath, Write(warnings));

        Assert.Empty(warnings);
        JObject json = JObject.Parse(File.ReadAllText(SidecarPath));
        Assert.Equal(1UL, (ulong)json["seq"]!);
        Assert.Equal(JTokenType.Null, json["parent_handover_id"]!.Type);
        Assert.False((bool)json["scope"]!["complete"]!);
        Assert.Equal(new[] { "assembly" }, json["scope"]!["kinds"]!.Values<string>());
        Assert.Equal(ModelId, (string?)json["model"]);
        Assert.Equal(Epsg, (uint)json["frame"]!["epsg"]!);
        Assert.Equal(new[] { VerticalCirculationHandoverV2Exporter.DefaultFileName }, Directory.GetFiles(_root).Select(Path.GetFileName));
    }

    [Fact]
    public void WriteStandalone_RepeatWithoutChange_LeavesTheFileUntouched()
    {
        var warnings = new List<string>();
        Write(warnings);
        byte[] before = File.ReadAllBytes(SidecarPath);
        DateTime stamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(SidecarPath, stamp);

        Assert.Equal(SidecarPath, Write(warnings));

        Assert.Empty(warnings);
        Assert.Equal(before, File.ReadAllBytes(SidecarPath));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(SidecarPath));
    }

    [Fact]
    public void WriteStandalone_ChangedContent_ContinuesTheSequenceFromThePreviousDocument()
    {
        var warnings = new List<string>();
        Write(warnings);
        string firstId = (string)JObject.Parse(File.ReadAllText(SidecarPath))["handover_id"]!;

        Write(warnings, length: 7d);

        JObject json = JObject.Parse(File.ReadAllText(SidecarPath));
        Assert.Empty(warnings);
        Assert.Equal(2UL, (ulong)json["seq"]!);
        Assert.Equal(firstId, (string?)json["parent_handover_id"]);
    }

    [Fact]
    public void WriteStandalone_AnotherModelInBetween_KeepsEachModelsSequence()
    {
        var warnings = new List<string>();
        Write(warnings, model: "other-model");
        string otherFirst = Id();
        Write(warnings, length: 7d);
        string ownFirst = Id();
        Write(warnings, length: 8d, model: "other-model");
        Assert.Equal((2UL, otherFirst), SeqAndParent());
        Write(warnings, length: 9d);

        Assert.Empty(warnings);
        Assert.Equal((2UL, ownFirst), SeqAndParent());
        Assert.Equal(ModelId, (string?)JObject.Parse(File.ReadAllText(SidecarPath))["model"]);
    }

    [Fact]
    public void WriteStandalone_UnverifiablePreviousDocument_WritesNothingAndLeavesItUntouched()
    {
        var warnings = new List<string>();
        Write(warnings);
        JObject tampered = JObject.Parse(File.ReadAllText(SidecarPath));
        tampered["seq"] = 7;
        File.WriteAllText(SidecarPath, tampered.ToString());
        byte[] before = File.ReadAllBytes(SidecarPath);

        Assert.Null(Write(warnings, length: 7d));

        Assert.Equal(before, File.ReadAllBytes(SidecarPath));
        Assert.Contains(warnings, w => w.Contains(VerticalCirculationHandoverV2Exporter.DefaultFileName, StringComparison.Ordinal));
    }

    [Fact]
    public void WriteStandalone_UnreadablePreviousDocument_WritesNothingAndLeavesItUntouched()
    {
        var warnings = new List<string>();
        File.WriteAllText(SidecarPath, "{ not json");

        Assert.Null(Write(warnings));

        Assert.Equal("{ not json", File.ReadAllText(SidecarPath));
        Assert.Single(warnings);
    }

    [Fact]
    public void WriteStandalone_WithoutAModelId_WritesNothingAndRemovesTheStaleFile()
    {
        var warnings = new List<string>();
        Write(warnings);

        Assert.Null(Write(warnings, model: "  "));

        Assert.False(File.Exists(SidecarPath));
        Assert.Contains(warnings, w => w.Contains("model id", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void WriteStandalone_NoElements_WritesNothingAndRemovesTheStaleFile()
    {
        var warnings = new List<string>();
        Write(warnings);

        Assert.Null(VerticalHandoverV2SidecarWriter.WriteStandalone(SidecarPath, Options(), warnings));

        Assert.False(File.Exists(SidecarPath));
        Assert.Empty(warnings);
    }

    [Fact]
    public void WriteStandalone_FailedBuild_RemovesTheStaleFileAndWarns()
    {
        var warnings = new List<string>();
        Write(warnings);
        VerticalHandoverV2Options options = Options();
        options.PointTransform = _ => new VerticalPoint2D(double.NaN, 0d);

        Assert.Null(VerticalHandoverV2SidecarWriter.WriteStandalone(SidecarPath, options, warnings, stairs: Stairs()));

        Assert.False(File.Exists(SidecarPath));
        Assert.Single(warnings);
    }

    [Fact]
    public void Resequence_ContinuesFromThePredecessorFileOrReusesItWhenUnchanged()
    {
        string predecessor = Path.Combine(_root, "published.json");
        VerticalCirculationHandoverV2Exporter.WriteToFile(predecessor, VerticalHandoverV2Lineage.Sequence(Draft(), null));
        string staged = Path.Combine(_root, "staged.json");

        VerticalCirculationHandoverV2Exporter.WriteToFile(staged, VerticalHandoverV2Lineage.Sequence(Draft(), null));
        VerticalHandoverV2Lineage.Resequence(staged, predecessor);
        Assert.Equal(File.ReadAllBytes(predecessor), File.ReadAllBytes(staged));

        VerticalCirculationHandoverV2Exporter.WriteToFile(staged, VerticalHandoverV2Lineage.Sequence(Draft(length: 7d), null));
        VerticalHandoverV2Lineage.Resequence(staged, predecessor);
        JObject json = JObject.Parse(File.ReadAllText(staged));
        Assert.Equal(2UL, (ulong)json["seq"]!);
        Assert.Equal((string?)JObject.Parse(File.ReadAllText(predecessor))["handover_id"], (string?)json["parent_handover_id"]);

        VerticalCirculationHandoverV2Exporter.WriteToFile(staged, VerticalHandoverV2Lineage.Sequence(Draft(length: 7d), null));
        VerticalHandoverV2Lineage.Resequence(staged, predecessorPath: null);
        Assert.Equal(1UL, (ulong)JObject.Parse(File.ReadAllText(staged))["seq"]!);
    }

    [Fact]
    public void Resequence_RefusesAnInvalidPredecessor()
    {
        string predecessor = Path.Combine(_root, "published.json");
        File.WriteAllText(predecessor, "{}");
        string staged = Path.Combine(_root, "staged.json");
        VerticalCirculationHandoverV2Exporter.WriteToFile(staged, VerticalHandoverV2Lineage.Sequence(Draft(), null));

        Assert.ThrowsAny<InvalidDataException>(() => VerticalHandoverV2Lineage.Resequence(staged, predecessor));
    }
}
