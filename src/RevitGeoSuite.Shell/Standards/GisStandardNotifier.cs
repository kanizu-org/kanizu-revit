using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using RevitGeoSuite.Core.ProjectMetadata;
using RevitGeoSuite.FloorPlanExport.Core.GisTools;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.FloorPlanExport.Export;
using RevitGeoSuite.RevitInterop;
using RevitGeoSuite.RevitInterop.Storage;
using RevitGeoSuite.FloorPlanExport.GisTools;
using RevitGeoSuite.SharedUI.Localization;
using RevitGeoSuite.Shell.Commands;
using RevitGeoSuite.Shell.Handlers;

namespace RevitGeoSuite.Shell.Standards;

/// <summary>
/// The standards check outside the export: one notice per model per Revit session when a GIS model
/// opens behind the standard, the standard state on the ribbon's Check button, and on the Kanizu Sync
/// face where the station stands in the round trip, with the count of GDB edits from Kanizu that wait
/// for the model. The count follows the drift file, and the round-trip word follows a new export: both
/// are read again when the file changes on disk, after Review GDB edits applies, and after a station
/// export is published.
/// </summary>
internal sealed class GisStandardNotifier
{
    private const string Title = "Kanizu GIS standard";

    private readonly HashSet<string> _noticedThisSession = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<Document> _pending = new();
    private readonly GisStandardNoticeStore _store = new();
    private static readonly TimeSpan DriftPollInterval = TimeSpan.FromSeconds(5);

    private PushButton? _button;
    private PushButton? _sync;
    private string? _buttonDocumentKey;
    private Document? _activeDocument;
    private string _driftPath = string.Empty;
    private readonly GisExternalStatus _external = new();
    private DateTime _nextDriftPoll;
    private bool _modelChanged;
    private bool _syncActiveDocument;
    private volatile bool _forceRefresh;
    private bool _showsModel;

    public static GisStandardNotifier Instance { get; } = new();

    public void Attach(UIControlledApplication application, PushButton? button, PushButton? sync)
    {
        _button = button;
        _sync = sync;
        UiLocalizer.Instance.PropertyChanged += OnLanguageChanged;
        application.ControlledApplication.DocumentOpened += OnDocumentOpened;
        application.ControlledApplication.DocumentSaved += OnDocumentSaved;
        application.ControlledApplication.DocumentSavedAs += OnDocumentSavedAs;
        application.ControlledApplication.DocumentChanged += OnModelChanged;
        application.ControlledApplication.DocumentClosed += OnDocumentClosed;
        application.ViewActivated += OnViewActivated;
        application.Idling += OnIdling;
    }

    public void Detach(UIControlledApplication application)
    {
        UiLocalizer.Instance.PropertyChanged -= OnLanguageChanged;
        application.ControlledApplication.DocumentOpened -= OnDocumentOpened;
        application.ControlledApplication.DocumentSaved -= OnDocumentSaved;
        application.ControlledApplication.DocumentSavedAs -= OnDocumentSavedAs;
        application.ControlledApplication.DocumentChanged -= OnModelChanged;
        application.ControlledApplication.DocumentClosed -= OnDocumentClosed;
        application.ViewActivated -= OnViewActivated;
        application.Idling -= OnIdling;
        _activeDocument = null;
    }

