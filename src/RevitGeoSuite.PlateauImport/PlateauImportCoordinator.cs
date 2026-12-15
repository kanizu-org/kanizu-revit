using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Autodesk.Revit.DB;
using RevitGeoSuite.Core.Storage;
using RevitGeoSuite.RevitInterop;

namespace RevitGeoSuite.PlateauImport;

public sealed class PlateauImportCoordinator
{
    private readonly PlateauContextImporter contextImporter;
    private readonly PlateauImportStateService stateService;

    public PlateauImportCoordinator(
        PlateauContextImporter? contextImporter = null,
        PlateauImportStateService? stateService = null)
    {
        this.contextImporter = contextImporter ?? new PlateauContextImporter();
        this.stateService = stateService ?? new PlateauImportStateService();
    }

    public PlateauImportResult Import(
        IDocumentHandle document,
        ContextImportPlan plan,
        PlateauImportReferenceSource referenceSource,
        PlateauImportState? existingState,
        Action<int, int, string>? onProgress = null,
        CancellationToken ct = default)
    {
        RevitDocumentHandle handle = document as RevitDocumentHandle
            ?? throw new InvalidOperationException("PLATEAU import requires a RevitDocumentHandle.");
        Document revitDocument = handle.Document;

        if (revitDocument.IsFamilyDocument)
        {
            throw new InvalidOperationException("PLATEAU context import is not supported in family documents.");
        }

        if (revitDocument.IsReadOnly)
        {
            throw new InvalidOperationException("This Revit document is read-only. PLATEAU import requires an editable project.");
        }

        if (revitDocument.IsModifiable)
        {
            throw new InvalidOperationException("Another Revit transaction is already active. Finish it before importing PLATEAU context.");
        }

        if (plan.Shapes.Count == 0)
        {
            return HandleEmptyPlan(plan, existingState);
        }

        return plan.GeometryImportMode == PlateauGeometryImportMode.DetailedDirectShape
            ? ImportPerFeature(handle, revitDocument, plan, referenceSource, existingState, onProgress, ct)
            : ImportClayCells(handle, revitDocument, plan, referenceSource, existingState, onProgress, ct);
    }

    internal static PlateauEmptyPlanKind ClassifyEmptyPlan(ContextImportPlan plan)
    {
        if (plan is null) throw new ArgumentNullException(nameof(plan));

        if (plan.UnreadableFilePaths is { Count: > 0 })
        {
            return PlateauEmptyPlanKind.FailedRead;
        }

        if (plan.SkippedFeatures is { Count: > 0 })
        {
            return PlateauEmptyPlanKind.UnusableGeometry;
        }

        return PlateauEmptyPlanKind.ValidEmpty;
    }

