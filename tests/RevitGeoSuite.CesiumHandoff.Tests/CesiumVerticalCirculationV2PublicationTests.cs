using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.CesiumHandoff;
using RevitGeoSuite.Verticals.Geometry;
using RevitGeoSuite.Verticals.Handover;
using RevitGeoSuite.Verticals.Specs;
using Xunit;

namespace RevitGeoSuite.CesiumHandoff.Tests;

/// <summary>
/// Publication of the reverse vertical-circulation handover: <c>gis.verticalCirculationV2</c> names the
/// file only for a fresh, verified document whose model and EPSG match the manifest and whose seq and
/// parent continue what the destination already holds. Uses synthetic stairs only.
/// </summary>
public sealed class CesiumVerticalCirculationV2PublicationTests : IDisposable
{
    private const string ModelId = "8d7f3c1e-2b4a-4f1e-9a51-0d3c2e1f4b6a";
    private const int Epsg = 6677;

    private readonly string _base = Path.Combine(Path.GetTempPath(), "cesium-vc-tests", Guid.NewGuid().ToString("N"));

    private string Station => Path.Combine(_base, "station");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_base))
            {
                Directory.Delete(_base, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static CesiumPackageBuildInputs Inputs(string? modelId = ModelId, int gisEpsg = Epsg) => new()
    {
        BuildingId = "tower",
        BuildingName = "Synthetic Tower",
        SourceModel = "Tower.rvt",
        DocumentKey = "doc-key",
        GeneratorVersion = "1.0.0",
        ProjectEpsg = Epsg,
        CoordinateMode = "SharedCoordinates",
        GisEpsg = gisEpsg,
        ModelId = modelId,
    };

    private static StairSpec Stair(double length) => new(
        "m|st-1|0",
        "L1",
        0d,
        "L2",
        3.6d,
        new[]
        {
            new StairRunSpec(
                "m|st-1|0-run1",
                new[] { new VerticalPoint2D(0d, 1d), new VerticalPoint2D(length, 1d) },
                VerticalPolygon2D.FromRectangle(0d, 0d, length, 2d),
                2d,
                0d,
                3.6d,
                18,
                length / 18d),
        },
        Array.Empty<StairLandingSpec>());

    /// <summary>What the floor-plan export writes into a fresh staging <c>gis/</c>: seq 1, no parent.</summary>
    private static void StageExport(CesiumPackageLayout layout, double length, string model = ModelId, uint epsg = Epsg)
    {
        File.WriteAllText(Path.Combine(layout.GisDirectory, "tower.gpkg"), "GPKG");
        var warnings = new List<string>();
        string? written = VerticalHandoverV2SidecarWriter.WriteDraft(
            Path.Combine(layout.GisDirectory, VerticalCirculationHandoverV2Exporter.DefaultFileName),
            new VerticalHandoverV2Options { Epsg = epsg, StationName = "Synthetic Tower", Model = model },
            warnings,
            stairs: new[]
            {
                new VerticalHandoverStairInput("m|st-1|0", Stair(length), "1F", "2F"),
            });
        Assert.NotNull(written);
        Assert.Empty(warnings);
    }

    private static string StagedSidecar(CesiumPackageLayout layout) =>
        Path.Combine(layout.GisDirectory, VerticalCirculationHandoverV2Exporter.DefaultFileName);

    /// <summary>A send as the add-in makes it: <see cref="CesiumVerticalCirculationV2.PublishPackage"/> under the station's lock.</summary>
    private (CesiumPackageManifest Manifest, CesiumPackageLayout Layout, List<string> Warnings) SendToStation(
        double length,
        string? manifestModelId = ModelId,
        int gisEpsg = Epsg,
        Action<CesiumPackageLayout>? beforeManifest = null,
        bool stage = true,
        string? station = null)
    {
        station ??= Station;
        CesiumPackageLayout staging = CesiumStationFolder.CreateStagingLayout(station);
        if (stage)
        {
            StageExport(staging, length);
        }
        else
        {
            File.WriteAllText(Path.Combine(staging.GisDirectory, "tower.gpkg"), "GPKG");
        }

        var warnings = new List<string>();
        CesiumPackageBuildInputs inputs = Inputs(manifestModelId, gisEpsg);
        bool committed = false;
        CesiumPackageLayout published = CesiumVerticalCirculationV2.PublishPackage(
            CesiumVerticalCirculationDestination.StationFolder(station),
            new CesiumPackageLayoutBuilder(),
            staging,
            inputs,
            stage ? StagedSidecar(staging) : null,
            (staged, predecessor) =>
            {
                VerticalHandoverV2Lineage.Resequence(staged, predecessor);
                beforeManifest?.Invoke(staging);
            },
            warnings,
            () => committed = true,
            CancellationToken.None,
            out CesiumPackageManifest manifest);
        Assert.True(committed);
        return (manifest, published, warnings);
    }

    /// <summary>A send by a writer that does not take the station's lock (an older add-in): only the manifest-time re-check protects it.</summary>
    private (CesiumPackageManifest Manifest, CesiumPackageLayout Layout, List<string> Warnings) SendUnlocked(
        double length,
        string? manifestModelId = ModelId,
        int gisEpsg = Epsg,
        Action<CesiumPackageLayout>? beforeManifest = null)
    {
        CesiumPackageLayout staging = CesiumStationFolder.CreateStagingLayout(Station);
        StageExport(staging, length);
        var warnings = new List<string>();
        CesiumVerticalCirculationV2Input? declared = CesiumVerticalCirculationV2.Prepare(
            StagedSidecar(staging),
            manifestModelId,
            () => CesiumVerticalCirculationV2.FindStationHead(Station, manifestModelId),
            VerticalHandoverV2Lineage.Resequence,
            warnings);
        beforeManifest?.Invoke(staging);
        CesiumPackageBuildInputs inputs = Inputs(manifestModelId, gisEpsg);
        inputs.GisVerticalCirculationV2 = declared;
        CesiumPackageManifest manifest = new CesiumPackageLayoutBuilder().WriteManifest(staging, inputs, warnings);
        CesiumPackageLayout published = CesiumStationFolder.Publish(staging, Station, manifest);
        return (manifest, published, warnings);
    }

    private static JObject PublishedDocument(CesiumPackageLayout layout) =>
        JObject.Parse(File.ReadAllText(StagedSidecar(layout)));

    [Fact]
    public void FirstSend_DeclaresTheVerifiedFileAndHashesIt()
    {
        var (manifest, layout, warnings) = SendToStation(length: 6d);

        Assert.Empty(warnings);
        Assert.Equal(CesiumVerticalCirculationV2.PackagePath, manifest.Gis!.VerticalCirculationV2);
        Assert.Equal(
            CesiumPackageContentHasher.Compute(layout.RootDirectory, new[] { "gis/tower.gpkg", CesiumVerticalCirculationV2.PackagePath }),
            manifest.ContentHash);
        JObject doc = PublishedDocument(layout);
        Assert.Equal(1UL, (ulong)doc["seq"]!);
        Assert.False((bool)doc["scope"]!["complete"]!);
        Assert.Contains("\"verticalCirculationV2\": \"gis/vertical_circulation.v2.json\"", File.ReadAllText(layout.ManifestPath), StringComparison.Ordinal);
    }

    [Fact]
    public void RepeatSendWithoutChange_ReusesTheSameDocumentAndContentHash()
    {
        var first = SendToStation(length: 6d);
        var second = SendToStation(length: 6d);

        Assert.Empty(second.Warnings);
        Assert.Equal(first.Manifest.ContentHash, second.Manifest.ContentHash);
        Assert.Equal(File.ReadAllBytes(StagedSidecar(first.Layout)), File.ReadAllBytes(StagedSidecar(second.Layout)));
        Assert.Equal(CesiumVerticalCirculationV2.PackagePath, second.Manifest.Gis!.VerticalCirculationV2);
    }

    [Fact]
    public void ChangedSend_ContinuesTheSequenceFromThePreviousPublishedPackage()
    {
        var first = SendToStation(length: 6d);
        var second = SendToStation(length: 7d);
        var third = SendToStation(length: 8d);

        Assert.Empty(third.Warnings);
        JObject firstDoc = PublishedDocument(first.Layout);
        JObject secondDoc = PublishedDocument(second.Layout);
        JObject thirdDoc = PublishedDocument(third.Layout);
        Assert.Equal(2UL, (ulong)secondDoc["seq"]!);
        Assert.Equal((string?)firstDoc["handover_id"], (string?)secondDoc["parent_handover_id"]);
        Assert.Equal(3UL, (ulong)thirdDoc["seq"]!);
        Assert.Equal((string?)secondDoc["handover_id"], (string?)thirdDoc["parent_handover_id"]);
        Assert.NotEqual(first.Manifest.ContentHash, second.Manifest.ContentHash);
    }

    [Fact]
    public void PublicationByAnotherSenderAfterSequencing_OmitsTheReviewData()
    {
        var result = SendUnlocked(length: 6d, beforeManifest: _ => SendUnlocked(length: 9d));

        Assert.Null(result.Manifest.Gis!.VerticalCirculationV2);
        Assert.False(File.Exists(StagedSidecar(result.Layout)));
        Assert.Contains(result.Warnings, w => w.IndexOf(VerticalCirculationHandoverV2Exporter.DefaultFileName, StringComparison.Ordinal) >= 0);
        Assert.Equal(CesiumPackageContentHasher.Compute(result.Layout.RootDirectory, new[] { "gis/tower.gpkg" }), result.Manifest.ContentHash);
    }

    [Fact]
    public void ForkedSequence_WithDifferentHandoverIdsAtTheSameSeq_OmitsTheReviewData()
    {
        SendToStation(length: 6d);
        var a = SendToStation(length: 7d);
        // Rewind a copy of a's version so its seq-2 document differs: two seq-2 heads with different ids.
        string copy = Path.Combine(Path.GetDirectoryName(a.Layout.RootDirectory)!, Path.GetFileName(a.Layout.RootDirectory) + "-9");
        CopyDirectory(a.Layout.RootDirectory, copy);
        var copyLayout = new CesiumPackageLayout(copy);
        VerticalHandoverV2Document doc = VerticalCirculationHandoverV2Exporter.Deserialize(File.ReadAllText(StagedSidecar(copyLayout)));
        doc.Suppressed.Add("assembly:other");
        doc.HandoverId = CanonicalFacetHasher.ComputeHandoverId(doc.Schema, doc.Model, doc.Seq, doc.Frame.Epsg, doc.Elements, doc.Suppressed);
        VerticalCirculationHandoverV2Exporter.WriteToFile(StagedSidecar(copyLayout), doc);

        CesiumVerticalCirculationHead head = CesiumVerticalCirculationV2.FindStationHead(Station, ModelId);

        Assert.Equal(CesiumVerticalCirculationHeadState.Invalid, head.State);
        Assert.Contains("seq 2", head.Reason, StringComparison.Ordinal);

        var next = SendToStation(length: 10d);
        Assert.Null(next.Manifest.Gis!.VerticalCirculationV2);
        Assert.False(File.Exists(StagedSidecar(next.Layout)));
        Assert.Contains(next.Warnings, w => w.IndexOf("seq 2", StringComparison.Ordinal) >= 0);
    }

    [Fact]
    public void ModelIdOfTheManifestMustMatchTheDocumentExactly()
    {
        var (manifest, layout, warnings) = SendToStation(length: 6d, manifestModelId: ModelId.ToUpperInvariant());

        Assert.Null(manifest.Gis!.VerticalCirculationV2);
        Assert.False(File.Exists(StagedSidecar(layout)));
        Assert.Contains(warnings, w => w.IndexOf("model", StringComparison.OrdinalIgnoreCase) >= 0);
    }

    [Fact]
    public void GisEpsgOfTheManifestMustMatchTheDocumentFrame()
    {
        var (manifest, layout, warnings) = SendToStation(length: 6d, gisEpsg: 6676);

        Assert.Null(manifest.Gis!.VerticalCirculationV2);
        Assert.False(File.Exists(StagedSidecar(layout)));
        Assert.Contains(warnings, w => w.IndexOf("6676", StringComparison.Ordinal) >= 0);
    }

    [Fact]
    public void WithoutAModelId_NothingIsDeclaredOrShipped()
    {
        var (manifest, layout, warnings) = SendToStation(length: 6d, manifestModelId: null);

        Assert.Null(manifest.Gis!.VerticalCirculationV2);
        Assert.False(File.Exists(StagedSidecar(layout)));
        Assert.NotEmpty(warnings);
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("seq0")]
    [InlineData("source")]
    public void DocumentsThatClaimMoreThanTheExportProves_AreNotDeclared(string tamper)
    {
        var result = SendToStation(length: 6d, beforeManifest: staging =>
        {
            JObject doc = JObject.Parse(File.ReadAllText(StagedSidecar(staging)));
            switch (tamper)
            {
                case "complete":
                    doc["scope"]!["complete"] = true;
                    break;
                case "seq0":
                    doc["seq"] = 0;
                    break;
                case "source":
                    doc["source"] = "kanizu";
                    break;
            }

            File.WriteAllText(StagedSidecar(staging), doc.ToString());
        });

        Assert.Null(result.Manifest.Gis!.VerticalCirculationV2);
        Assert.False(File.Exists(StagedSidecar(result.Layout)));
        Assert.NotEmpty(result.Warnings);
    }

    [Fact]
    public void UndeclaredSidecarInStaging_IsNeitherDeclaredHashedNorShipped()
    {
        CesiumPackageLayout staging = CesiumStationFolder.CreateStagingLayout(Station);
        StageExport(staging, length: 6d);
        var warnings = new List<string>();

        CesiumPackageManifest manifest = new CesiumPackageLayoutBuilder().WriteManifest(staging, Inputs(), warnings);

        Assert.Null(manifest.Gis!.VerticalCirculationV2);
        Assert.False(File.Exists(StagedSidecar(staging)));
        Assert.Equal(CesiumPackageContentHasher.Compute(staging.RootDirectory, new[] { "gis/tower.gpkg" }), manifest.ContentHash);
        Assert.Single(warnings);
    }

    [Fact]
    public void InPlacePublication_ContinuesTheSequenceAndKeepsOwnership()
    {
        string destination = Path.Combine(_base, "package");
        var builder = new CesiumPackageLayoutBuilder();
        string? firstId = null;
        for (int run = 0; run < 3; run++)
        {
            var (manifest, published, warnings) = PublishInPlace(destination, length: 6d + run);

            Assert.Empty(warnings);
            Assert.Equal(CesiumVerticalCirculationV2.PackagePath, manifest.Gis!.VerticalCirculationV2);
            JObject doc = PublishedDocument(published);
            Assert.Equal((ulong)(run + 1), (ulong)doc["seq"]!);
            if (run == 1)
            {
                Assert.Equal(firstId, (string?)doc["parent_handover_id"]);
            }

            firstId = (string?)doc["handover_id"];
        }

        builder.ValidatePublishDestination(destination);
    }

    [Fact]
    public void OlderManifestWithoutTheField_StillOwnsAndHashesItsSiblingFile()
    {
        string root = Path.Combine(_base, "legacy");
        var layout = new CesiumPackageLayout(root);
        Directory.CreateDirectory(layout.GisDirectory);
        File.WriteAllText(Path.Combine(layout.GisDirectory, "tower.gpkg"), "GPKG");
        File.WriteAllText(StagedSidecar(layout), "{\"legacy\":true}");
        var manifest = new CesiumPackageManifest
        {
            PackageId = "legacy",
            Gis = new CesiumPackageGis { Artifacts = new List<CesiumPackageGisArtifact> { new() { Path = "gis/tower.gpkg" } } },
        };
        File.WriteAllText(layout.ManifestPath, CesiumPackageManifestSerializer.Serialize(manifest));

        new CesiumPackageLayoutBuilder().ValidatePublishDestination(root);
    }

    [Fact]
    public void ManifestThatDeclaresTheField_DoesNotOwnAnUndeclaredSibling()
    {
        string root = Path.Combine(_base, "declared");
        var layout = new CesiumPackageLayout(root);
        Directory.CreateDirectory(Path.Combine(layout.GisDirectory, "review"));
        File.WriteAllText(Path.Combine(layout.GisDirectory, "tower.gpkg"), "GPKG");
        File.WriteAllText(Path.Combine(layout.GisDirectory, "review", "vc.json"), "{}");
        File.WriteAllText(StagedSidecar(layout), "{\"stale\":true}");
        var manifest = new CesiumPackageManifest
        {
            PackageId = "declared",
            Gis = new CesiumPackageGis
            {
                Artifacts = new List<CesiumPackageGisArtifact> { new() { Path = "gis/tower.gpkg" } },
                VerticalCirculationV2 = "gis/review/vc.json",
            },
        };
        File.WriteAllText(layout.ManifestPath, CesiumPackageManifestSerializer.Serialize(manifest));

        InvalidOperationException refused = Assert.Throws<InvalidOperationException>(
            () => new CesiumPackageLayoutBuilder().ValidatePublishDestination(root));
        Assert.Contains("gis/vertical_circulation.v2.json", refused.Message);
    }

    [Theory]
    [InlineData("../outside.json")]
    [InlineData("tiles/vertical_circulation.v2.json")]
    [InlineData("gis/../cesium-package.json")]
    public void DeclaredPathOutsideGis_IsRefusedByOwnershipChecks(string declared)
    {
        string root = Path.Combine(_base, "bad");
        var layout = new CesiumPackageLayout(root);
        Directory.CreateDirectory(layout.GisDirectory);
        File.WriteAllText(Path.Combine(layout.GisDirectory, "tower.gpkg"), "GPKG");
        var manifest = new CesiumPackageManifest
        {
            PackageId = "bad",
            Gis = new CesiumPackageGis
            {
                Artifacts = new List<CesiumPackageGisArtifact> { new() { Path = "gis/tower.gpkg" } },
                VerticalCirculationV2 = declared,
            },
        };
        File.WriteAllText(layout.ManifestPath, CesiumPackageManifestSerializer.Serialize(manifest));

        Assert.Throws<InvalidOperationException>(() => new CesiumPackageLayoutBuilder().ValidatePublishDestination(root));
    }

    [Fact]
    public void ManifestField_RoundTripsAsAPackageRelativeString()
    {
        var manifest = new CesiumPackageManifest
        {
            PackageId = "p",
            Gis = new CesiumPackageGis { VerticalCirculationV2 = CesiumVerticalCirculationV2.PackagePath },
        };

        string json = CesiumPackageManifestSerializer.Serialize(manifest);
        Assert.Equal(CesiumVerticalCirculationV2.PackagePath, (string?)JObject.Parse(json)["gis"]!["verticalCirculationV2"]);
        Assert.Equal(CesiumVerticalCirculationV2.PackagePath, CesiumPackageManifestSerializer.Deserialize(json).Gis!.VerticalCirculationV2);
        Assert.DoesNotContain("verticalCirculationV2", CesiumPackageManifestSerializer.Serialize(new CesiumPackageManifest { Gis = new CesiumPackageGis() }), StringComparison.Ordinal);
    }

    private (CesiumPackageManifest Manifest, CesiumPackageLayout Layout, List<string> Warnings) PublishInPlace(
        string destination,
        double length,
        string modelId = ModelId,
        bool stage = true)
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout staging = builder.CreateStagingLayout(destination);
        if (stage)
        {
            StageExport(staging, length, model: modelId);
        }
        else
        {
            File.WriteAllText(Path.Combine(staging.GisDirectory, "tower.gpkg"), "GPKG");
        }

        var warnings = new List<string>();
        CesiumPackageLayout published = CesiumVerticalCirculationV2.PublishPackage(
            CesiumVerticalCirculationDestination.InPlace(destination),
            builder,
            staging,
            Inputs(modelId),
            stage ? StagedSidecar(staging) : null,
            VerticalHandoverV2Lineage.Resequence,
            warnings,
            () => { },
            CancellationToken.None,
            out CesiumPackageManifest manifest);
        return (manifest, published, warnings);
    }

    private static (ulong Seq, string? Parent, string Id) Lineage(CesiumPackageLayout layout)
    {
        JObject doc = PublishedDocument(layout);
        return ((ulong)doc["seq"]!, (string?)doc["parent_handover_id"], (string)doc["handover_id"]!);
    }

    private IEnumerable<string> PublishedVersions() =>
        Directory.GetDirectories(Path.Combine(Station, CesiumStationFolder.RevitDirectoryName))
            .Where(model => !Path.GetFileName(model).StartsWith(".", StringComparison.Ordinal))
            .SelectMany(Directory.GetDirectories);

    // ---- one writer at a time, across threads, processes and machines ----

    [Fact]
    public async Task ConcurrentSendersToOneStation_ChainInsteadOfForking()
    {
        string first = Lineage(SendToStation(length: 6d).Layout).Id;
        using var sequenced = new CountdownEvent(2);
        (CesiumPackageManifest Manifest, CesiumPackageLayout Layout, List<string> Warnings) Send(double length) =>
            SendToStation(length, beforeManifest: _ =>
            {
                // Both senders sequence before either publishes, unless the station's lock keeps one waiting.
                sequenced.Signal();
                sequenced.Wait(TimeSpan.FromSeconds(2));
            });

        (CesiumPackageManifest Manifest, CesiumPackageLayout Layout, List<string> Warnings)[] sends = await Task.WhenAll(Task.Run(() => Send(7d)), Task.Run(() => Send(8d)));

        Assert.All(sends, send => Assert.Empty(send.Warnings));
        var chain = sends.Select(send => Lineage(send.Layout)).OrderBy(l => l.Seq).ToArray();
        Assert.Equal(2UL, chain[0].Seq);
        Assert.Equal(first, chain[0].Parent);
        Assert.Equal(3UL, chain[1].Seq);
        Assert.Equal(chain[0].Id, chain[1].Parent);
        Assert.Equal(CesiumVerticalCirculationHeadState.Found, CesiumVerticalCirculationV2.FindStationHead(Station, ModelId).State);
    }

    [Fact]
    public async Task SendWaitsForTheStationsLock_AndCancelsCleanly()
    {
        SendToStation(length: 6d);
        int versions = PublishedVersions().Count();
        CesiumVerticalCirculationDestination destination = CesiumVerticalCirculationDestination.StationFolder(Station);
        CesiumPackageLayout staging = CesiumStationFolder.CreateStagingLayout(Station);
        StageExport(staging, length: 7d);
        bool committed = false;
        using var cts = new CancellationTokenSource();
        Task send;
        using (destination.Lock(CancellationToken.None))
        {
            send = Task.Run(() => CesiumVerticalCirculationV2.PublishPackage(
                destination, new CesiumPackageLayoutBuilder(), staging, Inputs(), StagedSidecar(staging), VerticalHandoverV2Lineage.Resequence, new List<string>(),
                () => committed = true, cts.Token, out _));
            Assert.NotSame(send, await Task.WhenAny(send, Task.Delay(500)));
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
        }

        Assert.False(committed);
        Assert.Equal(versions, PublishedVersions().Count());
        Assert.False(File.Exists(staging.ManifestPath));
        Assert.Equal(1UL, CesiumVerticalCirculationV2.FindStationHead(Station, ModelId).Seq);
    }

    [Fact]
    public void UnavailableDestination_FailsBeforeAnythingIsPublished()
    {
        string blocked = Path.Combine(_base, "blocked");
        Directory.CreateDirectory(_base);
        File.WriteAllText(blocked, "a file where the package folder should be");
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout staging = CesiumStationFolder.CreateStagingLayout(Station);
        StageExport(staging, length: 6d);
        bool committed = false;

        Assert.ThrowsAny<IOException>(() => CesiumVerticalCirculationV2.PublishPackage(
            CesiumVerticalCirculationDestination.InPlace(blocked), builder, staging, Inputs(), StagedSidecar(staging), VerticalHandoverV2Lineage.Resequence, new List<string>(),
            () => committed = true, CancellationToken.None, out _));

        Assert.False(committed);
        Assert.Equal("a file where the package folder should be", File.ReadAllText(blocked));
    }

    // ---- the sequence survives skipped, pruned, replaced and other models' packages ----

    [Fact]
    public void StationVersionsPrunedByKanizu_DoNotRestartTheSequence()
    {
        SendToStation(length: 6d);
        var second = SendToStation(length: 7d);
        string secondId = Lineage(second.Layout).Id;
        SendToStation(length: 0d, stage: false);
        foreach (string version in PublishedVersions().ToList())
        {
            if (CesiumStationFolder.TryReadManifest(version)?.Gis?.VerticalCirculationV2 != null)
            {
                Directory.Delete(version, recursive: true);
            }
        }

        var next = SendToStation(length: 8d);

        Assert.Empty(next.Warnings);
        Assert.Equal((3UL, secondId), (Lineage(next.Layout).Seq, Lineage(next.Layout).Parent));
    }

    [Fact]
    public void InPlace_PackageWithoutReviewDataInBetween_DoesNotRestartTheSequence()
    {
        string destination = Path.Combine(_base, "package");
        var first = PublishInPlace(destination, length: 6d);
        string firstId = Lineage(first.Layout).Id;
        var skipped = PublishInPlace(destination, length: 0d, stage: false);
        Assert.Null(skipped.Manifest.Gis!.VerticalCirculationV2);

        var next = PublishInPlace(destination, length: 7d);

        Assert.Empty(next.Warnings);
        Assert.Equal((2UL, firstId), (Lineage(next.Layout).Seq, Lineage(next.Layout).Parent));
        new CesiumPackageLayoutBuilder().ValidatePublishDestination(destination);
    }

    [Fact]
    public void InPlace_AnotherModelInBetween_KeepsEachModelsSequence()
    {
        const string other = "0b9a5e7c-1d2f-4a3b-8c4d-5e6f7a8b9c0d";
        string destination = Path.Combine(_base, "package");
        string firstId = Lineage(PublishInPlace(destination, length: 6d).Layout).Id;
        string otherId = Lineage(PublishInPlace(destination, length: 6d, modelId: other).Layout).Id;

        var back = PublishInPlace(destination, length: 7d);
        Assert.Empty(back.Warnings);
        Assert.Equal((2UL, firstId), (Lineage(back.Layout).Seq, Lineage(back.Layout).Parent));

        var otherAgain = PublishInPlace(destination, length: 8d, modelId: other);
        Assert.Empty(otherAgain.Warnings);
        Assert.Equal((2UL, otherId), (Lineage(otherAgain.Layout).Seq, Lineage(otherAgain.Layout).Parent));
    }

    [Fact]
    public void InPlace_PackagePublishedBeforeTheLineageStore_IsRecordedBeforeItIsReplaced()
    {
        string destination = Path.Combine(_base, "package");
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout staging = builder.CreateStagingLayout(destination);
        StageExport(staging, length: 6d);
        CesiumPackageBuildInputs inputs = Inputs();
        inputs.GisVerticalCirculationV2 = CesiumVerticalCirculationV2.Prepare(
            StagedSidecar(staging), ModelId, () => CesiumVerticalCirculationHead.None, VerticalHandoverV2Lineage.Resequence, new List<string>());
        builder.WriteManifest(staging, inputs);
        string legacyId = Lineage(builder.PublishLayout(staging, destination)).Id;
        Assert.False(Directory.Exists(Path.Combine(destination, VerticalHandoverV2LineageStore.FolderName)));

        PublishInPlace(destination, length: 0d, stage: false);
        var next = PublishInPlace(destination, length: 7d);

        Assert.Equal((2UL, legacyId), (Lineage(next.Layout).Seq, Lineage(next.Layout).Parent));
    }

    [Fact]
    public void CorruptLineageRecord_OmitsTheReviewDataAndKeepsTheRecord()
    {
        SendToStation(length: 6d);
        string record = CesiumVerticalCirculationDestination.StationFolder(Station).RecordPath(ModelId);
        File.WriteAllText(record, "{ truncated");

        var next = SendToStation(length: 7d);

        Assert.Null(next.Manifest.Gis!.VerticalCirculationV2);
        Assert.False(File.Exists(StagedSidecar(next.Layout)));
        Assert.Contains(next.Warnings, w => w.IndexOf(record, StringComparison.Ordinal) >= 0);
        Assert.Equal("{ truncated", File.ReadAllText(record));
    }

    [Fact]
    public void LineageAndLock_StayOutOfEveryPackage()
    {
        var sent = SendToStation(length: 6d);
        string destination = Path.Combine(_base, "package");
        var inPlace = PublishInPlace(destination, length: 6d);

        // The station keeps them in revit/.kanizu-lineage, the in-place package beside tiles/ and gis/.
        Assert.True(File.Exists(CesiumVerticalCirculationDestination.StationFolder(Station).LockPath));
        Assert.True(File.Exists(CesiumVerticalCirculationDestination.InPlace(destination).LockPath));
        Assert.Empty(Directory.GetFileSystemEntries(sent.Layout.RootDirectory, ".*", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFileSystemEntries(inPlace.Layout.GisDirectory, ".*", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFileSystemEntries(inPlace.Layout.TilesDirectory, ".*", SearchOption.AllDirectories));
        foreach (var (manifest, layout) in new[] { (sent.Manifest, sent.Layout), (inPlace.Manifest, inPlace.Layout) })
        {
            Assert.Equal(
                CesiumPackageContentHasher.Compute(layout.RootDirectory, new[] { "gis/tower.gpkg", CesiumVerticalCirculationV2.PackagePath }),
                manifest.ContentHash);
        }

        // Neither a version nor staging is left as a model folder entry Kanizu would read.
        Assert.All(
            Directory.GetDirectories(Path.Combine(Station, CesiumStationFolder.RevitDirectoryName)).Select(Path.GetFileName),
            name => Assert.False(name!.StartsWith(CesiumStationFolder.StagingPrefix, StringComparison.Ordinal)));
        new CesiumPackageLayoutBuilder().ValidatePublishDestination(destination);
    }

    [Fact]
    public void FirstPublicationsWithoutReviewData_WorkOnEmptyDestinations()
    {
        var sent = SendToStation(length: 0d, stage: false, station: Path.Combine(_base, "empty-station"));
        var inPlace = PublishInPlace(Path.Combine(_base, "empty-package"), length: 0d, stage: false);

        Assert.Null(sent.Manifest.Gis!.VerticalCirculationV2);
        Assert.Null(inPlace.Manifest.Gis!.VerticalCirculationV2);
        Assert.Empty(sent.Warnings);
        Assert.Empty(inPlace.Warnings);
    }

    // ---- the outgoing model's lineage, proven content, and contradictions ----

    private const string OtherModel = "0b9a5e7c-1d2f-4a3b-8c4d-5e6f7a8b9c0d";

    /// <summary>An in-place package published by an add-in that predates the lineage store: no record is kept.</summary>
    private static string PublishLegacyInPlace(string destination, double length)
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout staging = builder.CreateStagingLayout(destination);
        StageExport(staging, length);
        CesiumPackageBuildInputs inputs = Inputs();
        inputs.GisVerticalCirculationV2 = CesiumVerticalCirculationV2.Prepare(
            StagedSidecar(staging), ModelId, () => CesiumVerticalCirculationHead.None, VerticalHandoverV2Lineage.Resequence, new List<string>());
        builder.WriteManifest(staging, inputs);
        return Lineage(builder.PublishLayout(staging, destination)).Id;
    }

    [Fact]
    public void InPlace_LegacyPackageReplacedByAnotherModel_IsRecordedForItsOwnModel()
    {
        string destination = Path.Combine(_base, "package");
        string legacyId = PublishLegacyInPlace(destination, length: 6d);

        var other = PublishInPlace(destination, length: 7d, modelId: OtherModel);
        var back = PublishInPlace(destination, length: 8d);

        Assert.Empty(other.Warnings);
        Assert.Empty(back.Warnings);
        Assert.Equal((2UL, legacyId), (Lineage(back.Layout).Seq, Lineage(back.Layout).Parent));
    }

    [Fact]
    public void InPlace_PublishedButUnrecordedHandover_IsRecordedBeforeAnotherModelReplacesIt()
    {
        string destination = Path.Combine(_base, "package");
        string record = CesiumVerticalCirculationDestination.InPlace(destination).RecordPath(ModelId);
        PublishInPlace(destination, length: 6d);
        string firstRecord = File.ReadAllText(record);
        string secondId = Lineage(PublishInPlace(destination, length: 7d).Layout).Id;
        // The second send was interrupted after its package was published and before it was recorded.
        File.WriteAllText(record, firstRecord);

        var other = PublishInPlace(destination, length: 7d, modelId: OtherModel);
        var back = PublishInPlace(destination, length: 8d);

        Assert.Empty(other.Warnings);
        Assert.Empty(back.Warnings);
        Assert.Equal((3UL, secondId), (Lineage(back.Layout).Seq, Lineage(back.Layout).Parent));
    }

    [Fact]
    public void InPlace_ReplacementInterruptedBeforeItsManifest_IsNotAdoptedAsAHandover()
    {
        string destination = Path.Combine(_base, "package");
        var first = PublishInPlace(destination, length: 6d);
        string firstId = Lineage(first.Layout).Id;
        string record = CesiumVerticalCirculationDestination.InPlace(destination).RecordPath(ModelId);
        string firstRecord = File.ReadAllText(record);

        // A replacement got as far as swapping gis/ in, but its manifest never followed.
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout staging = builder.CreateStagingLayout(destination);
        StageExport(staging, length: 7d);
        CesiumPackageBuildInputs inputs = Inputs();
        inputs.GisVerticalCirculationV2 = CesiumVerticalCirculationV2.Prepare(
            StagedSidecar(staging), ModelId, () => CesiumVerticalCirculationV2.FindPackageHead(destination, ModelId), VerticalHandoverV2Lineage.Resequence, new List<string>());
        builder.WriteManifest(staging, inputs);
        string phantomId = Lineage(staging).Id;
        Directory.Move(first.Layout.GisDirectory, Path.Combine(_base, "interrupted-backup-gis"));
        Directory.Move(staging.GisDirectory, first.Layout.GisDirectory);

        Assert.Equal(CesiumVerticalCirculationHeadState.Invalid, CesiumVerticalCirculationV2.FindPackageHead(destination, ModelId).State);
        var healing = PublishInPlace(destination, length: 8d);

        Assert.Null(healing.Manifest.Gis!.VerticalCirculationV2);
        Assert.Contains(healing.Warnings, w => w.IndexOf("contentHash", StringComparison.Ordinal) >= 0);
        Assert.Equal(firstRecord, File.ReadAllText(record));

        var next = PublishInPlace(destination, length: 8d);
        Assert.Empty(next.Warnings);
        Assert.Equal((2UL, firstId), (Lineage(next.Layout).Seq, Lineage(next.Layout).Parent));
        Assert.NotEqual(phantomId, Lineage(next.Layout).Parent);
    }

    [Fact]
    public void InPlace_OutgoingModelWithAContradictoryHistory_KeepsItsRecordAndWarns()
    {
        string destination = Path.Combine(_base, "package");
        string record = CesiumVerticalCirculationDestination.InPlace(destination).RecordPath(ModelId);
        PublishInPlace(destination, length: 6d);
        PublishInPlace(destination, length: 7d);
        // The record now names a seq-1 handover the published seq-2 one does not continue.
        string otherBranch = Path.Combine(_base, "other-branch");
        PublishInPlace(otherBranch, length: 9d);
        string foreignRecord = File.ReadAllText(CesiumVerticalCirculationDestination.InPlace(otherBranch).RecordPath(ModelId));
        File.WriteAllText(record, foreignRecord);

        var other = PublishInPlace(destination, length: 7d, modelId: OtherModel);

        Assert.Equal(CesiumVerticalCirculationV2.PackagePath, other.Manifest.Gis!.VerticalCirculationV2);
        Assert.Contains(other.Warnings, w => w.IndexOf(record, StringComparison.Ordinal) >= 0);
        Assert.Equal(foreignRecord, File.ReadAllText(record));
    }

    [Theory]
    [InlineData("scope-false")]
    [InlineData("frame-string")]
    [InlineData("array")]
    [InlineData("model-object")]
    [InlineData("seq-negative")]
    public void CorruptLineageRecord_DoesNotStopAnOrdinarySend(string corruption)
    {
        SendToStation(length: 6d);
        string record = CesiumVerticalCirculationDestination.StationFolder(Station).RecordPath(ModelId);
        JObject doc = JObject.Parse(File.ReadAllText(record));
        string corrupt = corruption switch
        {
            "scope-false" => Set(doc, "scope", false),
            "frame-string" => Set(doc, "frame", "6677"),
            "array" => "[" + doc.ToString() + "]",
            "model-object" => Set(doc, "model", new JObject { ["id"] = ModelId }),
            _ => Set(doc, "seq", -1),
        };
        File.WriteAllText(record, corrupt);

        var ordinary = SendToStation(length: 0d, stage: false);
        Assert.Null(ordinary.Manifest.Gis!.VerticalCirculationV2);
        Assert.Equal(CesiumVerticalCirculationHeadState.Invalid, CesiumVerticalCirculationV2.FindStationHead(Station, ModelId).State);

        var withReviewData = SendToStation(length: 7d);
        Assert.Null(withReviewData.Manifest.Gis!.VerticalCirculationV2);
        Assert.Contains(withReviewData.Warnings, w => w.IndexOf(record, StringComparison.Ordinal) >= 0);
        Assert.Equal(corrupt, File.ReadAllText(record));

        static string Set(JObject target, string name, JToken value)
        {
            target[name] = value;
            return target.ToString();
        }
    }

    [Fact]
    public void CorruptLineageRecord_DoesNotStopAnOrdinaryInPlacePublication()
    {
        string destination = Path.Combine(_base, "package");
        PublishInPlace(destination, length: 6d);
        string record = CesiumVerticalCirculationDestination.InPlace(destination).RecordPath(ModelId);
        JObject doc = JObject.Parse(File.ReadAllText(record));
        doc["scope"] = false;
        File.WriteAllText(record, doc.ToString());

        var other = PublishInPlace(destination, length: 6d, modelId: OtherModel);
        var ordinary = PublishInPlace(destination, length: 0d, stage: false);

        Assert.Equal(CesiumVerticalCirculationV2.PackagePath, other.Manifest.Gis!.VerticalCirculationV2);
        Assert.Null(ordinary.Manifest.Gis!.VerticalCirculationV2);
        Assert.Equal(doc.ToString(), File.ReadAllText(record));
    }

    [Fact]
    public void SameHandoverIdWithADifferentParent_IsAContradiction()
    {
        string x = Path.Combine(_base, "x"), y = Path.Combine(_base, "y");
        var x1 = SendToStation(length: 6d, station: x);
        SendToStation(length: 7d, station: y);
        var x2 = SendToStation(length: 8d, station: x);
        var y2 = SendToStation(length: 8d, station: y);
        // The same second contents give the same handover id on both stations, chained to different parents.
        Assert.Equal(Lineage(x2.Layout).Id, Lineage(y2.Layout).Id);
        Assert.NotEqual(Lineage(x2.Layout).Parent, Lineage(y2.Layout).Parent);
        // Kanizu pruned x's seq 1, so only the two seq-2 handovers can tell the branches apart.
        Directory.Delete(x1.Layout.RootDirectory, recursive: true);
        string recordX = CesiumVerticalCirculationDestination.StationFolder(x).RecordPath(ModelId);
        File.Copy(CesiumVerticalCirculationDestination.StationFolder(y).RecordPath(ModelId), recordX, overwrite: true);
        string copied = File.ReadAllText(recordX);

        CesiumVerticalCirculationHead head = CesiumVerticalCirculationV2.FindStationHead(x, ModelId);
        var next = SendToStation(length: 9d, station: x);

        Assert.Equal(CesiumVerticalCirculationHeadState.Invalid, head.State);
        Assert.Contains("parent", head.Reason, StringComparison.Ordinal);
        Assert.Null(next.Manifest.Gis!.VerticalCirculationV2);
        Assert.NotEmpty(next.Warnings);
        Assert.Equal(copied, File.ReadAllText(recordX));
    }

    [Fact]
    public void VersionThatDoesNotContinueTheVersionBelowIt_IsAContradiction()
    {
        string y = Path.Combine(_base, "y");
        SendToStation(length: 7d, station: y);
        var y2 = SendToStation(length: 8d, station: y);
        var z1 = SendToStation(length: 6d);
        // A valid seq-2 package of the same model, but chained to another station's seq 1.
        CopyDirectory(y2.Layout.RootDirectory, Path.Combine(Path.GetDirectoryName(z1.Layout.RootDirectory)!, Path.GetFileName(y2.Layout.RootDirectory) + "-copied"));

        CesiumVerticalCirculationHead head = CesiumVerticalCirculationV2.FindStationHead(Station, ModelId);
        var next = SendToStation(length: 9d);

        Assert.Equal(CesiumVerticalCirculationHeadState.Invalid, head.State);
        Assert.Contains("seq 1", head.Reason, StringComparison.Ordinal);
        Assert.Null(next.Manifest.Gis!.VerticalCirculationV2);
        Assert.NotEmpty(next.Warnings);
    }

    [Fact]
    public void PrunedVersionsBetweenCompatibleOnes_StillChain()
    {
        SendToStation(length: 6d);
        var second = SendToStation(length: 7d);
        var third = SendToStation(length: 8d);
        Directory.Delete(second.Layout.RootDirectory, recursive: true);

        var next = SendToStation(length: 9d);

        Assert.Empty(next.Warnings);
        Assert.Equal((4UL, Lineage(third.Layout).Id), (Lineage(next.Layout).Seq, Lineage(next.Layout).Parent));
    }

    [Fact]
    public void UnrecordedVersionWhoseContentDoesNotMatchItsManifest_IsNotAdopted()
    {
        SendToStation(length: 6d);
        var second = SendToStation(length: 7d);
        string record = CesiumVerticalCirculationDestination.StationFolder(Station).RecordPath(ModelId);
        string secondRecord = File.ReadAllText(record);
        File.Delete(record);
        File.WriteAllText(Path.Combine(second.Layout.GisDirectory, "tower.gpkg"), "CHANGED");

        CesiumVerticalCirculationHead head = CesiumVerticalCirculationV2.FindStationHead(Station, ModelId);
        var next = SendToStation(length: 8d);

        Assert.Equal(CesiumVerticalCirculationHeadState.Invalid, head.State);
        Assert.Contains("contentHash", head.Reason, StringComparison.Ordinal);
        Assert.Null(next.Manifest.Gis!.VerticalCirculationV2);
        Assert.False(File.Exists(record));

        // The same version, proven by the station's own record, needs no re-hash and still chains.
        File.WriteAllText(record, secondRecord);
        var proven = SendToStation(length: 8d);
        Assert.Empty(proven.Warnings);
        Assert.Equal((3UL, Lineage(second.Layout).Id), (Lineage(proven.Layout).Seq, Lineage(proven.Layout).Parent));
    }

    [Fact]
    public void UnrecordedVersionThatMatchesItsManifest_IsAdoptedAndRecorded()
    {
        SendToStation(length: 6d);
        var second = SendToStation(length: 7d);
        string record = CesiumVerticalCirculationDestination.StationFolder(Station).RecordPath(ModelId);
        string secondRecord = File.ReadAllText(record);
        File.Delete(record);

        var ordinary = SendToStation(length: 0d, stage: false);

        Assert.Empty(ordinary.Warnings);
        Assert.Equal(secondRecord, File.ReadAllText(record));
        var next = SendToStation(length: 8d);
        Assert.Equal((3UL, Lineage(second.Layout).Id), (Lineage(next.Layout).Seq, Lineage(next.Layout).Parent));
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }

        foreach (string dir in Directory.GetDirectories(source))
        {
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
        }
    }
}
