using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.ProjectMetadata;
using RevitGeoSuite.SharedUI.Web.Contracts;
using Xunit;

namespace RevitGeoSuite.Core.Tests;

/// <summary>
/// The project height answer through the real confirmation flow, with two stand-in documents in place of Revit.
/// The stand-in host stores the GeoProjectInfo payload as JSON and edits it with the same payload functions the
/// Revit storage uses. What needs live Revit is listed in the report: reading the placement and the transaction.
/// </summary>
public sealed class HeightDatumVerificationTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void AFirstSendWithoutAnyEarlierExportPublishesTpOnlyAfterTheUserConfirmsIt()
    {
        var host = new FakeHost();
        FakeDocument a = FakeDocument.Georeferenced("a", modelId: null);

        Snapshot before = host.Snapshot(a);
        Assert.Null(before.Status.Answer);
        Assert.False(before.Status.Stale);
        Assert.NotNull(before.Status.Frame);
        Assert.Equal("unknown", Export(a));

        host.Confirm(a, before, "TP");

        Snapshot after = host.Snapshot(a);
        Assert.Equal("TP", after.Status.Answer);
        Assert.False(after.Status.Stale);
        Assert.Equal("TP", Export(a));
        // The confirmation gave the model its id in the same transaction, so a later Send does not change the frame.
        Assert.False(string.IsNullOrWhiteSpace(JObject.Parse(a.Payload!).Value<string>("ModelId")));
    }

    [Fact]
    public void NotTpIsKeptDistinctFromUnansweredButNeverPublished()
    {
        var host = new FakeHost();
        FakeDocument a = FakeDocument.Georeferenced("a");
        host.Confirm(a, host.Snapshot(a), "notTp");

        Assert.Equal("notTp", host.Snapshot(a).Status.Answer);
        Assert.Equal("unknown", Export(a));
    }

    [Fact]
    public void AReviewOfAnOlderRevisionOrFrameIsRefusedBeforeAnyWrite()
    {
        var host = new FakeHost();
        FakeDocument a = FakeDocument.Georeferenced("a");
        Snapshot reviewed = host.Snapshot(a);
        string before = a.Payload!;

        host.Edit();
        Assert.Equal(HeightDatumRefusal.ReviewStale, host.Refusal(a, reviewed, "TP"));

        Snapshot again = host.Snapshot(a);
        Assert.Equal(HeightDatumRefusal.ReviewStale, host.Refusal(a, again.WithFrame("hdf1:other"), "TP"));
        Assert.Equal(HeightDatumRefusal.ReviewStale, host.Refusal(a, again.WithRevision(null), "TP"));
        Assert.Equal(before, a.Payload);
    }

    [Fact]
    public void ASwitchToAnotherProjectOrBackRefusesTheEarlierReview()
    {
        var host = new FakeHost();
        FakeDocument a = FakeDocument.Georeferenced("a");
        FakeDocument b = FakeDocument.Georeferenced("b");
        Snapshot reviewedA = host.Snapshot(a);

        // Confirming A while B is active, and A's review sent against B, are both refused.
        host.Observe(b);
        Assert.Equal(HeightDatumRefusal.DocumentChanged, host.Refusal(b, reviewedA, "TP"));
        // Back to A: the review predates the switch.
        Assert.Equal(HeightDatumRefusal.ReviewStale, host.Refusal(a, reviewedA, "TP"));
        Assert.Equal(HeightDatumRefusal.DocumentChanged, host.Refusal(null, reviewedA, "TP"));
        Assert.Null(host.Snapshot(a).Status.Answer);
        Assert.Null(host.Snapshot(b).Status.Answer);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("yes")]
    [InlineData("unknown")]
    [InlineData("T.P.")]
    public void AMissingBlankOrUnrecognizedAnswerIsRefused(string? answer)
    {
        var host = new FakeHost();
        FakeDocument a = FakeDocument.Georeferenced("a");
        Assert.Equal(HeightDatumRefusal.AnswerInvalid, host.Refusal(a, host.Snapshot(a), answer));
        Assert.Null(host.Snapshot(a).Status.Answer);
    }

    [Fact]
    public void AProjectWithoutAVerifiableFrameCannotBeConfirmed()
    {
        var host = new FakeHost();
        FakeDocument a = FakeDocument.Georeferenced("a");
        a.Payload = JsonConvert.SerializeObject(new GeoProjectInfo { ModelId = "m-a" });

        Snapshot snapshot = host.Snapshot(a);
        Assert.Null(snapshot.Status.Frame);
        Assert.Equal(HeightDatumRefusal.FrameUnavailable, host.Refusal(a, snapshot, "TP"));

        a.Payload = null;
        Assert.Equal(HeightDatumRefusal.FrameUnavailable, host.Refusal(a, host.Snapshot(a), "notTp"));
    }

    [Fact]
    public void TpIsRefusedForANonTpVerticalDatumButNotInferredFromATpOne()
    {
        var host = new FakeHost();
        FakeDocument a = FakeDocument.Georeferenced("a", verticalEpsg: 5703);
        Assert.Equal(HeightDatumRefusal.CrsIncompatible, host.Refusal(a, host.Snapshot(a), "TP"));
        host.Confirm(a, host.Snapshot(a), "notTp");

        // EPSG 6695 (the default JGD2011 vertical) and a verified georeference confirm nothing on their own.
        FakeDocument b = FakeDocument.Georeferenced("b", verticalEpsg: JapanVerticalDatums.Jgd2011Epsg);
        GeoProjectInfo info = JsonConvert.DeserializeObject<GeoProjectInfo>(b.Payload!)!;
        info.Confidence = GeoConfidenceLevel.Verified;
        b.Payload = JsonConvert.SerializeObject(info);
        Assert.Null(host.Snapshot(b).Status.Answer);
        Assert.Equal("unknown", Export(b));
    }

    [Fact]
    public void UnrelatedEditsSaveAsAndAnUnchangedSyncKeepTheAnswer()
    {
        var host = new FakeHost();
        FakeDocument a = FakeDocument.Georeferenced("a");
        host.Confirm(a, host.Snapshot(a), "TP");

        // Edits, Save As (same creation GUID and model id) and the station folder are not part of the frame.
        host.Edit();
        GeoProjectInfo info = JsonConvert.DeserializeObject<GeoProjectInfo>(a.Payload!)!;
        info.GisStationFolder = @"\\share\station";
        info.SetupSource = "re-saved";
        a.Payload = JsonConvert.SerializeObject(info);
        a.Title = "renamed by Save As";

        // A sync that writes the same station and placement back.
        info.StationId = "synthetic";
        a.Payload = JsonConvert.SerializeObject(info);

        Snapshot snapshot = host.Snapshot(a);
        Assert.Equal("TP", snapshot.Status.Answer);
        Assert.False(snapshot.Status.Stale);
        Assert.Equal("TP", Export(a));
    }

    [Theory]
    [InlineData("site")]
    [InlineData("reanchor")]
    [InlineData("basePoint")]
    [InlineData("surveyPoint")]
    [InlineData("rotation")]
    [InlineData("sharedOrigin")]
    [InlineData("crs")]
    [InlineData("vertical")]
    [InlineData("station")]
    [InlineData("modelId")]
    public void AChangedFrameMakesTheAnswerStaleAndExportsUnknown(string change)
    {
        var host = new FakeHost();
        FakeDocument a = FakeDocument.Georeferenced("a");
        host.Confirm(a, host.Snapshot(a), "TP");
        GeoProjectInfo info = JsonConvert.DeserializeObject<GeoProjectInfo>(a.Payload!)!;

        switch (change)
        {
            case "site": a.LocationUniqueId = "location-2"; break;
            case "reanchor": info.Origin = new ProjectOrigin { Latitude = 35.7, Longitude = 139.7, ElevationMeters = 3.5 }; break;
            case "basePoint": a.ProjectBasePoint = new[] { 10.0, 0, 0, 1010.0, 2000.0, 30.0 }; break;
            case "surveyPoint": a.SurveyPoint = new[] { 0.0, 0, 0.5, 1000.0, 2000.0, 30.5 }; break;
            case "rotation": a.AngleRadians += 0.01; break;
            case "sharedOrigin": a.InternalOriginShared = new[] { 1000.0, 2000.0, 31.0 }; break;
            case "crs": info.ProjectCrs = new CrsReference { EpsgCode = 6678 }; break;
            case "vertical": info.VerticalDatumEpsg = JapanVerticalDatums.Jgd2024Epsg; break;
            case "station": info.StationUuid = "00000000-0000-0000-0000-000000000002"; break;
            case "modelId": info.ModelId = "another-model"; break;
        }

        a.Payload = JsonConvert.SerializeObject(info);
        Snapshot snapshot = host.Snapshot(a);
        Assert.Equal("TP", snapshot.Status.Answer);
        Assert.True(snapshot.Status.Stale);
        Assert.Equal("unknown", Export(a));

        // Reviewing again and confirming the new frame makes it current.
        host.Confirm(a, snapshot, "TP");
        Assert.Equal("TP", Export(a));
    }

    [Fact]
    public void AnAnswerCopiedFromATemplateOrAnotherModelReadsAsUnanswered()
    {
        var host = new FakeHost();
        FakeDocument template = FakeDocument.Georeferenced("template");
        host.Confirm(template, host.Snapshot(template), "TP");

        // A new project from the template carries the template's stored record but gets its own creation GUID.
        FakeDocument created = FakeDocument.Georeferenced("created");
        created.Payload = template.Payload;

        Snapshot snapshot = host.Snapshot(created);
        Assert.Null(snapshot.Status.Answer);
        Assert.False(snapshot.Status.Stale);
        Assert.Equal("unknown", Export(created));
    }

    [Fact]
    public void InvalidOrTamperedMetadataReadsAsUnansweredAndKeepsTheRestOfTheRecord()
    {
        var host = new FakeHost();
        FakeDocument a = FakeDocument.Georeferenced("a");
        host.Confirm(a, host.Snapshot(a), "TP");
        JObject stored = JObject.Parse(a.Payload!);

        foreach (JToken broken in new JToken[]
        {
            "TP",
            new JObject { ["Answer"] = "TP", ["Frame"] = 12, ["Placement"] = "x" },
            new JObject { ["Answer"] = "TP", ["Frame"] = stored["HeightDatumVerification"]!["Frame"], ["Placement"] = new JObject { ["SurveyPoint"] = "abc" } },
            new JObject { ["Answer"] = "yes", ["Frame"] = stored["HeightDatumVerification"]!["Frame"], ["Placement"] = stored["HeightDatumVerification"]!["Placement"] },
            new JObject { ["Answer"] = "TP", ["Frame"] = "hdf1:forged", ["Placement"] = stored["HeightDatumVerification"]!["Placement"] },
        })
        {
            JObject copy = (JObject)stored.DeepClone();
            copy["HeightDatumVerification"] = broken;
            a.Payload = copy.ToString();

            GeoProjectInfo? info = JsonConvert.DeserializeObject<GeoProjectInfo>(a.Payload);
            Assert.NotNull(info);
            Assert.Equal(6677, info!.ProjectCrs!.EpsgCode);
            Snapshot snapshot = host.Snapshot(a);
            Assert.Null(snapshot.Status.Answer);
            Assert.Equal("unknown", Export(a));
        }

        // An edited placement no longer produces the stored frame either.
        JObject tampered = (JObject)stored.DeepClone();
        tampered["HeightDatumVerification"]!["Placement"]!["VerticalEpsg"] = 6695;
        a.Payload = tampered.ToString();
        Assert.Null(host.Snapshot(a).Status.Answer);
    }

    [Fact]
    public void TheWriteKeepsUnrelatedSavedMetadataAsStored()
    {
        var host = new FakeHost();
        FakeDocument a = FakeDocument.Georeferenced("a");
        JObject original = JObject.Parse(a.Payload!);
        original["FieldFromANewerVersion"] = new JObject { ["kept"] = true };
        original["SetupSource"] = "survey";
        a.Payload = original.ToString(Formatting.None);

        host.Confirm(a, host.Snapshot(a), "TP");

        JObject written = JObject.Parse(a.Payload!);
        Assert.True(written["FieldFromANewerVersion"]!.Value<bool>("kept"));
        Assert.Equal("survey", written.Value<string>("SetupSource"));
        foreach (JProperty property in original.Properties().Where(p => p.Name != "ModelId"))
        {
            Assert.True(JToken.DeepEquals(property.Value, written[property.Name]), property.Name);
        }
    }

    [Fact]
    public void AFailedWriteChangesNothing()
    {
        var host = new FakeHost();
        FakeDocument a = FakeDocument.Georeferenced("a", modelId: null);
        string before = a.Payload!;

        a.ReadOnly = true;
        Assert.Equal(HeightDatumRefusal.WriteFailed, host.Refusal(a, host.Snapshot(a), "TP"));
        a.ReadOnly = false;

        // The readback disagrees: the change is rolled back, model id included.
        a.BreakReadback = true;
        Assert.Equal(HeightDatumRefusal.WriteFailed, host.Refusal(a, host.Snapshot(a), "TP"));
        Assert.Equal(before, a.Payload);
    }

    [Fact]
    public void AnExportPublishesTpOnlyForTheSameVerifiedFrameAtPreparationAndPublish()
    {
        var host = new FakeHost();
        FakeDocument a = FakeDocument.Georeferenced("a");
        host.Confirm(a, host.Snapshot(a), "TP");
        HeightDatumStatus prepared = host.Snapshot(a).Status;

        Assert.Equal("TP", HeightDatumExport.Resolve(prepared, host.Snapshot(a).Status));
        Assert.Equal("TP", HeightDatumExport.Resolve(prepared, prepared, "unknown"));
        // A client that says otherwise demotes, and one that claims T.P. cannot promote.
        Assert.Equal("unknown", HeightDatumExport.Resolve(prepared, prepared, "notTp"));
        Assert.False(HeightDatumExport.ClaimNotPublished("unknown", prepared, "notTp"));
        FakeDocument b = FakeDocument.Georeferenced("b");
        HeightDatumStatus unanswered = host.Snapshot(b).Status;
        Assert.Equal("unknown", HeightDatumExport.Resolve(unanswered, unanswered, "TP"));
        Assert.True(HeightDatumExport.ClaimNotPublished("unknown", unanswered, "TP"));

        // The frame changed during the export.
        a.LocationUniqueId = "moved";
        HeightDatumStatus atPublish = host.Snapshot(a).Status;
        Assert.Equal("unknown", HeightDatumExport.Resolve(prepared, atPublish));
        Assert.True(HeightDatumExport.ClaimNotPublished("unknown", atPublish));
    }

    [Fact]
    public void TpIsPublishedOnlyForAnAnchorHeightTheVerifiedFrameAccountsFor()
    {
        // After a re-anchor: the survey point (internal 3 m) at 20 m T.P., so internal 0 sits at 17 m.
        const double ft = 0.3048;
        var host = new FakeHost();
        FakeDocument a = FakeDocument.Georeferenced("a");
        a.InternalOriginShared = new[] { 1000.0, 2000.0, 17.0 / ft };
        a.SurveyPoint = new[] { 0.0, 0, 3.0 / ft, 1000.0, 2000.0, 20.0 / ft };
        a.ProjectBasePoint = new[] { 0.0, 0, 0, 1000.0, 2000.0, 17.0 / ft };
        host.Confirm(a, host.Snapshot(a), "TP");
        HeightDatumStatus status = host.Snapshot(a).Status;
        HeightDatumPlacement placement = FakeHost.Placement(a)!;
        string Published(HeightDatumPlacement? p, int epsg, double anchorZFeet, double anchorElevation)
        {
            HeightDatumStatus prepared = HeightDatumExport.ForPublishedAnchor(status, p, epsg, anchorZFeet, anchorElevation);
            return HeightDatumExport.Resolve(prepared, status);
        }

        // The live shared height at the anchor's internal point, at the project base point or the survey point.
        Assert.Equal("TP", Published(placement, 6677, 0.0, 17.0));
        Assert.Equal("TP", Published(placement, 6677, 3.0 / ft, 20.0));
        Assert.Equal("TP", Published(placement, 6677, 0.0, 17.0004));
        // The working base saved before the re-anchor: its 10 m would put a 22 m level at 15 m.
        HeightDatumStatus stale = HeightDatumExport.ForPublishedAnchor(status, placement, 6677, 0.0, 10.0);
        Assert.Equal("unknown", HeightDatumExport.Resolve(stale, status));
        Assert.True(HeightDatumExport.ClaimNotPublished("unknown", stale));
        Assert.Equal("unknown", Published(placement, 6677, 0.0, 17.0006));
        // A reference in another horizontal CRS than the one the answer was given for.
        Assert.Equal("unknown", Published(placement, 6676, 0.0, 17.0));
        // A placement other than the one the status was read from, or none.
        FakeDocument b = FakeDocument.Georeferenced("b");
        Assert.Equal("unknown", Published(FakeHost.Placement(b), 6677, 0.0, 17.0));
        Assert.Equal("unknown", Published(null, 6677, 0.0, 17.0));

        // Anything but a verified T.P. passes through unchanged.
        HeightDatumStatus unanswered = host.Snapshot(b).Status;
        Assert.Same(unanswered, HeightDatumExport.ForPublishedAnchor(unanswered, FakeHost.Placement(b), 6677, 0.0, 99.0));
    }

    [Fact]
    public void PublishedWireValuesAreTheOnesTheKanizuPackageReaderKnows()
    {
        // kanizu crates/kanizu-core/src/revit/package.rs: Anchor::height_datum is Tp only for "TP" (ASCII case
        // ignored) and Unknown for anything else, absent included.
        static string KanizuReads(string? value) =>
            value is not null && value.Equals("TP", StringComparison.OrdinalIgnoreCase) ? "Tp" : "Unknown";

        var host = new FakeHost();
        FakeDocument a = FakeDocument.Georeferenced("a");
        FakeDocument b = FakeDocument.Georeferenced("b");
        host.Confirm(a, host.Snapshot(a), "TP");
        host.Confirm(b, host.Snapshot(b), "notTp");

        Assert.Equal("TP", Export(a));
        Assert.Equal("Tp", KanizuReads(Export(a)));
        Assert.Equal("unknown", Export(b));
        Assert.Equal("Unknown", KanizuReads(Export(b)));
        Assert.Equal("Unknown", KanizuReads(HeightDatumStatus.Evaluate(null, null).ExportDatum));
    }

    [Fact]
    public void TheSnapshotAndConfirmContractsUseTheGeneratedWireNames()
    {
        JsonSerializerSettings wire = new()
        {
            ContractResolver = new DefaultContractResolver { NamingStrategy = new CamelCaseNamingStrategy() },
        };
        JObject snapshot = JObject.Parse(JsonConvert.SerializeObject(new ProjectSnapshotResponse
        {
            State = "active",
            HeightDatumAnswer = "TP",
            HeightDatumFrame = "hdf1:abc",
            HeightDatumStale = true,
        }, wire));
        Assert.Equal("TP", snapshot.Value<string>("heightDatumAnswer"));
        Assert.Equal("hdf1:abc", snapshot.Value<string>("heightDatumFrame"));
        Assert.True(snapshot.Value<bool>("heightDatumStale"));

        // Older snapshots without the fields stay readable; absent means unanswered.
        ProjectSnapshotResponse old = JsonConvert.DeserializeObject<ProjectSnapshotResponse>("{\"state\":\"active\",\"revision\":3}")!;
        Assert.Null(old.HeightDatumAnswer);
        Assert.Null(old.HeightDatumStale);

        JObject request = JObject.Parse(JsonConvert.SerializeObject(new ProjectConfirmHeightDatumRequest
        {
            DocumentId = "d",
            Revision = 4,
            HeightDatumFrame = "hdf1:abc",
            Answer = "notTp",
        }, wire));
        Assert.Equal(new[] { "answer", "documentId", "heightDatumFrame", "revision" }, request.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
    }

    [Fact]
    public void NoProductionCodeReadsTheHeightAnswerFromOld3DTilesHistory()
    {
        string src = TestPaths.GetRepoPath("src");
        Regex tilesHistory = new(@"(?i)tiles\w*\??\.LastHeightDatum\b");
        string[] readers = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
            .Where(file => tilesHistory.IsMatch(File.ReadAllText(file)))
            .Select(file => Path.GetFileName(file))
            .ToArray();

        Assert.Empty(readers);
    }

    private static string Export(FakeDocument document) =>
        HeightDatumStatus.Evaluate(FakeHost.Stored(document), FakeHost.Placement(document)).ExportDatum;

    private sealed class Snapshot
    {
        public Snapshot(string? documentId, long? revision, string? frame, HeightDatumStatus status)
        {
            DocumentId = documentId;
            Revision = revision;
            Frame = frame;
            Status = status;
        }

        public string? DocumentId { get; }

        public long? Revision { get; }

        public string? Frame { get; }

        public HeightDatumStatus Status { get; }

        public Snapshot WithFrame(string frame) => new(DocumentId, Revision, frame, Status);

        public Snapshot WithRevision(long? revision) => new(DocumentId, revision, Frame, Status);
    }

    private sealed class FakeDocument
    {
        private FakeDocument(string id)
        {
            Id = id;
            CreationGuid = "creation-" + id;
        }

        public string Id { get; }

        public string CreationGuid { get; }

        public string Title { get; set; } = string.Empty;

        public string? Payload { get; set; }

        public string LocationUniqueId { get; set; } = "location-1";

        public double[] InternalOriginShared { get; set; } = { 1000.0, 2000.0, 30.0 };

        public double AngleRadians { get; set; } = 0.25;

        public double[] SurveyPoint { get; set; } = { 0.0, 0, 0, 1000.0, 2000.0, 30.0 };

        public double[] ProjectBasePoint { get; set; } = { 0.0, 0, 0, 1000.0, 2000.0, 30.0 };

        public bool ReadOnly { get; set; }

        public bool BreakReadback { get; set; }

        public static FakeDocument Georeferenced(string id, string? modelId = "", int? verticalEpsg = null) =>
            new(id)
            {
                Title = id,
                Payload = JsonConvert.SerializeObject(new GeoProjectInfo
                {
                    ProjectCrs = new CrsReference { EpsgCode = 6677, NameSnapshot = "JGD2011 / Japan Plane Rectangular CS IX" },
                    Origin = new ProjectOrigin { Latitude = 35.68, Longitude = 139.76, ElevationMeters = 3.0 },
                    TrueNorthAngle = 0.25,
                    ModelId = modelId == string.Empty ? "model-" + id : modelId,
                    VerticalDatumEpsg = verticalEpsg,
                    StationUuid = "00000000-0000-0000-0000-000000000001",
                    StationId = "synthetic",
                }),
            };
    }

    /// <summary>Stand-in for Revit and the project observer: one active document and a revision.</summary>
    private sealed class FakeHost : IHeightDatumHost<FakeDocument>
    {
        private string? active;
        private long revision;

        public static GeoProjectInfo? Info(FakeDocument document) =>
            document.Payload is null ? null : JsonConvert.DeserializeObject<GeoProjectInfo>(document.Payload);

        public static HeightDatumVerification? Stored(FakeDocument document) => Info(document)?.HeightDatumVerification;

        // Mirrors HeightDatumFrameReader.Read: identity and CRS from the stored record, geometry from the document.
        public static HeightDatumPlacement? Placement(FakeDocument document)
        {
            GeoProjectInfo? info = Info(document);
            if (info?.ProjectCrs is null)
            {
                return null;
            }

            return new HeightDatumPlacement
            {
                ModelId = info.ModelId ?? string.Empty,
                CreationGuid = document.CreationGuid,
                StationUuid = info.StationUuid,
                StationId = info.StationId,
                LocationUniqueId = document.LocationUniqueId,
                SiteCoordinateSystemId = "JGD2011.JPN-09",
                SiteLatitudeRadians = 0.6227,
                SiteLongitudeRadians = 2.4393,
                HorizontalEpsg = info.ProjectCrs.EpsgCode,
                VerticalEpsg = info.VerticalDatumEpsg,
                InternalOriginShared = document.InternalOriginShared,
                AngleRadians = document.AngleRadians,
                SurveyPoint = document.SurveyPoint,
                ProjectBasePoint = document.ProjectBasePoint,
                Anchor = info.Origin is null
                    ? Array.Empty<double>()
                    : new[] { info.Origin.Latitude, info.Origin.Longitude, info.Origin.ElevationMeters, info.TrueNorthAngle },
                NorthReference = info.NorthReference?.ToContractString(),
            };
        }

        public void Edit() => revision++;

        public void Observe(FakeDocument document) => Observe(document.Id);

        public Snapshot Snapshot(FakeDocument document)
        {
            Observe(document.Id);
            HeightDatumStatus status = HeightDatumStatus.Evaluate(Stored(document), Placement(document));
            return new Snapshot(document.Id, revision, status.Frame, status);
        }

        public void Confirm(FakeDocument document, Snapshot reviewed, string answer)
        {
            HeightDatumConfirmFlow.Confirm(this, document, Request(reviewed, answer), () => Now);
        }

        public HeightDatumRefusal? Refusal(FakeDocument? document, Snapshot reviewed, string? answer)
        {
            try
            {
                HeightDatumConfirmFlow.Confirm(this, document, Request(reviewed, answer), () => Now);
                return null;
            }
            catch (HeightDatumRefusedException refused)
            {
                Assert.StartsWith("HEIGHT_DATUM_", refused.Code, StringComparison.Ordinal);
                return refused.Refusal;
            }
        }

        public string Identify(FakeDocument document) => document.Id;

        public (string? ActiveDocumentId, long Revision) Observe(string documentId)
        {
            if (!string.Equals(active, documentId, StringComparison.Ordinal))
            {
                active = documentId;
                revision++;
            }

            return (active, revision);
        }

        public HeightDatumPlacement? ReadPlacement(FakeDocument document) => Placement(document);

        public HeightDatumVerification? ReadStored(FakeDocument document) =>
            document.BreakReadback ? null : Stored(document);

        public void InTransaction(FakeDocument document, Action write)
        {
            if (document.ReadOnly)
            {
                throw new HeightDatumRefusedException(HeightDatumRefusal.WriteFailed, "read-only");
            }

            string? before = document.Payload;
            try
            {
                write();
                revision++;
            }
            catch
            {
                document.Payload = before;
                throw;
            }
        }

        public void EnsureModelId(FakeDocument document) =>
            document.Payload = GeoProjectInfoPayload.EnsureModelId(document.Payload!, () => new Guid("11111111-2222-3333-4444-555555555555"), out _);

        public void Save(FakeDocument document, HeightDatumVerification verification) =>
            document.Payload = GeoProjectInfoPayload.WithHeightDatumVerification(document.Payload!, verification);

        private static HeightDatumConfirmation Request(Snapshot reviewed, string? answer) => new()
        {
            DocumentId = reviewed.DocumentId,
            Revision = reviewed.Revision,
            Frame = reviewed.Frame,
            Answer = answer,
        };
    }
}
