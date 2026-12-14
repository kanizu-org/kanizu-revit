using System;
using Autodesk.Revit.DB;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;

namespace RevitGeoSuite.Shell;

public sealed class WebShellWindowManager
{
    private static readonly Lazy<WebShellWindowManager> lazy = new(() => new WebShellWindowManager());

    public static WebShellWindowManager Instance => lazy.Value;

    private WebShellWindow? currentWindow;
    private WebShellOptions? currentOptions;
    private string? lastNotifiedDocumentId;
    private string? lastNotifiedDocumentTitle;
    private string? lastAnnouncedProjectId;
    private long? lastAnnouncedRevision;

    private WebShellWindowManager() { }

    public WebShellWindow? CurrentWindow => currentWindow;

    public WebShellWindow GetOrCreateWindow(WebShellOptions options)
    {
        if (currentWindow != null && !currentWindow.IsClosed)
        {
            return currentWindow;
        }

        currentOptions = options;
        lastNotifiedDocumentId = null;
        lastNotifiedDocumentTitle = null;
        lastAnnouncedProjectId = null;
        lastAnnouncedRevision = null;
        currentWindow = new WebShellWindow(options);
        currentWindow.Closed += OnWindowClosed;
        return currentWindow;
    }

    /// <summary>
    /// Notifies the open modeless web shell when the active Revit document changes so the UI
    /// refreshes its title bar, status bar, readiness, and document binding.
    /// </summary>
    public void NotifyActiveDocument(Document? document)
    {
        WebShellWindow? window = currentWindow;
        if (window == null || window.IsClosed)
        {
            return;
        }

        string documentId = document != null && document.IsValidObject
            ? DocumentIdentity.Create(document)
            : string.Empty;
        string documentTitle = document != null && document.IsValidObject
            ? document.Title ?? string.Empty
            : string.Empty;
        if (string.Equals(lastNotifiedDocumentId, documentId, StringComparison.Ordinal) &&
            string.Equals(lastNotifiedDocumentTitle, documentTitle, StringComparison.Ordinal))
        {
            return;
        }

        lastNotifiedDocumentId = documentId;
        lastNotifiedDocumentTitle = documentTitle;

        window.Bridge.SendEvent("document.changed", new DocumentChangedEvent
        {
            DocumentId = documentId,
            DocumentTitle = documentTitle
        });
    }

    /// <summary>
    /// Tells the open shell the project moved to another document or revision, at most once per change.
    /// Called from Revit's idle path, so a burst of edits becomes one refresh.
    /// </summary>
    public void NotifyProjectChanged(string? documentId, long revision)
    {
        WebShellWindow? window = currentWindow;
        if (window == null || window.IsClosed)
        {
            return;
        }

        if (lastAnnouncedRevision == revision && string.Equals(lastAnnouncedProjectId, documentId, StringComparison.Ordinal))
        {
            return;
        }

        lastAnnouncedProjectId = documentId;
        lastAnnouncedRevision = revision;
        window.Bridge.SendEvent("project.changed", new ProjectChangedEvent
        {
            DocumentId = documentId,
            Revision = revision
        });
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        ProjectObserver.Instance.NoteWindowClosed();
        if (currentWindow != null)
        {
            currentWindow.Closed -= OnWindowClosed;
        }
        currentWindow = null;
        lastNotifiedDocumentId = null;
        lastNotifiedDocumentTitle = null;
        lastAnnouncedProjectId = null;
        lastAnnouncedRevision = null;
    }
}
