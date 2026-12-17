using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Structure;
using NetTopologySuite.Geometries;
using RevitGeoSuite.Core.Storage;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;
using RevitGeoSuite.RevitInterop.Storage;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;
using RevitTransaction = Autodesk.Revit.DB.Transaction;
using static RevitGeoSuite.Shell.Bootstrap.KanizuBootstrapSyncCoordinator;

namespace RevitGeoSuite.Shell.Bootstrap;

/// <summary>Execution counts returned by <see cref="KanizuHandoverV2Executor"/> for one v2 handover document.</summary>
internal sealed class HandoverV2ExecutionSummary
{
    public int Created { get; set; }

    public int Updated { get; set; }

    public int Skipped { get; set; }

    public int LevelsAdopted { get; set; }

    public List<string> Warnings { get; } = new();
}

/// <summary>
/// Native Revit executor for projected Handover v2 documents (<c>kanizu.station-shell</c> and
/// <c>kanizu.vertical-circulation</c>, <c>schema_version: 2</c>) covering ALL 12 element kinds:
/// <list type="bullet">
///   <item>Shell (8): <c>level</c>, <c>slab</c>, <c>wall</c>, <c>opening</c>, <c>gate</c>, <c>locker</c>, <c>track</c>, <c>tactile</c></item>
///   <item>Vertical (4): <c>assembly</c>, <c>escalator</c> (incl. moving walkway), <c>shaft</c>, <c>void</c></item>
/// </list>
/// Runs inside the caller's outer <see cref="TransactionGroup"/>, stamps every created element with
/// <see cref="KanizuElementOwnershipStorage"/>, updates <see cref="KanizuSyncBindingStorePayload"/>
/// (including child run/landing labels under assembly keys), and verifies every outcome via
/// <see cref="KanizuBootstrapHandoverPreflight.ValidateApplyOutcome"/>. Writes zero sidecar files.
/// </summary>
internal static class KanizuHandoverV2Executor
{
    private const double MetersToFeet = ProjectedHandoverTransform.MetersToFeet;
    private const string HostedWallCutBuildMode = "HostedWallCut";
    private const double FeetToMeters = ProjectedHandoverTransform.FeetToMeters;
    private const double MillimetersToFeet = MetersToFeet / 1000.0d;
    private const double MinRunWidthFeet = 0.50d;
    private const double DefaultLandingThicknessFeet = 0.20d * MetersToFeet;
    private const double MinVoidOverlapSqFeet = 0.01d;
    private const double MaxHostWallProjectionDistanceFeet = 0.50d;
    private const double RailHeightFeet = 0.85d * MetersToFeet;
    private const double RailHeadWidthFeet = 0.075d * MetersToFeet;
    private const double RailHeadHeightFeet = 0.140d * MetersToFeet;
    private const double TactileHeightFeet = 0.006d * MetersToFeet;

    private static readonly GeometryFactory NtsFactory = new();
    private static readonly string[] WidthParameterNames = { "Width", "幅" };
    private static readonly string[] HeightParameterNames = { "Height", "高さ" };
    private static readonly string[] SillHeightParameterNames = { "Sill Height", "下端高さ" };

    /// <summary>Resolves a <c>UniqueId</c> in <paramref name="doc"/> to a descriptor that includes its deletion dependents.</summary>
    public static Func<string, LiveRevitElementDescriptor?> CreateLiveResolver(Document doc) => uid =>
    {
        if (string.IsNullOrWhiteSpace(uid))
        {
            return null;
        }

        Element? elem = doc.GetElement(uid.Trim());
        return elem is not null && elem.IsValidObject
            ? KanizuBootstrapSyncCoordinator.DescribeLiveElement(elem, includeDependents: true)
            : null;
    };

    /// <summary>Plans every v2 handover of the run against the document's live levels and elements.</summary>
    public static IReadOnlyList<ProjectedHandoverV2Plan> PlanLive(
        Document doc,
        IReadOnlyList<(ProjectedHandoverV2Document Document, bool UpdateExistingOnChange)> documents,
        string? stationUuid,
        string resolvedModelId,
        ProjectedHandoverTransform transform,
        IReadOnlyList<PersistedBootstrapLevelBinding> manifestLevelBindings,
        KanizuSyncBindingStorePayload workingBindings,
        HandoverFrameRevision frame, bool allowPlannedDeletions, bool hasEstablishedStreamIdentity)
    {
        return ProjectedHandoverV2Planner.PlanAll(
            documents,
            stationUuid,
            resolvedModelId,
            transform,
            ReadTargetLevels(doc, manifestLevelBindings),
            workingBindings,
            CreateLiveResolver(doc),
            frame, allowPlannedDeletions, hasEstablishedStreamIdentity, allowBlockedDeletionPreview: false);
    }

    public static GlobalV2DeletionResult ExecuteGlobalDeletions(Document doc, IReadOnlyList<ProjectedHandoverV2Plan> plans,
        KanizuSyncBindingStorePayload? workingBindings)
    {
        if (plans.Count == 0) return new GlobalV2DeletionResult(Array.Empty<HandoverV2DeletionTarget>());
        using var session = new DeletionSession(doc);
        return ProjectedHandoverV2DeletionExecutor.ExecuteGlobalDeletionTransaction(session, plans, workingBindings!);
    }

