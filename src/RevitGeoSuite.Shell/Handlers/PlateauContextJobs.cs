using System;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using RevitGeoSuite.PlateauImport;
using RevitGeoSuite.SharedUI.Shell;

namespace RevitGeoSuite.Shell.Handlers;

internal static class PlateauContextJobs
{
    internal static readonly ExclusiveJobSlot Slot = new();

    // Cancel inside the API turn, never the dispatch Task: the slot must cover rollback too.
    internal static Task<T> InvokeAsync<T>(CancellationToken ct, string? documentId, Func<Document, T> work, Document? expected = null)
        => RevitContext.Instance.InvokeAsync(app =>
        {
            ct.ThrowIfCancellationRequested();
            Document? doc = app.ActiveUIDocument?.Document;
            if (doc is null || (expected != null && !DocumentIdentity.IsSameDocument(doc, expected))
                || (!string.IsNullOrWhiteSpace(documentId) && !DocumentIdentity.Matches(doc, documentId)))
            {
                throw new RpcFailureException(PlateauContextCodes.DocumentChanged, "The active project changed. Review the area and try again.");
            }

            return work(doc);
        });

    internal static string Start(JobManager jobs, string method, string? documentId, Func<JobExecutionContext, Task<object?>> work)
        => jobs.StartExclusive(Slot, new JobStartOptions { JobType = method, DocumentId = documentId ?? string.Empty }, work)
            ?? throw new RpcFailureException(PlateauContextCodes.Busy, "Another PLATEAU operation is running.");
}
