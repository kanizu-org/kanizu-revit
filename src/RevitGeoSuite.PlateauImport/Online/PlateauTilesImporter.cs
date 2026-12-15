using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Autodesk.Revit.DB;
using Newtonsoft.Json;
using NetTopologySuite.Index.Strtree;
using RevitGeoSuite.RevitInterop.Storage;
using ProjectEnvelope = NetTopologySuite.Geometries.Envelope;
using RevitGeoSuite.Core.Plateau.Tiles3D;

namespace RevitGeoSuite.PlateauImport.Online;

/// <summary>
/// Creates Revit DirectShape elements from a PLATEAU 3D Tiles or OSM Buildings dataset.
/// Coordinates in the input model are project-CRS metres; this importer converts them to
/// internal feet, and batches DirectShape creation into per-tile/grid transactions inside a
/// <see cref="TransactionGroup"/> when invoked outside an active transaction. Prior imports are
/// superseded only after their replacement exists: per building (any LOD) and, for a grid rebuilt
/// completely from a complete download, its other same-LOD buildings.
/// </summary>
public sealed class PlateauTilesImporter
{
    // Keep writing the legacy RevitGeoSuite marker so mixed-version teams sharing .rvt models
    // recognize imported elements without duplicating them; recognize KanizuRevit.* on read too.
    internal const string ApplicationId = "RevitGeoSuite.PlateauImport.Online";
    internal const string KanizuApplicationId = "KanizuRevit.PlateauImport.Online";

    internal static bool IsOwnedApplicationId(string? applicationId)
    {
        return string.Equals(applicationId, ApplicationId, StringComparison.Ordinal)
            || string.Equals(applicationId, KanizuApplicationId, StringComparison.Ordinal);
    }

    internal static readonly PlateauImportOwnership Ownership = new PlateauImportOwnership(
        ApplicationId,
        IsOwnedApplicationId,
        LegacyGroupKeyOf,
        IsLegacyGroupName);

    // A group is one chunk of one grid, not necessarily the entire download.
    internal static string? LegacyGroupKeyOf(string? json)
    {
        if (!TryReadMetadata(json, out PlateauOnlineImportMetadata? metadata) || metadata is null
            || !Enum.TryParse(metadata.Mode, out PlateauOnlineGeometryMode mode)
            || !Enum.IsDefined(typeof(PlateauOnlineGeometryMode), mode)
            || !string.Equals(mode.ToString(), metadata.Mode, StringComparison.Ordinal))
        {
            return null;
        }

        string prefix = GroupPrefix(metadata.AreaCode, metadata.Dataset, metadata.Lod, metadata.GridId);
        // The sanitized Revit name and mode cannot contain '|'. The source URL may.
        return $"{prefix}|{mode}|{metadata.SourceUrl}";
    }

    internal static bool IsLegacyGroupName(string groupName, string groupKey)
    {
        string[] parts = groupKey.Split(new[] { '|' }, 3);
        if (parts.Length != 3) return false;
        string prefix = parts[0];
        string mode = " (" + parts[1] + ")";
        if (PlateauOwnedElementRemover.MatchesGeneratedName(groupName, prefix + mode)) return true;
        string chunkPrefix = prefix + " Part ";
        if (!groupName.StartsWith(chunkPrefix, StringComparison.Ordinal)) return false;
        int end = groupName.IndexOf(' ', chunkPrefix.Length);
        if (end <= chunkPrefix.Length
            || !int.TryParse(groupName.Substring(chunkPrefix.Length, end - chunkPrefix.Length),
                NumberStyles.None, CultureInfo.InvariantCulture, out int index) || index <= 0) return false;
        return PlateauOwnedElementRemover.MatchesGeneratedName(groupName,
            chunkPrefix + index.ToString(CultureInfo.InvariantCulture) + mode);
    }

    internal const int DefaultMaxFeaturesPerBatch = 250;

    /// <summary>
    /// Imports every dataset as one undo step that rolls back as a whole if any dataset fails,
    /// while each dataset still commits its grid batches in separate transactions.
    /// <paramref name="sourceIsComplete"/> marks, per dataset, whether the download skipped nothing;
    /// omitted means complete. <paramref name="preparedFaces"/> holds, per dataset, faces planned off
    /// the Revit thread; a dataset or feature without them keeps its original triangles.
    /// </summary>
    public IReadOnlyList<PlateauTilesImporterResult> ImportAll(
        Document document,
        string undoName,
        IReadOnlyList<PlateauTilesetModel> datasets,
        PlateauOnlineGeometryMode mode,
        CancellationToken cancellationToken = default,
        IReadOnlyList<bool>? sourceIsComplete = null,
        IReadOnlyList<PlateauOnlinePreparedFaces?>? preparedFaces = null)
    {
        if (document is null) throw new ArgumentNullException(nameof(document));
        if (datasets is null) throw new ArgumentNullException(nameof(datasets));
        if (sourceIsComplete is not null && sourceIsComplete.Count != datasets.Count)
        {
            throw new ArgumentException("Provide one completeness flag per dataset.", nameof(sourceIsComplete));
        }

        if (preparedFaces is not null && preparedFaces.Count != datasets.Count)
        {
            throw new ArgumentException("Provide one set of prepared faces per dataset.", nameof(preparedFaces));
        }

        EnsureImportableDocument(document);
        using TransactionGroup importGroup = new TransactionGroup(document, undoName);
        importGroup.Start();
        try
        {
            List<PlateauTilesImporterResult> results = new List<PlateauTilesImporterResult>(datasets.Count);
            for (int i = 0; i < datasets.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                results.Add(Import(document, datasets[i], mode, cancellationToken, sourceIsComplete?[i] ?? true, preparedFaces?[i]));
            }

            cancellationToken.ThrowIfCancellationRequested();
            RequireCommitted(importGroup.Assimilate(), undoName);
            return results;
        }
        catch
        {
            if (importGroup.GetStatus() == TransactionStatus.Started)
            {
                importGroup.RollBack();
            }

            throw;
        }
    }