    public static void CaptureAppliedElementDigests(Document doc, KanizuSyncBindingStorePayload bindings,
        HashSet<(string Schema, string SyncKey)> mutatedKeys, string? stationUuid, string modelId)
    {
        foreach (var (schema, key) in mutatedKeys)
        {
            var entry = bindings.FindBinding(stationUuid, modelId, key);
            if (entry is null || entry.Schema != schema)
                throw new InvalidOperationException($"Missing v2 binding after build: {key}.");
            entry.AppliedElementHashes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string uid in entry.GetAllBoundUniqueIds())
            {
                string? digest = KanizuElementDigestSampler.TryComputeDigest(doc.GetElement(uid));
                if (!ProjectedHandoverV2ElementDigest.IsCurrentVersion(digest))
                {
                    entry.AppliedElementHashes.Clear();
                    break;
                }
                entry.AppliedElementHashes.Add(uid, digest!);
            }
        }
    }

    public static HandoverV2ExecutionSummary Execute(
        Document doc,
        ProjectedHandoverV2Plan plan,
        KanizuSyncBindingStorePayload workingBindings,
        GlobalV2DeletionResult globalDeletions)
    {
        if (doc is null)
        {
            throw new ArgumentNullException(nameof(doc));
        }

        if (plan is null)
        {
            throw new ArgumentNullException(nameof(plan));
        }

        if (workingBindings is null)
        {
            throw new ArgumentNullException(nameof(workingBindings));
        }

        ProjectedHandoverV2Document v2Doc = plan.Document;
        HandoverV2ExecutionSummary summary = new();
        summary.Warnings.AddRange(plan.Warnings);

        string ownerAppId = ProjectedHandoverV2Planner.OwnerApplicationIdForSchema(v2Doc.Schema);
        string handoverLabel = v2Doc.IsStationShell ? "station-shell-v2" : "vertical-circulation-v2";

        List<(string Id, string Kind, string Action, string Status, string Message, string? UniqueId)> outcomeItems = new(plan.Elements.Count);
        Dictionary<string, IReadOnlyList<string>> linkedUidsByKey = new(StringComparer.Ordinal);
        int failedCount = 0;

        Dictionary<string, IReadOnlyList<string>> deletedUniqueIdsByKey = new(StringComparer.Ordinal);
        foreach (var deletion in globalDeletions.Deleted.Where(d => d.Schema == v2Doc.Schema))
        {
            outcomeItems.Add((deletion.SyncKey, deletion.Kind, "Delete", "Deleted", string.Empty, null));
            deletedUniqueIdsByKey.Add(deletion.SyncKey, deletion.UniqueIds);
        }

        if (v2Doc.IsStationShell)
        {
            ExecuteShellPlan(
                doc,
                plan,
                ownerAppId,
                workingBindings,
                summary,
                outcomeItems,
                linkedUidsByKey,
                ref failedCount);
        }
        else
        {
            ExecuteVerticalPlan(
                doc,
                plan,
                ownerAppId,
                workingBindings,
                summary,
                outcomeItems,
                linkedUidsByKey,
                ref failedCount);
        }

        // Strict fail-fast post-apply outcome verification (live Revit existence of EVERY created/updated/skipped element).
        KanizuBootstrapHandoverPreflight.ValidateApplyOutcome(
            handoverLabel,
            failedCount,
            outcomeItems,
            uid => !string.IsNullOrWhiteSpace(uid) && doc.GetElement(uid.Trim()) is Element el && el.IsValidObject,
            linkedUidsByKey, deletedUniqueIdsByKey);

        workingBindings.UpsertStreamState(new KanizuSyncStreamState
        {
            StationUuid = plan.StationUuid,
            ModelId = plan.ModelId,
            Schema = v2Doc.Schema,
            LastHandoverId = v2Doc.HandoverId,
            LastSeq = v2Doc.Seq,
            LastSyncedAtUtc = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        });

        return summary;
    }

    private static void ExecuteShellPlan(
        Document doc,
        ProjectedHandoverV2Plan plan,
        string ownerAppId,
        KanizuSyncBindingStorePayload workingBindings,
        HandoverV2ExecutionSummary summary,
        List<(string Id, string Kind, string Action, string Status, string Message, string? UniqueId)> outcomeItems,
        Dictionary<string, IReadOnlyList<string>> linkedUidsByKey,
        ref int failedCount)
    {
        // Always record level adoptions & skip-existing elements first.
        Dictionary<string, Wall> liveWallsBySyncKey = new(StringComparer.Ordinal);
        bool hasActionableShellWork = plan.Elements.Any(e =>
            e.Action == ProjectedV2ElementAction.Create || e.Action == ProjectedV2ElementAction.Update);

        // Pre-populate liveWallsBySyncKey for SkipExisting walls so new/updated openings can host into them.
        foreach (PlannedProjectedV2Element item in plan.Elements)
        {
            if (item.Source is ProjectedWallElement
                && item.Action == ProjectedV2ElementAction.SkipExisting
                && !string.IsNullOrWhiteSpace(item.ExistingRevitUniqueId))
            {
                if (doc.GetElement(item.ExistingRevitUniqueId!) is Wall existingWall && existingWall.IsValidObject)
                {
                    liveWallsBySyncKey[item.SyncKey] = existingWall;
                }
            }
        }

        if (!hasActionableShellWork)
        {
            foreach (PlannedProjectedV2Element item in plan.Elements)
            {
                RecordNonMutatingItem(plan, item, workingBindings, summary, outcomeItems, linkedUidsByKey);
            }

            return;
        }

        List<WallType> basicWallTypes = new FilteredElementCollector(doc)
            .OfClass(typeof(WallType))
            .Cast<WallType>()
            .Where(wt => wt.Kind == WallKind.Basic)
            .ToList();
        List<FloorType> floorTypes = new FilteredElementCollector(doc)
            .OfClass(typeof(FloorType))
            .Cast<FloorType>()
            .Where(ft => !ft.IsFoundationSlab)
            .ToList();
        if (floorTypes.Count == 0)
        {
            floorTypes = new FilteredElementCollector(doc)
                .OfClass(typeof(FloorType))
                .Cast<FloorType>()
                .ToList();
        }

        List<FamilySymbol> doorSymbols = new FilteredElementCollector(doc)
            .OfClass(typeof(FamilySymbol))
            .OfCategory(BuiltInCategory.OST_Doors)
            .Cast<FamilySymbol>()
            .ToList();

        int localFailed = 0;
        RunVerifiedTransaction(doc, "Kanizu v2: Apply station shell elements", () =>
        {
            bool anyWallsCreated = false;
            bool regeneratedForOpenings = false;

            foreach (PlannedProjectedV2Element item in plan.Elements)
            {
                if (item.Action == ProjectedV2ElementAction.AdoptLevel || item.Action == ProjectedV2ElementAction.SkipExisting)
                {
                    RecordNonMutatingItem(plan, item, workingBindings, summary, outcomeItems, linkedUidsByKey);
                    continue;
                }

                Level baseLevel = doc.GetElement(new ElementId(item.TargetLevel.ElementId)) as Level
                    ?? throw new InvalidOperationException(
                        $"Matched Revit Level '{item.TargetLevel.Name}' (#{item.TargetLevel.ElementId}) for {item.Kind} '{item.SyncKey}' was not found.");

                if (item.Source is ProjectedOpeningElement && anyWallsCreated && !regeneratedForOpenings)
                {
                    doc.Regenerate();
                    regeneratedForOpenings = true;
                }

                (Element? createdEl, string buildMode, string error) = item.Source switch
                {
                    ProjectedSlabElement slab => BuildSlab(doc, slab, baseLevel, plan.Transform, floorTypes, ownerAppId),
                    ProjectedWallElement wall => BuildWall(doc, wall, baseLevel, plan.Transform, basicWallTypes, ownerAppId),
                    ProjectedOpeningElement opening => BuildOpening(doc, opening, baseLevel, plan.Transform, liveWallsBySyncKey, doorSymbols, ownerAppId, summary.Warnings),
                    ProjectedGateElement gate => BuildGate(doc, gate, baseLevel, plan.Transform, ownerAppId),
                    ProjectedLockerElement locker => BuildLocker(doc, locker, baseLevel, plan.Transform, ownerAppId),
                    ProjectedTrackElement track => BuildTrack(doc, track, baseLevel, plan.Transform, ownerAppId),
                    ProjectedTactileElement tactile => BuildTactile(doc, tactile, baseLevel, plan.Transform, ownerAppId),
                    _ => (null, "Unsupported", $"Unsupported shell v2 element kind '{item.Kind}'."),
                };

                if (createdEl is null)
                {
                    localFailed++;
                    outcomeItems.Add((item.SyncKey, item.Kind, item.Action.ToString(), "Failed", error, null));
                    continue;
                }

                if (createdEl is Wall builtWall)
                {
                    liveWallsBySyncKey[item.SyncKey] = builtWall;
                    anyWallsCreated = true;
                }

                RecordCreatedOrUpdatedSingleElement(
                    plan,
                    item,
                    createdEl,
                    buildMode,
                    workingBindings,
                    summary,
                    outcomeItems,
                    linkedUidsByKey);
            }
        });

        failedCount += localFailed;
    }

    private static void ExecuteVerticalPlan(
        Document doc,
        ProjectedHandoverV2Plan plan,
        string ownerAppId,
        KanizuSyncBindingStorePayload workingBindings,
        HandoverV2ExecutionSummary summary,
        List<(string Id, string Kind, string Action, string Status, string Message, string? UniqueId)> outcomeItems,
        Dictionary<string, IReadOnlyList<string>> linkedUidsByKey,
        ref int failedCount)
    {
        List<StairsType> stairTypes = new FilteredElementCollector(doc)
            .OfClass(typeof(StairsType))
            .Cast<StairsType>()
            .ToList();

        // Pass 1: Assemblies (native StairsEditScope MUST run outside any active Transaction, inside outer TransactionGroup).
        foreach (PlannedProjectedV2Element item in plan.Elements.Where(e => e.Source is ProjectedAssemblyElement))
        {
            if (item.Action == ProjectedV2ElementAction.SkipExisting)
            {
                RecordNonMutatingItem(plan, item, workingBindings, summary, outcomeItems, linkedUidsByKey);
                continue;
            }

            ProjectedAssemblyElement asm = (ProjectedAssemblyElement)item.Source;
            Level baseLevel = doc.GetElement(new ElementId(item.TargetLevel.ElementId)) as Level
                ?? throw new InvalidOperationException($"Base level #{item.TargetLevel.ElementId} for assembly '{item.SyncKey}' not found.");
            Level? topLevel = item.UpperTargetLevelElementId.HasValue
                ? doc.GetElement(new ElementId(item.UpperTargetLevelElementId.Value)) as Level
                : null;

            (Element? stairElem, Dictionary<string, KanizuSyncChildBinding> children, string buildMode, string error) =
                BuildAssembly(doc, asm, baseLevel, topLevel, plan.Transform, stairTypes, ownerAppId);

            if (stairElem is null)
            {
                failedCount++;
                outcomeItems.Add((item.SyncKey, item.Kind, item.Action.ToString(), "Failed", error, null));
                continue;
            }

            RecordCreatedOrUpdatedSingleElement(
                plan,
                item,
                stairElem,
                buildMode,
                workingBindings,
                summary,
                outcomeItems,
                linkedUidsByKey,
                children);
        }

        // Pass 2: Escalators (incl. MovingWalkway), Shafts, and Voids in one verified transaction.
        List<PlannedProjectedV2Element> nonAssemblyItems = plan.Elements
            .Where(e => e.Source is not ProjectedAssemblyElement)
            .ToList();

        bool hasNonAssemblyWork = nonAssemblyItems.Any(e =>
            e.Action == ProjectedV2ElementAction.Create || e.Action == ProjectedV2ElementAction.Update);

        if (!hasNonAssemblyWork)
        {
            foreach (PlannedProjectedV2Element item in nonAssemblyItems)
            {
                RecordNonMutatingItem(plan, item, workingBindings, summary, outcomeItems, linkedUidsByKey);
            }

            return;
        }

        int localFailed = 0;
        RunVerifiedTransaction(doc, "Kanizu v2: Apply vertical circulation elements", () =>
        {
            Dictionary<long, List<(Floor Floor, NtsGeometry Outline)>> floorsByLevelCache = new();

            foreach (PlannedProjectedV2Element item in nonAssemblyItems)
            {
                if (item.Action == ProjectedV2ElementAction.SkipExisting)
                {
                    RecordNonMutatingItem(plan, item, workingBindings, summary, outcomeItems, linkedUidsByKey);
                    continue;
                }

                Level baseLevel = doc.GetElement(new ElementId(item.TargetLevel.ElementId)) as Level
                    ?? throw new InvalidOperationException($"Base level #{item.TargetLevel.ElementId} for {item.Kind} '{item.SyncKey}' not found.");

                if (item.Source is ProjectedVoidElement voidEl)
                {
                    (List<(Opening Opening, long HostFloorId)> openings, string error) =
                        BuildVoid(doc, voidEl, baseLevel, plan.Transform, floorsByLevelCache, ownerAppId);

                    if (openings.Count == 0)
                    {
                        localFailed++;
                        outcomeItems.Add((item.SyncKey, item.Kind, item.Action.ToString(), "Failed", error, null));
                        continue;
                    }

                    bool isUpdate = item.Action == ProjectedV2ElementAction.Update;
                    if (isUpdate)
                    {
                        summary.Updated++;
                    }
                    else
                    {
                        summary.Created++;
                    }

                    string primaryUid = openings[0].Opening.UniqueId;
                    List<string> additionalUids = openings.Skip(1).Select(o => o.Opening.UniqueId).ToList();
                    List<string> allUids = openings.Select(o => o.Opening.UniqueId).ToList();

                    workingBindings.UpsertBinding(new KanizuSyncBindingEntry
                    {
                        StationUuid = plan.StationUuid,
                        ModelId = plan.ModelId,
                        SyncKey = item.SyncKey,
                        Schema = plan.Document.Schema,
                        Kind = item.Kind,
                        DiagnosticId = item.Source.Id,
                        RevitUniqueId = primaryUid,
                        AdditionalUniqueIds = additionalUids,
                        LevelUniqueId = item.TargetLevel.UniqueId,
                        FacetHashes = CloneStringDictionary(item.Source.Sync.Hashes),
                        BuildMode = "Opening",
                        FrameRevision = plan.FrameRevision ?? string.Empty,
                        LastSeq = plan.Document.Seq,
                    });

                    linkedUidsByKey[item.SyncKey] = Array.AsReadOnly(allUids.ToArray());
                    outcomeItems.Add((
                        item.SyncKey,
                        item.Kind,
                        item.Action.ToString(),
                        isUpdate ? "Updated" : "Created",
                        string.Empty,
                        primaryUid));
                    continue;
                }

                (Element? built, string buildMode, string err) = item.Source switch
                {
                    ProjectedEscalatorElement esc => BuildEscalator(doc, esc, baseLevel, plan.Transform, ownerAppId),
                    ProjectedShaftElement shaft => BuildShaft(doc, shaft, baseLevel, plan.Transform, ownerAppId),
                    _ => (null, "Unsupported", $"Unsupported vertical v2 element kind '{item.Kind}'."),
                };

                if (built is null)
                {
                    localFailed++;
                    outcomeItems.Add((item.SyncKey, item.Kind, item.Action.ToString(), "Failed", err, null));
                    continue;
                }

                RecordCreatedOrUpdatedSingleElement(
                    plan,
                    item,
                    built,
                    buildMode,
                    workingBindings,
                    summary,
                    outcomeItems,
                    linkedUidsByKey);
            }
        });

        failedCount += localFailed;
    }

    private static (Element? Element, string BuildMode, string Error) BuildSlab(
        Document doc,
        ProjectedSlabElement slab,
        Level baseLevel,
        ProjectedHandoverTransform transform,
        List<FloorType> floorTypes,
        string ownerAppId)
    {
        FloorType? baseType = floorTypes.FirstOrDefault(ft =>
                ft.IsValidObject && string.Equals(ft.Name, slab.FloorType, StringComparison.OrdinalIgnoreCase))
            ?? floorTypes.FirstOrDefault(ft => ft.IsValidObject);
        if (baseType is null)
        {
            return (null, "Skipped", $"No FloorType is available in the document for slab '{slab.SyncKey}' (requested '{slab.FloorType}').");
        }

        double thicknessFeet = slab.ThicknessMeters * MetersToFeet;
        double shortCurveTol = doc.Application.ShortCurveTolerance;
        IReadOnlyList<LocalPoint3DFeet> localRing = transform.ToLocalRing(slab.Ring, baseLevel.ProjectElevation);
        double minH = slab.Ring.Min(p => p.HeightAboveLevelMeters);
        double maxH = slab.Ring.Max(p => p.HeightAboveLevelMeters);
        double baseZFeet = baseLevel.ProjectElevation + (minH * MetersToFeet);

        CurveLoop? loop = TryBuildHorizontalCurveLoop(localRing, baseZFeet, shortCurveTol);
        if (loop is null)
        {
            return (null, "Skipped", $"Slab '{slab.SyncKey}' ring could not form a valid Revit CurveLoop.");
        }

        using SubTransaction sub = new(doc);
        if (sub.Start() != TransactionStatus.Started)
        {
            return (null, "Skipped", $"Could not start SubTransaction for slab '{slab.SyncKey}'.");
        }

        try
        {
            FloorType floorType = ResolveTypeWithThickness(baseType, thicknessFeet, floorTypes);
            Floor createdFloor;
            if ((maxH - minH) > 0.001d)
            {
                // Sloped ramp slab: compute planar slope arrow from lowest to highest vertex.
                ProjectedPoint3D loPt = slab.Ring.OrderBy(p => p.HeightAboveLevelMeters).First();
                ProjectedPoint3D hiPt = slab.Ring.OrderByDescending(p => p.HeightAboveLevelMeters).First();
                LocalPoint3DFeet lo = transform.ToLocalPoint3D(loPt, baseLevel.ProjectElevation);
                LocalPoint3DFeet hi = transform.ToLocalPoint3D(hiPt, baseLevel.ProjectElevation);
                double runFeet = lo.Distance2DTo(hi);
                double riseFeet = hi.ZFeet - lo.ZFeet;

                if (runFeet > shortCurveTol * 2.0d)
                {
                    Line slopeArrow = Line.CreateBound(
                        new XYZ(lo.XFeet, lo.YFeet, baseZFeet),
                        new XYZ(hi.XFeet, hi.YFeet, baseZFeet));
                    double slope = riseFeet / runFeet;
                    createdFloor = Floor.Create(
                        doc,
                        new List<CurveLoop> { loop },
                        floorType.Id,
                        baseLevel.Id,
                        false,
                        slopeArrow,
                        slope);
                }
                else
                {
                    createdFloor = Floor.Create(doc, new List<CurveLoop> { loop }, floorType.Id, baseLevel.Id);
                }
            }
            else
            {
                createdFloor = Floor.Create(doc, new List<CurveLoop> { loop }, floorType.Id, baseLevel.Id);
            }

            if (Math.Abs(minH) > 1e-4d)
            {
                Parameter? offsetParam = createdFloor.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM);
                if (offsetParam is not null && !offsetParam.IsReadOnly && offsetParam.StorageType == StorageType.Double)
                {
                    offsetParam.Set(minH * MetersToFeet);
                }
            }

            double? builtThicknessFeet = createdFloor.get_Parameter(BuiltInParameter.FLOOR_ATTR_THICKNESS_PARAM)?.AsDouble();
            if (!builtThicknessFeet.HasValue || !ProjectedHandoverV2BuildRules.MatchesThickness(builtThicknessFeet.Value, thicknessFeet))
            {
                sub.RollBack();
                return (null, "Skipped", $"Slab '{slab.SyncKey}' was built {(builtThicknessFeet ?? 0.0d) * FeetToMeters:F4} m thick instead of thickness_m {slab.ThicknessMeters:F4} m.");
            }

            StampSyncMetadata(createdFloor, ownerAppId, slab.SyncKey, slab.Id);
            if (sub.Commit() != TransactionStatus.Committed)
            {
                return (null, "Skipped", $"SubTransaction commit failed for slab '{slab.SyncKey}'.");
            }

            return (createdFloor, slab.IsRamp ? "NativeRampFloor" : "NativeFloor", string.Empty);
        }
        catch (Exception ex)
        {
            if (sub.GetStatus() == TransactionStatus.Started)
            {
                sub.RollBack();
            }

            return (null, "Skipped", $"Failed to build slab '{slab.SyncKey}': {ex.Message}");
        }
    }

    /// <summary>
    /// Returns <paramref name="baseType"/> when it already has the requested total thickness, otherwise a
    /// duplicate named "<c>&lt;base&gt; &lt;mm&gt;mm</c>" whose compound layers sum to it (reused when present).
    /// </summary>
    private static T ResolveTypeWithThickness<T>(T baseType, double thicknessFeet, List<T> types)
        where T : HostObjAttributes
    {
        CompoundStructure? baseStructure = baseType.GetCompoundStructure();
        if (baseStructure is null)
        {
            throw new InvalidOperationException($"{typeof(T).Name} '{baseType.Name}' has no compound structure to set thickness on.");
        }

        if (ProjectedHandoverV2BuildRules.MatchesThickness(baseStructure.GetWidth(), thicknessFeet))
        {
            return baseType;
        }

        string name = string.Format(
            CultureInfo.InvariantCulture,
            "{0} {1}mm",
            baseType.Name,
            Math.Round(thicknessFeet * FeetToMeters * 1000.0d));
        T? sized = types.FirstOrDefault(t => t.IsValidObject && string.Equals(t.Name, name, StringComparison.Ordinal));
        if (sized is not null)
        {
            CompoundStructure? existing = sized.GetCompoundStructure();
            if (existing is null || !ProjectedHandoverV2BuildRules.MatchesThickness(existing.GetWidth(), thicknessFeet))
            {
                throw new InvalidOperationException($"{typeof(T).Name} '{name}' exists but is not {thicknessFeet * FeetToMeters:F4} m thick.");
            }

            return sized;
        }

        sized = (T)baseType.Duplicate(name);
        CompoundStructure structure = sized.GetCompoundStructure()!;
        IList<CompoundStructureLayer> layers = structure.GetLayers();
        int adjustable = structure.VariableLayerIndex >= 0 ? structure.VariableLayerIndex : structure.StructuralMaterialIndex;
        IReadOnlyList<double> widths = ProjectedHandoverV2BuildRules.ResizeLayersToThickness(
            layers.Select(l => l.Width).ToList(),
            adjustable,
            thicknessFeet,
            CompoundStructure.GetMinimumLayerThickness());
        for (int i = 0; i < widths.Count; i++)
        {
            structure.SetLayerWidth(i, widths[i]);
        }

        sized.SetCompoundStructure(structure);
        types.Add(sized);
        return sized;
    }

    private static (Element? Element, string BuildMode, string Error) BuildWall(
        Document doc,
        ProjectedWallElement wall,
        Level baseLevel,
        ProjectedHandoverTransform transform,
        List<WallType> basicWallTypes,
        string ownerAppId)
    {
        double thicknessFeet = wall.ThicknessMeters * MetersToFeet;
        WallType? baseType = basicWallTypes.FirstOrDefault(wt =>
                wt.IsValidObject && string.Equals(wt.Name, wall.WallType, StringComparison.OrdinalIgnoreCase))
            ?? basicWallTypes.Where(wt => wt.IsValidObject)
                .OrderBy(wt => Math.Abs(wt.Width - thicknessFeet))
                .FirstOrDefault();
        if (baseType is null)
        {
            return (null, "Skipped", $"No Basic WallType is available in the document for wall '{wall.SyncKey}'.");
        }

        double shortCurveTol = doc.Application.ShortCurveTolerance;
        LocalPoint3DFeet start = transform.ToLocalPoint3D(wall.Start, baseLevel.ProjectElevation);
        LocalPoint3DFeet end = transform.ToLocalPoint3D(wall.End, baseLevel.ProjectElevation);
        XYZ p0 = new(start.XFeet, start.YFeet, baseLevel.ProjectElevation);
        XYZ p1 = new(end.XFeet, end.YFeet, baseLevel.ProjectElevation);
        if (p0.DistanceTo(p1) <= shortCurveTol * 2.0d)
        {
            return (null, "Skipped", $"Wall '{wall.SyncKey}' centerline is shorter than Revit short-curve tolerance.");
        }

        double baseOffsetFeet = wall.Start.HeightAboveLevelMeters * MetersToFeet;
        double heightFeet = wall.HeightMeters * MetersToFeet;

        using SubTransaction sub = new(doc);
        if (sub.Start() != TransactionStatus.Started)
        {
            return (null, "Skipped", $"Could not start SubTransaction for wall '{wall.SyncKey}'.");
        }

        try
        {
            WallType wallType = ResolveTypeWithThickness(baseType, thicknessFeet, basicWallTypes);
            Line curve = Line.CreateBound(p0, p1);
            Wall createdWall = Wall.Create(
                doc,
                curve,
                wallType.Id,
                baseLevel.Id,
                heightFeet,
                baseOffsetFeet,
                false,
                false);

            Parameter? topConstraint = createdWall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE);
            if (topConstraint is not null && !topConstraint.IsReadOnly && topConstraint.StorageType == StorageType.ElementId)
            {
                topConstraint.Set(ElementId.InvalidElementId);
            }

            Parameter? userHeight = createdWall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM);
            if (userHeight is not null && !userHeight.IsReadOnly && userHeight.StorageType == StorageType.Double)
            {
                userHeight.Set(heightFeet);
            }

            double builtThicknessFeet = createdWall.Width;
            if (!ProjectedHandoverV2BuildRules.MatchesThickness(builtThicknessFeet, thicknessFeet))
            {
                sub.RollBack();
                return (null, "Skipped", $"Wall '{wall.SyncKey}' was built {builtThicknessFeet * FeetToMeters:F4} m thick instead of thickness_m {wall.ThicknessMeters:F4} m.");
            }

            StampSyncMetadata(createdWall, ownerAppId, wall.SyncKey, wall.Id);
            if (sub.Commit() != TransactionStatus.Committed)
            {
                return (null, "Skipped", $"SubTransaction commit failed for wall '{wall.SyncKey}'.");
            }

            return (createdWall, "NativeBasicWall", string.Empty);
        }
        catch (Exception ex)
        {
            if (sub.GetStatus() == TransactionStatus.Started)
            {
                sub.RollBack();
            }

            return (null, "Skipped", $"Failed to build wall '{wall.SyncKey}': {ex.Message}");
        }
    }

    private static (Element? Element, string BuildMode, string Error) BuildOpening(
        Document doc,
        ProjectedOpeningElement opening,
        Level baseLevel,
        ProjectedHandoverTransform transform,
        Dictionary<string, Wall> liveWallsBySyncKey,
        List<FamilySymbol> doorSymbols,
        string ownerAppId,
        List<string> notices)
    {
        LocalPoint3DFeet pt = transform.ToLocalPoint3D(opening.Point, baseLevel.ProjectElevation);
        double widthFeet = opening.WidthMeters * MetersToFeet;
        double heightFeet = opening.HeightMeters * MetersToFeet;

        if (!opening.Freestanding)
        {
            if (!liveWallsBySyncKey.TryGetValue(opening.HostWallKey, out Wall? hostWall) || hostWall is null || !hostWall.IsValidObject)
            {
                return (null, "Skipped", $"Host wall '{opening.HostWallKey}' for opening '{opening.SyncKey}' was not found in the active document.");
            }

            string? familyName = (doorSymbols.FirstOrDefault(s =>
                    string.Equals(s.FamilyName, opening.Family, StringComparison.OrdinalIgnoreCase))
                ?? doorSymbols.FirstOrDefault())?.FamilyName;
            if (familyName is null)
            {
                return BuildHostedWallCut(
                    doc, opening, hostWall, pt, widthFeet, heightFeet, ownerAppId,
                    $"no OST_Doors family is loaded (requested '{opening.Family}')", notices);
            }

            List<FamilySymbol> familyTypes = doorSymbols
                .Where(s => string.Equals(s.FamilyName, familyName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            OpeningTypeChoice choice = ProjectedHandoverV2OpeningTypes.Choose(
                familyTypes.Select(s => new OpeningTypeDimensions(s.Name, ReadOpeningWidthFeet(s), ReadOpeningHeightFeet(s))).ToList(),
                opening.WidthMeters,
                opening.HeightMeters,
                ProjectedHandoverV2OpeningTypes.StarterKitBody(familyName));
            string? whyNoDoor = choice.CutReason;
            if (whyNoDoor is null)
            {
                (FamilyInstance? door, string error) = PlaceHostedDoor(
                    doc, opening, hostWall, baseLevel, pt, familyTypes, choice, ownerAppId);
                if (door is not null)
                {
                    if (choice.DuplicateName is not null)
                    {
                        doorSymbols.Add(door.Symbol);
                    }

                    return (door, "HostedDoorFamily", string.Empty);
                }

                whyNoDoor = error;
            }

            return BuildHostedWallCut(
                doc, opening, hostWall, pt, widthFeet, heightFeet, ownerAppId, $"{familyName}: {whyNoDoor}", notices);
        }

        // Freestanding opening: build an OST_Doors DirectShape portal box so freestanding openings are never silently dropped.
        double halfW = Math.Max(0.10d, widthFeet * 0.5d);
        double halfDepth = 0.15d * MetersToFeet;
        return BuildOrientedBoxDirectShape(
            doc,
            BuiltInCategory.OST_Doors,
            ownerAppId,
            opening.SyncKey,
            opening.Id,
            pt.XFeet,
            pt.YFeet,
            pt.ZFeet,
            new Vec2D(1.0d, 0.0d),
            halfW * 2.0d,
            halfDepth * 2.0d,
            heightFeet,
            "FreestandingOpeningDirectShape");
    }

    /// <summary>
    /// Places a door of the chosen type in its wall and checks the size it builds. Rolls back and returns why when
    /// the door cannot be placed at the requested size, so the caller can cut the wall instead.
    /// </summary>
    private static (FamilyInstance? Door, string Error) PlaceHostedDoor(
        Document doc,
        ProjectedOpeningElement opening,
        Wall hostWall,
        Level baseLevel,
        LocalPoint3DFeet pt,
        List<FamilySymbol> familyTypes,
        OpeningTypeChoice choice,
        string ownerAppId)
    {
        double widthFeet = opening.WidthMeters * MetersToFeet;
        double heightFeet = opening.HeightMeters * MetersToFeet;
        double sillFeet = opening.Point.HeightAboveLevelMeters * MetersToFeet;

        using SubTransaction sub = new(doc);
        if (sub.Start() != TransactionStatus.Started)
        {
            return (null, "could not start a SubTransaction to place the door");
        }

        // Read before anything can roll back: a duplicated type is invalid afterwards.
        string typeName = choice.DuplicateName ?? familyTypes[choice.ReuseIndex!.Value].Name;
        try
        {
            FamilySymbol symbol;
            if (choice.ReuseIndex is int reuse)
            {
                symbol = familyTypes[reuse];
            }
            else
            {
                // A new type only this opening's size uses, so no other element changes.
                symbol = familyTypes[choice.DuplicateFromIndex!.Value].Duplicate(choice.DuplicateName) as FamilySymbol
                    ?? throw new InvalidOperationException($"could not create door type '{choice.DuplicateName}'");
                TrySetDoubleParam(symbol, widthFeet, BuiltInParameter.DOOR_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM, WidthParameterNames);
                TrySetDoubleParam(symbol, heightFeet, BuiltInParameter.DOOR_HEIGHT, BuiltInParameter.FAMILY_HEIGHT_PARAM, HeightParameterNames);
            }

            if (!symbol.IsActive)
            {
                symbol.Activate();
                doc.Regenerate();
            }

            XYZ placePt = new(pt.XFeet, pt.YFeet, baseLevel.ProjectElevation);
            if (hostWall.Location is LocationCurve locCurve && locCurve.Curve is not null)
            {
                IntersectionResult? proj = locCurve.Curve.Project(placePt);
                if (proj is not null && proj.XYZPoint is not null && proj.Distance <= MaxHostWallProjectionDistanceFeet)
                {
                    placePt = new XYZ(proj.XYZPoint.X, proj.XYZPoint.Y, baseLevel.ProjectElevation);
                }
            }

            FamilyInstance inst = doc.Create.NewFamilyInstance(
                placePt,
                symbol,
                hostWall,
                baseLevel,
                StructuralType.NonStructural);

            TrySetDoubleParam(inst, widthFeet, BuiltInParameter.DOOR_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM, WidthParameterNames);
            TrySetDoubleParam(inst, heightFeet, BuiltInParameter.DOOR_HEIGHT, BuiltInParameter.FAMILY_HEIGHT_PARAM, HeightParameterNames);
            TrySetDoubleParam(inst, sillFeet, BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM, null, SillHeightParameterNames);
            doc.Regenerate();

            double? builtWidthFeet = ReadOpeningWidthFeet(inst) ?? ReadOpeningWidthFeet(symbol);
            double? builtHeightFeet = ReadOpeningHeightFeet(inst) ?? ReadOpeningHeightFeet(symbol);
            if (!ProjectedHandoverV2OpeningTypes.SizeMatches(builtWidthFeet, builtHeightFeet, opening.WidthMeters, opening.HeightMeters))
            {
                string mismatch =
                    $"door type '{typeName}' builds {FormatFeetAsMeters(builtWidthFeet)} x {FormatFeetAsMeters(builtHeightFeet)} m";
                sub.RollBack();
                return (null, mismatch);
            }

            StampSyncMetadata(inst, ownerAppId, opening.SyncKey, opening.Id);
            if (sub.Commit() != TransactionStatus.Committed)
            {
                return (null, $"the SubTransaction placing door type '{typeName}' did not commit");
            }

            return (inst, string.Empty);
        }
        catch (Exception ex)
        {
            if (sub.GetStatus() == TransactionStatus.Started)
            {
                sub.RollBack();
            }

            return (null, $"placing door type '{typeName}' failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Cuts the opening's rectangle through a straight host wall, centred on the opening point projected onto the
    /// wall line, from the sill up. Used when no door type builds the requested size: the cut has no door body, which
    /// <paramref name="notices"/> reports. Rolls back unless Revit builds exactly the planned rectangle in that wall.
    /// </summary>
    private static (Element? Element, string BuildMode, string Error) BuildHostedWallCut(
        Document doc,
        ProjectedOpeningElement opening,
        Wall hostWall,
        LocalPoint3DFeet sillCenter,
        double widthFeet,
        double heightFeet,
        string ownerAppId,
        string whyNoDoor,
        List<string> notices)
    {
        string noDoor = string.Format(
            CultureInfo.InvariantCulture,
            "Hosted opening '{0}' has no door type that builds {1:0.###} x {2:0.###} m ({3})",
            opening.SyncKey,
            opening.WidthMeters,
            opening.HeightMeters,
            whyNoDoor);
        if (hostWall.Location is not LocationCurve { Curve: Line wallLine })
        {
            return (null, "Skipped", $"{noDoor}, and host wall '{opening.HostWallKey}' is not straight, so Kanizu cannot cut it.");
        }

        BoundingBoxXYZ? wallBox = hostWall.get_BoundingBox(null);
        if (wallBox is null)
        {
            return (null, "Skipped", $"{noDoor}, and host wall '{opening.HostWallKey}' has no extent to cut.");
        }

        XYZ wallStart = wallLine.GetEndPoint(0);
        XYZ wallEnd = wallLine.GetEndPoint(1);
        WallCutPlan plan = ProjectedHandoverV2WallCut.Plan(
            new LocalPoint3DFeet(wallStart.X, wallStart.Y, wallStart.Z),
            new LocalPoint3DFeet(wallEnd.X, wallEnd.Y, wallEnd.Z),
            wallBox.Min.Z,
            wallBox.Max.Z,
            sillCenter,
            widthFeet,
            heightFeet,
            MaxHostWallProjectionDistanceFeet);
        if (plan.Rect is not WallCutRect rect)
        {
            return (null, "Skipped", $"{noDoor}, and host wall '{opening.HostWallKey}' cannot take a cut: {plan.Error}.");
        }

        using SubTransaction sub = new(doc);
        if (sub.Start() != TransactionStatus.Started)
        {
            return (null, "Skipped", $"{noDoor}, and Kanizu could not start a SubTransaction to cut the wall.");
        }

        try
        {
            Opening cut = doc.Create.NewOpening(
                hostWall,
                new XYZ(rect.Start.XFeet, rect.Start.YFeet, rect.Start.ZFeet),
                new XYZ(rect.End.XFeet, rect.End.YFeet, rect.End.ZFeet));
            doc.Regenerate();

            string? wrongCut = CheckWallCut(cut, hostWall, rect);
            if (wrongCut is not null)
            {
                sub.RollBack();
                return (null, "Skipped", $"{noDoor}; the wall cut was rolled back because {wrongCut}.");
            }

            StampSyncMetadata(cut, ownerAppId, opening.SyncKey, opening.Id);
            if (sub.Commit() != TransactionStatus.Committed)
            {
                return (null, "Skipped", $"{noDoor}; the SubTransaction cutting the wall did not commit.");
            }

            notices.Add(
                $"{noDoor}. Built it as build mode '{HostedWallCutBuildMode}': a rectangular cut in wall '{opening.HostWallKey}' with no door body.");
            return (cut, HostedWallCutBuildMode, string.Empty);
        }
        catch (Exception ex)
        {
            if (sub.GetStatus() == TransactionStatus.Started)
            {
                sub.RollBack();
            }

            return (null, "Skipped", $"{noDoor}; cutting the wall failed and was rolled back: {ex.Message}");
        }
    }

    private static string? CheckWallCut(Opening? cut, Wall hostWall, WallCutRect rect)
    {
        if (cut is null || !cut.IsValidObject)
        {
            return "Revit returned no opening";
        }

        if (cut.Host is not Wall host || host.Id != hostWall.Id)
        {
            return "Revit did not host the opening in the wall";
        }

        if (!cut.IsRectBoundary || cut.BoundaryRect is not { Count: 2 } corners)
        {
            return "Revit did not build a rectangular opening";
        }

        return ProjectedHandoverV2WallCut.Verify(
            rect,
            new LocalPoint3DFeet(corners[0].X, corners[0].Y, corners[0].Z),
            new LocalPoint3DFeet(corners[1].X, corners[1].Y, corners[1].Z));
    }

    private static (Element? Element, string BuildMode, string Error) BuildGate(
        Document doc,
        ProjectedGateElement gate,
        Level baseLevel,
        ProjectedHandoverTransform transform,
        string ownerAppId)
    {
        FixturePlacement placement = ProjectedHandoverV2Placement.Gate(
            transform.ToLocalPoint3D(gate.Start, baseLevel.ProjectElevation),
            transform.ToLocalPoint3D(gate.End, baseLevel.ProjectElevation),
            gate.DepthMeters,
            gate.HeightMeters);
        return BuildPlacedFixture(
            doc, placement, gate.Family, BuiltInCategory.OST_SpecialityEquipment, baseLevel, ownerAppId, gate.SyncKey, gate.Id,
            "FamilyInstance", "FallbackDirectShape");
    }

    private static (Element? Element, string BuildMode, string Error) BuildLocker(
        Document doc,
        ProjectedLockerElement locker,
        Level baseLevel,
        ProjectedHandoverTransform transform,
        string ownerAppId)
    {
        FixturePlacement placement = ProjectedHandoverV2Placement.Locker(
            transform.ToLocalPoint3D(locker.Start, baseLevel.ProjectElevation),
            transform.ToLocalPoint3D(locker.End, baseLevel.ProjectElevation),
            locker.DepthMeters,
            locker.HeightMeters);
        return BuildPlacedFixture(
            doc, placement, locker.Family, BuiltInCategory.OST_Furniture, baseLevel, ownerAppId, locker.SyncKey, locker.Id,
            "FamilyInstance", "FallbackDirectShape");
    }

    private static (Element? Element, string BuildMode, string Error) BuildTrack(
        Document doc,
        ProjectedTrackElement track,
        Level baseLevel,
        ProjectedHandoverTransform transform,
        string ownerAppId)
    {
        double shortCurveTol = doc.Application.ShortCurveTolerance;
        double halfGaugeFeet = (track.GaugeMeters * MetersToFeet) * 0.5d;
        List<GeometryObject> solids = new();

        for (int i = 0; i < track.Path.Count - 1; i++)
        {
            LocalPoint3DFeet a = transform.ToLocalPoint3D(track.Path[i], baseLevel.ProjectElevation);
            LocalPoint3DFeet b = transform.ToLocalPoint3D(track.Path[i + 1], baseLevel.ProjectElevation);
            double segLen = a.Distance2DTo(b);
            if (segLen <= shortCurveTol * 2.0d)
            {
                // Preflight rejects short segments; never drop one silently here.
                return (null, "Skipped", $"Track '{track.SyncKey}' segment {i} is shorter than Revit's short-curve tolerance.");
            }

            Vec2D u = new Vec2D(b.XFeet - a.XFeet, b.YFeet - a.YFeet).Normalized();
            Vec2D v = new(-u.Y, u.X);
            double zBase = Math.Min(a.ZFeet, b.ZFeet);

            // Extrude twin rails at -halfGauge and +halfGauge along the track centerline segment.
            double[] offsets = { -halfGaugeFeet, halfGaugeFeet };
            foreach (double lat in offsets)
            {
                double cx = ((a.XFeet + b.XFeet) * 0.5d) + (v.X * lat);
                double cy = ((a.YFeet + b.YFeet) * 0.5d) + (v.Y * lat);
                Solid? railSolid = TryCreateOrientedBoxSolid(cx, cy, zBase, u, segLen, RailHeadWidthFeet, RailHeadHeightFeet, shortCurveTol);
                if (railSolid is null)
                {
                    return (null, "Skipped", $"Track '{track.SyncKey}' segment {i} rail geometry could not be built.");
                }

                solids.Add(railSolid);
            }
        }

        if (solids.Count == 0)
        {
            return (null, "Skipped", $"Track '{track.SyncKey}' produced no valid rail geometry.");
        }

        return CreateStampedDirectShape(doc, BuiltInCategory.OST_GenericModel, solids, ownerAppId, track.SyncKey, track.Id, "NativeTrackDirectShape");
    }

    private static (Element? Element, string BuildMode, string Error) BuildTactile(
        Document doc,
        ProjectedTactileElement tactile,
        Level baseLevel,
        ProjectedHandoverTransform transform,
        string ownerAppId)
    {
        LocalPoint3DFeet a = transform.ToLocalPoint3D(tactile.Start, baseLevel.ProjectElevation);
        LocalPoint3DFeet b = transform.ToLocalPoint3D(tactile.End, baseLevel.ProjectElevation);
        double lenFeet = a.Distance2DTo(b);
        double widthFeet = tactile.WidthMeters * MetersToFeet;
        Vec2D u = new Vec2D(b.XFeet - a.XFeet, b.YFeet - a.YFeet).Normalized();
        double cx = (a.XFeet + b.XFeet) * 0.5d;
        double cy = (a.YFeet + b.YFeet) * 0.5d;
        double zBase = Math.Min(a.ZFeet, b.ZFeet);

        return BuildOrientedBoxDirectShape(
            doc,
            BuiltInCategory.OST_GenericModel,
            ownerAppId,
            tactile.SyncKey,
            tactile.Id,
            cx,
            cy,
            zBase,
            u,
            lenFeet,
            widthFeet,
            TactileHeightFeet,
            "NativeTactileDirectShape");
    }

    private static (Element? Element, Dictionary<string, KanizuSyncChildBinding> Children, string BuildMode, string Error) BuildAssembly(
        Document doc,
        ProjectedAssemblyElement asm,
        Level baseLevel,
        Level? topLevel,
        ProjectedHandoverTransform transform,
        List<StairsType> stairTypes,
        string ownerAppId)
    {
        Dictionary<string, KanizuSyncChildBinding> children = new(StringComparer.Ordinal);
        StairsType? selectedType = stairTypes.FirstOrDefault(st =>
                string.Equals(st.Name, asm.StairsType, StringComparison.OrdinalIgnoreCase))
            ?? stairTypes.FirstOrDefault();

        // Attempt native StairsEditScope first when a valid baseLevel, topLevel, and StairsType exist.
        if (selectedType is not null && topLevel is not null && topLevel.ProjectElevation > baseLevel.ProjectElevation + 0.05d)
        {
            if (TryBuildNativeAssemblyStairs(doc, asm, baseLevel, topLevel, selectedType, transform, out Stairs? nativeStairs, out Dictionary<string, KanizuSyncChildBinding> nativeChildren))
            {
                RunVerifiedTransaction(doc, $"Kanizu v2: Stamp stair assembly {asm.SyncKey}", () =>
                {
                    StampSyncMetadata(nativeStairs!, ownerAppId, asm.SyncKey, asm.Id);
                    foreach (KanizuSyncChildBinding child in nativeChildren.Values)
                    {
                        Element part = doc.GetElement(child.RevitUniqueId)
                            ?? throw new InvalidOperationException($"Assembly '{asm.SyncKey}' {child.Kind} '{child.Label}' vanished after the stairs edit scope committed.");
                        KanizuElementOwnershipStorage.Stamp(part, ownerAppId, asm.SyncKey);
                    }

                    BuildNativeAssemblyRails(doc, asm, nativeStairs!, baseLevel, transform, ownerAppId, nativeChildren);
                });
                return (nativeStairs, nativeChildren, "NativeStairsAssembly", string.Empty);
            }
        }

        // Complete multi-branch stepped DirectShape builder: preserves EVERY flight branch AND EVERY landing (zero silent drops).
        Element? dsResult = null;
        string dsError = string.Empty;
        RunVerifiedTransaction(doc, $"Kanizu v2: Build stepped assembly {asm.SyncKey}", () =>
        {
            (dsResult, dsError) = BuildSteppedAssemblyDirectShape(doc, asm, baseLevel, transform, ownerAppId);
        });

        if (dsResult is null)
        {
            return (null, children, "Skipped", dsError);
        }

        // Record child label bindings pointing to the composite stair element UID.
        foreach (string flLabel in asm.Flights.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            children["flight:" + flLabel] = new KanizuSyncChildBinding
            {
                Label = flLabel,
                Kind = "flight",
                RevitUniqueId = dsResult.UniqueId,
            };
        }

        foreach (string ldLabel in asm.Landings.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            children["landing:" + ldLabel] = new KanizuSyncChildBinding
            {
                Label = ldLabel,
                Kind = "landing",
                RevitUniqueId = dsResult.UniqueId,
            };
        }

        foreach (ProjectedAssemblyFlight fl in asm.Flights.Values)
        {
            foreach (AssemblyRailSide side in ProjectedHandoverV2BuildRules.EnabledRailSides(fl))
            {
                children[AssemblyRailPath.ChildKeyFor(fl.Label, side)] = new KanizuSyncChildBinding
                {
                    Label = fl.Label,
                    Kind = "rail",
                    RevitUniqueId = dsResult.UniqueId,
                };
            }
        }

        return (dsResult, children, "SteppedAssemblyDirectShape", string.Empty);
    }

    /// <summary>
    /// Replaces the railings Revit adds to new stairs with one stamped railing per side each flight's
    /// <c>rails</c> entry turns on, hosted on the stairs so it follows the run slope.
    /// </summary>
    private static void BuildNativeAssemblyRails(
        Document doc,
        ProjectedAssemblyElement asm,
        Stairs stairs,
        Level baseLevel,
        ProjectedHandoverTransform transform,
        string ownerAppId,
        Dictionary<string, KanizuSyncChildBinding> children)
    {
        foreach (ElementId autoRailingId in stairs.GetAssociatedRailings().ToList())
        {
            doc.Delete(autoRailingId);
        }

        List<AssemblyRailPath> rails = new();
        foreach (ProjectedAssemblyFlight fl in asm.Flights.Values.OrderBy(f => f.Label, StringComparer.Ordinal))
        {
            LocalPoint3DFeet p0 = transform.ToLocalPoint3D(fl.Start, baseLevel.ProjectElevation);
            LocalPoint3DFeet p1 = transform.ToLocalPoint3D(fl.End, baseLevel.ProjectElevation);
            rails.AddRange(ProjectedHandoverV2BuildRules.RailPaths(
                fl,
                p0.XFeet,
                p0.YFeet,
                p1.XFeet,
                p1.YFeet,
                Math.Max(MinRunWidthFeet, fl.WidthMeters * MetersToFeet)));
        }

        if (rails.Count == 0)
        {
            return;
        }

        RailingType railingType = new FilteredElementCollector(doc)
            .OfClass(typeof(RailingType))
            .Cast<RailingType>()
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .FirstOrDefault()
            ?? throw new InvalidOperationException($"Assembly '{asm.SyncKey}' needs railings, but the document has no RailingType.");

        foreach (AssemblyRailPath rail in rails)
        {
            ProjectedAssemblyFlight fl = asm.Flights[rail.FlightLabel];
            double z = baseLevel.ProjectElevation
                + (Math.Min(fl.Start.HeightAboveLevelMeters, fl.End.HeightAboveLevelMeters) * MetersToFeet);
            CurveLoop path = new();
            path.Append(Line.CreateBound(new XYZ(rail.StartXFeet, rail.StartYFeet, z), new XYZ(rail.EndXFeet, rail.EndYFeet, z)));
            Railing railing = Railing.Create(doc, path, railingType.Id, baseLevel.Id)
                ?? throw new InvalidOperationException($"Revit did not create the {rail.Side} railing of assembly '{asm.SyncKey}' flight '{rail.FlightLabel}'.");
            ElementId runId = doc.GetElement(children["flight:" + rail.FlightLabel].RevitUniqueId).Id;
            if (!railing.RailingCanBeHostedByElement(runId))
            {
                throw new InvalidOperationException($"Assembly '{asm.SyncKey}' flight '{rail.FlightLabel}' run cannot host a railing.");
            }

            // Hosting on the run makes the railing follow the run's slope from its start.
            railing.HostId = runId;
            KanizuElementOwnershipStorage.Stamp(railing, ownerAppId, asm.SyncKey);
            children[rail.ChildKey] = new KanizuSyncChildBinding
            {
                Label = rail.FlightLabel,
                Kind = "rail",
                RevitUniqueId = railing.UniqueId,
            };
        }
    }

    private static bool TryBuildNativeAssemblyStairs(
        Document doc,
        ProjectedAssemblyElement asm,
        Level baseLevel,
        Level topLevel,
        StairsType stairsType,
        ProjectedHandoverTransform transform,
        out Stairs? createdStairs,
        out Dictionary<string, KanizuSyncChildBinding> children)
    {
        createdStairs = null;
        children = new Dictionary<string, KanizuSyncChildBinding>(StringComparer.Ordinal);
        double shortCurveTol = doc.Application.ShortCurveTolerance;

        StairsEditScope? scope = null;
        try
        {
            scope = new StairsEditScope(doc, $"Kanizu v2: Create assembly {asm.SyncKey}");
            ElementId stairsId = scope.Start(baseLevel.Id, topLevel.Id);

            bool txCommitted;
            using (RevitTransaction tx = new(doc, "Kanizu v2: Build assembly runs and landings"))
            {
                if (tx.Start() != TransactionStatus.Started)
                {
                    scope.Cancel();
                    return false;
                }

                Stairs? stairs = doc.GetElement(stairsId) as Stairs;
                if (stairs is null)
                {
                    tx.RollBack();
                    scope.Cancel();
                    return false;
                }

                if (stairs.GetTypeId() != stairsType.Id)
                {
                    stairs.ChangeTypeId(stairsType.Id);
                }

                foreach (KeyValuePair<string, ProjectedAssemblyFlight> kvp in asm.Flights.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    ProjectedAssemblyFlight fl = kvp.Value;
                    LocalPoint3DFeet p0 = transform.ToLocalPoint3D(fl.Start, baseLevel.ProjectElevation);
                    LocalPoint3DFeet p1 = transform.ToLocalPoint3D(fl.End, baseLevel.ProjectElevation);
                    double baseOffsetFeet = Math.Min(fl.Start.HeightAboveLevelMeters, fl.End.HeightAboveLevelMeters) * MetersToFeet;
                    double runZ = baseLevel.ProjectElevation + baseOffsetFeet;
                    XYZ start = new(p0.XFeet, p0.YFeet, runZ);
                    XYZ end = new(p1.XFeet, p1.YFeet, runZ);
                    if (start.DistanceTo(end) <= shortCurveTol * 2.0d)
                    {
                        tx.RollBack();
                        scope.Cancel();
                        return false;
                    }

                    Line path = Line.CreateBound(start, end);
                    StairsRun run = StairsRun.CreateStraightRun(doc, stairsId, path, StairsRunJustification.Center);
                    run.ActualRunWidth = Math.Max(MinRunWidthFeet, fl.WidthMeters * MetersToFeet);
                    if (baseOffsetFeet > 1e-4d)
                    {
                        run.BaseElevation = baseOffsetFeet;
                    }

                    children["flight:" + fl.Label] = new KanizuSyncChildBinding
                    {
                        Label = fl.Label,
                        Kind = "flight",
                        RevitUniqueId = run.UniqueId,
                    };
                }

                foreach (KeyValuePair<string, ProjectedAssemblyLanding> kvp in asm.Landings.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    ProjectedAssemblyLanding ld = kvp.Value;
                    IReadOnlyList<LocalPoint3DFeet> ring = transform.ToLocalRing(ld.Ring, baseLevel.ProjectElevation);
                    double offsetFeet = ld.Ring[0].HeightAboveLevelMeters * MetersToFeet;
                    double landingZ = baseLevel.ProjectElevation + offsetFeet;
                    CurveLoop? loop = TryBuildHorizontalCurveLoop(ring, landingZ, shortCurveTol);
                    if (loop is null)
                    {
                        tx.RollBack();
                        scope.Cancel();
                        return false;
                    }

                    StairsLanding landing = StairsLanding.CreateSketchedLanding(doc, stairsId, loop, offsetFeet);
                    children["landing:" + ld.Label] = new KanizuSyncChildBinding
                    {
                        Label = ld.Label,
                        Kind = "landing",
                        RevitUniqueId = landing.UniqueId,
                    };
                }

                txCommitted = tx.Commit() == TransactionStatus.Committed;
            }

            if (!txCommitted)
            {
                scope.Cancel();
                return false;
            }

            StrictDeletionFailurePreprocessor preprocessor = new();
            scope.Commit(preprocessor);
            if (preprocessor.HasError)
            {
                return false;
            }

            createdStairs = doc.GetElement(stairsId) as Stairs;
            return createdStairs is not null && createdStairs.IsValidObject;
        }
        catch
        {
            if (scope is not null && scope.IsActive)
            {
                try
                {
                    scope.Cancel();
                }
                catch
                {
                    // Ignore cancel cleanup error; stepped DirectShape builder executes next.
                }
            }

            return false;
        }
        finally
        {
            scope?.Dispose();
        }
    }

    private static (Element? Element, string Error) BuildSteppedAssemblyDirectShape(
        Document doc,
        ProjectedAssemblyElement asm,
        Level baseLevel,
        ProjectedHandoverTransform transform,
        string ownerAppId)
    {
        double shortCurveTol = doc.Application.ShortCurveTolerance;
        List<GeometryObject> solids = new();

        foreach (ProjectedAssemblyFlight fl in asm.Flights.Values.OrderBy(f => f.Label, StringComparer.Ordinal))
        {
            LocalPoint3DFeet a = transform.ToLocalPoint3D(fl.Start, baseLevel.ProjectElevation);
            LocalPoint3DFeet b = transform.ToLocalPoint3D(fl.End, baseLevel.ProjectElevation);
            double lenFeet = a.Distance2DTo(b);
            double widthFeet = Math.Max(MinRunWidthFeet, fl.WidthMeters * MetersToFeet);
            double riseFeet = Math.Max(0.25d, Math.Abs(b.ZFeet - a.ZFeet));
            double baseZ = Math.Min(a.ZFeet, b.ZFeet);

            if (lenFeet <= shortCurveTol * 4.0d)
            {
                return (null, $"Assembly '{asm.SyncKey}' flight '{fl.Label}' has degenerate 2D length.");
            }

            int steps = Math.Max(2, Math.Min(64, (int)Math.Round(riseFeet / Math.Max(0.20d, fl.RiserMeters * MetersToFeet))));
            Vec2D u = a.ZFeet <= b.ZFeet
                ? new Vec2D(b.XFeet - a.XFeet, b.YFeet - a.YFeet).Normalized()
                : new Vec2D(a.XFeet - b.XFeet, a.YFeet - b.YFeet).Normalized();
            LocalPoint3DFeet startPt = a.ZFeet <= b.ZFeet ? a : b;
            double stepLen = lenFeet / steps;
            double stepRise = riseFeet / steps;

            for (int s = 0; s < steps; s++)
            {
                double cx = startPt.XFeet + (u.X * ((s + 0.5d) * stepLen));
                double cy = startPt.YFeet + (u.Y * ((s + 0.5d) * stepLen));
                double zBottom = Math.Max(baseZ, baseZ + (s * stepRise) - (DefaultLandingThicknessFeet * 0.5d));
                double zHeight = (baseZ + ((s + 1) * stepRise)) - zBottom;
                if (zHeight <= shortCurveTol * 2.0d)
                {
                    continue;
                }

                Solid? stepSolid = TryCreateOrientedBoxSolid(cx, cy, zBottom, u, stepLen, widthFeet, zHeight, shortCurveTol);
                if (stepSolid is not null)
                {
                    solids.Add(stepSolid);
                }

                // Stepped balustrade on each side the flight's rails entry turns on.
                foreach (AssemblyRailPath rail in ProjectedHandoverV2BuildRules.RailPaths(fl, a.XFeet, a.YFeet, b.XFeet, b.YFeet, widthFeet))
                {
                    Solid? railSolid = TryCreateOrientedBoxSolid(
                        cx + (rail.StartXFeet - a.XFeet),
                        cy + (rail.StartYFeet - a.YFeet),
                        baseZ + ((s + 1) * stepRise),
                        u,
                        stepLen,
                        RailHeadWidthFeet,
                        RailHeightFeet,
                        shortCurveTol);
                    if (railSolid is null)
                    {
                        return (null, $"Assembly '{asm.SyncKey}' flight '{fl.Label}' {rail.Side} rail geometry could not be built.");
                    }

                    solids.Add(railSolid);
                }
            }
        }

        foreach (ProjectedAssemblyLanding ld in asm.Landings.Values.OrderBy(l => l.Label, StringComparer.Ordinal))
        {
            IReadOnlyList<LocalPoint3DFeet> ring = transform.ToLocalRing(ld.Ring, baseLevel.ProjectElevation);
            double landingTopZ = ring[0].ZFeet;
            double zBottom = landingTopZ - DefaultLandingThicknessFeet;
            CurveLoop? loop = TryBuildHorizontalCurveLoop(ring, zBottom, shortCurveTol);
            if (loop is null)
            {
                return (null, $"Assembly '{asm.SyncKey}' landing '{ld.Label}' ring could not form a valid CurveLoop.");
            }

            Solid landingSolid = GeometryCreationUtilities.CreateExtrusionGeometry(
                new List<CurveLoop> { loop },
                XYZ.BasisZ,
                DefaultLandingThicknessFeet);
            solids.Add(landingSolid);
        }

        if (solids.Count == 0)
        {
            return (null, $"Assembly '{asm.SyncKey}' produced no valid flight or landing geometry.");
        }

        (Element? el, _, string err) = CreateStampedDirectShape(
            doc,
            BuiltInCategory.OST_Stairs,
            solids,
            ownerAppId,
            asm.SyncKey,
            asm.Id,
            "SteppedAssemblyDirectShape");
        return (el, err);
    }

    private static (Element? Element, string BuildMode, string Error) BuildEscalator(
        Document doc,
        ProjectedEscalatorElement esc,
        Level baseLevel,
        ProjectedHandoverTransform transform,
        string ownerAppId)
    {
        FixturePlacement placement = ProjectedHandoverV2Placement.Escalator(
            transform.ToLocalPoint3D(esc.Start, baseLevel.ProjectElevation),
            transform.ToLocalPoint3D(esc.End, baseLevel.ProjectElevation),
            esc.WidthMeters,
            esc.UpperBridgeSMeters);
        return BuildPlacedFixture(
            doc, placement, esc.Family, BuiltInCategory.OST_SpecialityEquipment, baseLevel, ownerAppId, esc.SyncKey, esc.Id,
            esc.IsMovingWalkway ? "NativeMovingWalkwayFamily" : "NativeEscalatorFamily",
            esc.IsMovingWalkway ? "MovingWalkwayDirectShape" : "EscalatorDirectShape");
    }

    private static (Element? Element, string BuildMode, string Error) BuildShaft(
        Document doc,
        ProjectedShaftElement shaft,
        Level baseLevel,
        ProjectedHandoverTransform transform,
        string ownerAppId)
    {
        double shortCurveTol = doc.Application.ShortCurveTolerance;
        IReadOnlyList<LocalPoint3DFeet> ring = transform.ToLocalRing(shaft.Ring, baseLevel.ProjectElevation);
        double heightFeet = shaft.HeightMeters * MetersToFeet;

        // The kit elevator is a fixed car, while this record describes a multi-storey
        // enclosure. Preserve the surveyed footprint and height even when the car is loaded.
        CurveLoop? loop = TryBuildHorizontalCurveLoop(ring, baseLevel.ProjectElevation, shortCurveTol);
        if (loop is null)
        {
            return (null, "Skipped", $"Shaft '{shaft.SyncKey}' ring could not form a valid CurveLoop.");
        }

        Solid solid = GeometryCreationUtilities.CreateExtrusionGeometry(
            new List<CurveLoop> { loop },
            XYZ.BasisZ,
            heightFeet);
        return CreateStampedDirectShape(
            doc,
            BuiltInCategory.OST_SpecialityEquipment,
            new List<GeometryObject> { solid },
            ownerAppId,
            shaft.SyncKey,
            shaft.Id,
            "ShaftDirectShape");
    }

    private static (List<(Opening Opening, long HostFloorId)> Openings, string Error) BuildVoid(
        Document doc,
        ProjectedVoidElement voidEl,
        Level baseLevel,
        ProjectedHandoverTransform transform,
        Dictionary<long, List<(Floor Floor, NtsGeometry Outline)>> floorsByLevelCache,
        string ownerAppId)
    {
        double shortCurveTol = doc.Application.ShortCurveTolerance;
        IReadOnlyList<LocalPoint3DFeet> ring = transform.ToLocalRing(voidEl.Ring, baseLevel.ProjectElevation);
        NtsGeometry? voidPoly = TryCreateNtsPolygon(ring);
        if (voidPoly is null || voidPoly.Area < MinVoidOverlapSqFeet)
        {
            return (new List<(Opening, long)>(), $"Void '{voidEl.SyncKey}' has invalid or degenerate ring polygon.");
        }

        List<(Floor Floor, NtsGeometry Outline)> candidateFloors = GetOrCollectFloorsOnLevel(doc, baseLevel.Id, floorsByLevelCache);
        if (candidateFloors.Count == 0)
        {
            return (new List<(Opening, long)>(), $"Void '{voidEl.SyncKey}' found no host floor on level '{baseLevel.Name}'.");
        }

        // F11B: Fail loudly if overlap check throws on any host floor.
        List<Floor> hostFloors = VoidHostDiscovery.SelectHosts(
            candidateFloors,
            f => f.Id.Value,
            voidPoly,
            MinVoidOverlapSqFeet);

        if (hostFloors.Count == 0)
        {
            return (new List<(Opening, long)>(), $"Void '{voidEl.SyncKey}' did not overlap any host floor on level '{baseLevel.Name}'.");
        }

        CurveArray? curveArray = TryBuildCurveArray(ring, baseLevel.ProjectElevation, shortCurveTol);
        if (curveArray is null)
        {
            return (new List<(Opening, long)>(), $"Void '{voidEl.SyncKey}' ring could not form a valid Revit CurveArray.");
        }

        Dictionary<long, Floor> floorById = hostFloors.ToDictionary(f => f.Id.Value);
        List<long> hostIds = hostFloors.Select(f => f.Id.Value).ToList();

        using SubTransaction sub = new(doc);
        if (sub.Start() != TransactionStatus.Started)
        {
            return (new List<(Opening, long)>(), $"Could not start SubTransaction for void '{voidEl.SyncKey}'.");
        }

        VoidHostCutResult<Opening> cutResult = VoidHostCutPolicy.CutAllOrNothing(
            hostIds,
            hostId =>
            {
                Opening opening = doc.Create.NewOpening(floorById[hostId], curveArray, true);
                string stampKey = hostIds.Count == 1
                    ? voidEl.SyncKey
                    : $"{voidEl.SyncKey}{ProjectedHandoverV2Contract.ReservedHostSeparator}{hostId}";
                StampSyncMetadata(opening, ownerAppId, stampKey, voidEl.Id);
                return opening;
            },
            opening => opening is not null && opening.IsValidObject && doc.GetElement(opening.UniqueId) is Opening live && live.IsValidObject,
            () => sub.Commit() == TransactionStatus.Committed ? null : "SubTransaction commit failed.",
            () =>
            {
                if (sub.GetStatus() == TransactionStatus.Started)
                {
                    sub.RollBack();
                }
            });

        if (!cutResult.Succeeded)
        {
            return (new List<(Opening, long)>(), string.Join("; ", cutResult.Errors));
        }

        return (cutResult.Openings.ToList(), string.Empty);
    }

    /// <summary>
    /// Places the first type of <paramref name="familyName"/> whose type dimensions build the source geometry, at the
    /// family's own origin. Otherwise builds the exact source box as a DirectShape; shared type parameters are never changed.
    /// </summary>
    private static (Element? Element, string BuildMode, string Error) BuildPlacedFixture(
        Document doc,
        FixturePlacement placement,
        string familyName,
        BuiltInCategory fallbackCategory,
        Level baseLevel,
        string ownerAppId,
        string syncKey,
        string diagnosticId,
        string familyBuildMode,
        string fallbackBuildMode)
    {
        FamilySymbol? symbol = placement.Family is null
            ? null
            : FindFamilySymbols(doc, familyName).FirstOrDefault(s => placement.TypeMatches(name => ReadTypeLengthFeet(s, name)));
        if (symbol is not null && placement.Family is FamilyPlacementFeet family)
        {
            using SubTransaction sub = new(doc);
            if (sub.Start() == TransactionStatus.Started)
            {
                try
                {
                    if (!symbol.IsActive)
                    {
                        symbol.Activate();
                        doc.Regenerate();
                    }

                    XYZ origin = new(family.Origin.X, family.Origin.Y, family.ZFeet);
                    FamilyInstance inst = doc.Create.NewFamilyInstance(origin, symbol, baseLevel, StructuralType.NonStructural);
                    if (Math.Abs(family.RotationRadians) > 1e-9d)
                    {
                        ElementTransformUtils.RotateElement(doc, inst.Id, Line.CreateBound(origin, origin + XYZ.BasisZ), family.RotationRadians);
                    }

                    StampSyncMetadata(inst, ownerAppId, syncKey, diagnosticId);
                    if (sub.Commit() == TransactionStatus.Committed)
                    {
                        return (inst, familyBuildMode, string.Empty);
                    }
                }
                catch
                {
                    if (sub.GetStatus() == TransactionStatus.Started)
                    {
                        sub.RollBack();
                    }
                }
            }
        }

        PlanBoxFeet box = placement.Box;
        return BuildOrientedBoxDirectShape(
            doc,
            fallbackCategory,
            ownerAppId,
            syncKey,
            diagnosticId,
            box.Center.X,
            box.Center.Y,
            box.BaseZFeet,
            box.Axis,
            box.LengthFeet,
            box.WidthFeet,
            box.HeightFeet,
            fallbackBuildMode);
    }

    private static (Element? Element, string BuildMode, string Error) BuildOrientedBoxDirectShape(
        Document doc,
        BuiltInCategory category,
        string ownerAppId,
        string syncKey,
        string diagnosticId,
        double cxFeet,
        double cyFeet,
        double zBaseFeet,
        Vec2D uAxis,
        double lengthFeet,
        double widthFeet,
        double heightFeet,
        string buildMode)
    {
        double shortCurveTol = doc.Application.ShortCurveTolerance;
        Solid? solid = TryCreateOrientedBoxSolid(cxFeet, cyFeet, zBaseFeet, uAxis, lengthFeet, widthFeet, heightFeet, shortCurveTol);
        if (solid is null)
        {
            return (null, "Skipped", $"Could not extrude DirectShape solid for '{syncKey}'.");
        }

        return CreateStampedDirectShape(doc, category, new List<GeometryObject> { solid }, ownerAppId, syncKey, diagnosticId, buildMode);
    }

    private static (Element? Element, string BuildMode, string Error) CreateStampedDirectShape(
        Document doc,
        BuiltInCategory preferredCategory,
        IList<GeometryObject> solids,
        string ownerAppId,
        string syncKey,
        string diagnosticId,
        string buildMode)
    {
        using SubTransaction sub = new(doc);
        if (sub.Start() != TransactionStatus.Started)
        {
            return (null, "Skipped", $"Could not start SubTransaction for DirectShape '{syncKey}'.");
        }

        try
        {
            ElementId catId = new(preferredCategory);
            if (!DirectShape.IsValidCategoryId(catId, doc))
            {
                catId = new ElementId(BuiltInCategory.OST_GenericModel);
            }

            DirectShape ds = DirectShape.CreateElement(doc, catId);
            ds.ApplicationId = ownerAppId;
            ds.ApplicationDataId = syncKey;
            ds.Name = string.IsNullOrWhiteSpace(diagnosticId) ? syncKey : diagnosticId;
            ds.SetShape(solids);
            StampSyncMetadata(ds, ownerAppId, syncKey, diagnosticId);

            if (sub.Commit() != TransactionStatus.Committed)
            {
                return (null, "Skipped", $"SubTransaction commit failed for DirectShape '{syncKey}'.");
            }

            return (ds, buildMode, string.Empty);
        }
        catch (Exception ex)
        {
            if (sub.GetStatus() == TransactionStatus.Started)
            {
                sub.RollBack();
            }

            return (null, "Skipped", $"Failed to create DirectShape '{syncKey}': {ex.Message}");
        }
    }

    private static Solid? TryCreateOrientedBoxSolid(
        double cxFeet,
        double cyFeet,
        double zBaseFeet,
        Vec2D uAxis,
        double lengthFeet,
        double widthFeet,
        double heightFeet,
        double shortCurveTol)
    {
        double halfL = lengthFeet * 0.5d;
        double halfW = widthFeet * 0.5d;
        if (halfL <= shortCurveTol || halfW <= shortCurveTol || heightFeet <= shortCurveTol)
        {
            return null;
        }

        Vec2D u = uAxis.Normalized();
        Vec2D v = new(-u.Y, u.X);

        XYZ p0 = new(cxFeet - (u.X * halfL) - (v.X * halfW), cyFeet - (u.Y * halfL) - (v.Y * halfW), zBaseFeet);
        XYZ p1 = new(cxFeet + (u.X * halfL) - (v.X * halfW), cyFeet + (u.Y * halfL) - (v.Y * halfW), zBaseFeet);
        XYZ p2 = new(cxFeet + (u.X * halfL) + (v.X * halfW), cyFeet + (u.Y * halfL) + (v.Y * halfW), zBaseFeet);
        XYZ p3 = new(cxFeet - (u.X * halfL) + (v.X * halfW), cyFeet - (u.Y * halfL) + (v.Y * halfW), zBaseFeet);

        CurveLoop loop = new();
        loop.Append(Line.CreateBound(p0, p1));
        loop.Append(Line.CreateBound(p1, p2));
        loop.Append(Line.CreateBound(p2, p3));
        loop.Append(Line.CreateBound(p3, p0));

        return GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { loop }, XYZ.BasisZ, heightFeet);
    }

    private static void RecordNonMutatingItem(
        ProjectedHandoverV2Plan plan,
        PlannedProjectedV2Element item,
        KanizuSyncBindingStorePayload workingBindings,
        HandoverV2ExecutionSummary summary,
        List<(string Id, string Kind, string Action, string Status, string Message, string? UniqueId)> outcomeItems,
        Dictionary<string, IReadOnlyList<string>> linkedUidsByKey)
    {
        if (item.Action == ProjectedV2ElementAction.AdoptLevel)
        {
            summary.LevelsAdopted++;
            workingBindings.UpsertBinding(new KanizuSyncBindingEntry
            {
                StationUuid = plan.StationUuid,
                ModelId = plan.ModelId,
                SyncKey = item.SyncKey,
                Schema = plan.Document.Schema,
                Kind = item.Kind,
                DiagnosticId = item.Source.Id,
                RevitUniqueId = item.TargetLevel.UniqueId,
                LevelUniqueId = item.TargetLevel.UniqueId,
                FacetHashes = CloneStringDictionary(item.Source.Sync.Hashes),
                BuildMode = "RevitLevelSteward",
                FrameRevision = plan.FrameRevision ?? string.Empty,
                LastSeq = plan.Document.Seq,
            });
            linkedUidsByKey[item.SyncKey] = Array.AsReadOnly(new[] { item.TargetLevel.UniqueId });
            outcomeItems.Add((item.SyncKey, item.Kind, "SkipExisting", "Skipped", string.Empty, item.TargetLevel.UniqueId));
            return;
        }

        summary.Skipped++;
        KanizuSyncBindingEntry? existing = workingBindings.FindBinding(plan.StationUuid, plan.ModelId, item.SyncKey);
        if (item.Source is ProjectedOpeningElement { Freestanding: false }
            && existing?.BuildMode == HostedWallCutBuildMode)
        {
            summary.Warnings.Add($"Hosted opening '{item.SyncKey}' remains a rectangular wall cut with no door body.");
        }

        IReadOnlyList<string> uids = existing is not null
            ? existing.GetAllBoundUniqueIds()
            : (!string.IsNullOrWhiteSpace(item.ExistingRevitUniqueId)
                ? Array.AsReadOnly(new[] { item.ExistingRevitUniqueId! })
                : Array.Empty<string>());
        linkedUidsByKey[item.SyncKey] = uids;
        outcomeItems.Add((item.SyncKey, item.Kind, "SkipExisting", "Skipped", string.Empty, item.ExistingRevitUniqueId));
    }

    private static void RecordCreatedOrUpdatedSingleElement(
        ProjectedHandoverV2Plan plan,
        PlannedProjectedV2Element item,
        Element element,
        string buildMode,
        KanizuSyncBindingStorePayload workingBindings,
        HandoverV2ExecutionSummary summary,
        List<(string Id, string Kind, string Action, string Status, string Message, string? UniqueId)> outcomeItems,
        Dictionary<string, IReadOnlyList<string>> linkedUidsByKey,
        Dictionary<string, KanizuSyncChildBinding>? children = null)
    {
        bool isUpdate = item.Action == ProjectedV2ElementAction.Update;
        if (isUpdate)
        {
            summary.Updated++;
        }
        else
        {
            summary.Created++;
        }

        KanizuSyncBindingEntry entry = new()
        {
            StationUuid = plan.StationUuid,
            ModelId = plan.ModelId,
            SyncKey = item.SyncKey,
            Schema = plan.Document.Schema,
            Kind = item.Kind,
            DiagnosticId = item.Source.Id,
            RevitUniqueId = element.UniqueId,
            LevelUniqueId = item.TargetLevel.UniqueId,
            UpperLevelUniqueId = item.UpperTargetLevelUniqueId ?? string.Empty,
            Children = children ?? new Dictionary<string, KanizuSyncChildBinding>(StringComparer.Ordinal),
            FacetHashes = CloneStringDictionary(item.Source.Sync.Hashes),
            BuildMode = buildMode,
            FrameRevision = plan.FrameRevision ?? string.Empty,
            LastSeq = plan.Document.Seq,
        };
        workingBindings.UpsertBinding(entry);

        linkedUidsByKey[item.SyncKey] = entry.GetAllBoundUniqueIds();
        outcomeItems.Add((
            item.SyncKey,
            item.Kind,
            item.Action.ToString(),
            isUpdate ? "Updated" : "Created",
            string.Empty,
            element.UniqueId));
    }

    private sealed class DeletionSession : IHandoverV2DeletionSession, IDisposable
    {
        private readonly Document doc;
        private RevitTransaction tx = null!;

        public DeletionSession(Document doc) => this.doc = doc;
        public void Dispose() => tx?.Dispose();

        private static HandoverV2TransactionStatus Status(TransactionStatus status) => status switch
        {
            TransactionStatus.Started => HandoverV2TransactionStatus.Started,
            TransactionStatus.Committed => HandoverV2TransactionStatus.Committed,
            TransactionStatus.RolledBack => HandoverV2TransactionStatus.RolledBack,
            TransactionStatus.Pending => HandoverV2TransactionStatus.Pending,
            _ => HandoverV2TransactionStatus.Error,
        };

        public HandoverV2TransactionStatus Start(string transactionName)
        {
            tx = new RevitTransaction(doc, transactionName);
            TransactionStatus startStatus = tx.Start();
            if (startStatus == TransactionStatus.Started)
            {
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetForcedModalHandling(true);
                fho.SetClearAfterRollback(true);
                fho.SetFailuresPreprocessor(new StrictDeletionFailurePreprocessor());
                tx.SetFailureHandlingOptions(fho);
            }
            return Status(startStatus);
        }

        public HandoverV2TransactionStatus GetStatus() => Status(tx.GetStatus());
        public HandoverV2TransactionStatus Commit() => Status(tx.Commit());
        public HandoverV2TransactionStatus RollBack() => Status(tx.RollBack());
        public bool ElementExists(string uniqueId) => doc.GetElement(uniqueId) is { IsValidObject: true };

        public void VerifyPreDeleteSafety(string ownerAppId, string syncKey, string uniqueId, string? expectedDigest, bool requireUneditedCheck)
        {
            if (string.IsNullOrWhiteSpace(uniqueId) || doc.GetElement(uniqueId) is not { IsValidObject: true } elem)
                throw new KanizuBootstrapPreflightException("BS-SYNC-DELETE-MISSING", $"Missing deletion target '{syncKey}' ({uniqueId}).");
            var live = DescribeLiveElement(elem);
            if (!ProjectedHandoverV2Planner.IsOwnedByKanizuSync(live, ownerAppId, syncKey, out string? reason))
                throw new KanizuBootstrapPreflightException("BS-SYNC-OWNERSHIP", $"Cannot delete '{syncKey}': {reason}.");
            if (requireUneditedCheck && (live.IsWorksharedBlocked || doc.IsWorkshared || live.IsPinned || live.IsInGroup
                || live.IsInDesignOption || !ProjectedHandoverV2ElementDigest.IsCurrentVersion(expectedDigest)
                || expectedDigest != live.LiveElementDigest))
                throw new KanizuBootstrapPreflightException("BS-HO-PLAN-DRIFT", $"Deletion target '{syncKey}' is no longer eligible.");
        }

        public HandoverV2DeleteCallResult DeleteElement(string ownerAppId, string syncKey, string uniqueId, ISet<string> allowedDeletionUniqueIds)
        {
            Element elem = doc.GetElement(uniqueId);
            ElementId hostId = elem.Id;
            var dependents = ClassifyDeletionDependents(doc, elem);
            List<string> removed = new(), unexpected = new(), unauthorized = new();
            foreach (ElementId deletedId in doc.Delete(hostId))
            {
                if (deletedId == hostId) continue;
                if (!dependents.TryGetValue(deletedId, out var info)) unexpected.Add(deletedId.Value.ToString(CultureInfo.InvariantCulture));
                else if (info.RequiresApproval && !allowedDeletionUniqueIds.Contains(info.UniqueId)) unauthorized.Add(info.UniqueId);
                else removed.Add(info.UniqueId);
            }
            return new HandoverV2DeleteCallResult(removed, unexpected, unauthorized, ElementExists(uniqueId));
        }
    }

    private static void StampSyncMetadata(Element element, string ownerAppId, string syncKey, string diagnosticId)
    {
        KanizuElementOwnershipStorage.Stamp(element, ownerAppId, syncKey);
        TrySetSharedStringParam(element, GisSharedParameters.GisKey, syncKey);
        if (!string.IsNullOrWhiteSpace(diagnosticId))
        {
            TrySetSharedStringParam(element, GisSharedParameters.Id, diagnosticId);
        }
    }

    private static List<ProjectedV2TargetLevel> ReadTargetLevels(
        Document doc,
        IReadOnlyList<PersistedBootstrapLevelBinding> manifestLevelBindings)
    {
        Dictionary<string, IReadOnlyList<string>> labelsByUniqueId = new(StringComparer.Ordinal);
        if (manifestLevelBindings is not null)
        {
            foreach (PersistedBootstrapLevelBinding binding in manifestLevelBindings)
            {
                if (!string.IsNullOrWhiteSpace(binding.RevitLevelUniqueId) && binding.HandoverLabels is { Count: > 0 })
                {
                    labelsByUniqueId[binding.RevitLevelUniqueId.Trim()] = binding.HandoverLabels;
                }
            }
        }

        List<ProjectedV2TargetLevel> levels = new();
        foreach (Level lvl in new FilteredElementCollector(doc)
            .OfClass(typeof(Level))
            .Cast<Level>()
            .OrderBy(l => l.ProjectElevation))
        {
            string uid = lvl.UniqueId ?? string.Empty;
            labelsByUniqueId.TryGetValue(uid.Trim(), out IReadOnlyList<string>? labels);
            levels.Add(new ProjectedV2TargetLevel(
                elementId: lvl.Id.Value,
                uniqueId: uid,
                name: lvl.Name ?? string.Empty,
                projectElevationFeet: lvl.ProjectElevation,
                gisLevelId: ReadSharedStringParam(lvl, GisSharedParameters.LevelId),
                gisShortName: ReadSharedStringParam(lvl, GisSharedParameters.ShortName),
                gisOrdinal: ReadSharedIntParam(lvl, GisSharedParameters.Ordinal),
                handoverLabels: labels));
        }

        return levels;
    }

    private static List<(Floor Floor, NtsGeometry Outline)> GetOrCollectFloorsOnLevel(
        Document doc,
        ElementId levelId,
        Dictionary<long, List<(Floor Floor, NtsGeometry Outline)>> cache)
    {
        if (cache.TryGetValue(levelId.Value, out List<(Floor Floor, NtsGeometry Outline)>? cached))
        {
            return cached;
        }

        List<Floor> floorsOnLevel = new FilteredElementCollector(doc)
            .OfClass(typeof(Floor))
            .Cast<Floor>()
            .Where(f => f.LevelId == levelId)
            .ToList();

        // F11B: Use VoidHostDiscovery.ReadOutlines so any top-face query failure throws loudly.
        List<(Floor Floor, NtsGeometry Outline)> list = VoidHostDiscovery.ReadOutlines(
            floorsOnLevel,
            f => f.Id.Value,
            ExtractFloorTopFaceParts);

        cache[levelId.Value] = list;
        return list;
    }

    private static IReadOnlyList<NtsGeometry> ExtractFloorTopFaceParts(Floor floor)
    {
        Options opts = new() { ComputeReferences = false, DetailLevel = ViewDetailLevel.Coarse };
        GeometryElement geom = floor.get_Geometry(opts);
        if (geom is null)
        {
            return Array.Empty<NtsGeometry>();
        }

        List<NtsGeometry> polygons = new();
        foreach (GeometryObject obj in geom)
        {
            if (obj is not Solid solid || solid.Faces.Size == 0)
            {
                continue;
            }

            foreach (Face face in solid.Faces)
            {
                if (face is PlanarFace pf && pf.FaceNormal.Z > 0.9d)
                {
                    IList<CurveLoop> loops = pf.GetEdgesAsCurveLoops();
                    if (loops.Count == 0)
                    {
                        continue;
                    }

                    LinearRing? shell = CurveLoopToLinearRing(loops[0]);
                    if (shell is not null)
                    {
                        polygons.Add(NtsFactory.CreatePolygon(shell));
                    }
                }
            }
        }

        return polygons;
    }

    private static Dictionary<string, string> CloneStringDictionary(IReadOnlyDictionary<string, string>? source)
    {
        Dictionary<string, string> copy = new(StringComparer.Ordinal);
        if (source is null)
        {
            return copy;
        }

        foreach (KeyValuePair<string, string> kvp in source)
        {
            copy[kvp.Key] = kvp.Value;
        }

        return copy;
    }

    private static LinearRing? CurveLoopToLinearRing(CurveLoop loop)
    {
        List<Coordinate> coords = new();
        foreach (Curve curve in loop)
        {
            IList<XYZ> pts = curve.Tessellate();
            for (int i = 0; i < pts.Count - 1; i++)
            {
                coords.Add(new Coordinate(pts[i].X, pts[i].Y));
            }
        }

        if (coords.Count < 3)
        {
            return null;
        }

        coords.Add(coords[0]);
        return NtsFactory.CreateLinearRing(coords.ToArray());
    }

    private static NtsGeometry? TryCreateNtsPolygon(IReadOnlyList<LocalPoint3DFeet> ring)
    {
        if (ring.Count < 3)
        {
            return null;
        }

        Coordinate[] coords = new Coordinate[ring.Count + 1];
        for (int i = 0; i < ring.Count; i++)
        {
            coords[i] = new Coordinate(ring[i].XFeet, ring[i].YFeet);
        }

        coords[ring.Count] = coords[0];
        return NtsFactory.CreatePolygon(coords);
    }

    private static CurveLoop? TryBuildHorizontalCurveLoop(
        IReadOnlyList<LocalPoint3DFeet> ring,
        double zFeet,
        double shortCurveTol)
    {
        List<XYZ> pts = CleanRingPoints(ring, zFeet, shortCurveTol);
        if (pts.Count < 3)
        {
            return null;
        }

        CurveLoop loop = new();
        for (int i = 0; i < pts.Count; i++)
        {
            XYZ a = pts[i];
            XYZ b = pts[(i + 1) % pts.Count];
            if (a.DistanceTo(b) <= shortCurveTol)
            {
                return null;
            }

            loop.Append(Line.CreateBound(a, b));
        }

        return loop;
    }

    private static CurveArray? TryBuildCurveArray(
        IReadOnlyList<LocalPoint3DFeet> ring,
        double zFeet,
        double shortCurveTol)
    {
        List<XYZ> pts = CleanRingPoints(ring, zFeet, shortCurveTol);
        if (pts.Count < 3)
        {
            return null;
        }

        CurveArray arr = new();
        for (int i = 0; i < pts.Count; i++)
        {
            XYZ a = pts[i];
            XYZ b = pts[(i + 1) % pts.Count];
            if (a.DistanceTo(b) <= shortCurveTol)
            {
                return null;
            }

            arr.Append(Line.CreateBound(a, b));
        }

        return arr;
    }

    private static List<XYZ> CleanRingPoints(IReadOnlyList<LocalPoint3DFeet> ring, double zFeet, double shortCurveTol)
    {
        List<XYZ> pts = new(ring.Count);
        for (int i = 0; i < ring.Count; i++)
        {
            XYZ p = new(ring[i].XFeet, ring[i].YFeet, zFeet);
            if (pts.Count == 0 || pts[pts.Count - 1].DistanceTo(p) > shortCurveTol)
            {
                pts.Add(p);
            }
        }

        while (pts.Count > 1 && pts[0].DistanceTo(pts[pts.Count - 1]) <= shortCurveTol)
        {
            pts.RemoveAt(pts.Count - 1);
        }

        return pts;
    }

    private static IEnumerable<FamilySymbol> FindFamilySymbols(Document doc, string familyName)
    {
        if (string.IsNullOrWhiteSpace(familyName))
        {
            return Enumerable.Empty<FamilySymbol>();
        }

        return new FilteredElementCollector(doc)
            .OfClass(typeof(FamilySymbol))
            .Cast<FamilySymbol>()
            .Where(s => string.Equals(s.FamilyName, familyName.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private static double? ReadTypeLengthFeet(FamilySymbol symbol, string parameterName)
    {
        Parameter? p = symbol.LookupParameter(parameterName);
        return p is not null && p.HasValue && p.StorageType == StorageType.Double ? p.AsDouble() : null;
    }

    private static double? ReadOpeningWidthFeet(Element elem) =>
        ReadDoubleParam(elem, BuiltInParameter.DOOR_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM, WidthParameterNames);

    private static double? ReadOpeningHeightFeet(Element elem) =>
        ReadDoubleParam(elem, BuiltInParameter.DOOR_HEIGHT, BuiltInParameter.FAMILY_HEIGHT_PARAM, HeightParameterNames);

    private static double? ReadDoubleParam(Element elem, BuiltInParameter primary, BuiltInParameter secondary, string[] fallbackNames)
    {
        Parameter? p = elem.get_Parameter(primary) ?? elem.get_Parameter(secondary);
        if (p is null)
        {
            foreach (string name in fallbackNames)
            {
                p = elem.LookupParameter(name);
                if (p is not null)
                {
                    break;
                }
            }
        }

        return p is not null && p.HasValue && p.StorageType == StorageType.Double ? p.AsDouble() : null;
    }

    private static string FormatFeetAsMeters(double? feet) =>
        feet.HasValue ? (feet.Value / MetersToFeet).ToString("0.###", CultureInfo.InvariantCulture) : "unknown";

    private static void TrySetDoubleParam(
        Element elem,
        double valueFeet,
        BuiltInParameter primary,
        BuiltInParameter? secondary,
        string[] fallbackNames)
    {
        Parameter? p = elem.get_Parameter(primary);
        if (p is null && secondary.HasValue)
        {
            p = elem.get_Parameter(secondary.Value);
        }

        if (p is null)
        {
            foreach (string name in fallbackNames)
            {
                p = elem.LookupParameter(name);
                if (p is not null)
                {
                    break;
                }
            }
        }

        if (p is not null && !p.IsReadOnly && p.StorageType == StorageType.Double)
        {
            p.Set(valueFeet);
        }
    }

    private static void TrySetSharedStringParam(Element elem, string paramName, string value)
    {
        Parameter? p = GisSharedParameters.TryGet(paramName, out GisParameterDefinition def)
            ? elem.get_Parameter(def.Guid)
            : null;
        p ??= elem.LookupParameter(paramName);
        if (p is not null && !p.IsReadOnly && p.StorageType == StorageType.String)
        {
            p.Set(value ?? string.Empty);
        }
    }

    private static string? ReadSharedStringParam(Element elem, string paramName)
    {
        Parameter? p = GisSharedParameters.TryGet(paramName, out GisParameterDefinition def)
            ? elem.get_Parameter(def.Guid)
            : null;
        p ??= elem.LookupParameter(paramName);
        if (p is null || p.StorageType != StorageType.String)
        {
            return null;
        }

        string? v = p.AsString();
        return string.IsNullOrWhiteSpace(v) ? null : v!.Trim();
    }

    private static int? ReadSharedIntParam(Element elem, string paramName)
    {
        Parameter? p = GisSharedParameters.TryGet(paramName, out GisParameterDefinition def)
            ? elem.get_Parameter(def.Guid)
            : null;
        p ??= elem.LookupParameter(paramName);
        if (p is null || !p.HasValue)
        {
            return null;
        }

        if (p.StorageType == StorageType.Integer)
        {
            return p.AsInteger();
        }

        if (p.StorageType == StorageType.String && int.TryParse(p.AsString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            return parsed;
        }

        return null;
    }

    private sealed class StrictDeletionFailurePreprocessor : IFailuresPreprocessor
    {
        public bool HasError { get; private set; }

        public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
        {
            IList<FailureMessageAccessor> failures = failuresAccessor.GetFailureMessages();
            foreach (FailureMessageAccessor failure in failures)
            {
                if (failure.GetSeverity() == FailureSeverity.Warning)
                {
                    failuresAccessor.DeleteWarning(failure);
                }
                else
                {
                    HasError = true;
                }
            }

            return HasError ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }
    }
}
