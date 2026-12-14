using System;
using System.Threading;

namespace RevitGeoSuite.FloorPlanExport.Export;

/// <summary>
/// The point after which an export has replaced its baseline and can no longer be cancelled.
/// Before it, cancellation stops the export; after it, the export completes and a late cancel
/// becomes a warning on its result.
/// </summary>
public sealed class ExportCommitPoint
{
    internal const string LateCancelWarning =
        "Cancel arrived after the export had saved its results, so the export completed.";

    private readonly Action? onCommitted;
    private bool lateCancelNoted;

    /// <param name="onCommitted">Told once, at the commit, so the job stops accepting cancels.</param>
    public ExportCommitPoint(Action? onCommitted = null)
    {
        this.onCommitted = onCommitted;
    }

    public bool IsCommitted { get; private set; }

    public void Commit()
    {
        if (IsCommitted)
        {
            return;
        }

        // The host rejects this transition if it already accepted Cancel.
        // Keep the saved files reversible until that decision returns.
        onCommitted?.Invoke();
        IsCommitted = true;
    }

    /// <summary>
    /// Throws when cancellation was requested before the commit; after it, records the late
    /// cancel as a warning on <paramref name="result"/> once.
    /// </summary>
    public void ThrowIfCancelledBeforeCommit(FloorGeoPackageExportResult result, CancellationToken cancellationToken)
    {
        if (!IsCommitted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }

        if (cancellationToken.IsCancellationRequested && !lateCancelNoted)
        {
            lateCancelNoted = true;
            result.AddWarning(LateCancelWarning);
        }
    }
}
