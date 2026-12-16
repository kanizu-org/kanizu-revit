using System;
using System.Threading.Tasks;
using RevitGeoSuite.PlateauImport;
using RevitGeoSuite.SharedUI.Shell;

namespace RevitGeoSuite.Shell.Handlers;

internal static class PlateauContextJobs
{
    internal static readonly ExclusiveJobSlot Slot = new();

    internal static string Start(JobManager jobs, string method, string? documentId, Func<JobExecutionContext, Task<object?>> work)
        => jobs.StartExclusive(Slot, new JobStartOptions { JobType = method, DocumentId = documentId ?? string.Empty }, work)
            ?? throw new RpcFailureException(PlateauContextCodes.Busy, "Another PLATEAU operation is running.");
}
