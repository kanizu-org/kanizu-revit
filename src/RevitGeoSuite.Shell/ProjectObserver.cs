using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitGeoSuite.Core.ProjectMetadata;
using RevitGeoSuite.Core.Storage;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.GisTools;
using RevitGeoSuite.FloorPlanExport.Export;
using RevitGeoSuite.FloorPlanExport.GisTools;
using RevitGeoSuite.RevitInterop;
using RevitGeoSuite.RevitInterop.GeoPlacement;
using RevitGeoSuite.RevitInterop.Storage;
using RevitGeoSuite.SharedUI.Web.Contracts;

namespace RevitGeoSuite.Shell;

/// <summary>
/// The application's one in-memory view of the open project: which document is active and a revision that
/// advances on anything that can change what a review saw. App attaches it on startup and detaches it on
/// shutdown; <see cref="Standards.GisStandardNotifier"/> forwards its Revit event hooks here. Every hook runs on
/// the Revit API thread and only touches memory. Snapshot reads happen when a client asks for one.
/// </summary>
internal sealed class ProjectObserver
{
    private const int OutcomeMemory = 8;

    private readonly object gate = new();
    private readonly Dictionary<string, ProjectOutcome> outcomes = new(StringComparer.Ordinal);
    private readonly Queue<string> outcomeOrder = new();
    private volatile bool attached;

    public static ProjectObserver Instance { get; } = new();

    public ProjectReviewLedger Ledger { get; private set; } = new();
    public BootstrapCreatePlanLedger CreateLedger { get; } = new();

    public void Attach()
    {
        Ledger = new ProjectReviewLedger();
        lock (gate)
        {
            outcomes.Clear();
            outcomeOrder.Clear();
        }

        attached = true;
    }

    public void Detach()
    {
        attached = false;
        NoteWindowClosed();
        lock (gate)
        {
            outcomes.Clear();
            outcomeOrder.Clear();
        }
    }

    /// <summary>The project a sync or snapshot may use: never a family, linked or invalid document.</summary>
    public static Document? ProjectDocument(Document? document)
    {
        try
        {
            return document is not null && document.IsValidObject && !document.IsFamilyDocument && !document.IsLinked
                ? document
                : null;
        }
        catch
        {
            return null;
        }
    }

    public static string? IdentityOf(Document? document)
    {
        Document? project = ProjectDocument(document);
        return project is null ? null : DocumentIdentity.Create(project);
    }

    /// <summary>A view activated or Revit went idle with this document active. Views of one document change nothing.</summary>
    public void Observe(Document? active)
    {
        if (attached)
        {
            Ledger.Observe(IdentityOf(active));
        }
    }

    /// <summary>Every DocumentChanged, including undo and redo, before any element filter.</summary>
    public void NoteModelChanged()
    {
        if (attached)
        {
            Ledger.NoteModelChanged();
        }
    }

    public void NoteSavedAs()
    {
        if (attached)
        {
            Ledger.NoteSavedAs();
        }
    }

    public void NoteDocumentClosed()
    {
        if (attached)
        {
            Ledger.NoteDocumentClosed();
        }
    }

    public void NoteWindowClosed()
    {
        Ledger.ExpirePlans();
        CreateLedger.ExpirePlans();
    }

    /// <summary>On the existing idle path: one <c>project.changed</c> per change of document or revision.</summary>
    public void OnIdle(Document? active)
    {
        if (!attached)
        {
            return;
        }

        Observe(active);
        WebShellWindowManager.Instance.NotifyProjectChanged(Ledger.ActiveDocumentId, Ledger.Revision);
    }

    public void RecordOutcome(string documentId, ProjectOutcome outcome)
    {
        if (string.IsNullOrWhiteSpace(documentId) || outcome is null)
        {
            return;
        }

        lock (gate)
        {
            if (!outcomes.ContainsKey(documentId))
            {
                outcomeOrder.Enqueue(documentId);
            }

            outcomes[documentId] = outcome;
            while (outcomeOrder.Count > OutcomeMemory)
            {
                outcomes.Remove(outcomeOrder.Dequeue());
            }
        }
    }

    /// <summary>Reads the snapshot on the API thread. Each value that cannot be read is null.</summary>
    public ProjectSnapshotResponse ReadSnapshot(UIApplication app)
    {
        Document? document = ProjectDocument(app?.ActiveUIDocument?.Document);
        string? documentId = document is null ? null : DocumentIdentity.Create(document);
        Ledger.Observe(documentId);
        if (document is null || documentId is null)
        {
            return new ProjectSnapshotResponse { State = "none", Revision = Ledger.Revision };
        }

        RevitDocumentHandle handle = new(document);
        GeoProjectInfo? info = Try(() => new GeoProjectInfoStorage().Load(handle), "georeference");
        KanizuBootstrapSyncState? sync = Try(
            () => new ModuleStateStorage().Load<KanizuBootstrapSyncState>(handle, ModuleStateIds.BootstrapSync),
            "bootstrap sync state");
        string? template = Try(() => CamelCase(GisStandardStateReader.Check(document).State.ToString()), "GIS standard");

        ProjectOutcome? outcome;
        lock (gate)
        {
            outcomes.TryGetValue(documentId, out outcome);
        }

        HeightDatumStatus height = HeightDatumStatus.Evaluate(
            info?.HeightDatumVerification,
            Try(() => HeightDatumFrameReader.Read(document, info), "placement"));

        string? stationId = Blank(sync?.StationId);
        return new ProjectSnapshotResponse
        {
            State = "active",
            DocumentId = documentId,
            Revision = Ledger.Revision,
            Title = Blank(Try(() => document.Title, "title")),
            ModelId = Blank(info?.ModelId) ?? Blank(sync?.ModelId),
            Station = stationId is null ? null : new ProjectStation { Id = stationId, Name = Blank(sync?.StationName) },
            CrsEpsg = Positive(info?.ProjectCrs?.EpsgCode),
            VerticalDatumEpsg = Positive(info?.VerticalDatumEpsg),
            TemplateStatus = template,
            SyncState = Try(() => RoundTripOf(document) is RoundTripState state ? CamelCase(state.ToString()) : null, "round trip"),
            LastOutcome = ProjectOutcome.WithLatestJob(
                ProjectOutcome.WithLastSync(outcome, sync?.LastSyncedAtUtc),
                HostJobLifetime.Instance.TryGetLatestSummaryPayload(documentId)),
            HeightDatumAnswer = height.Answer,
            HeightDatumFrame = height.Frame,
            HeightDatumStale = height.Stale,
        };
    }

    /// <summary>
    /// The station's round-trip state, read from its folder as the ribbon's Check button reads it, so the two
    /// never disagree. Null without a station folder or before the first export.
    /// </summary>
    internal static RoundTripState? RoundTripOf(Document document)
    {
        string station = GisDriftSource.Locate(document).StationFolder;
        return station.Length == 0 ? null : RoundTrip.Station(RoundTrip.Models(station));
    }

    internal static string NowUtc() => DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static int? Positive(int? value) => value > 0 ? value : null;

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string CamelCase(string name) =>
        string.IsNullOrEmpty(name) ? name : char.ToLowerInvariant(name[0]) + name.Substring(1);

    private static T? Try<T>(Func<T?> read, string what)
        where T : class
    {
        try
        {
            return read();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Kanizu project snapshot could not read the {what}: {ex.Message}");
            return null;
        }
    }
}
