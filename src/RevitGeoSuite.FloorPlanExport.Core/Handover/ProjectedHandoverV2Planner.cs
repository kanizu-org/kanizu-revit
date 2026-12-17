using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RevitGeoSuite.Core.Storage;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;

namespace RevitGeoSuite.FloorPlanExport.Core.Handover;

/// <summary>Execution action computed by <see cref="ProjectedHandoverV2Planner"/> for one synced element.</summary>
public enum ProjectedV2ElementAction
{
    Create = 0,
    Update = 1,
    SkipExisting = 2,
    AdoptLevel = 3,
}

/// <summary>Snapshot of one target Revit <c>Level</c> used for pure-C# v2 planning.</summary>
public sealed class ProjectedV2TargetLevel
{
    public ProjectedV2TargetLevel(
        long elementId,
        string uniqueId,
        string name,
        double projectElevationFeet,
        string? gisLevelId = null,
        string? gisShortName = null,
        int? gisOrdinal = null,
        IReadOnlyList<string>? handoverLabels = null)
    {
        ElementId = elementId;
        UniqueId = uniqueId ?? string.Empty;
        Name = name ?? string.Empty;
        ProjectElevationFeet = projectElevationFeet;
        GisLevelId = gisLevelId;
        GisShortName = gisShortName;
        GisOrdinal = gisOrdinal;
        HandoverLabels = handoverLabels ?? Array.Empty<string>();
    }

    public long ElementId { get; }

    public string UniqueId { get; }

    public string Name { get; }

    public double ProjectElevationFeet { get; }

    public double ProjectElevationMeters => ProjectElevationFeet * ProjectedHandoverTransform.FeetToMeters;

    public string? GisLevelId { get; }

    public string? GisShortName { get; }

    public int? GisOrdinal { get; }

    public IReadOnlyList<string> HandoverLabels { get; }
}

/// <summary>One planned v2 element ready for native Revit execution and binding persistence.</summary>
public sealed class PlannedProjectedV2Element
{
    public PlannedProjectedV2Element(
        ProjectedHandoverElement source,
        ProjectedV2ElementAction action,
        ProjectedV2TargetLevel targetLevel,
        string? existingRevitUniqueId,
        IReadOnlyList<string> previousUniqueIdsToDelete,
        IReadOnlyList<string> changedFacets,
        string? upperTargetLevelUniqueId = null,
        long? upperTargetLevelElementId = null,
        double? upperTargetLevelElevationFeet = null)
    {
        Source = source ?? throw new ArgumentNullException(nameof(source));
        Action = action;
        TargetLevel = targetLevel ?? throw new ArgumentNullException(nameof(targetLevel));
        ExistingRevitUniqueId = existingRevitUniqueId;
        PreviousUniqueIdsToDelete = previousUniqueIdsToDelete ?? Array.Empty<string>();
        ChangedFacets = changedFacets ?? Array.Empty<string>();
        UpperTargetLevelUniqueId = upperTargetLevelUniqueId;
        UpperTargetLevelElementId = upperTargetLevelElementId;
        UpperTargetLevelElevationFeet = upperTargetLevelElevationFeet;
    }

    public ProjectedHandoverElement Source { get; }

    public string SyncKey => Source.SyncKey;

    public string Kind => Source.Kind;

    public ProjectedV2ElementAction Action { get; }

    public ProjectedV2TargetLevel TargetLevel { get; }

    public string? ExistingRevitUniqueId { get; }

    public IReadOnlyList<string> PreviousUniqueIdsToDelete { get; }

    public IReadOnlyList<string> ChangedFacets { get; }

    public string? UpperTargetLevelUniqueId { get; }

    public long? UpperTargetLevelElementId { get; }

    public double? UpperTargetLevelElevationFeet { get; }
}

/// <summary>Complete deterministic execution plan produced by <see cref="ProjectedHandoverV2Planner"/>.</summary>
public sealed class ProjectedHandoverV2Plan
{
    public ProjectedHandoverV2Plan(
        ProjectedHandoverV2Document document,
        string stationUuid,
        string modelId,
        ProjectedHandoverTransform transform,
        IReadOnlyList<PlannedProjectedV2Element> elements,
        IReadOnlyList<string> suppressedKeysNotDeleted,
        IReadOnlyList<string> omittedBoundKeysPreserved,
        IReadOnlyList<string> warnings,
        string? frameRevision = null,
        bool allowPlannedDeletions = false,
        IReadOnlyList<PlannedProjectedV2Deletion>? eligibleDeletions = null,
        IReadOnlyList<PreservedOmittedV2Element>? preservedOmittedElements = null,
        IReadOnlyList<BlockedUpdateCascadeDependency>? blockedByDisabledPlannedDeletions = null)
    {
        Document = document ?? throw new ArgumentNullException(nameof(document));
        StationUuid = stationUuid ?? string.Empty;
        ModelId = modelId ?? string.Empty;
        Transform = transform ?? throw new ArgumentNullException(nameof(transform));
        Elements = elements ?? Array.Empty<PlannedProjectedV2Element>();
        SuppressedKeysNotDeleted = suppressedKeysNotDeleted ?? Array.Empty<string>();
        OmittedBoundKeysPreserved = omittedBoundKeysPreserved ?? Array.Empty<string>();
        Warnings = warnings ?? Array.Empty<string>();
        FrameRevision = frameRevision;
        AllowPlannedDeletions = allowPlannedDeletions;
        EligibleDeletions = Array.AsReadOnly(eligibleDeletions?.ToArray() ?? Array.Empty<PlannedProjectedV2Deletion>());
        PlannedDeletions = allowPlannedDeletions ? EligibleDeletions : Array.Empty<PlannedProjectedV2Deletion>();
        PreservedOmittedElements = Array.AsReadOnly(preservedOmittedElements?.ToArray() ?? Array.Empty<PreservedOmittedV2Element>());
        BlockedByDisabledPlannedDeletions = Array.AsReadOnly(blockedByDisabledPlannedDeletions?.ToArray() ?? Array.Empty<BlockedUpdateCascadeDependency>());
    }

    public ProjectedHandoverV2Document Document { get; }

    public string StationUuid { get; }

    public string ModelId { get; }

    public ProjectedHandoverTransform Transform { get; }

    public IReadOnlyList<PlannedProjectedV2Element> Elements { get; }

    /// <summary>Suppressed keys are never deletion candidates.</summary>
    public IReadOnlyList<string> SuppressedKeysNotDeleted { get; }

