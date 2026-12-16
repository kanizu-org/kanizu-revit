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
    private string? lastNotifiedRevitTheme;

    private WebShellWindowManager() { }

    public WebShellWindow? CurrentWindow => currentWindow;

    public WebShellWindow GetOrCreateWindow(WebShellOptions options)
    {
        if (currentWindow != null && !currentWindow.IsClosed)
        {
            return currentWindow;
        }

        // Opened from a ribbon command, on the Revit API thread, so Revit's theme can be read here.
        string revitTheme = RevitUiTheme.Current();
        WebShellOptions effectiveOptions = new()
        {
            InitialRoute = options.InitialRoute,
            TitleKey = options.TitleKey,
            OwnerHandle = options.OwnerHandle,
            Handlers = options.Handlers,
            JobSummaryStore = options.JobSummaryStore ?? HostJobLifetime.Instance.SummaryStore,
            RegisterHandlers = options.RegisterHandlers,
            DarkFrame = revitTheme == RevitTheme.Dark,
        };

        currentOptions = effectiveOptions;
        lastNotifiedDocumentId = null;
        lastNotifiedDocumentTitle = null;
        lastAnnouncedProjectId = null;
        lastAnnouncedRevision = null;
        lastNotifiedRevitTheme = revitTheme;
        currentWindow = new WebShellWindow(effectiveOptions);
        HostJobLifetime.Instance.RegisterWindowJobs(currentWindow.Jobs);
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

    /// <summary>Tells the open shell Revit's UI theme changed, once per change, for Settings' Match Revit.</summary>
    public void NotifyRevitTheme(string theme)
    {
        WebShellWindow? window = currentWindow;
        if (window == null || window.IsClosed || string.Equals(lastNotifiedRevitTheme, theme, StringComparison.Ordinal))
        {
            return;
        }

        lastNotifiedRevitTheme = theme;
        window.Bridge.SendEvent("revitTheme.changed", new RevitTheme { Theme = theme });
    }

    /// <summary>Tells the open shell to read the project snapshot again after a change outside the model.</summary>
    public void NotifyProjectStatusChanged(string? documentId)
    {
        WebShellWindow? window = currentWindow;
        if (window == null || window.IsClosed)
        {
            return;
        }

        window.Bridge.SendEvent("project.statusChanged", new ProjectStatusChangedEvent { DocumentId = documentId });
    }

    public void Shutdown()
    {
        WebShellWindow? window = currentWindow;
        if (window == null)
        {
            return;
        }

        try
        {
            window.Closed -= OnWindowClosed;
            HostJobLifetime.Instance.EndWindowSessions(window.Jobs);
            if (!window.IsClosed)
            {
                window.Close();
            }
        }
        catch
        {
            // Best-effort cleanup during Revit shutdown.
        }
        finally
        {
            currentWindow = null;
            currentOptions = null;
            lastNotifiedDocumentId = null;
            lastNotifiedDocumentTitle = null;
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        ProjectObserver.Instance.NoteWindowClosed();
        WebShellWindow? closingWindow = currentWindow;
        if (closingWindow != null)
        {
            closingWindow.Closed -= OnWindowClosed;
            HostJobLifetime.Instance.EndWindowSessions(closingWindow.Jobs);
        }
        currentWindow = null;
        currentOptions = null;
        lastAnnouncedProjectId = null;
        lastAnnouncedRevision = null;
        lastNotifiedDocumentId = null;
        lastNotifiedDocumentTitle = null;
        lastNotifiedRevitTheme = null;
    }
}
