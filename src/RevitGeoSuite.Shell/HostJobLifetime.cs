using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;

namespace RevitGeoSuite.Shell;

internal interface IDocumentScopedSession : IDisposable
{
    void OnDocumentClosed(string documentId);
}

/// <summary>
/// Application-scoped lifetime owner for host job summaries, document-scoped job cancellation,
/// session teardown on window close or Revit shutdown, and the host summary lookup used by
/// project snapshot consumers (Phase B2).
///
/// Retains only bounded, detached <see cref="HostJobSummary"/> records (no <see cref="Document"/>,
/// <see cref="View"/>, or WPF window references in the summary store).
/// </summary>
public sealed class HostJobLifetime
{
    private static readonly Lazy<HostJobLifetime> Lazy = new(() => new HostJobLifetime());

    public static HostJobLifetime Instance => Lazy.Value;

    private readonly object gate = new();
    private readonly HostJobSummaryStore summaryStore = new();
    private readonly List<JobManager> activeJobManagers = new();
    private readonly Dictionary<JobManager, List<IDocumentScopedSession>> sessionsByJobManager = new();
    private readonly ConcurrentDictionary<int, string> closingTokensByRevitDocId = new();

    private HostJobLifetime()
    {
    }

    public HostJobSummaryStore SummaryStore => summaryStore;

    /// <summary>Simple host summary lookup for project snapshot / readiness consumers (Phase B2).</summary>
    public HostJobSummary? TryGetLatestSummary(string? documentId)
    {
        return summaryStore.TryGetLatestForDocument(documentId);
    }

    /// <summary>Convenience lookup for the most recent terminal job summary for a live Revit document.</summary>
    public HostJobSummary? TryGetLatestSummary(Document? document)
    {
        string? token = DocumentIdentity.TryGetToken(document);
        return string.IsNullOrEmpty(token) ? null : summaryStore.TryGetLatestForDocument(token);
    }

    /// <summary>Returns the most recent terminal job summary formatted as a wire DTO for a live document.</summary>
    public HostJobSummaryPayload? TryGetLatestSummaryPayload(string? documentId)
    {
        return summaryStore.TryGetLatestForDocument(documentId)?.ToPayload();
    }

    /// <summary>Returns bounded recent terminal summaries for the specified live document token.</summary>
    public IReadOnlyList<HostJobSummary> GetRecentSummaries(string? documentId)
    {
        return summaryStore.GetRecentForDocument(documentId);
    }

    /// <summary>Returns a detached snapshot of an active job (optionally filtered by live document token).</summary>
    public ActiveJobSnapshot? TryGetActiveJob(string? documentId = null)
    {
        JobManager[] managers;
        lock (gate)
        {
            managers = activeJobManagers.ToArray();
        }

        foreach (JobManager manager in managers)
        {
            ActiveJobSnapshot? snapshot = manager.TryGetActiveJob(documentId);
            if (snapshot != null)
            {
                return snapshot;
            }
        }

        return null;
    }

    internal void Attach(UIControlledApplication application)
    {
        if (application is null)
        {
            return;
        }

        application.ControlledApplication.DocumentClosing += OnDocumentClosing;
        application.ControlledApplication.DocumentClosed += OnDocumentClosed;
    }

    internal void Shutdown(UIControlledApplication? application)
    {
        if (application != null)
        {
            try { application.ControlledApplication.DocumentClosing -= OnDocumentClosing; }
            catch { }
            try { application.ControlledApplication.DocumentClosed -= OnDocumentClosed; }
            catch { }
        }

        JobManager[] managers;
        List<IDocumentScopedSession> sessionsToDispose = new();
        lock (gate)
        {
            managers = activeJobManagers.ToArray();
            activeJobManagers.Clear();
            foreach (List<IDocumentScopedSession> list in sessionsByJobManager.Values)
            {
                sessionsToDispose.AddRange(list);
            }
            sessionsByJobManager.Clear();
        }

        foreach (JobManager manager in managers)
        {
            try { manager.CancelAll(); }
            catch { }
        }

        foreach (IDocumentScopedSession session in sessionsToDispose)
        {
            try { session.Dispose(); }
            catch { }
        }

        closingTokensByRevitDocId.Clear();
        // Jobs cancelled above may still finish; a closed store drops their late summaries.
        summaryStore.Close();
        DocumentIdentity.ClearAll();
    }