    /// <summary>Previously bound keys absent from the delivery and not scheduled for deletion.</summary>
    public IReadOnlyList<string> OmittedBoundKeysPreserved { get; }

    public IReadOnlyList<string> Warnings { get; }

    /// <summary>Placement frame created and updated elements are built in; bindings record it. Null when planned without a frame.</summary>
    public string? FrameRevision { get; }

    public int CreateCount => Elements.Count(e => e.Action == ProjectedV2ElementAction.Create);

    public int UpdateCount => Elements.Count(e => e.Action == ProjectedV2ElementAction.Update);

    public int SkipExistingCount => Elements.Count(e => e.Action == ProjectedV2ElementAction.SkipExisting);

    public int AdoptLevelCount => Elements.Count(e => e.Action == ProjectedV2ElementAction.AdoptLevel);

    public bool AllowPlannedDeletions { get; }
    public IReadOnlyList<PlannedProjectedV2Deletion> EligibleDeletions { get; }
    public IReadOnlyList<PlannedProjectedV2Deletion> PlannedDeletions { get; }
    public IReadOnlyList<PreservedOmittedV2Element> PreservedOmittedElements { get; }
    public IReadOnlyList<BlockedUpdateCascadeDependency> BlockedByDisabledPlannedDeletions { get; }
    public bool RequiresPlannedDeletionsToApply => BlockedByDisabledPlannedDeletions.Count > 0;
    public int EligibleDeleteCount => EligibleDeletions.Count;
    public int EligibleDeleteElementCount => EligibleDeletions.Sum(d => d.PhysicalElementCount);
    public int DeleteCount => PlannedDeletions.Count;
    public int DeleteElementCount => PlannedDeletions.Sum(d => d.PhysicalElementCount);
}

/// <summary>
/// Pure-C# planner for projected Handover v2 documents (all 12 kinds).
/// Performs level resolution (<c>sync.adopts</c> -> persisted binding -> GIS <c>level_id</c> ->
/// handover label -> exact name -> elevation), facet-hash diffing against <see cref="KanizuSyncBindingStorePayload"/>,
/// Kanizu ownership verification, hosted-opening cascade updates, and gated deletion of omissions.
/// </summary>
public static partial class ProjectedHandoverV2Planner
{
    public const string ShellOwnerApplicationId = "Kanizu.HandoverV2.Shell";
    public const string VerticalOwnerApplicationId = "Kanizu.HandoverV2.Vertical";
    private const double LevelElevationMatchToleranceMeters = 0.01d;

    public static string OwnerApplicationIdForSchema(string schema) =>
        string.Equals(schema, ProjectedHandoverV2Contract.StationShellSchema, StringComparison.Ordinal)
            ? ShellOwnerApplicationId
            : VerticalOwnerApplicationId;

    /// <summary>Prefix of the placeholder <c>UniqueId</c> that preflight gives a level bootstrap has yet to create.</summary>
    public const string PendingLevelUniqueIdPrefix = "pending-level:";