    public PlateauTilesImporterResult Import(
        Document document,
        PlateauTilesetModel buildings,
        PlateauOnlineGeometryMode mode)
    {
        return Import(document, buildings, mode, CancellationToken.None);
    }

    public PlateauTilesImporterResult Import(
        Document document,
        PlateauTilesetModel buildings,
        PlateauOnlineGeometryMode mode,
        CancellationToken cancellationToken,
        bool sourceIsComplete = true,
        PlateauOnlinePreparedFaces? preparedFaces = null)
    {
        if (document is null) throw new ArgumentNullException(nameof(document));
        if (buildings is null) throw new ArgumentNullException(nameof(buildings));

        cancellationToken.ThrowIfCancellationRequested();
        if (!sourceIsComplete)
        {
            // A gml_id may span several tile leaves. Replacing even a matching ID with just
            // its decoded fragments would discard the original, possibly at a different LOD.
            return new PlateauTilesImporterResult(0, 0, new[]
            {
                "Skipped the incomplete 3D dataset. Existing geometry was kept. Retry the download before importing again."
            });
        }

        List<string> warnings = new List<string>();
        if (preparedFaces is not null)
        {
            warnings.AddRange(preparedFaces.Warnings);
        }

        FaceStaging staging = new FaceStaging(document, preparedFaces);
        int importedCount = 0;
        int groupCount = 0;

        // Stage → validate → swap: classify prior imports before creating anything, then supersede
        // only those whose replacement was created.
        IReadOnlyList<PlateauReplacementCandidate> candidates = ClassifyExisting(
            ReadExistingImports(document),
            buildings,
            out int legacyOsmBatchShapeCount);
        string? legacyOsmWarning = BuildLegacyOsmWarningIfNeeded(legacyOsmBatchShapeCount);
        if (legacyOsmWarning is not null)
        {
            warnings.Add(legacyOsmWarning);
        }

        // Keep the complete plan in the ledger. A withheld fragment makes its
        // partition incomplete, so unrelated old shapes cannot be swept away.
        PlateauReplacementLedger ledger = PlanLedger(buildings, sourceIsComplete);
        var (batches, covered) = PlanBatches(buildings, candidates, id =>
        {
            BoundingBoxXYZ? box = document.GetElement(new ElementId(id))?.get_BoundingBox(null);
            if (box is null) return null;
            return (FeetToMeters(box.Min.X), FeetToMeters(box.Min.Y), FeetToMeters(box.Max.X), FeetToMeters(box.Max.Y));
        }, warnings);
        if (batches.Count == 0) return new PlateauTilesImporterResult(0, 0, warnings);

        if (!document.IsModifiable)
        {
            EnsureImportableDocument(document);

            using TransactionGroup transactionGroup = new TransactionGroup(document, "Import PLATEAU Online");
            transactionGroup.Start();
            try
            {
                HashSet<string> existingGroupNames = GetExistingGroupNames(document);
                ElementId categoryId = ResolveCategoryId(document, warnings);
                PlateauImportMaterialFactory materialFactory = new PlateauImportMaterialFactory();

                for (int i = 0; i < batches.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    OnlineImportBatch batch = batches[i];

                    using Transaction batchTx = new Transaction(document, BuildBatchTransactionName(buildings, batch));
                    batchTx.Start();
                    ElementId buildingMaterialId = materialFactory.GetMaterialId(document, PlateauFeatureType.Building);
                    (int batchImported, int batchGroups) = ImportBatchInActiveTransaction(
                        document,
                        buildings,
                        batch,
                        mode,
                        categoryId,
                        buildingMaterialId,
                        existingGroupNames,
                        warnings,
                        ledger,
                        staging,
                        cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    RequireCommitted(batchTx.Commit(), batchTx.GetName());

                    importedCount += batchImported;
                    groupCount += batchGroups;
                }

                cancellationToken.ThrowIfCancellationRequested();
                using (Transaction swapTx = new Transaction(document, "Replace PLATEAU Online Imports"))
                {
                    swapTx.Start();
                    SupersedeReplacedImports(document, covered, ledger, warnings);
                    cancellationToken.ThrowIfCancellationRequested();
                    RequireCommitted(swapTx.Commit(), swapTx.GetName());
                }

                staging.AddWarnings(warnings);

                cancellationToken.ThrowIfCancellationRequested();
                RequireCommitted(transactionGroup.Assimilate(), "Import PLATEAU Online");
                return new PlateauTilesImporterResult(importedCount, groupCount, warnings);
            }
            catch
            {
                if (transactionGroup.GetStatus() == TransactionStatus.Started)
                {
                    transactionGroup.RollBack();
                }

                throw;
            }
        }

        // Caller already owns an active transaction (e.g. legacy handler wrapper): perform the same
        // per-grid/tile batch creation + grouping and scoped swap within it.
        HashSet<string> activeGroupNames = GetExistingGroupNames(document);
        ElementId activeCategoryId = ResolveCategoryId(document, warnings);
        PlateauImportMaterialFactory activeMaterialFactory = new PlateauImportMaterialFactory();
        ElementId activeBuildingMaterialId = activeMaterialFactory.GetMaterialId(document, PlateauFeatureType.Building);

        for (int i = 0; i < batches.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (int batchImported, int batchGroups) = ImportBatchInActiveTransaction(
                document,
                buildings,
                batches[i],
                mode,
                activeCategoryId,
                activeBuildingMaterialId,
                activeGroupNames,
                warnings,
                ledger,
                staging,
                cancellationToken);
            importedCount += batchImported;
            groupCount += batchGroups;
        }

        cancellationToken.ThrowIfCancellationRequested();
        SupersedeReplacedImports(document, covered, ledger, warnings);
        staging.AddWarnings(warnings);
        return new PlateauTilesImporterResult(importedCount, groupCount, warnings);
    }

    private static void EnsureImportableDocument(Document document)
    {
        if (document.IsFamilyDocument)
        {
            throw new InvalidOperationException("PLATEAU online import is not supported in family documents.");
        }

        if (document.IsReadOnly)
        {
            throw new InvalidOperationException("This Revit document is read-only. PLATEAU online import requires an editable project.");
        }
    }

    // Revit's failure handling can roll a commit back and report it only through the returned status.
    private static void RequireCommitted(TransactionStatus status, string operation)
    {
        if (status != TransactionStatus.Committed)
        {
            throw new InvalidOperationException($"Revit did not commit '{operation}' (status: {status}).");
        }
    }

    private static (int ImportedCount, int GroupCount) ImportBatchInActiveTransaction(
        Document document,
        PlateauTilesetModel buildings,
        OnlineImportBatch batch,
        PlateauOnlineGeometryMode mode,
        ElementId categoryId,
        ElementId buildingMaterialId,
        ISet<string> existingGroupNames,
        ICollection<string> warnings,
        PlateauReplacementLedger ledger,
        FaceStaging staging,
        CancellationToken cancellationToken)
    {
        List<ElementId> createdElements = new List<ElementId>(batch.Features.Count);
        int unstampedCount = 0;
        foreach (PlateauTilesetFeature feature in batch.Features)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DirectShape? directShape = null;
            try
            {
                IList<GeometryObject>? geometry = staging.Build(feature, warnings, buildingMaterialId);
                if (geometry is null || geometry.Count == 0) continue;

                directShape = DirectShape.CreateElement(document, categoryId);
                directShape.ApplicationId = ApplicationId;
                directShape.ApplicationDataId = SerializeMetadata(buildings, feature, mode);
                directShape.Name = BuildElementName(feature, buildings);
                directShape.SetShape(geometry);
                if (!PlateauOwnedElementRemover.TryStampElement(directShape, ApplicationId))
                {
                    unstampedCount++;
                }

                createdElements.Add(directShape.Id);
                ledger.Built(PartitionOf(feature), FeatureKeyOf(feature));
            }
            catch (Exception ex)
            {
                // SetShape can fail after CreateElement has already inserted a blank shape.
                if (directShape is { IsValidObject: true })
                {
                    document.Delete(directShape.Id);
                }

                warnings.Add($"Skipped {feature.Id}: {ex.Message}");
            }
        }

        int groupCount = 0;
        if (createdElements.Count > 0)
        {
            try
            {
                Group group = document.Create.NewGroup(createdElements);
                string preferred = BuildPreferredGroupName(buildings, batch, mode);
                string uniqueName = MakeUniqueGroupName(existingGroupNames, preferred);
                group.GroupType.Name = uniqueName;
                existingGroupNames.Add(uniqueName);
                groupCount = 1;
                if (!PlateauOwnedElementRemover.TryStampGroup(group, ApplicationId))
                {
                    unstampedCount++;
                }
            }
            catch (Exception ex)
            {
                warnings.Add($"Imported {createdElements.Count} elements but grouping failed: {ex.Message}");
            }
        }

        if (unstampedCount > 0)
        {
            warnings.Add(PlateauOwnedElementRemover.BuildUnstampedWarning(unstampedCount));
        }

        return (createdElements.Count, groupCount);
    }