    /// <summary>
    /// Distinguishes a valid empty selection (no matching features in the chosen tiles/themes; returns a clean
    /// no-op result without modifying Revit) from a failed read or unusable geometry (throws so the job fails
    /// truthfully and leaves existing geometry untouched).
    /// </summary>
    internal static PlateauImportResult HandleEmptyPlan(ContextImportPlan plan, PlateauImportState? existingState)
    {
        if (plan is null) throw new ArgumentNullException(nameof(plan));

        IReadOnlyCollection<string> warnings = plan.WarningMessages ?? Array.Empty<string>();
        string detail = warnings.FirstOrDefault() is string firstWarning && !string.IsNullOrWhiteSpace(firstWarning)
            ? " " + firstWarning
            : string.Empty;

        switch (ClassifyEmptyPlan(plan))
        {
            case PlateauEmptyPlanKind.FailedRead:
                throw new InvalidOperationException(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "PLATEAU import could not read {0} source file(s), so nothing was imported and existing geometry was kept.{1}",
                        plan.UnreadableFilePaths.Count,
                        detail));
            case PlateauEmptyPlanKind.UnusableGeometry:
                throw new InvalidOperationException(
                    "The selected PLATEAU features had no usable geometry for this import mode, so nothing was imported and existing geometry was kept." + detail);
            default:
                return new PlateauImportResult
                {
                    ImportedElementCount = 0,
                    CreatedGroupCount = 0,
                    UpdatedState = existingState ?? new PlateauImportState(),
                    ImportedTileIds = Array.Empty<string>(),
                    WarningMessages = warnings,
                    SummaryMessage = "No matching PLATEAU features were found in the selected tiles for the chosen themes; the model was not modified."
                };
        }
    }

    /// <summary>
    /// Lightweight context as clay cells (one DirectShape per tile, 200 m cell and layer). Scopes that still hold
    /// per-feature imports keep that lifecycle. An unchanged import leaves the model and the undo history alone.
    /// </summary>
    private PlateauImportResult ImportClayCells(
        RevitDocumentHandle handle,
        Document revitDocument,
        ContextImportPlan plan,
        PlateauImportReferenceSource referenceSource,
        PlateauImportState? existingState,
        Action<int, int, string>? onProgress,
        CancellationToken ct)
    {
        List<string> warnings = new List<string>(plan.WarningMessages ?? Array.Empty<string>());
        PlateauClayCellPlan cells = PlateauClayCellPlanner.Plan(plan, PlateauClayCellImporter.MinSegmentLengthFeet(revitDocument));
        int perFeatureGroups = 0;
        PlateauImportState? updatedState = null;
        PlateauClayCellImporter host = new PlateauClayCellImporter(
            revitDocument,
            (scopes, runWarnings) =>
            {
                var batch = ImportPerFeatureScopes(revitDocument, SubPlan(plan, scopes), runWarnings, onProgress, ct);
                perFeatureGroups = batch.Groups;
                return (batch.Imported, batch.Ledger);
            },
            run =>
            {
                updatedState = BuildUpdatedState(existingState, plan, Execution(run, perFeatureGroups, warnings), referenceSource, run.ImportedTileIds);
                using Transaction stateTransaction = new Transaction(revitDocument, "Record PLATEAU Import State");
                stateTransaction.Start();
                stateService.Save(handle, updatedState);
                RequireCommitted(stateTransaction.Commit(), stateTransaction.GetName());
            },
            warnings);

        PlateauClayRunResult result;
        try
        {
            result = PlateauClayCellRefresh.Run(host, cells, warnings, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not InvalidOperationException)
        {
            throw new InvalidOperationException("PLATEAU context import failed. Revit rolled back the transaction. " + ex.Message, ex);
        }

        onProgress?.Invoke(1, 1, "PLATEAU context refreshed.");
        PlateauContextImportExecutionResult execution = Execution(result, perFeatureGroups, warnings);
        return new PlateauImportResult
        {
            ImportedElementCount = execution.ImportedElementCount,
            CreatedGroupCount = execution.CreatedGroupCount,
            UpdatedState = updatedState ?? existingState ?? new PlateauImportState(),
            ImportedTileIds = result.ImportedTileIds,
            WarningMessages = warnings,
            SummaryMessage = BuildClaySummary(result) + (warnings.Count == 0 ? string.Empty : string.Format(CultureInfo.InvariantCulture, " {0} warning(s) were recorded.", warnings.Count))
        };
    }

    private static PlateauContextImportExecutionResult Execution(PlateauClayRunResult run, int perFeatureGroups, IReadOnlyCollection<string> warnings)
        => new PlateauContextImportExecutionResult
        {
            ImportedElementCount = run.Created + run.Replaced + run.PerFeatureImported,
            CreatedGroupCount = perFeatureGroups,
            WarningMessages = warnings
        };

    /// <summary>
    /// Tiles of a per-feature plan that it describes completely: none when the scan reported problems, and never a
    /// tile with a feature that could not be prepared.
    /// </summary>
    internal static IReadOnlyList<string> CompleteTileIds(ContextImportPlan plan, PlateauReplacementLedger ledger)
    {
        if (plan.IncompleteScan)
        {
            return Array.Empty<string>();
        }

        HashSet<string> partial = new HashSet<string>(plan.SkippedFeatures.Select(s => s.TileId), StringComparer.Ordinal);
        // Use the original request. A withheld layer has no entry in the replacement
        // ledger, and a failed or rolled-back partition never reached its planned count.
        return plan.Shapes.GroupBy(shape => shape.TileId, StringComparer.Ordinal)
            .Where(tile => !partial.Contains(tile.Key)
                && tile.All(shape => ledger.IsPartitionComplete(PlateauContextImporter.PartitionOf(shape))))
            .Select(tile => tile.Key)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();
    }

    internal static string BuildClaySummary(PlateauClayRunResult run)
    {
        int kept = run.Scopes.Count(s => s.Outcome == PlateauClayScopeOutcome.Kept || s.Outcome == PlateauClayScopeOutcome.Failed);
        int partial = run.Scopes.Count(s => s.Outcome == PlateauClayScopeOutcome.PerFeatureIncomplete
            || (s.Outcome == PlateauClayScopeOutcome.Refreshed && !s.Scope.IsComplete));
        int empty = run.Scopes.Count(s => s.Outcome == PlateauClayScopeOutcome.Empty);
        string text = run.Changed
            ? string.Format(CultureInfo.InvariantCulture, "PLATEAU clay cells: {0} created, {1} replaced, {2} removed, {3} unchanged.", run.Created, run.Replaced, run.Retired, run.Reused)
            : kept + empty == 0
                ? string.Format(CultureInfo.InvariantCulture, "PLATEAU context is already up to date ({0} clay cell(s) unchanged); the model was not modified.", run.Reused)
                : string.Format(CultureInfo.InvariantCulture, "The model was not modified: {0} clay cell(s) already match the source, but not every tile layer could be refreshed.", run.Reused);
        if (kept > 0)
        {
            text += string.Format(CultureInfo.InvariantCulture, " {0} tile layer(s) kept their earlier geometry; see the warnings.", kept);
        }

        if (partial > 0)
        {
            text += string.Format(CultureInfo.InvariantCulture, " {0} tile layer(s) were imported without some of their features and are not recorded as imported; see the warnings.", partial);
        }

        if (empty > 0)
        {
            text += string.Format(CultureInfo.InvariantCulture, " {0} tile layer(s) produced nothing to import; see the warnings.", empty);
        }

        if (run.PerFeatureImported > 0)
        {
            text += string.Format(CultureInfo.InvariantCulture, " {0} element(s) refreshed individually where earlier imports were made per feature.", run.PerFeatureImported);
        }

        return text;
    }

    /// <summary>The plan restricted to the given scopes, including the features those scopes lost in planning.</summary>
    internal static ContextImportPlan SubPlan(ContextImportPlan plan, IReadOnlyList<PlateauClayScope> scopes)
    {
        HashSet<(string, PlateauFeatureType)> keys = new HashSet<(string, PlateauFeatureType)>(scopes.Select(s => (s.TileId, s.FeatureType)));
        return new ContextImportPlan
        {
            SourceFolderPath = plan.SourceFolderPath,
            ReferenceContext = plan.ReferenceContext,
            GeometryImportMode = plan.GeometryImportMode,
            SourceModels = plan.SourceModels,
            SelectedFeatureTypes = plan.SelectedFeatureTypes,
            SelectedTileIds = plan.SelectedTileIds,
            Shapes = scopes.SelectMany(s => s.SourceShapes).ToList(),
            WarningMessages = plan.WarningMessages,
            UnreadableFilePaths = plan.UnreadableFilePaths,
            IncompleteScan = plan.IncompleteScan,
            SkippedFeatures = plan.SkippedFeatures.Where(s => keys.Contains((s.TileId, s.Type))).ToList(),
            SourceFeatureCount = plan.SourceFeatureCount,
            PreparedSurfaceCount = plan.PreparedSurfaceCount,
            PreparedTriangleCount = plan.PreparedTriangleCount
        };
    }

    /// <summary>Detailed shapes keep the per-feature lifecycle, except where clay cells already stand.</summary>
    private PlateauImportResult ImportPerFeature(
        RevitDocumentHandle handle,
        Document revitDocument,
        ContextImportPlan plan,
        PlateauImportReferenceSource referenceSource,
        PlateauImportState? existingState,
        Action<int, int, string>? onProgress,
        CancellationToken ct)
    {
        List<string> warnings = new List<string>(plan.WarningMessages ?? Array.Empty<string>());
        ContextImportPlan requested = plan;
        plan = PlateauClayCellRefresh.WithoutCellScopes(plan, PlateauClayCellImporter.ReadStampedShapes(revitDocument), id => PlateauClayCellImporter.ReadExtent(revitDocument, id), warnings);
        if (plan.Shapes.Count == 0)
        {
            throw new InvalidOperationException("Nothing was imported: clay cells already stand everywhere this import would place geometry. " + string.Join(" ", warnings));
        }

        // Import one tile per transaction inside a TransactionGroup. Committing each tile lets Revit
        // release transient regeneration memory between tiles; building every tile in a single
        // transaction exhausts Revit's native heap on large selections and crashes the process. The
        // group makes the whole import a single undo step (same pattern the DXF basemap path uses).
        using TransactionGroup transactionGroup = new TransactionGroup(revitDocument, "Import PLATEAU Context");
        transactionGroup.Start();
        try
        {
            (int importedCount, int createdGroupCount, PlateauReplacementLedger ledger) = ImportPerFeatureScopes(revitDocument, plan, warnings, onProgress, ct);

            PlateauContextImportExecutionResult execution = new PlateauContextImportExecutionResult
            {
                ImportedElementCount = importedCount,
                CreatedGroupCount = createdGroupCount,
                WarningMessages = warnings
            };

            IReadOnlyList<string> importedTileIds = CompleteTileIds(requested, ledger);
            PlateauImportState updatedState = BuildUpdatedState(existingState, plan, execution, referenceSource, importedTileIds);

            // Persist import state, then assimilate so the whole import collapses to one undo step.
            using (Transaction stateTransaction = new Transaction(revitDocument, "Record PLATEAU Import State"))
            {
                stateTransaction.Start();
                stateService.Save(handle, updatedState);
                RequireCommitted(stateTransaction.Commit(), stateTransaction.GetName());
            }

            ct.ThrowIfCancellationRequested();
            RequireCommitted(transactionGroup.Assimilate(), "Import PLATEAU Context");

            return new PlateauImportResult
            {
                ImportedElementCount = execution.ImportedElementCount,
                CreatedGroupCount = execution.CreatedGroupCount,
                UpdatedState = updatedState,
                ImportedTileIds = importedTileIds,
                WarningMessages = execution.WarningMessages,
                SummaryMessage = BuildSummaryMessage(plan, execution, referenceSource)
            };
        }
        catch (OperationCanceledException)
        {
            // Surface cancellation unchanged so the job layer reports "Cancelled", not a failure.
            if (transactionGroup.GetStatus() == TransactionStatus.Started)
            {
                transactionGroup.RollBack();
            }

            throw;
        }
        catch (Exception ex)
        {
            if (transactionGroup.GetStatus() == TransactionStatus.Started)
            {
                transactionGroup.RollBack();
            }

            throw new InvalidOperationException("PLATEAU context import failed. Revit rolled back the transaction. " + ex.Message, ex);
        }
    }

    /// <summary>
    /// The per-feature lifecycle, inside the caller's open transaction group: one transaction per tile and feature
    /// type, then the swap. Stage → validate → swap: snapshot prior imports, create every replacement, and only
    /// then delete old geometry whose replacement exists. Throws when nothing could be imported.
    /// </summary>
    private (int Imported, int Groups, PlateauReplacementLedger Ledger) ImportPerFeatureScopes(
        Document revitDocument,
        ContextImportPlan plan,
        ICollection<string> warnings,
        Action<int, int, string>? onProgress,
        CancellationToken ct)
    {
        IReadOnlyList<(long ElementId, PlateauImportedElementMetadata Metadata)> existingImports =
            PlateauContextImporter.ReadExistingImports(revitDocument);
        PlateauReplacementLedger ledger = PlateauContextImporter.PlanLedger(plan);
        var replacing = new HashSet<string>(
            PlateauContextImporter.ClassifyExisting(existingImports, ledger).Select(item => item.Partition),
            StringComparer.Ordinal);

        // Shared across per-tile transactions so newly created group names stay unique.
        ISet<string> existingGroupNames = contextImporter.GetImportGroupNames(revitDocument);
        PlateauImportMaterialFactory materials = new PlateauImportMaterialFactory();

        List<IGrouping<string, ContextShapePlan>> tileBatches = plan.Shapes
            .GroupBy(shape => shape.TileId, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .ToList();

        int importedCount = 0;
        int createdGroupCount = 0;
        for (int index = 0; index < tileBatches.Count; index++)
        {
            ct.ThrowIfCancellationRequested();

            IGrouping<string, ContextShapePlan> tileBatch = tileBatches[index];
            foreach (var partition in tileBatch.GroupBy(PlateauContextImporter.PartitionOf))
            {
                ct.ThrowIfCancellationRequested();
                using Transaction transaction = new Transaction(revitDocument, $"Import PLATEAU {partition.Key}");
                transaction.Start();
                (int imported, int groups) = contextImporter.ImportShapeBatch(
                    revitDocument, partition.ToArray(), warnings, existingGroupNames, materials, ledger);

                // Keep the prior partition intact. Committing the surviving pieces alongside
                // it would create duplicates, particularly when bridge parts change order.
                if (replacing.Contains(partition.Key) && !ledger.IsPartitionComplete(partition.Key))
                {
                    if (transaction.RollBack() != TransactionStatus.RolledBack)
                    {
                        throw new InvalidOperationException("Revit could not undo the incomplete PLATEAU replacement.");
                    }

                    // The rolled-back material IDs and newly reserved group names are no longer valid.
                    materials = new PlateauImportMaterialFactory();
                    existingGroupNames = contextImporter.GetImportGroupNames(revitDocument);
                    continue;
                }

                RequireCommitted(transaction.Commit(), transaction.GetName());
                importedCount += imported;
                createdGroupCount += groups;
            }

            onProgress?.Invoke(index + 1, tileBatches.Count, $"Importing tile {tileBatch.Key} ({index + 1}/{tileBatches.Count})…");
        }

        if (importedCount == 0)
        {
            throw new InvalidOperationException("No PLATEAU geometry could be imported safely. Existing geometry was kept. Check for incomplete source files or invalid shapes and try again.");
        }

        ct.ThrowIfCancellationRequested();
        using (Transaction swapTransaction = new Transaction(revitDocument, "Replace PLATEAU Imports"))
        {
            swapTransaction.Start();
            PlateauContextImporter.SupersedeReplacedImports(revitDocument, existingImports, ledger, warnings);
            RequireCommitted(swapTransaction.Commit(), swapTransaction.GetName());
        }

        return (importedCount, createdGroupCount, ledger);
    }

    // Revit's failure handling can roll a commit back and report it only through the returned status.
    private static void RequireCommitted(TransactionStatus status, string operation)
    {
        if (status != TransactionStatus.Committed)
        {
            throw new InvalidOperationException($"Revit did not commit '{operation}' (status: {status}).");
        }
    }

    /// <summary>The state after an import. <paramref name="importedTileIds"/> are the tiles it actually brought in.</summary>
    internal static PlateauImportState BuildUpdatedState(
        PlateauImportState? existingState,
        ContextImportPlan plan,
        PlateauContextImportExecutionResult execution,
        PlateauImportReferenceSource referenceSource,
        IEnumerable<string> importedTileIds)
    {
        PlateauImportState updatedState = new PlateauImportState
        {
            ImportedTileIds = new List<string>((IEnumerable<string>?)existingState?.ImportedTileIds ?? Array.Empty<string>()),
            LastImportDateUtc = DateTime.UtcNow,
            LastImportedFilePath = plan.SourceModels.Count == 1 ? plan.SourceModels.First().SourcePath : string.Empty,
            LastImportedFolderPath = plan.SourceFolderPath,
            LastReferenceSource = referenceSource,
            LastGeometryImportMode = plan.GeometryImportMode,
            LastImportedFeatureCount = execution.ImportedElementCount,
            LastImportedGroupCount = execution.CreatedGroupCount,
            LastSelectedTileIds = plan.SelectedTileIds.OrderBy(tileId => tileId, StringComparer.Ordinal).ToList(),
            LastSelectedFeatureTypes = plan.SelectedFeatureTypes.Select(type => type.ToString()).OrderBy(name => name, StringComparer.Ordinal).ToList(),
            LastImportSummary = string.Format(CultureInfo.InvariantCulture, "Imported {0} elements in {1} groups using {2}.", execution.ImportedElementCount, execution.CreatedGroupCount, plan.GeometryImportMode.GetDisplayName().ToLowerInvariant())
        };

        foreach (string tileId in importedTileIds)
        {
            if (!updatedState.ImportedTileIds.Contains(tileId, StringComparer.Ordinal))
            {
                updatedState.ImportedTileIds.Add(tileId);
            }
        }

        return updatedState;
    }

    private static string BuildSummaryMessage(
        ContextImportPlan plan,
        PlateauContextImportExecutionResult execution,
        PlateauImportReferenceSource referenceSource)
    {
        string folderName = string.IsNullOrWhiteSpace(plan.SourceFolderPath)
            ? "selected folder"
            : Path.GetFileName(plan.SourceFolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string sourceText = referenceSource == PlateauImportReferenceSource.WorkingProjectBasePoint
            ? "Project Base Point"
            : "Canonical Origin";
        string modeText = plan.GeometryImportMode.GetDisplayName();
        string tileText = plan.SelectedTileIds.Count == 0
            ? "No tile filter was recorded."
            : "Tiles: " + string.Join(", ", plan.SelectedTileIds);
        string categoryText = plan.SelectedFeatureTypes.Count == 0
            ? "No category filter was recorded."
            : "Categories: " + string.Join(", ", plan.SelectedFeatureTypes.Select(type => type.GetPluralDisplayName()));
        string warningText = execution.WarningMessages.Count == 0
            ? string.Empty
            : string.Format(CultureInfo.InvariantCulture, " {0} warning(s) were recorded.", execution.WarningMessages.Count);

        return string.Format(
            CultureInfo.InvariantCulture,
            "Imported {0} PLATEAU context elements from '{1}' using {2} in {3} mode and created {4} Revit group(s). {5} {6}{7}",
            execution.ImportedElementCount,
            folderName,
            sourceText,
            modeText,
            execution.CreatedGroupCount,
            categoryText,
            tileText,
            warningText);
    }
}

internal enum PlateauEmptyPlanKind
{
    ValidEmpty,
    FailedRead,
    UnusableGeometry
}