    public static ProjectedHandoverV2Plan Plan(
        ProjectedHandoverV2Document document,
        string? stationUuid,
        string? modelId,
        ProjectedHandoverTransform transform,
        IReadOnlyList<ProjectedV2TargetLevel> targetLevels,
        KanizuSyncBindingStorePayload? existingBindings,
        Func<string, LiveRevitElementDescriptor?> resolveLiveElementByUniqueId,
        bool updateExistingOnChange = true,
        HandoverFrameRevision? frame = null,
        bool allowPlannedDeletions = false,
        bool hasEstablishedStreamIdentity = true,
        bool allowBlockedDeletionPreview = false)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        return PlanAll(
            new[] { (document, updateExistingOnChange) },
            stationUuid,
            modelId,
            transform,
            targetLevels,
            existingBindings,
            resolveLiveElementByUniqueId,
            frame, allowPlannedDeletions, hasEstablishedStreamIdentity, allowBlockedDeletionPreview)[0];
    }

    /// <summary>
    /// Plans every handover document of one sync together so a deletion in one document (for example a
    /// replaced slab) is checked against every element it would cascade into, including elements of the
    /// other document (for example a void opening cut in that slab).
    /// <list type="bullet">
    ///   <item>A cascaded dependent bound to a delivered key that would otherwise be skipped is replaced with its host.</item>
    ///   <item>Replacing a host of an omitted dependent requires an eligible, explicitly authorized deletion.</item>
    ///   <item>A cascaded dependent that no binding owns fails preflight.</item>
    /// </list>
    /// With a <paramref name="frame"/>, an element whose binding was placed under another frame is rebuilt.
    /// </summary>
    public static IReadOnlyList<ProjectedHandoverV2Plan> PlanAll(
        IReadOnlyList<(ProjectedHandoverV2Document Document, bool UpdateExistingOnChange)> documents,
        string? stationUuid,
        string? modelId,
        ProjectedHandoverTransform transform,
        IReadOnlyList<ProjectedV2TargetLevel> targetLevels,
        KanizuSyncBindingStorePayload? existingBindings,
        Func<string, LiveRevitElementDescriptor?> resolveLiveElementByUniqueId,
        HandoverFrameRevision? frame = null,
        bool allowPlannedDeletions = false,
        bool hasEstablishedStreamIdentity = true,
        bool allowBlockedDeletionPreview = false)
    {
        if (documents is null || documents.Count == 0)
        {
            throw new ArgumentException("At least one handover document is required.", nameof(documents));
        }

        if (resolveLiveElementByUniqueId is null)
        {
            throw new ArgumentNullException(nameof(resolveLiveElementByUniqueId));
        }

        KanizuSyncBindingStorePayload bindings = existingBindings ?? new KanizuSyncBindingStorePayload();
        Dictionary<string, LiveRevitElementDescriptor?> snapshot = new(StringComparer.Ordinal);
        LiveRevitElementDescriptor? Resolve(string uid) => snapshot.TryGetValue(uid, out var live)
            ? live : snapshot[uid] = resolveLiveElementByUniqueId(uid);
        List<ProjectedHandoverV2Plan> plans = new(documents.Count);
        foreach ((ProjectedHandoverV2Document document, bool updateExistingOnChange) in documents)
        {
            plans.Add(PlanSingle(
                document ?? throw new ArgumentException("Handover document list contains null.", nameof(documents)),
                stationUuid,
                modelId,
                transform,
                targetLevels,
                bindings,
                Resolve,
                updateExistingOnChange,
                frame));
        }

        return ApplyDeletionCascade(plans, bindings, Resolve, allowPlannedDeletions, hasEstablishedStreamIdentity, allowBlockedDeletionPreview);
    }

    private static ProjectedHandoverV2Plan PlanSingle(
        ProjectedHandoverV2Document document,
        string? stationUuid,
        string? modelId,
        ProjectedHandoverTransform transform,
        IReadOnlyList<ProjectedV2TargetLevel> targetLevels,
        KanizuSyncBindingStorePayload bindings,
        Func<string, LiveRevitElementDescriptor?> resolveLiveElementByUniqueId,
        bool updateExistingOnChange,
        HandoverFrameRevision? frame)
    {
        if (transform is null)
        {
            throw new ArgumentNullException(nameof(transform));
        }

        if (targetLevels is null)
        {
            throw new ArgumentNullException(nameof(targetLevels));
        }

        if (transform.ProjectEpsg > 0 && transform.ProjectEpsg != (int)document.Frame.Epsg)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-EPSG-MISMATCH",
                $"Handover '{document.Schema}' uses EPSG:{document.Frame.Epsg}, which does not match active transform EPSG:{transform.ProjectEpsg}.");
        }

        string normStation = KanizuSyncBindingStorePayload.NormalizeScopeToken(stationUuid);
        string normModel = KanizuSyncBindingStorePayload.NormalizeScopeToken(modelId);
        string expectedOwnerApp = OwnerApplicationIdForSchema(document.Schema);

        List<string> warnings = new();
        Dictionary<string, ProjectedV2TargetLevel> resolvedLevelsByLabel = new(StringComparer.OrdinalIgnoreCase);

        // Pass 1: Resolve all steward:"revit" level elements first so every dependent element uses the exact matched level.
        foreach (ProjectedLevelElement levelEl in document.Levels)
        {
            KanizuSyncBindingEntry? existingLevelBinding = bindings.FindBinding(normStation, normModel, levelEl.SyncKey);
            ProjectedV2TargetLevel matched = ResolveTargetLevelForLevelElement(
                levelEl,
                existingLevelBinding,
                targetLevels,
                transform);
            resolvedLevelsByLabel[levelEl.Level] = matched;
        }

        // First pass: plan every element individually.
        List<PlannedProjectedV2Element> planned = new(document.Elements.Count);
        Dictionary<string, ProjectedV2ElementAction> wallActionsByKey = new(StringComparer.Ordinal);

        // Order shell elements: level -> slab -> wall -> opening -> gate -> locker -> track -> tactile
        // Order vertical elements: assembly -> escalator -> shaft -> void
        IEnumerable<ProjectedHandoverElement> orderedElements = document.Elements
            .OrderBy(e => ExecutionOrder(e.Kind))
            .ThenBy(e => e.SyncKey, StringComparer.Ordinal);

        foreach (ProjectedHandoverElement element in orderedElements)
        {
            KanizuSyncBindingEntry? existing = bindings.FindBinding(normStation, normModel, element.SyncKey);

            if (element is ProjectedLevelElement levelEl)
            {
                ProjectedV2TargetLevel matched = resolvedLevelsByLabel[levelEl.Level];
                List<string> changed = ComputeChangedFacets(existing, element.Sync.Hashes);
                planned.Add(new PlannedProjectedV2Element(
                    element,
                    ProjectedV2ElementAction.AdoptLevel,
                    matched,
                    matched.UniqueId,
                    Array.Empty<string>(),
                    Array.AsReadOnly(changed.ToArray())));
                continue;
            }

            ProjectedV2TargetLevel targetLevel = ResolveTargetLevelByLabel(
                element.Level,
                resolvedLevelsByLabel,
                targetLevels,
                $"{element.Kind} '{element.SyncKey}'");

            // Resolve optional upper target level for escalators / assemblies when present.
            ProjectedV2TargetLevel? upperLevel = null;
            if (element is ProjectedEscalatorElement esc && !string.IsNullOrWhiteSpace(esc.UpperLevel))
            {
                upperLevel = ResolveTargetLevelByLabel(
                    esc.UpperLevel,
                    resolvedLevelsByLabel,
                    targetLevels,
                    $"escalator '{esc.SyncKey}' upper_level");
            }
            else if (element is ProjectedAssemblyElement asm)
            {
                upperLevel = TryResolveAssemblyUpperLevel(asm, targetLevel, targetLevels);
            }

            (ProjectedV2ElementAction action, string? existingUid, IReadOnlyList<string> prevToDelete, IReadOnlyList<string> changedFacets) =
                DecideElementAction(
                    element,
                    existing,
                    targetLevel,
                    upperLevel,
                    document.Schema,
                    expectedOwnerApp,
                    resolveLiveElementByUniqueId,
                    updateExistingOnChange,
                    frame);

            // Hosted opening whose host wall is being recreated/updated must also be recreated to stay hosted.
            if (element is ProjectedOpeningElement opening
                && !opening.Freestanding
                && action == ProjectedV2ElementAction.SkipExisting
                && wallActionsByKey.TryGetValue(opening.HostWallKey, out ProjectedV2ElementAction hostAction)
                && (hostAction == ProjectedV2ElementAction.Update || hostAction == ProjectedV2ElementAction.Create))
            {
                List<string> deleteUids = new();
                if (existing is not null)
                {
                    foreach (string uid in existing.GetAllBoundUniqueIds())
                    {
                        if (resolveLiveElementByUniqueId(uid) is not null)
                        {
                            deleteUids.Add(uid);
                        }
                    }
                }

                action = ProjectedV2ElementAction.Update;
                prevToDelete = Array.AsReadOnly(deleteUids.ToArray());
                List<string> cascadeChanged = new(changedFacets);
                if (!cascadeChanged.Contains("host", StringComparer.Ordinal))
                {
                    cascadeChanged.Add("host");
                }

                changedFacets = Array.AsReadOnly(cascadeChanged.ToArray());
            }

            if (element is ProjectedWallElement)
            {
                wallActionsByKey[element.SyncKey] = action;
            }

            planned.Add(new PlannedProjectedV2Element(
                element,
                action,
                targetLevel,
                existingUid,
                prevToDelete,
                changedFacets,
                upperLevel?.UniqueId,
                upperLevel?.ElementId,
                upperLevel?.ProjectElevationFeet));
        }

        if (document.Suppressed.Count > 0)
            warnings.Add($"Handover '{document.Schema}' preserves {document.Suppressed.Count} suppressed key(s).");

        return new ProjectedHandoverV2Plan(
            document,
            normStation,
            normModel,
            transform,
            Array.AsReadOnly(planned.ToArray()),
            document.Suppressed,
            Array.Empty<string>(),
            Array.AsReadOnly(warnings.ToArray()),
            frame?.Current);
    }

    /// <summary>
    /// Predicts the Revit levels bootstrap step 3 will leave in the document, so v2 planning and ownership
    /// checks can run before any transaction. A level step 3 has yet to create gets the placeholder
    /// <c>UniqueId</c> <see cref="PendingLevelUniqueIdPrefix"/> + manifest level id and a negative element id.
    /// </summary>
    public static IReadOnlyList<ProjectedV2TargetLevel> PredictTargetLevels(
        IReadOnlyList<BootstrapLevelSyncItem> plannedLevels,
        IReadOnlyList<ExistingBootstrapLevelSnapshot> existingLevels)
    {
        if (plannedLevels is null)
        {
            throw new ArgumentNullException(nameof(plannedLevels));
        }

        List<ProjectedV2TargetLevel> predicted = new();
        HashSet<long> claimed = new();
        long pendingId = -1;
        foreach (BootstrapLevelSyncItem item in plannedLevels)
        {
            bool reuse = item.Action == BootstrapLevelAction.ReuseExistingLevel && !string.IsNullOrWhiteSpace(item.MatchedLevelUniqueId);
            ExistingBootstrapLevelSnapshot? existing = reuse
                ? existingLevels?.FirstOrDefault(e => e.ElementId == item.MatchedLevelElementId)
                : null;
            if (existing is not null)
            {
                claimed.Add(existing.ElementId);
            }

            predicted.Add(new ProjectedV2TargetLevel(
                elementId: reuse ? item.MatchedLevelElementId ?? pendingId-- : pendingId--,
                uniqueId: reuse ? item.MatchedLevelUniqueId!.Trim() : PendingLevelUniqueIdPrefix + item.LevelId.Trim(),
                name: existing?.Name ?? item.Name,
                projectElevationFeet: item.InternalElevationMeters * ProjectedHandoverTransform.MetersToFeet,
                gisLevelId: item.LevelId,
                gisShortName: item.Name,
                gisOrdinal: item.Ordinal,
                handoverLabels: item.HandoverLabels));
        }

        foreach (ExistingBootstrapLevelSnapshot existing in existingLevels ?? Array.Empty<ExistingBootstrapLevelSnapshot>())
        {
            if (claimed.Contains(existing.ElementId))
            {
                continue;
            }

            predicted.Add(new ProjectedV2TargetLevel(
                existing.ElementId,
                existing.UniqueId ?? string.Empty,
                existing.Name,
                existing.InternalElevationMeters * ProjectedHandoverTransform.MetersToFeet,
                existing.GisLevelId,
                existing.GisShortName,
                existing.GisOrdinal));
        }

        return predicted.OrderBy(l => l.ProjectElevationFeet).ToList();
    }

    /// <summary>
    /// Transform the bootstrap coordinate plan will establish: projected EPSG plus the vertical datum step 2
    /// leaves at the survey point. Planning reads only these two parts of the transform.
    /// </summary>
    public static ProjectedHandoverTransform PredictTransform(BootstrapCoordinateSetupPlan coordinatePlan)
    {
        if (coordinatePlan is null)
        {
            throw new ArgumentNullException(nameof(coordinatePlan));
        }

        return new ProjectedHandoverTransform(new VerticalImportReferenceFrame
        {
            ProjectEpsg = coordinatePlan.ProjectEpsg,
            AnchorEastingMeters = coordinatePlan.EastingMeters,
            AnchorNorthingMeters = coordinatePlan.NorthingMeters,
            AnchorElevationMeters = coordinatePlan.SurveyPointSharedElevationMeters,
            AnchorZFeet = coordinatePlan.SurveyPointInternalElevationMeters * ProjectedHandoverTransform.MetersToFeet,
        });
    }

    /// <summary>
    /// Fails when the plan computed against the live document after level sync differs from the plan
    /// preflight verified: a different action or a different deletion set for any key.
    /// </summary>
    public static void EnsureNoPlanDrift(
        IReadOnlyList<ProjectedHandoverV2Plan> preflightPlans,
        IReadOnlyList<ProjectedHandoverV2Plan> runtimePlans)
    {
        EnsureMatchesReviewedFingerprint(ComputePlanFingerprint(preflightPlans), runtimePlans);
    }

    /// <summary>
    /// Follows every planned deletion to the elements Revit deletes with it and makes each of them an
    /// explicit part of the plan, or fails preflight when that would delete something this sync does not own
    /// or does not deliver.
    /// </summary>
    private static IReadOnlyList<ProjectedHandoverV2Plan> ApplyDeletionCascade(
        List<ProjectedHandoverV2Plan> plans,
        KanizuSyncBindingStorePayload bindings,
        Func<string, LiveRevitElementDescriptor?> resolveLiveElementByUniqueId,
        bool allowPlannedDeletions, bool hasEstablishedStreamIdentity, bool allowBlockedDeletionPreview)
    {
        string normStation = plans[0].StationUuid;
        string normModel = plans[0].ModelId;

        // Revit UniqueIds belong to the document. A binding can claim the same
        // element even if it is outside the station or model being synchronized.
        Dictionary<string, KanizuSyncBindingEntry> outsideClaims = new(StringComparer.Ordinal);
        Dictionary<string, HashSet<string>> ownerKeysByUid = new(StringComparer.Ordinal);
        Dictionary<string, KanizuSyncBindingEntry> bindingByKey = new(StringComparer.Ordinal);
        HashSet<string> ambiguousKeys = new(StringComparer.Ordinal);
        foreach (KanizuSyncBindingEntry binding in bindings.Bindings)
        {
            if (!string.Equals(KanizuSyncBindingStorePayload.NormalizeScopeToken(binding.StationUuid), normStation, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(KanizuSyncBindingStorePayload.NormalizeScopeToken(binding.ModelId), normModel, StringComparison.OrdinalIgnoreCase))
            {
                foreach (string uid in binding.GetAllBoundUniqueIds())
                {
                    outsideClaims[uid] = binding;
                }

                continue;
            }

            string key = (binding.SyncKey ?? string.Empty).Trim();
            // RemoveBinding is scoped by station, model and key, even across schema records.
            if (bindingByKey.ContainsKey(key)) ambiguousKeys.Add(key);
            bindingByKey[key] = binding;
            foreach (string uid in binding.GetAllBoundUniqueIds())
            {
                if (!ownerKeysByUid.TryGetValue(uid, out HashSet<string>? owners))
                {
                    ownerKeysByUid[uid] = owners = new HashSet<string>(StringComparer.Ordinal);
                }

                owners.Add(key);
            }
        }

        List<PlannedProjectedV2Element>[] elements = plans.Select(p => p.Elements.ToList()).ToArray();
        Dictionary<string, (int Plan, int Index)> incoming = new(StringComparer.Ordinal);
        for (int p = 0; p < elements.Length; p++)
        {
            for (int i = 0; i < elements[p].Count; i++)
            {
                incoming[elements[p][i].SyncKey] = (p, i);
            }
        }

        List<PlannedProjectedV2Deletion> eligible = new();
        List<PreservedOmittedV2Element> kept = new();
        foreach (var plan in plans)
            EvaluateOmissions(plan, bindings, hasEstablishedStreamIdentity, resolveLiveElementByUniqueId,
                outsideClaims, ownerKeysByUid, ambiguousKeys, eligible, kept);
        PruneDependentHosts(eligible, kept, resolveLiveElementByUniqueId, ownerKeysByUid, incoming.ContainsKey);
        var eligibleByUid = eligible.SelectMany(e => e.RevitUniqueIdsToDelete.Select(uid => (uid, e)))
            .ToDictionary(pair => pair.uid, pair => pair.e, StringComparer.Ordinal);
        var blocked = plans.Select(_ => new List<BlockedUpdateCascadeDependency>()).ToArray();
        bool changed = true;
        while (changed)
        {
            changed = false;
            HashSet<string> deleting = new(
                elements.SelectMany(list => list).SelectMany(e => e.PreviousUniqueIdsToDelete),
                StringComparer.Ordinal);
            if (allowPlannedDeletions) deleting.UnionWith(eligibleByUid.Keys);
            foreach (var list in blocked) list.Clear();
            foreach (PlannedProjectedV2Element host in elements.SelectMany(list => list).ToList())
            {
                foreach (string hostUid in host.PreviousUniqueIdsToDelete)
                {
                    LiveRevitElementDescriptor? live = resolveLiveElementByUniqueId(hostUid);
                    if (live is null)
                    {
                        continue;
                    }

                    foreach (string dependentUid in live.DependentUniqueIds)
                    {
                        if (deleting.Contains(dependentUid))
                        {
                            continue;
                        }

                        if (!ownerKeysByUid.TryGetValue(dependentUid, out HashSet<string>? dependentOwners))
                        {
                            throw new KanizuBootstrapPreflightException(
                                "BS-SYNC-CASCADE-UNOWNED",
                                $"Replacing {host.Kind} '{host.SyncKey}' would make Revit delete element '{dependentUid}', which no Kanizu sync binding owns.");
                        }

                        if (dependentOwners.Count != 1)
                        {
                            throw new KanizuBootstrapPreflightException(
                                "BS-SYNC-CROSS-BINDING",
                                $"Replacing {host.Kind} '{host.SyncKey}' would delete dependent '{dependentUid}' claimed by multiple bindings: {string.Join(", ", dependentOwners.OrderBy(o => o, StringComparer.Ordinal))}.");
                        }

                        string ownerKey = dependentOwners.Single();
                        if (!incoming.TryGetValue(ownerKey, out (int Plan, int Index) slot))
                        {
                            if (!allowPlannedDeletions && allowBlockedDeletionPreview && eligibleByUid.TryGetValue(dependentUid, out var omission))
                            {
                                blocked[incoming[host.SyncKey].Plan].Add(new BlockedUpdateCascadeDependency(
                                    host.SyncKey, host.Kind, ownerKey, omission.Kind, dependentUid));
                                continue;
                            }

                            throw new KanizuBootstrapPreflightException(
                                "BS-SYNC-CASCADE-SCOPE",
                                $"Replacing {host.Kind} '{host.SyncKey}' would make Revit delete element '{dependentUid}' of '{ownerKey}', which this handover does not deliver (omitted, suppressed, or out of scope). Deliver '{ownerKey}' in the same sync or keep its host unchanged.");
                        }

                        PlannedProjectedV2Element dependent = elements[slot.Plan][slot.Index];
                        if (dependent.Action != ProjectedV2ElementAction.SkipExisting)
                        {
                            throw new KanizuBootstrapPreflightException(
                                "BS-SYNC-CASCADE-SCOPE",
                                $"Replacing {host.Kind} '{host.SyncKey}' would make Revit delete element '{dependentUid}' of {dependent.Kind} '{ownerKey}', whose planned action '{dependent.Action}' does not replace it.");
                        }

                        elements[slot.Plan][slot.Index] = RebuildForHostReplacement(dependent, bindingByKey[ownerKey], resolveLiveElementByUniqueId);
                        deleting.UnionWith(elements[slot.Plan][slot.Index].PreviousUniqueIdsToDelete);
                        changed = true;
                    }
                }

                if (changed)
                {
                    break;
                }
            }
        }

        // Validate the final deletion set. Replacing a host can promote an unchanged
        // dependent and bring all of that binding's other element IDs into the plan.
        foreach (PlannedProjectedV2Element element in elements.SelectMany(list => list))
        {
            foreach (string uid in element.PreviousUniqueIdsToDelete)
            {
                if (outsideClaims.TryGetValue(uid, out KanizuSyncBindingEntry? claim))
                {
                    throw new KanizuBootstrapPreflightException(
                        "BS-SYNC-CROSS-BINDING",
                        $"Replacing {element.Kind} '{element.SyncKey}' would delete element '{uid}' also claimed by '{claim.SyncKey}' in station '{claim.StationUuid}', model '{claim.ModelId}'.");
                }

                if (ownerKeysByUid.TryGetValue(uid, out HashSet<string>? owners)
                    && owners.Any(o => !string.Equals(o, element.SyncKey, StringComparison.Ordinal)))
                {
                    throw new KanizuBootstrapPreflightException(
                        "BS-SYNC-CROSS-BINDING",
                        $"Replacing {element.Kind} '{element.SyncKey}' would delete element '{uid}', which is also bound to '{string.Join("', '", owners.Where(o => !string.Equals(o, element.SyncKey, StringComparison.Ordinal)).OrderBy(o => o, StringComparer.Ordinal))}'.");
                }
            }
        }

        return plans
            .Select((plan, p) => new ProjectedHandoverV2Plan(
                plan.Document,
                plan.StationUuid,
                plan.ModelId,
                plan.Transform,
                Array.AsReadOnly(elements[p].ToArray()),
                plan.SuppressedKeysNotDeleted,
                kept.Where(e => e.Schema == plan.Document.Schema).Select(e => e.SyncKey)
                    .Concat(eligible.Where(e => !allowPlannedDeletions && e.Schema == plan.Document.Schema).Select(e => e.SyncKey))
                    .OrderBy(k => k, StringComparer.Ordinal).ToArray(),
                plan.Warnings,
                plan.FrameRevision,
                allowPlannedDeletions,
                eligible.Where(e => e.Schema == plan.Document.Schema).ToArray(),
                kept.Where(e => e.Schema == plan.Document.Schema).OrderBy(e => e.SyncKey, StringComparer.Ordinal).ToArray(),
                blocked[p]))
            .ToList();
    }

    private static PlannedProjectedV2Element RebuildForHostReplacement(
        PlannedProjectedV2Element dependent,
        KanizuSyncBindingEntry binding,
        Func<string, LiveRevitElementDescriptor?> resolveLiveElementByUniqueId)
    {
        // Primary element first, so a host is deleted before the parts Revit removes with it.
        string[] liveUids = binding.GetAllBoundUniqueIds()
            .Where(uid => resolveLiveElementByUniqueId(uid) is not null)
            .ToArray();
        List<string> facets = new(dependent.ChangedFacets);
        if (!facets.Contains("host", StringComparer.Ordinal))
        {
            facets.Add("host");
        }

        return new PlannedProjectedV2Element(
            dependent.Source,
            ProjectedV2ElementAction.Update,
            dependent.TargetLevel,
            dependent.ExistingRevitUniqueId,
            Array.AsReadOnly(liveUids),
            Array.AsReadOnly(facets.ToArray()),
            dependent.UpperTargetLevelUniqueId,
            dependent.UpperTargetLevelElementId,
            dependent.UpperTargetLevelElevationFeet);
    }

    /// <summary>
    /// Validates that a live Revit element bound to a v2 sync key carries affirmative Kanizu ownership
    /// evidence matching <paramref name="expectedOwnerApp"/> and <paramref name="syncKey"/> (F12).
    /// </summary>
    public static bool IsOwnedByKanizuSync(
        LiveRevitElementDescriptor descriptor,
        string expectedOwnerApp,
        string syncKey,
        out string? failureReason)
    {
        failureReason = null;
        if (descriptor is null)
        {
            failureReason = "element descriptor is null";
            return false;
        }

        string? actualApp = descriptor.KanizuOwnerApplicationId?.Trim();
        string? actualKey = descriptor.KanizuOwnerLinkKey?.Trim();
        if (string.IsNullOrWhiteSpace(actualApp) || string.IsNullOrWhiteSpace(actualKey))
        {
            failureReason = $"element '{descriptor.UniqueId}' ({descriptor.ElementClass}) lacks a Kanizu ExtensibleStorage ownership stamp";
            return false;
        }

        if (!string.Equals(actualApp, expectedOwnerApp, StringComparison.Ordinal))
        {
            failureReason = $"element '{descriptor.UniqueId}' ownership application '{actualApp}' does not match expected '{expectedOwnerApp}'";
            return false;
        }

        // Exact syncKey match OR multi-host void opening key "<syncKey>::host:<floorId>".
        bool exactMatch = string.Equals(actualKey, syncKey, StringComparison.Ordinal);
        bool multiHostMatch = actualKey!.StartsWith(syncKey + ProjectedHandoverV2Contract.ReservedHostSeparator, StringComparison.Ordinal);
        if (!exactMatch && !multiHostMatch)
        {
            failureReason = $"element '{descriptor.UniqueId}' ownership key '{actualKey}' does not match sync.key '{syncKey}'";
            return false;
        }

        return true;
    }

    private static (ProjectedV2ElementAction Action, string? ExistingUid, IReadOnlyList<string> PrevToDelete, IReadOnlyList<string> ChangedFacets) DecideElementAction(
        ProjectedHandoverElement element,
        KanizuSyncBindingEntry? existing,
        ProjectedV2TargetLevel targetLevel,
        ProjectedV2TargetLevel? upperLevel,
        string schema,
        string expectedOwnerApp,
        Func<string, LiveRevitElementDescriptor?> resolveLiveElementByUniqueId,
        bool updateExistingOnChange,
        HandoverFrameRevision? frame)
    {
        if (existing is null)
        {
            return (ProjectedV2ElementAction.Create, null, Array.Empty<string>(), Array.AsReadOnly(element.Sync.Hashes.Keys.ToArray()));
        }

        // A binding written for another kind or schema owns another element, even when an old mapping left its
        // kind unrecorded (then the key prefix names it). Replacing it would delete that element.
        string boundKind = string.IsNullOrWhiteSpace(existing.Kind)
            ? ProjectedHandoverV2Contract.KeyKind(existing.SyncKey) ?? string.Empty
            : existing.Kind.Trim();
        string boundSchema = (existing.Schema ?? string.Empty).Trim();
        if (!string.Equals(boundKind, element.Kind, StringComparison.Ordinal)
            || (boundSchema.Length > 0 && !string.Equals(boundSchema, schema, StringComparison.Ordinal)))
        {
            throw new KanizuBootstrapPreflightException(
                "BS-SYNC-KIND-MISMATCH",
                $"Refusing to reuse or modify {element.Kind} '{element.SyncKey}': its binding belongs to {(boundKind.Length == 0 ? "an unknown kind" : boundKind)} in schema '{(boundSchema.Length == 0 ? "(unrecorded)" : boundSchema)}'.");
        }

        // Every bound UniqueId, including assembly runs, landings, and railings, must still exist and carry
        // this sync's ownership stamp; a missing child forces a rebuild instead of a skip.
        IReadOnlyList<string> boundUids = existing.GetAllBoundUniqueIds();
        if (boundUids.Count == 0)
        {
            return (ProjectedV2ElementAction.Create, null, Array.Empty<string>(), Array.AsReadOnly(element.Sync.Hashes.Keys.ToArray()));
        }

        List<string> liveUids = new(boundUids.Count);
        bool anyMissing = false;

        foreach (string uid in boundUids)
        {
            LiveRevitElementDescriptor? live = resolveLiveElementByUniqueId(uid);
            if (live is null)
            {
                anyMissing = true;
                continue;
            }

            if (!IsOwnedByKanizuSync(live, expectedOwnerApp, element.SyncKey, out string? ownershipError))
            {
                throw new KanizuBootstrapPreflightException(
                    "BS-SYNC-OWNERSHIP",
                    $"Refusing to reuse or modify {element.Kind} '{element.SyncKey}': {ownershipError}.");
            }

            liveUids.Add(uid);
        }

        // If every linked element was manually deleted from Revit, recreate cleanly.
        if (liveUids.Count == 0)
        {
            return (ProjectedV2ElementAction.Create, null, Array.Empty<string>(), Array.AsReadOnly(element.Sync.Hashes.Keys.ToArray()));
        }

        // If a multi-element binding (e.g. multi-host void) lost one of its elements, recreate all cleanly.
        if (anyMissing)
        {
            return (
                ProjectedV2ElementAction.Update,
                liveUids[0],
                Array.AsReadOnly(liveUids.ToArray()),
                Array.AsReadOnly(new[] { "missing-part" }));
        }

        List<string> changedFacets = ComputeChangedFacets(existing, element.Sync.Hashes);
        AppendLevelIdentityChanges(changedFacets, existing, targetLevel, upperLevel);
        if (frame is not null && !string.Equals(frame.RevisionOf(existing), frame.Current, StringComparison.Ordinal))
        {
            changedFacets.Add("frame");
        }

        if (changedFacets.Count == 0)
        {
            return (ProjectedV2ElementAction.SkipExisting, liveUids[0], Array.Empty<string>(), Array.Empty<string>());
        }

        if (!updateExistingOnChange)
        {
            return (ProjectedV2ElementAction.SkipExisting, liveUids[0], Array.Empty<string>(), Array.AsReadOnly(changedFacets.ToArray()));
        }

        return (
            ProjectedV2ElementAction.Update,
            liveUids[0],
            Array.AsReadOnly(liveUids.ToArray()),
            Array.AsReadOnly(changedFacets.ToArray()));
    }

    /// <summary>
    /// Facet hashes omit the element's level label, so a level-only move is detected by comparing the
    /// resolved level identity with the identity recorded in the binding.
    /// </summary>
    private static void AppendLevelIdentityChanges(
        List<string> changedFacets,
        KanizuSyncBindingEntry existing,
        ProjectedV2TargetLevel targetLevel,
        ProjectedV2TargetLevel? upperLevel)
    {
        if (!string.Equals((existing.LevelUniqueId ?? string.Empty).Trim(), targetLevel.UniqueId.Trim(), StringComparison.Ordinal))
        {
            changedFacets.Add("level");
        }

        string upperUid = upperLevel?.UniqueId.Trim() ?? string.Empty;
        if (!string.Equals((existing.UpperLevelUniqueId ?? string.Empty).Trim(), upperUid, StringComparison.Ordinal))
        {
            changedFacets.Add("upper_level");
        }
    }

    private static List<string> ComputeChangedFacets(
        KanizuSyncBindingEntry? existing,
        IReadOnlyDictionary<string, string> incomingHashes)
    {
        if (existing?.FacetHashes is null)
        {
            return incomingHashes.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
        }

        List<string> changed = new();
        HashSet<string> allKeys = new(incomingHashes.Keys, StringComparer.Ordinal);
        foreach (string k in existing.FacetHashes.Keys)
        {
            allKeys.Add(k);
        }

        foreach (string facet in allKeys.OrderBy(k => k, StringComparer.Ordinal))
        {
            bool hasIn = incomingHashes.TryGetValue(facet, out string? inHash);
            bool hasEx = existing.FacetHashes.TryGetValue(facet, out string? exHash);
            if (!hasIn || !hasEx || !string.Equals(inHash, exHash, StringComparison.Ordinal))
            {
                changed.Add(facet);
            }
        }

        return changed;
    }

    private static ProjectedV2TargetLevel ResolveTargetLevelForLevelElement(
        ProjectedLevelElement levelEl,
        KanizuSyncBindingEntry? existingBinding,
        IReadOnlyList<ProjectedV2TargetLevel> targetLevels,
        ProjectedHandoverTransform transform)
    {
        // 1. sync.adopts (exact Revit Level.UniqueId)
        if (!string.IsNullOrWhiteSpace(levelEl.Sync.Adopts))
        {
            string adoptUid = levelEl.Sync.Adopts!.Trim();
            List<ProjectedV2TargetLevel> byAdopt = targetLevels
                .Where(l => string.Equals(l.UniqueId.Trim(), adoptUid, StringComparison.Ordinal))
                .ToList();
            if (byAdopt.Count == 1)
            {
                return byAdopt[0];
            }

            throw new KanizuBootstrapPreflightException(
                "BS-LVL-ADOPTS-MISSING",
                $"Level '{levelEl.Level}' ({levelEl.SyncKey}) declares sync.adopts='{adoptUid}', which matched {byAdopt.Count} Revit level(s).");
        }

        // 2. Persisted v2 binding
        if (existingBinding is not null && !string.IsNullOrWhiteSpace(existingBinding.RevitUniqueId))
        {
            string boundUid = existingBinding.RevitUniqueId.Trim();
            ProjectedV2TargetLevel? byBound = targetLevels.FirstOrDefault(l =>
                string.Equals(l.UniqueId.Trim(), boundUid, StringComparison.Ordinal));
            if (byBound is not null)
            {
                return byBound;
            }
        }

        // 3. Handover labels / GIS level_id / exact name
        ProjectedV2TargetLevel? byLabel = TryResolveLevelByMetadataOrName(levelEl.Level, targetLevels, $"level '{levelEl.SyncKey}'");
        if (byLabel is not null)
        {
            return byLabel;
        }

        // 4. Unique elevation within 10 mm
        double expectedLocalFeet = transform.ToLocalElevationFeet(levelEl.ElevationMeters);
        double tolFeet = LevelElevationMatchToleranceMeters * ProjectedHandoverTransform.MetersToFeet;
        List<ProjectedV2TargetLevel> byElev = targetLevels
            .Where(l => Math.Abs(l.ProjectElevationFeet - expectedLocalFeet) <= tolFeet)
            .ToList();
        if (byElev.Count == 1)
        {
            return byElev[0];
        }

        throw new KanizuBootstrapPreflightException(
            "BS-HO-LEVEL-UNRESOLVED",
            $"Could not unambiguously resolve v2 level '{levelEl.Level}' ({levelEl.SyncKey}, elev={levelEl.ElevationMeters.ToString(CultureInfo.InvariantCulture)} m) to a Revit Level.");
    }

    private static ProjectedV2TargetLevel ResolveTargetLevelByLabel(
        string label,
        Dictionary<string, ProjectedV2TargetLevel> resolvedLevelsByLabel,
        IReadOnlyList<ProjectedV2TargetLevel> targetLevels,
        string ownerDesc)
    {
        string trimmed = (label ?? string.Empty).Trim();
        if (resolvedLevelsByLabel.TryGetValue(trimmed, out ProjectedV2TargetLevel? cached))
        {
            return cached;
        }

        ProjectedV2TargetLevel? matched = TryResolveLevelByMetadataOrName(trimmed, targetLevels, ownerDesc);
        if (matched is not null)
        {
            resolvedLevelsByLabel[trimmed] = matched;
            return matched;
        }

        throw new KanizuBootstrapPreflightException(
            "BS-HO-LEVEL-UNRESOLVED",
            $"Handover element {ownerDesc} references level '{label}', which could not be resolved to any Revit Level.");
    }

    private static ProjectedV2TargetLevel? TryResolveLevelByMetadataOrName(
        string label,
        IReadOnlyList<ProjectedV2TargetLevel> targetLevels,
        string ownerDesc)
    {
        // Priority A: Explicit manifest handoverLabels
        List<ProjectedV2TargetLevel> byHandoverLabel = targetLevels
            .Where(l => l.HandoverLabels.Any(hl => string.Equals(hl.Trim(), label, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (byHandoverLabel.Count == 1)
        {
            return byHandoverLabel[0];
        }

        if (byHandoverLabel.Count > 1)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-LEVEL-AMBIGUOUS",
                $"Handover {ownerDesc} level '{label}' ambiguously matches {byHandoverLabel.Count} levels by handoverLabels.");
        }

        // Priority B: GIS level_id (exact or "level:<label>")
        string prefixed = label.StartsWith("level:", StringComparison.OrdinalIgnoreCase) ? label : "level:" + label;
        List<ProjectedV2TargetLevel> byGisId = targetLevels
            .Where(l => !string.IsNullOrWhiteSpace(l.GisLevelId)
                && (string.Equals(l.GisLevelId!.Trim(), label, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(l.GisLevelId!.Trim(), prefixed, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (byGisId.Count == 1)
        {
            return byGisId[0];
        }

        if (byGisId.Count > 1)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-LEVEL-AMBIGUOUS",
                $"Handover {ownerDesc} level '{label}' ambiguously matches {byGisId.Count} levels by GIS level_id.");
        }

        // Priority C: Exact GIS short_name or Revit Level.Name
        List<ProjectedV2TargetLevel> byName = targetLevels
            .Where(l => string.Equals(l.Name.Trim(), label, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(l.GisShortName)
                    && string.Equals(l.GisShortName!.Trim(), label, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (byName.Count == 1)
        {
            return byName[0];
        }

        if (byName.Count > 1)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-LEVEL-AMBIGUOUS",
                $"Handover {ownerDesc} level '{label}' ambiguously matches {byName.Count} levels by name.");
        }

        return null;
    }

    private static ProjectedV2TargetLevel? TryResolveAssemblyUpperLevel(
        ProjectedHandoverElement assemblyElement,
        ProjectedV2TargetLevel baseLevel,
        IReadOnlyList<ProjectedV2TargetLevel> targetLevels)
    {
        ProjectedAssemblyElement assembly = (ProjectedAssemblyElement)assemblyElement;
        List<ProjectedV2TargetLevel> ordinalLevels = targetLevels.Where(l => l.GisOrdinal.HasValue).ToList();
        IReadOnlyList<string> endpointErrors = ProjectedHandoverV2BuildRules.CheckFloorEndpoints(
            assembly,
            baseLevel.ProjectElevationMeters,
            ordinalLevels.Select(l => (l.GisOrdinal!.Value, l.ProjectElevationMeters)).ToList());
        if (endpointErrors.Count > 0)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-HO-ASSEMBLY-LEVEL-UNRESOLVED",
                string.Join(" ", endpointErrors));
        }

        double maxH = double.NegativeInfinity;
        (int Ordinal, double Height)? topFloorEndpoint = null;
        foreach (ProjectedAssemblyFlight flight in assembly.Flights.Values)
        {
            maxH = Math.Max(maxH, Math.Max(flight.Start.HeightAboveLevelMeters, flight.End.HeightAboveLevelMeters));
            foreach ((AssemblyFlightEndpoint endpoint, double height) in new[]
            {
                (flight.From, flight.Start.HeightAboveLevelMeters),
                (flight.To, flight.End.HeightAboveLevelMeters),
            })
            {
                if (endpoint.Kind == AssemblyEndpointKind.FloorOrdinal && endpoint.FloorOrdinal.HasValue
                    && (!topFloorEndpoint.HasValue || height > topFloorEndpoint.Value.Height))
                {
                    topFloorEndpoint = (endpoint.FloorOrdinal.Value, height);
                }
            }
        }

        // The highest floor endpoint names the top level; its height was checked against that level above.
        if (topFloorEndpoint.HasValue)
        {
            ProjectedV2TargetLevel top = ordinalLevels.Single(l => l.GisOrdinal!.Value == topFloorEndpoint.Value.Ordinal);
            if (top.ElementId != baseLevel.ElementId
                && Math.Abs(top.ProjectElevationMeters - baseLevel.ProjectElevationMeters) > ProjectedHandoverV2BuildRules.AssemblyFloorEndpointToleranceMeters)
            {
                return top;
            }
        }

        // No floor endpoint leaves the base floor: a deck or landing top may still sit on a level.
        if (!double.IsInfinity(maxH) && maxH > 0.05d)
        {
            double targetZFeet = baseLevel.ProjectElevationFeet + (maxH * ProjectedHandoverTransform.MetersToFeet);
            ProjectedV2TargetLevel? nearest = targetLevels
                .Where(l => l.ElementId != baseLevel.ElementId && l.ProjectElevationFeet > baseLevel.ProjectElevationFeet)
                .OrderBy(l => Math.Abs(l.ProjectElevationFeet - targetZFeet))
                .FirstOrDefault();
            if (nearest is not null && Math.Abs(nearest.ProjectElevationFeet - targetZFeet) <= 0.15d * ProjectedHandoverTransform.MetersToFeet)
            {
                return nearest;
            }
        }

        return null;
    }

    private static int ExecutionOrder(string kind) => kind switch
    {
        "level" => 0,
        "slab" => 1,
        "wall" => 2,
        "opening" => 3,
        "gate" => 4,
        "locker" => 5,
        "track" => 6,
        "tactile" => 7,
        "assembly" => 10,
        "escalator" => 11,
        "shaft" => 12,
        "void" => 13,
        _ => 99,
    };
}