    internal static string SerializeMetadata(
        PlateauTilesetModel buildings,
        PlateauTilesetFeature feature,
        PlateauOnlineGeometryMode mode)
    {
        PlateauOnlineImportMetadata metadata = new PlateauOnlineImportMetadata
        {
            GmlId = feature.Id,
            FeatureType = feature.GetStringAttribute("feature_type") ?? "bldg:Building",
            SourceUrl = buildings.SourceUrl,
            AreaCode = buildings.AreaCode,
            Dataset = buildings.TypeEn,
            Lod = buildings.Lod,
            GridId = feature.GridId,
            Mode = mode.ToString()
        };
        return JsonConvert.SerializeObject(metadata);
    }

    internal static bool TryReadMetadata(string? json, out PlateauOnlineImportMetadata? metadata)
    {
        metadata = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            metadata = JsonConvert.DeserializeObject<PlateauOnlineImportMetadata>(json!);
            return metadata is not null;
        }
        catch
        {
            return false;
        }
    }

    internal static HashSet<string> CollectIncomingGridIds(PlateauTilesetModel buildings)
    {
        HashSet<string> gridIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (PlateauTilesetFeature feature in buildings.Features)
        {
            string normalized = NormalizeScopeToken(feature.GridId);
            if (normalized.Length > 0)
            {
                gridIds.Add(normalized);
            }
        }

        // A feature touching the selected mesh can have its own grid ID in a neighboring
        // mesh. Its individual replacement is valid, but it cannot establish coverage there.
        if (buildings.SelectedMeshIds is { } selected)
        {
            gridIds.IntersectWith(selected);
        }

        return gridIds;
    }

    internal static HashSet<string> CollectIncomingFeatureIds(PlateauTilesetModel buildings)
    {
        HashSet<string> featureIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (PlateauTilesetFeature feature in buildings.Features)
        {
            string normalized = NormalizeScopeToken(feature.Id);
            if (normalized.Length > 0)
            {
                featureIds.Add(normalized);
            }
        }

        return featureIds;
    }

    internal static string PartitionOf(PlateauTilesetFeature feature) => NormalizeScopeToken(feature.GridId);

    internal static string FeatureKeyOf(PlateauTilesetFeature feature) => NormalizeScopeToken(feature.Id);

    internal static PlateauReplacementLedger PlanLedger(PlateauTilesetModel incoming, bool sourceIsComplete)
    {
        PlateauReplacementLedger ledger = new PlateauReplacementLedger(sourceIsComplete);
        foreach (PlateauTilesetFeature feature in incoming.Features)
        {
            ledger.Plan(PartitionOf(feature), FeatureKeyOf(feature));
        }

        return ledger;
    }

    internal static IReadOnlyList<PlateauReplacementCandidate> ClassifyExisting(
        IEnumerable<(long ElementId, PlateauOnlineImportMetadata Metadata)> existing,
        PlateauTilesetModel incoming,
        out int legacyOsmBatchShapeCount)
    {
        HashSet<string> incomingGridIds = CollectIncomingGridIds(incoming);
        HashSet<string> incomingFeatureIds = CollectIncomingFeatureIds(incoming);
        List<PlateauReplacementCandidate> candidates = new List<PlateauReplacementCandidate>();
        legacyOsmBatchShapeCount = 0;
        foreach ((long elementId, PlateauOnlineImportMetadata metadata) in existing)
        {
            PlateauReplacementMatch match = Classify(metadata, incoming, incomingGridIds, incomingFeatureIds);
            if (match == PlateauReplacementMatch.None)
            {
                if (IsLegacyUnmatchedOsmBatchShape(metadata, incoming))
                {
                    legacyOsmBatchShapeCount++;
                }

                continue;
            }

            candidates.Add(new PlateauReplacementCandidate(
                elementId,
                NormalizeScopeToken(metadata.GridId),
                NormalizeScopeToken(metadata.GmlId),
                match));
        }

        return candidates;
    }

    internal static PlateauReplacementMatch Classify(
        PlateauOnlineImportMetadata existing,
        PlateauTilesetModel incoming,
        ISet<string> incomingGridIds)
    {
        return Classify(existing, incoming, incomingGridIds, CollectIncomingFeatureIds(incoming));
    }

    /// <summary>
    /// Relates an existing online-imported DirectShape to <paramref name="incoming"/>. Identity is
    /// <c>(area, dataset, gml_id)</c>; LOD is a revision of the same building, so a LOD2 import
    /// supersedes the LOD1 copy of the same <c>gml_id</c>.
    /// <list type="bullet">
    /// <item><see cref="PlateauReplacementMatch.SameFeature"/>: same area and dataset (legacy shapes
    /// without <c>dataset</c> fall back to source URL unless the <c>gml_id</c> matches in an area-coded
    /// import) and the incoming import carries the same <c>gml_id</c>, in any grid or LOD.</item>
    /// <item><see cref="PlateauReplacementMatch.SamePartition"/>: an area-coded shape with the same LOD
    /// in an incoming grid. Legacy shapes without <c>grid_id</c> and OSM / bounding-box imports
    /// (<c>AreaCode == null</c>) never match this way, so a smaller re-import cannot mass-delete.</item>
    /// </list>
    /// </summary>
    internal static PlateauReplacementMatch Classify(
        PlateauOnlineImportMetadata existing,
        PlateauTilesetModel incoming,
        ISet<string> incomingGridIds,
        ISet<string>? incomingFeatureIds)
    {
        if (existing is null) throw new ArgumentNullException(nameof(existing));
        if (incoming is null) throw new ArgumentNullException(nameof(incoming));
        if (incomingGridIds is null) throw new ArgumentNullException(nameof(incomingGridIds));

        // 1) Area code (handles null == null for OSM Buildings).
        string existingArea = NormalizeScopeToken(existing.AreaCode);
        string incomingArea = NormalizeScopeToken(incoming.AreaCode);
        if (!string.Equals(existingArea, incomingArea, StringComparison.OrdinalIgnoreCase))
        {
            return PlateauReplacementMatch.None;
        }

        // 2) Dataset (TypeEn). Legacy shapes without "dataset" fall back to source URL below.
        string existingDataset = NormalizeScopeToken(existing.Dataset);
        if (existingDataset.Length > 0
            && !string.Equals(existingDataset, NormalizeScopeToken(incoming.TypeEn), StringComparison.OrdinalIgnoreCase))
        {
            return PlateauReplacementMatch.None;
        }

        string existingGmlId = NormalizeScopeToken(existing.GmlId);
        bool sameFeature = existingGmlId.Length > 0 && incomingFeatureIds is not null && incomingFeatureIds.Contains(existingGmlId);

        // 3) Source URL for legacy shapes and non-area-coded (OSM) imports. Each LOD is its own tileset
        //    URL, so an area-coded legacy shape still matches its own gml_id across LODs.
        string existingSourceUrl = NormalizeScopeToken(existing.SourceUrl);
        string incomingSourceUrl = NormalizeScopeToken(incoming.SourceUrl);
        if ((existingDataset.Length == 0 || incomingArea.Length == 0)
            && existingSourceUrl.Length > 0
            && incomingSourceUrl.Length > 0
            && !string.Equals(existingSourceUrl, incomingSourceUrl, StringComparison.OrdinalIgnoreCase)
            && !(sameFeature && incomingArea.Length > 0))
        {
            return PlateauReplacementMatch.None;
        }

        bool sameLod = string.Equals(NormalizeScopeToken(existing.Lod), NormalizeScopeToken(incoming.Lod), StringComparison.OrdinalIgnoreCase);

        // 4) Non-area-coded (OSM / bounding-box) imports: replace ONLY exact matching feature IDs.
        //    Never mass-delete by 1 km mesh GridId or legacy no-grid_id wildcard, since OSM imports
        //    target an arbitrary radius rather than whole PLATEAU mesh grids.
        if (incomingArea.Length == 0)
        {
            return sameFeature && sameLod ? PlateauReplacementMatch.SameFeature : PlateauReplacementMatch.None;
        }

        // 5) Area-coded PLATEAU imports. The same building in any grid or LOD is the same identity,
        //    which also deduplicates buildings straddling a grid boundary.
        if (sameFeature)
        {
            return PlateauReplacementMatch.SameFeature;
        }

        // Other buildings belong to a replaced partition only when they carry a grid_id in an incoming
        // grid at the same LOD. Legacy shapes without grid_id and other-LOD buildings are kept: absence
        // from this import does not prove they were removed. Importing grid B never touches grid A.
        string existingGrid = NormalizeScopeToken(existing.GridId);
        return existingGrid.Length > 0 && sameLod && incomingGridIds.Contains(existingGrid)
            ? PlateauReplacementMatch.SamePartition
            : PlateauReplacementMatch.None;
    }

    internal static bool IsLegacyUnmatchedOsmBatchShape(
        PlateauOnlineImportMetadata existing,
        PlateauTilesetModel incoming)
    {
        if (existing is null) throw new ArgumentNullException(nameof(existing));
        if (incoming is null) throw new ArgumentNullException(nameof(incoming));

        if (NormalizeScopeToken(incoming.AreaCode).Length > 0
            || NormalizeScopeToken(existing.AreaCode).Length > 0)
        {
            return false;
        }

        string existingDataset = NormalizeScopeToken(existing.Dataset);
        string incomingDataset = NormalizeScopeToken(incoming.TypeEn);
        if (existingDataset.Length > 0
            && !string.Equals(existingDataset, incomingDataset, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string existingSourceUrl = NormalizeScopeToken(existing.SourceUrl);
        string incomingSourceUrl = NormalizeScopeToken(incoming.SourceUrl);
        if (existingSourceUrl.Length > 0
            && incomingSourceUrl.Length > 0
            && !string.Equals(existingSourceUrl, incomingSourceUrl, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string existingLod = NormalizeScopeToken(existing.Lod);
        string incomingLod = NormalizeScopeToken(incoming.Lod);
        if (!string.Equals(existingLod, incomingLod, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string existingGrid = NormalizeScopeToken(existing.GridId);
        string existingGmlId = NormalizeScopeToken(existing.GmlId);
        return existingGrid.Length == 0
            && existingGmlId.StartsWith("batch-", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? BuildLegacyOsmWarningIfNeeded(int legacyOsmBatchShapeCount)
    {
        if (legacyOsmBatchShapeCount <= 0)
        {
            return null;
        }

        return string.Format(
            CultureInfo.InvariantCulture,
            "Left {0} legacy OSM building shape(s) from an earlier version in place to avoid unintended deletions outside the current bounding box; delete them manually if you want to remove prior imports.",
            legacyOsmBatchShapeCount);
    }

    // One building can span several leaves. Even an equal bounding box can
    // hide a missing wing. Only actual omitted regions limit a replacement.
    internal static (IReadOnlyList<OnlineImportBatch> Batches, IReadOnlyList<PlateauReplacementCandidate> Covered)
        PlanBatches(
            PlateauTilesetModel buildings,
            IReadOnlyList<PlateauReplacementCandidate> candidates,
            Func<long, (double MinX, double MinY, double MaxX, double MaxY)?> existingBounds,
            ICollection<string> warnings)
    {
        if (buildings.OmittedRegions.Count == 0 || candidates.Count == 0)
        {
            return (PartitionIntoBatches(buildings), candidates);
        }

        var omitted = new STRtree<int>();
        foreach (var region in buildings.OmittedRegions)
        {
            omitted.Insert(new ProjectEnvelope(region.MinX, region.MaxX, region.MinY, region.MaxY), 0);
        }

        var withheld = new HashSet<string>(StringComparer.Ordinal);
        var covered = new List<PlateauReplacementCandidate>();
        foreach (var candidate in candidates)
        {
            if (existingBounds(candidate.ElementId) is { } box
                && omitted.Query(new ProjectEnvelope(box.MinX, box.MaxX, box.MinY, box.MaxY)).Count == 0)
            {
                covered.Add(candidate);
            }
            else if (candidate.Match == PlateauReplacementMatch.SameFeature)
            {
                withheld.Add(candidate.FeatureKey);
            }
        }

        if (covered.Count != candidates.Count)
        {
            warnings.Add($"Kept {candidates.Count - covered.Count} existing building(s) with uncertain tile coverage. Include neighbouring grids to update them.");
        }

        var batches = withheld.Count == 0
            ? PartitionIntoBatches(buildings)
            : PartitionFeatures(buildings.Features.Where(feature => !withheld.Contains(FeatureKeyOf(feature))), DefaultMaxFeaturesPerBatch);
        return (batches, covered);
    }

    internal static IReadOnlyList<OnlineImportBatch> PartitionIntoBatches(
        PlateauTilesetModel buildings,
        int maxFeaturesPerBatch = DefaultMaxFeaturesPerBatch)
    {
        if (buildings is null) throw new ArgumentNullException(nameof(buildings));
        if (maxFeaturesPerBatch < 1) throw new ArgumentOutOfRangeException(nameof(maxFeaturesPerBatch));

        return PartitionFeatures(buildings.Features, maxFeaturesPerBatch);
    }

    private static IReadOnlyList<OnlineImportBatch> PartitionFeatures(IEnumerable<PlateauTilesetFeature> features, int maxFeaturesPerBatch)
    {
        List<OnlineImportBatch> batches = new List<OnlineImportBatch>();
        IEnumerable<IGrouping<string, PlateauTilesetFeature>> byGrid = features
            .GroupBy(feature => NormalizeScopeToken(feature.GridId), StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase);

        foreach (IGrouping<string, PlateauTilesetFeature> gridGroup in byGrid)
        {
            List<PlateauTilesetFeature> gridFeatures = gridGroup.ToList();
            int totalChunks = (gridFeatures.Count + maxFeaturesPerBatch - 1) / maxFeaturesPerBatch;
            for (int chunkIndex = 0; chunkIndex < totalChunks; chunkIndex++)
            {
                int start = chunkIndex * maxFeaturesPerBatch;
                int count = Math.Min(maxFeaturesPerBatch, gridFeatures.Count - start);
                List<PlateauTilesetFeature> slice = gridFeatures.GetRange(start, count);
                batches.Add(new OnlineImportBatch(gridGroup.Key, chunkIndex + 1, totalChunks, slice));
            }
        }

        return batches;
    }

    private static string NormalizeScopeToken(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? string.Empty : value!.Trim();
    }

    private static IList<GeometryObject>? BuildTessellatedGeometry(
        PlateauTilesetFeature feature,
        ICollection<string> warnings,
        ElementId materialId,
        out TessellatedShapeBuilderOutcome outcome)
    {
        outcome = TessellatedShapeBuilderOutcome.Nothing;
        if (feature.Triangles.Count == 0)
        {
            warnings.Add($"Skipped {feature.Id}: feature contained no triangles.");
            return null;
        }

        TessellatedShapeBuilder builder = new TessellatedShapeBuilder();
        builder.OpenConnectedFaceSet(false);
        int facesAdded = 0;
        foreach (PlateauTilesetTriangle tri in feature.Triangles)
        {
            XYZ a = ToFeet(tri.A);
            XYZ b = ToFeet(tri.B);
            XYZ c = ToFeet(tri.C);
            if (IsDegenerate(a, b, c)) continue;
            builder.AddFace(new TessellatedFace(new List<XYZ> { a, b, c }, materialId));
            facesAdded++;
        }
        builder.CloseConnectedFaceSet();

        if (facesAdded == 0)
        {
            warnings.Add($"Skipped {feature.Id}: all triangles were degenerate after unit conversion.");
            return null;
        }

        builder.Target = TessellatedShapeBuilderTarget.AnyGeometry;
        builder.Fallback = TessellatedShapeBuilderFallback.Mesh;
        builder.Build();
        TessellatedShapeBuilderResult result = builder.GetBuildResult();
        outcome = result.Outcome;
        return result.GetGeometricalObjects();
    }

    /// <summary>
    /// Stages a feature from its prepared faces only when Revit builds every face without an issue
    /// and the result is no weaker than the original triangles; otherwise from those triangles.
    /// </summary>
    private sealed class FaceStaging
    {
        private readonly Document document;
        private readonly PlateauOnlinePreparedFaces? prepared;
        private ElementId? roofMaterialId;
        private int keptTriangles;

        public FaceStaging(Document document, PlateauOnlinePreparedFaces? prepared)
        {
            this.document = document;
            this.prepared = prepared;
        }

        public IList<GeometryObject>? Build(PlateauTilesetFeature feature, ICollection<string> warnings, ElementId wallMaterialId)
        {
            if (prepared is null || !prepared.TryGet(feature, out PlateauOnlineFeatureFaces faces))
            {
                return BuildTessellatedGeometry(feature, warnings, wallMaterialId, out _);
            }

            IList<GeometryObject>? merged = BuildVerifiedFaces(faces, wallMaterialId, out TessellatedShapeBuilderOutcome outcome);
            if (merged is not null && outcome == TessellatedShapeBuilderOutcome.Solid)
            {
                return merged;
            }

            IList<GeometryObject>? original = BuildTessellatedGeometry(feature, warnings, wallMaterialId, out TessellatedShapeBuilderOutcome originalOutcome);
            if (merged is not null && originalOutcome != TessellatedShapeBuilderOutcome.Solid)
            {
                return merged;
            }

            keptTriangles++;
            return original;
        }

        public void AddWarnings(ICollection<string> warnings)
        {
            if (keptTriangles > 0)
            {
                warnings.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "Kept the original triangles for {0} building(s) whose merged faces Revit did not build as completely.",
                    keptTriangles));
            }
        }

        private IList<GeometryObject>? BuildVerifiedFaces(
            PlateauOnlineFeatureFaces faces,
            ElementId wallMaterialId,
            out TessellatedShapeBuilderOutcome outcome)
        {
            outcome = TessellatedShapeBuilderOutcome.Nothing;
            try
            {
                TessellatedShapeBuilder builder = new TessellatedShapeBuilder();
                builder.OpenConnectedFaceSet(false);
                foreach (PlateauOnlineFace face in faces.Faces)
                {
                    List<IList<XYZ>> loops = new List<IList<XYZ>>(face.Loops.Count);
                    foreach (IReadOnlyList<Core.Plateau.Tiles3D.Vector3d> loop in face.Loops)
                    {
                        loops.Add(loop.Select(ToFeet).ToList());
                    }

                    ElementId materialId = face.Kind == PlateauOnlineFaceKind.Roof
                        ? roofMaterialId ??= PlateauOnlineRoofMaterial.FindOrCreate(document)
                        : wallMaterialId;
                    builder.AddFace(new TessellatedFace(loops, materialId));
                }

                builder.CloseConnectedFaceSet();
                builder.Target = TessellatedShapeBuilderTarget.AnyGeometry;
                builder.Fallback = TessellatedShapeBuilderFallback.Mesh;
                builder.Build();
                TessellatedShapeBuilderResult result = builder.GetBuildResult();
                if (!result.AreObjectsAvailable || result.HasInvalidData) return null;
                for (int i = 0; i < result.GetNumberOfFaceSets(); i++)
                {
                    if (result.GetIssuesForFaceSet(i).Count > 0) return null;
                }

                outcome = result.Outcome;
                return result.GetGeometricalObjects();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return null;
            }
        }
    }

    private static ElementId ResolveCategoryId(Document document, ICollection<string> warnings)
    {
        ElementId preferred = new ElementId(BuiltInCategory.OST_GenericModel);
        if (DirectShape.IsValidCategoryId(preferred, document)) return preferred;
        warnings.Add("OST_GenericModel was not valid for DirectShape; falling back to default.");
        return preferred;
    }

    private static IReadOnlyList<(long ElementId, PlateauOnlineImportMetadata Metadata)> ReadExistingImports(Document document)
    {
        List<(long, PlateauOnlineImportMetadata)> existing = new List<(long, PlateauOnlineImportMetadata)>();
        foreach (DirectShape directShape in new FilteredElementCollector(document).OfClass(typeof(DirectShape)).Cast<DirectShape>())
        {
            if (IsOwnedApplicationId(directShape.ApplicationId)
                && TryReadMetadata(directShape.ApplicationDataId, out PlateauOnlineImportMetadata? metadata)
                && metadata is not null)
            {
                // A moved copy can overlap unloaded tiles even when the original
                // has full coverage. Never let its bounds veto the original's update.
                KanizuElementOwnershipStorage.TryRead(directShape, out string? owner, out string? key);
                var origin = PlateauOwnedElementRemover.ClassifyElement(true, owner, key, directShape.UniqueId, IsOwnedApplicationId);
                if (origin == PlateauElementOrigin.Original || origin == PlateauElementOrigin.Legacy)
                {
                    existing.Add((directShape.Id.Value, metadata));
                }
            }
        }

        return existing;
    }

    private static void SupersedeReplacedImports(
        Document document,
        IReadOnlyList<PlateauReplacementCandidate> candidates,
        PlateauReplacementLedger ledger,
        ICollection<string> warnings)
    {
        PlateauReplacementDecision decision = PlateauReplacementPolicy.Decide(candidates, ledger);
        PlateauOwnedElementRemover.Remove(
            document,
            decision.SupersededElementIds,
            Ownership,
            warnings);
        foreach (string warning in decision.Warnings)
        {
            warnings.Add(warning);
        }
    }

    private static string BuildBatchTransactionName(PlateauTilesetModel buildings, OnlineImportBatch batch)
    {
        string scope = string.IsNullOrWhiteSpace(batch.GridId)
            ? (string.IsNullOrWhiteSpace(buildings.AreaCode) ? buildings.TypeEn : buildings.AreaCode!)
            : batch.GridId;
        return batch.TotalChunks > 1
            ? $"Import PLATEAU Online {scope} ({batch.ChunkNumber}/{batch.TotalChunks})"
            : $"Import PLATEAU Online {scope}";
    }

    private static string GroupPrefix(string? areaCode, string? dataset, string? lod, string? gridId)
    {
        List<string> parts = new List<string> { "PLATEAU Online" };
        if (!string.IsNullOrWhiteSpace(areaCode)) parts.Add(areaCode!.Trim());
        if (!string.IsNullOrWhiteSpace(dataset)) parts.Add(dataset!.Trim());
        if (!string.IsNullOrWhiteSpace(lod)) parts.Add("LOD" + lod!.Trim());
        if (!string.IsNullOrWhiteSpace(gridId)) parts.Add(gridId!.Trim());
        return SanitizeRevitName(string.Join(" ", parts));
    }

    private static string BuildPreferredGroupName(PlateauTilesetModel buildings, OnlineImportBatch batch, PlateauOnlineGeometryMode mode)
    {
        string baseName = GroupPrefix(buildings.AreaCode, buildings.TypeEn, buildings.Lod, batch.GridId);
        if (batch.TotalChunks > 1)
        {
            baseName = string.Format(CultureInfo.InvariantCulture, "{0} Part {1}", baseName, batch.ChunkNumber);
        }

        return SanitizeRevitName($"{baseName} ({mode})");
    }

    private static string BuildElementName(PlateauTilesetFeature feature, PlateauTilesetModel buildings)
    {
        string baseName = feature.GetStringAttribute("feature_type") ?? buildings.TypeEn;
        return SanitizeRevitName($"{baseName} {feature.Id}");
    }

    private static readonly char[] RevitProhibitedNameChars = new[] { '\\', ':', '{', '}', '[', ']', '|', ';', '<', '>', '?', '`', '~' };

    private static string SanitizeRevitName(string name)
    {
        if (string.IsNullOrEmpty(name)) return "unnamed";
        char[] buffer = new char[name.Length];
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            buffer[i] = Array.IndexOf(RevitProhibitedNameChars, c) >= 0 ? '_' : c;
        }
        return new string(buffer);
    }

    private static HashSet<string> GetExistingGroupNames(Document document)
    {
        return new HashSet<string>(
            new FilteredElementCollector(document).OfClass(typeof(GroupType)).Cast<GroupType>().Select(t => t.Name),
            StringComparer.OrdinalIgnoreCase);
    }

    private static string MakeUniqueGroupName(ISet<string> existing, string preferred)
    {
        if (!existing.Contains(preferred)) return preferred;
        for (int i = 2; i < 1000; i++)
        {
            string candidate = string.Format(CultureInfo.InvariantCulture, "{0} ({1})", preferred, i);
            if (!existing.Contains(candidate)) return candidate;
        }
        return preferred + " " + Guid.NewGuid().ToString("N").Substring(0, 6);
    }

    private static bool IsDegenerate(XYZ a, XYZ b, XYZ c) => (b - a).CrossProduct(c - a).GetLength() <= 1e-8;

    private static double FeetToMeters(double feet) => UnitUtils.ConvertFromInternalUnits(feet, UnitTypeId.Meters);

    private static double MetersToFeet(double meters) => UnitUtils.ConvertToInternalUnits(meters, UnitTypeId.Meters);

    private static XYZ ToFeet(Core.Plateau.Tiles3D.Vector3d v) => new XYZ(MetersToFeet(v.X), MetersToFeet(v.Y), MetersToFeet(v.Z));

    internal sealed class PlateauOnlineImportMetadata
    {
        [JsonProperty("gml_id")]
        public string? GmlId { get; set; }

        [JsonProperty("feature_type")]
        public string? FeatureType { get; set; }

        [JsonProperty("source_url")]
        public string? SourceUrl { get; set; }

        [JsonProperty("area_code")]
        public string? AreaCode { get; set; }

        [JsonProperty("dataset")]
        public string? Dataset { get; set; }

        [JsonProperty("lod")]
        public string? Lod { get; set; }

        [JsonProperty("grid_id")]
        public string? GridId { get; set; }

        [JsonProperty("mode")]
        public string? Mode { get; set; }
    }

    internal sealed class OnlineImportBatch
    {
        public OnlineImportBatch(
            string gridId,
            int chunkNumber,
            int totalChunks,
            IReadOnlyList<PlateauTilesetFeature> features)
        {
            GridId = gridId;
            ChunkNumber = chunkNumber;
            TotalChunks = totalChunks;
            Features = features;
        }

        public string GridId { get; }

        public int ChunkNumber { get; }

        public int TotalChunks { get; }

        public IReadOnlyList<PlateauTilesetFeature> Features { get; }
    }
}
