using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitGeoSuite.FloorPlanExport.Core.Bootstrap;

/// <summary>
/// Thrown when a bootstrap sync failed AND restoring the previous state also failed (F3).
/// <see cref="Exception.InnerException"/> is the original failure. <see cref="RevitRollbackFailures"/>
/// lists why the Revit <c>TransactionGroup</c> could not be rolled back, and <see cref="DxfRollbackErrors"/>
/// lists external DXF files that could not be restored. Callers must treat the Revit document and the
/// external DXF directory as possibly modified whenever this exception is raised.
/// </summary>
public sealed class KanizuBootstrapRollbackFailedException : InvalidOperationException
{
    public KanizuBootstrapRollbackFailedException(
        Exception primaryFailure,
        IReadOnlyList<Exception> revitRollbackFailures,
        IReadOnlyList<string> dxfRollbackErrors,
        string? preservedDxfBackupDirectory)
        : base(FormatMessage(primaryFailure, revitRollbackFailures, dxfRollbackErrors, preservedDxfBackupDirectory), primaryFailure)
    {
        RevitRollbackFailures = revitRollbackFailures ?? Array.Empty<Exception>();
        DxfRollbackErrors = dxfRollbackErrors ?? Array.Empty<string>();
        PreservedDxfBackupDirectory = preservedDxfBackupDirectory;
    }

    public Exception PrimaryFailure => InnerException!;

    public IReadOnlyList<Exception> RevitRollbackFailures { get; }

    public IReadOnlyList<string> DxfRollbackErrors { get; }

    public string? PreservedDxfBackupDirectory { get; }

    public bool RevitRestorationFailed => RevitRollbackFailures.Count > 0;

    public bool DxfRestorationFailed => DxfRollbackErrors.Count > 0;

    private static string FormatMessage(
        Exception primaryFailure,
        IReadOnlyList<Exception>? revitRollbackFailures,
        IReadOnlyList<string>? dxfRollbackErrors,
        string? preservedDxfBackupDirectory)
    {
        List<string> parts = new() { primaryFailure?.Message ?? "Bootstrap sync failed." };
        if (revitRollbackFailures is { Count: > 0 })
        {
            parts.Add(
                "Revit rollback FAILED; the document may still contain partial changes: "
                + string.Join("; ", revitRollbackFailures.Select(e => e.Message)));
        }

        if (dxfRollbackErrors is { Count: > 0 })
        {
            string backupNote = string.IsNullOrWhiteSpace(preservedDxfBackupDirectory)
                ? string.Empty
                : $"; backup directory was preserved intact at '{preservedDxfBackupDirectory}'";
            parts.Add(
                $"External DXF rollback encountered {dxfRollbackErrors.Count} error(s){backupNote}: "
                + string.Join("; ", dxfRollbackErrors));
        }

        return string.Join(" ", parts);
    }
}

/// <summary>
/// Runs Revit document mutations inside an outer transaction group and reports a failed rollback
/// instead of hiding it (F3). The Revit-specific calls are passed as delegates so the policy is
/// testable without Revit.
/// </summary>
public static class KanizuBootstrapRevitRollback
{
    /// <summary>
    /// Runs <paramref name="body"/>. If it throws while <paramref name="groupNeedsRollback"/> reports the
    /// group is still open, calls <paramref name="rollBack"/>. <paramref name="rollBack"/> returns <c>null</c>
    /// when Revit reports <c>TransactionStatus.RolledBack</c>, or a description of the unexpected status.
    /// When the rollback returns a failure status or throws, raises
    /// <see cref="KanizuBootstrapRollbackFailedException"/> carrying both the original failure and the
    /// rollback failure. Otherwise rethrows the original failure unchanged.
    /// </summary>
    public static T Run<T>(Func<T> body, Func<bool> groupNeedsRollback, Func<string?> rollBack)
    {
        if (body is null)
        {
            throw new ArgumentNullException(nameof(body));
        }

        if (groupNeedsRollback is null)
        {
            throw new ArgumentNullException(nameof(groupNeedsRollback));
        }

        if (rollBack is null)
        {
            throw new ArgumentNullException(nameof(rollBack));
        }

        try
        {
            return body();
        }
        catch (Exception primary)
        {
            List<Exception> rollbackFailures = new();
            try
            {
                if (groupNeedsRollback())
                {
                    string? statusFailure = rollBack();
                    if (statusFailure is not null)
                    {
                        rollbackFailures.Add(new InvalidOperationException(statusFailure));
                    }
                }
            }
            catch (Exception rollbackEx)
            {
                rollbackFailures.Add(rollbackEx);
            }

            if (rollbackFailures.Count == 0)
            {
                throw;
            }

            throw new KanizuBootstrapRollbackFailedException(
                primary,
                rollbackFailures.AsReadOnly(),
                Array.Empty<string>(),
                preservedDxfBackupDirectory: null);
        }
    }
}
