using System;
using System.Threading;
using System.Threading.Tasks;

namespace RevitGeoSuite.FloorPlanExport.Export;

/// <summary>
/// One export run's Revit callbacks, each refused before it starts when the project revision moved
/// since the run's previous callback ended. Between two callbacks Revit is the user's: an edit, an
/// undo or redo, or a switch to another model and back advances the revision, and a later callback
/// would otherwise write values read before that change back to the model or into the output.
/// The run's own transactions (temporary views, IDs, metadata) advance the revision too, inside its
/// own callback; the revision is read again as each callback ends, so they never refuse the run.
/// Cleanup is never refused. Create one per run.
/// </summary>
public sealed class RevisionGuardedRevitInvoker : IRevitThreadInvoker
{
    private readonly IRevitThreadInvoker inner;
    private readonly Func<long> readRevision;

    // Read and written only inside callbacks on the Revit API thread, one at a time.
    private long? revisionAfterLastCallback;

    /// <param name="inner">The host invoker that already refuses callbacks while another document is active.</param>
    /// <param name="readRevision">The project revision. Revit raises the change for each transaction before Commit returns.</param>
    public RevisionGuardedRevitInvoker(IRevitThreadInvoker inner, Func<long> readRevision)
    {
        this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
        this.readRevision = readRevision ?? throw new ArgumentNullException(nameof(readRevision));
    }

    public Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken = default)
    {
        if (action == null) throw new ArgumentNullException(nameof(action));
        return inner.InvokeAsync(() =>
        {
            if (revisionAfterLastCallback is long expected && readRevision() != expected)
            {
                throw new ExportModelChangedException();
            }

            try
            {
                return action();
            }
            finally
            {
                revisionAfterLastCallback = readRevision();
            }
        }, cancellationToken);
    }

    public Task InvokeCleanupAsync(Action cleanup) => inner.InvokeCleanupAsync(cleanup);
}

/// <summary>The model changed between two of an export's Revit callbacks, so the export stopped.</summary>
public sealed class ExportModelChangedException : InvalidOperationException
{
    public ExportModelChangedException()
        : base(
            "The model changed while the export was running (an edit, undo or redo, or a switch to another model and back). " +
            "The export stopped so that it would not write values it read before the change back to the model or into its output. " +
            "Export again to use the current model.")
    {
    }
}