    /// <summary>A station export was published, or the UI language changed: the button reads again on the next idle.</summary>
    internal void NoteExportPublished() => _forceRefresh = true;

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UiLocalizer.CurrentLanguage))
        {
            _forceRefresh = true;
        }
    }

    private void OnDocumentOpened(object sender, DocumentOpenedEventArgs e)
    {
        Document? document = e.Document;
        if (document == null || document.IsFamilyDocument || document.IsLinked)
        {
            return;
        }

        // A dialog inside DocumentOpened can interrupt Revit's own opening work; show it when Revit is idle.
        _pending.Enqueue(document);
    }

    private void OnDocumentSaved(object sender, DocumentSavedEventArgs e)
    {
        HandleDocumentSaved(e.Document);
    }

    private void OnDocumentSavedAs(object sender, DocumentSavedAsEventArgs e)
    {
        ProjectObserver.Instance.NoteSavedAs();
        HandleDocumentSaved(e.Document);
    }

    private void HandleDocumentSaved(Document? document)
    {
        _buttonDocumentKey = null;
        // A save leaves the revision as it was: the handover check it outdates is marked, and the page reads it again.
        string? documentId = ProjectObserver.IdentityOf(document);
        if (documentId != null)
        {
            HandoverCheckReports.NoteSaved(documentId);
            WebShellWindowManager.Instance.NotifyProjectStatusChanged(documentId);
        }

        if (DocumentIdentity.IsSameDocument(_activeDocument, document))
        {
            WebShellWindowManager.Instance.NotifyActiveDocument(document);
        }
        else
        {
            _syncActiveDocument = true;
        }
    }

    // Only floors, rooms, levels and family instances carry GDB edits: the drift rows' units, fixtures and
    // levels, and the floors shape edits redraw. Edits to anything else leave the count as it is.
    private static readonly ElementFilter CountedElements = new LogicalOrFilter(
        new ElementMulticategoryFilter(new[] { BuiltInCategory.OST_Floors, BuiltInCategory.OST_Levels, BuiltInCategory.OST_Rooms }),
        new ElementClassFilter(typeof(FamilyInstance)));

    // An edit or an Undo can settle or reopen a GDB edit. Only a flag here: the Idling poll counts
    // again at most every few seconds, so nothing is re-planned per edit. The project revision advances
    // first, for every change: anchors, walls and other uncounted elements still invalidate a review.
    private void OnModelChanged(object sender, DocumentChangedEventArgs e)
    {
        ProjectObserver.Instance.NoteModelChanged();
        HandoverCheckReports.NoteChanged(ProjectObserver.IdentityOf(e.GetDocument()));
        if (!_modelChanged &&
            (e.GetDeletedElementIds().Count > 0 || e.GetAddedElementIds(CountedElements).Count > 0 || e.GetModifiedElementIds(CountedElements).Count > 0))
        {
            _modelChanged = true;
        }
    }

    private void OnDocumentClosed(object sender, DocumentClosedEventArgs e)
    {
        ProjectObserver.Instance.NoteDocumentClosed();
        _buttonDocumentKey = null;
        _syncActiveDocument = true;
    }

    private void OnViewActivated(object sender, ViewActivatedEventArgs e)
    {
        ProjectObserver.Instance.Observe(e.Document);
        _activeDocument = e.Document;
        Refresh(e.Document, force: false);
        GisNetworkWork.ReloadIfWritten(sender as UIApplication, e.Document);
        WebShellWindowManager.Instance.NotifyActiveDocument(e.Document);
    }

    private void OnIdling(object sender, IdlingEventArgs e)
    {
        while (_pending.Count > 0)
        {
            Document document = _pending.Dequeue();
            try
            {
                if (document.IsValidObject)
                {
                    Refresh(document, force: true);
                    MaybeNotify(document, (sender as UIApplication)?.MainWindowHandle ?? IntPtr.Zero);
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"Kanizu GIS standards check failed: {ex}");
            }
        }

        Document? active = (sender as UIApplication)?.ActiveUIDocument?.Document;
        _activeDocument = active;
        if (_syncActiveDocument)
        {
            _syncActiveDocument = false;
            WebShellWindowManager.Instance.NotifyActiveDocument(active);
        }

        ProjectObserver.Instance.OnIdle(active);

        if (active == null || active.IsFamilyDocument)
        {
            // No model to show: the button goes back to its plain label, in the current language.
            if (_forceRefresh || _showsModel)
            {
                _forceRefresh = false;
                ShowPlain();
            }
        }
        else if (_forceRefresh)
        {
            _forceRefresh = false;
            Refresh(active, force: true);
        }

        if (DateTime.UtcNow >= _nextDriftPoll)
        {
            _nextDriftPoll = DateTime.UtcNow + DriftPollInterval;
            if (_modelChanged || DriftFileChanged() || VersionFoldersChanged(active))
            {
                _modelChanged = false;
                Refresh(active, force: true);
            }
        }
    }

    /// <summary>Whether Kanizu wrote, replaced or removed the drift file the button counted, or wrote one where there was none.</summary>
    private bool DriftFileChanged()
    {
        if (_buttonDocumentKey == null)
        {
            return false;
        }

        try
        {
            return WrittenAt(_driftPath) != _external.DriftWritten;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static DateTime WrittenAt(string path) =>
        path.Length > 0 && System.IO.File.Exists(path) ? System.IO.File.GetLastWriteTimeUtc(path) : DateTime.MinValue;

    /// <summary>
    /// Labels the Check button from the model, and the Kanizu Sync face from the station folder. When the drift file or the exports moved
    /// since the last label of this live document, the web shell reads the project status again: the model's revision
    /// did not move. Whichever refresh reads the change sends it, whether the poll, a forced refresh after a
    /// station send, or the refresh a model edit triggers.
    /// </summary>
    internal void Refresh(Document? document, bool force)
    {
        if (_button == null || document == null || document.IsFamilyDocument)
        {
            return;
        }

        string key = ModelKey(document);
        if (!force && string.Equals(key, _buttonDocumentKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string? statusMoved = null;
        try
        {
            GisStandardStatus status = GisStandardStateReader.Check(document);
            (int waiting, string path) = WaitingIn(document);
            (_, string station, string expected) = GisDriftSource.Locate(document);
            _driftPath = path.Length > 0 ? path : expected;
            statusMoved = _external.Record(ProjectObserver.IdentityOf(document), WrittenAt(_driftPath), station.Length == 0 ? string.Empty : RoundTrip.VersionStamp(station));
            RoundTripState? roundTrip = ProjectObserver.RoundTripOf(document);
            string? stateWord = roundTrip is RoundTripState state ? UiLocalizer.Instance.Get(StateKey(state)) : null;
            string? roundTripHint = roundTrip is RoundTripState shown ? UiLocalizer.Instance.Get(StateKey(shown) + ".Hint") : null;
            UiLanguage language = UiLocalizer.Instance.CurrentLanguage;
            _button.ItemText = KanizuRibbonLayout.CheckText(language, KanizuRibbonLayout.CheckState(status).In(language));
            _button.ToolTip = KanizuRibbonLayout.CheckSummary(status).In(language);
            if (_sync != null)
            {
                _sync.ItemText = KanizuRibbonLayout.SyncText(language, stateWord, waiting);
                _sync.ToolTip = KanizuRibbonLayout.SyncToolTipFor(language, roundTripHint, waiting);
            }

            _buttonDocumentKey = key;
            _showsModel = true;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Kanizu GIS standards check failed: {ex}");
        }

        if (statusMoved != null)
        {
            WebShellWindowManager.Instance.NotifyProjectStatusChanged(statusMoved);
        }
    }

    /// <summary>The waiting GDB edits, or none when the drift file cannot be planned: the state label must still show.</summary>
    private static (int Count, string Path) WaitingIn(Document document)
    {
        try
        {
            return GisDriftWork.Waiting(document);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Counting the waiting GDB edits failed: {ex}");
            return (0, string.Empty);
        }
    }

    private void ShowPlain()
    {
        _buttonDocumentKey = null;
        _showsModel = false;
        if (_button == null)
        {
            return;
        }

        try
        {
            UiLanguage language = UiLocalizer.Instance.CurrentLanguage;
            _button.ItemText = KanizuRibbonLayout.CheckText(language, null);
            _button.ToolTip = KanizuRibbonLayout.CheckToolTip.In(language);
            if (_sync != null)
            {
                _sync.ItemText = KanizuRibbonLayout.SyncText(language, null, 0);
                _sync.ToolTip = KanizuRibbonLayout.SyncToolTip.In(language);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Could not reset the Check and Kanizu Sync buttons: {ex}");
        }
    }

    private static string StateKey(RoundTripState state) => state switch
    {
        RoundTripState.InSync => "RoundTrip.InSync",
        RoundTripState.RevitAhead => "RoundTrip.RevitAhead",
        RoundTripState.GdbAhead => "RoundTrip.GdbAhead",
        RoundTripState.BothChanged => "RoundTrip.BothChanged",
        _ => "RoundTrip.Blocked",
    };

    /// <summary>Whether a new export appeared under the station's <c>revit/</c> since the button was labelled.</summary>
    private bool VersionFoldersChanged(Document? document)
    {
        if (document == null || _buttonDocumentKey == null)
        {
            return false;
        }

        try
        {
            string station = GisDriftSource.Locate(document).StationFolder;
            string? stamp = station.Length == 0 ? string.Empty : RoundTrip.VersionStamp(station);
            return stamp != _external.VersionStamp;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private void MaybeNotify(Document document, IntPtr owner)
    {
        string key = ModelKey(document);
        if (!_noticedThisSession.Add(key))
        {
            return;
        }

        GisStandardStatus status = GisStandardStateReader.Check(document);
        bool behind = status.State != GisStandardState.Current || status.BlocksExport;
        if (!status.AppliesToModel || !behind || _store.IsSkipped(key, GisStandard.Version))
        {
            return;
        }

        var dialog = new TaskDialog(Title)
        {
            MainInstruction = status.Summary,
            MainContent = string.Join(Environment.NewLine, status.Issues.Take(4).Select(issue => issue.Message)),
            FooterText = $"Model version: {status.ModelVersion?.ToString() ?? "none"}. Current: {status.CurrentVersion}. Oldest exported: {status.OldestSupportedVersion}.",
        };
        dialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink1, "Update now", "Opens the GIS standard page, which previews every change before it applies it.");
        dialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink2, "Later", "Asks again the next time Revit opens this model.");
        dialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink3, "Skip this version", $"No notice for this model until a standard newer than {GisStandard.Version}.");
        switch (dialog.Show())
        {
            case TaskDialogResult.CommandLink1:
                GisStandardCommand.OpenPage(owner);
                break;
            case TaskDialogResult.CommandLink3:
                try
                {
                    _store.Skip(key, GisStandard.Version);
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"Could not save the skipped standards notice: {ex}");
                }

                break;
        }
    }

    /// <summary>The model's stable id, else the document key, so the notice follows the model.</summary>
    private static string ModelKey(Document document)
    {
        try
        {
            GeoProjectInfo? info = new GeoProjectInfoStorage().Load(new RevitDocumentHandle(document));
            if (!string.IsNullOrWhiteSpace(info?.ModelId))
            {
                return info!.ModelId!;
            }
        }
        catch (Exception)
        {
            // A model whose georeference cannot be read is keyed by document.
        }

        return DocumentProjectKeyBuilder.Create(document);
    }
}