    internal void RegisterWindowJobs(JobManager jobManager)
    {
        if (jobManager is null)
        {
            return;
        }

        lock (gate)
        {
            if (!activeJobManagers.Contains(jobManager))
            {
                activeJobManagers.Add(jobManager);
            }
        }
    }

    internal void RegisterWindowSession(JobManager jobManager, IDocumentScopedSession session)
    {
        if (jobManager is null || session is null)
        {
            return;
        }

        lock (gate)
        {
            if (!activeJobManagers.Contains(jobManager))
            {
                activeJobManagers.Add(jobManager);
            }

            if (!sessionsByJobManager.TryGetValue(jobManager, out List<IDocumentScopedSession>? list))
            {
                list = new List<IDocumentScopedSession>();
                sessionsByJobManager[jobManager] = list;
            }

            if (!list.Contains(session))
            {
                list.Add(session);
            }
        }
    }

    internal void EndWindowSessions(JobManager? jobManager)
    {
        if (jobManager is null)
        {
            return;
        }

        List<IDocumentScopedSession>? sessions = null;
        lock (gate)
        {
            activeJobManagers.Remove(jobManager);
            if (sessionsByJobManager.TryGetValue(jobManager, out List<IDocumentScopedSession>? existing))
            {
                sessions = existing;
                sessionsByJobManager.Remove(jobManager);
            }
        }

        try { jobManager.CancelAll(); }
        catch { }

        if (sessions != null)
        {
            foreach (IDocumentScopedSession session in sessions)
            {
                try { session.Dispose(); }
                catch { }
            }
        }
    }

    internal void ClearClosedDocument(string documentId)
    {
        if (string.IsNullOrWhiteSpace(documentId))
        {
            return;
        }

        string normalized = documentId.Trim();
        JobManager[] managers;
        IDocumentScopedSession[] sessions;
        lock (gate)
        {
            managers = activeJobManagers.ToArray();
            sessions = sessionsByJobManager.Values.SelectMany(list => list).ToArray();
        }

        foreach (JobManager manager in managers)
        {
            try { manager.CancelForDocument(normalized); }
            catch { }
        }

        foreach (IDocumentScopedSession session in sessions)
        {
            try { session.OnDocumentClosed(normalized); }
            catch { }
        }

        // Clearing also revokes the token, so jobs that finish after the close record nothing.
        summaryStore.ClearDocument(normalized);
    }

    private void OnDocumentClosing(object? sender, DocumentClosingEventArgs e)
    {
        try
        {
            string? token = DocumentIdentity.TryGetToken(e.Document);
            if (!string.IsNullOrEmpty(token))
            {
                closingTokensByRevitDocId[e.DocumentId] = token!;
            }
        }
        catch
        {
            // Never disrupt Revit's document close flow.
        }
    }

    private void OnDocumentClosed(object? sender, DocumentClosedEventArgs e)
    {
        try
        {
            HashSet<string> closedTokens = new(StringComparer.Ordinal);
            if (closingTokensByRevitDocId.TryRemove(e.DocumentId, out string? recorded) &&
                e.Status == RevitAPIEventStatus.Succeeded &&
                !string.IsNullOrEmpty(recorded))
            {
                closedTokens.Add(recorded);
            }

            foreach (string pruned in DocumentIdentity.PruneInvalid())
            {
                closedTokens.Add(pruned);
            }

            foreach (string token in closedTokens)
            {
                ClearClosedDocument(token);
            }
        }
        catch
        {
            // Never disrupt Revit's document close flow.
        }
    }
}
