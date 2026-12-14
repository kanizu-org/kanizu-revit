using System;
using System.Threading;
using RevitGeoSuite.FloorPlanExport.Core.Diagnostics;

namespace RevitGeoSuite.FloorPlanExport.Export;

/// <summary>
/// Replaces an export's baseline with the one it just wrote. Saving the baseline is the export's
/// commit: from then on the written files are what the next changed-views-only export reuses.
/// </summary>
public static class ExportBaselineCommit
{
    public static void Run(
        ExportBaselineStore baselineStore,
        string baselineKey,
        ExportDiagnosticsReport diagnosticsReport,
        ExportPackageManifest packageManifest,
        PackageValidationResult? packageValidation,
        FloorGeoPackageExportResult result,
        bool persistBaseline,
        ExportCommitPoint commit,
        CancellationToken cancellationToken)
    {
        commit.ThrowIfCancelledBeforeCommit(result, cancellationToken);
        bool canReplaceBaseline = result.PendingBaselineSnapshot != null &&
                                  (packageValidation == null || !packageValidation.HasErrors);
        if (canReplaceBaseline)
        {
            ExportArtifactReuse.RecordArtifactDigests(result.PendingBaselineSnapshot!, cancellationToken);
            commit.ThrowIfCancelledBeforeCommit(result, cancellationToken);
            if (persistBaseline)
            {
                baselineStore.Save(baselineKey, diagnosticsReport, packageManifest,
                    result.PendingBaselineSnapshot!, cancellationToken, commit.Commit);
                return;
            }
            else
            {
                result.SetPendingBaselineUpdate(diagnosticsReport, packageManifest);
            }
        }
        else if (packageValidation?.HasErrors == true)
        {
            result.AddWarning("Package validation errors prevented the export baseline from being replaced.");
        }

        commit.Commit();
    }
}
