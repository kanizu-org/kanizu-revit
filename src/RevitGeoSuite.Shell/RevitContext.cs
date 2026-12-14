using System;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitGeoSuite.Core.Threading;

namespace RevitGeoSuite.Shell;

/// <summary>
/// Marshals work onto Revit's API thread from the long-lived WebView2 shell, which fires bridge
/// handlers outside any <see cref="IExternalCommand"/> context. Work submitted here runs inside a
/// valid Revit API context (so transactions are legal) and resolves the *current* active document
/// at execution time — never a stale reference captured at command-launch.
/// </summary>
public sealed class RevitContext
{
    private static RevitContext? instance;

    private readonly ExternalEvent externalEvent;
    private readonly HostCallbackQueue<UIApplication> queue;

    private RevitContext()
    {
        var handler = new WorkQueueHandler();
        externalEvent = ExternalEvent.Create(handler);
        queue = new HostCallbackQueue<UIApplication>(RequestTurn);
        handler.Queue = queue;
    }

    /// <summary>The initialized instance. Call <see cref="Initialize"/> from OnStartup first.</summary>
    public static RevitContext Instance =>
        instance ?? throw new InvalidOperationException(
            "RevitContext is not initialized. Call RevitContext.Initialize() in IExternalApplication.OnStartup.");

    /// <summary>
    /// Creates the shared <see cref="ExternalEvent"/>. Must be called from a valid Revit API
    /// context (OnStartup is one). Idempotent.
    /// </summary>
    public static RevitContext Initialize()
    {
        return instance ??= new RevitContext();
    }

    /// <summary>Runs <paramref name="work"/> on the Revit API thread and returns its result.</summary>
    public Task<T> InvokeAsync<T>(Func<UIApplication, T> work)
    {
        return InvokeAsync(work, CancellationToken.None);
    }

    /// <summary>
    /// Runs <paramref name="work"/> on the Revit API thread and returns its result, guarding queued
    /// callbacks against stale cancellation so work cancelled before Revit dequeues it never runs.
    /// </summary>
    public Task<T> InvokeAsync<T>(Func<UIApplication, T> work, CancellationToken cancellationToken)
    {
        if (work == null) throw new ArgumentNullException(nameof(work));
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        int cancelled = 0;
        CancellationTokenRegistration registration = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(() =>
            {
                Interlocked.Exchange(ref cancelled, 1);
                tcs.TrySetCanceled(cancellationToken);
            })
            : default;

        bool scheduled = queue.Enqueue(app =>
        {
            using (registration)
            {
                if (Volatile.Read(ref cancelled) != 0 || cancellationToken.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(cancellationToken);
                    return;
                }

                try { tcs.TrySetResult(work(app)); }
                catch (OperationCanceledException oce)
                {
                    tcs.TrySetCanceled(oce.CancellationToken.CanBeCanceled ? oce.CancellationToken : cancellationToken);
                }
                catch (Exception ex) { tcs.TrySetException(ex); }
            }
        },
        abandon: Fail);

        if (!scheduled)
        {
            Fail(new InvalidOperationException(
                "Revit could not schedule the operation. Close any active Revit dialog or command and try again."));
        }

        return tcs.Task;

        void Fail(Exception error)
        {
            Interlocked.Exchange(ref cancelled, 1);
            registration.Dispose();
            tcs.TrySetException(error);
        }
    }

    /// <summary>Runs <paramref name="work"/> on the Revit API thread (no return value).</summary>
    public Task InvokeAsync(Action<UIApplication> work, CancellationToken cancellationToken = default)
    {
        if (work == null) throw new ArgumentNullException(nameof(work));
        return InvokeAsync<object?>(app => { work(app); return null; }, cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="work"/> on the API thread against the *current* active document,
    /// throwing a clean error when there is no active document.
    /// </summary>
    public Task<T> InvokeWithDocumentAsync<T>(Func<Document, T> work, CancellationToken cancellationToken = default)
    {
        if (work == null) throw new ArgumentNullException(nameof(work));
        return InvokeAsync(app =>
        {
            Document? doc = app.ActiveUIDocument?.Document;
            if (doc == null)
            {
                throw new InvalidOperationException("No active Revit document.");
            }
            return work(doc);
        }, cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="work"/> on the API thread only if the active document still matches
    /// <paramref name="expectedDocumentId"/> (and optional <paramref name="expectedDocument"/> instance).
    /// </summary>
    public Task<T> InvokeWithExpectedDocumentAsync<T>(
        string? expectedDocumentId,
        string operationDescription,
        Func<Document, T> work,
        Document? expectedDocument = null,
        CancellationToken cancellationToken = default)
    {
        if (work == null) throw new ArgumentNullException(nameof(work));
        return InvokeWithDocumentAsync(doc =>
        {
            if (expectedDocument != null && !DocumentIdentity.IsSameDocument(doc, expectedDocument))
            {
                string activeTitle = string.IsNullOrWhiteSpace(doc.Title) ? "another model" : doc.Title;
                throw new InvalidOperationException(
                    $"Active Revit model changed to '{activeTitle}' before {operationDescription} could be applied. " +
                    "Switch back to the original model or reload the page to review the current model before retrying.");
            }

            DocumentIdentity.EnsureMatches(doc, expectedDocumentId, operationDescription);
            return work(doc);
        }, cancellationToken);
    }

    private bool RequestTurn()
    {
        ExternalEventRequest raiseResult = externalEvent.Raise();
        return raiseResult == ExternalEventRequest.Accepted || raiseResult == ExternalEventRequest.Pending;
    }

    private sealed class WorkQueueHandler : IExternalEventHandler
    {
        public HostCallbackQueue<UIApplication>? Queue { get; set; }

        // Each work item already captures its own try/catch around the caller's TCS, so one
        // failure can't starve the rest of the queue. A turn runs only the work queued before it
        // began; see HostCallbackQueue.
        public void Execute(UIApplication app) => Queue?.RunTurn(app);

        public string GetName() => "RevitGeoSuite.RevitContext";
    }
}
