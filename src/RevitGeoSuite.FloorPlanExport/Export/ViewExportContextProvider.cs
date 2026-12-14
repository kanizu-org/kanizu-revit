using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using RevitGeoSuite.FloorPlanExport.Core.Geometry;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.FloorPlanExport.Extractors;
using RevitGeoSuite.RevitInterop.Storage;

namespace RevitGeoSuite.FloorPlanExport.Export;

public sealed class ViewExportContextProvider
{
    private const double MinUsefulClipExtentFeet = 3.28d; // 1 m
    private const double FeetToMeters = 0.3048d;

    private readonly Document _document;

    public ViewExportContextProvider(Document document)
    {
        _document = document ?? throw new ArgumentNullException(nameof(document));
    }

    public IReadOnlyList<ViewExportContext> BuildContexts(
        IReadOnlyList<ViewPlan> selectedViews,
        ZoneCatalog zoneCatalog,
        IReadOnlyDictionary<string, string>? familyCategoryOverrides = null,
        IReadOnlyList<string>? acceptedOpeningFamilies = null,
        LinkExportOptions? linkExportOptions = null,
        Temp3DViewScope? threeDViewScope = null,
        ICollection<LinkCoverageProblem>? linkReadFailures = null,
        Temp3DViewScope? verticalFallbackThreeDViewScope = null,
        CancellationToken cancellationToken = default)
    {
        ViewExportContextBatchBuilder batch = BeginBuildContexts(
            selectedViews,
            zoneCatalog,
            familyCategoryOverrides,
            acceptedOpeningFamilies,
            linkExportOptions,
            threeDViewScope,
            linkReadFailures,
            verticalFallbackThreeDViewScope,
            cancellationToken);
        while (batch.HasMoreViews)
        {
            cancellationToken.ThrowIfCancellationRequested();
            batch.BuildNext(cancellationToken);
        }

        return batch.Contexts;
    }

    internal ViewExportContextBatchBuilder BeginBuildContexts(
        IReadOnlyList<ViewPlan> selectedViews,
        ZoneCatalog zoneCatalog,
        IReadOnlyDictionary<string, string>? familyCategoryOverrides = null,
        IReadOnlyList<string>? acceptedOpeningFamilies = null,
        LinkExportOptions? linkExportOptions = null,
        Temp3DViewScope? threeDViewScope = null,
        ICollection<LinkCoverageProblem>? linkReadFailures = null,
        Temp3DViewScope? verticalFallbackThreeDViewScope = null,
        CancellationToken cancellationToken = default)
    {
        if (selectedViews is null)
        {
            throw new ArgumentNullException(nameof(selectedViews));
        }

        if (zoneCatalog is null)
        {
            throw new ArgumentNullException(nameof(zoneCatalog));
        }

        cancellationToken.ThrowIfCancellationRequested();

        bool includeLinks = linkExportOptions?.IncludeLinkedModels == true &&
                            (linkExportOptions.SelectedLinkInstanceIds?.Count ?? 0) > 0;
        IReadOnlyList<RevitLinkInstance> loadedLinkInstances = includeLinks
            ? GetLoadedLinkInstances()
            : Array.Empty<RevitLinkInstance>();
        HashSet<long> selectedLinkIds = includeLinks
            ? new HashSet<long>(linkExportOptions!.SelectedLinkInstanceIds ?? new List<long>())
            : new HashSet<long>();

        int? hostStandardVersion = GisStandardStateReader.ReadStandardVersion(_document);
        IReadOnlyDictionary<string, string> overrides = familyCategoryOverrides ??
            new Dictionary<string, string>(StringComparer.Ordinal);

        // Pre-index document-wide stairs, moving-circulation instances, and slab/shaft openings
        // ONCE per document outside the view loop to avoid O(V * N) scans across multi-floor exports.
        DocumentVerticalIndex hostVerticalIndex = BuildDocumentVerticalIndex(_document, zoneCatalog, overrides);
        Dictionary<long, DocumentVerticalIndex> linkedVerticalIndices = new();
        if (includeLinks && selectedLinkIds.Count > 0)
        {
            foreach (RevitLinkInstance linkInstance in loadedLinkInstances)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!selectedLinkIds.Contains(linkInstance.Id.Value))
                {
                    continue;
                }

                Document? linkedDocument = linkInstance.GetLinkDocument();
                if (linkedDocument == null || RevitShowcaseElementFilter.IsShowcaseDocument(linkedDocument))
                {
                    continue;
                }

                linkedVerticalIndices[linkInstance.Id.Value] = BuildDocumentVerticalIndex(linkedDocument, zoneCatalog, overrides);
            }
        }

        return new ViewExportContextBatchBuilder(
            selectedViews,
            candidate => BuildSingleContext(
                candidate,
                zoneCatalog,
                overrides,
                acceptedOpeningFamilies,
                linkExportOptions,
                threeDViewScope,
                linkReadFailures,
                verticalFallbackThreeDViewScope,
                loadedLinkInstances,
                selectedLinkIds,
                hostStandardVersion,
                hostVerticalIndex,
                linkedVerticalIndices));
    }

    private ViewExportContext? BuildSingleContext(
        ViewPlan? candidate,
        ZoneCatalog zoneCatalog,
        IReadOnlyDictionary<string, string> overrides,
        IReadOnlyList<string>? acceptedOpeningFamilies,
        LinkExportOptions? linkExportOptions,
        Temp3DViewScope? threeDViewScope,
        ICollection<LinkCoverageProblem>? linkReadFailures,
        Temp3DViewScope? verticalFallbackThreeDViewScope,
        IReadOnlyList<RevitLinkInstance> loadedLinkInstances,
        HashSet<long> selectedLinkIds,
        int? hostStandardVersion,
        DocumentVerticalIndex hostVerticalIndex,
        Dictionary<long, DocumentVerticalIndex> linkedVerticalIndices)
    {
        if (candidate == null)
        {
            return null;
        }

        ViewPlan view = candidate;
        Level? level = view.GenLevel;
        if (level == null)
        {
            return null;
        }

        ClipRegion2D? clipRegion = TryGetViewClipRegion(view);
        View3D? explicitGeometryView = threeDViewScope?.TryGetCreatedView(view);
        if (clipRegion == null && explicitGeometryView != null)
        {
            clipRegion = TryGetSectionBoxClipRegion(explicitGeometryView);
        }

        ViewVisibilityFilterState viewVisibility = ViewVisibilityFilterState.Create(_document, view);
        ViewPlan capturedView = view;
        Temp3DViewScope? fallbackScope = verticalFallbackThreeDViewScope ?? threeDViewScope;
        Func<View3D?>? verticalFallbackFactory = explicitGeometryView == null && fallbackScope != null
            ? () => fallbackScope.GetOrCreateView(capturedView)
            : null;

        List<FamilyInstance> openingInstances =
            CollectOpeningInstancesInView(view.Id, acceptedOpeningFamilies, clipRegion, hostStandardVersion);
        List<Room> collectedRooms = CollectRoomsInView(view.Id, clipRegion);
        IReadOnlyList<ExcludedRoomDiagnostic> excludedRooms =
            InspectExcludedHostRoomsForLevel(level, collectedRooms, clipRegion, hostVerticalIndex, viewVisibility);
        return new ViewExportContext(
            view,
            level,
            CollectFloorsInView(view.Id, clipRegion),
            CollectHostOpeningsForLevel(view, level, clipRegion, hostVerticalIndex, viewVisibility),
            collectedRooms,
            CollectStairsForLevel(view, level, clipRegion, hostVerticalIndex, viewVisibility),
            CollectFamilyUnitsForLevel(view, level, zoneCatalog, overrides, clipRegion, hostVerticalIndex, viewVisibility),
            openingInstances,
            CollectUnsupportedOpeningInstancesInView(view.Id, acceptedOpeningFamilies, clipRegion, hostStandardVersion),
            CollectDetailCurvesInView(view.Id, clipRegion),
            CollectLinkedSourcesInView(
                view,
                level,
                zoneCatalog,
                overrides,
                acceptedOpeningFamilies,
                linkExportOptions,
                loadedLinkInstances,
                selectedLinkIds,
                linkedVerticalIndices,
                viewVisibility,
                clipRegion,
                linkReadFailures),
            geometryView: explicitGeometryView,
            columns: CollectColumnsInView(view.Id, zoneCatalog, overrides, clipRegion),
            nonParametricStairs: CollectNonParametricStairsForLevel(view, level, clipRegion, hostVerticalIndex, viewVisibility),
            verticalFallbackGeometryViewFactory: verticalFallbackFactory,
            wallCuts: CollectKanizuWallCutsForLevel(level, clipRegion, hostVerticalIndex, viewVisibility),
            excludedRooms: excludedRooms);
    }

    internal sealed class ViewExportContextBatchBuilder
    {
        private readonly IReadOnlyList<ViewPlan> _selectedViews;
        private readonly string[] _viewNames;
        private readonly Func<ViewPlan?, ViewExportContext?> _buildOne;
        private readonly List<ViewExportContext> _contexts;
        private int _nextIndex;

        public ViewExportContextBatchBuilder(
            IReadOnlyList<ViewPlan> selectedViews,
            Func<ViewPlan?, ViewExportContext?> buildOne)
        {
            _selectedViews = selectedViews;
            _viewNames = selectedViews.Select(view => view?.Name ?? string.Empty).ToArray();
            _buildOne = buildOne;
            _contexts = new List<ViewExportContext>(selectedViews.Count);
        }

        public int TotalCount => _selectedViews.Count;

        public int CompletedCount => _nextIndex;

        public bool HasMoreViews => _nextIndex < _selectedViews.Count;

        public IReadOnlyList<ViewExportContext> Contexts => _contexts;

        public string? CurrentViewName => HasMoreViews ? _viewNames[_nextIndex] : null;

        public void BuildNext(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!HasMoreViews)
            {
                return;
            }

            ViewPlan? candidate = _selectedViews[_nextIndex++];
            ViewExportContext? context = _buildOne(candidate);
            if (context != null)
            {
                _contexts.Add(context);
            }
        }
    }

    public IReadOnlyList<RevitLinkInstance> GetLoadedLinkInstances()
    {
        return new FilteredElementCollector(_document)
            .OfClass(typeof(RevitLinkInstance))
            .WhereElementIsNotElementType()
            .Cast<RevitLinkInstance>()
            .Where(instance => instance.GetLinkDocument() is Document linkedDoc &&
                               !RevitShowcaseElementFilter.IsShowcaseDocument(linkedDoc))
            .OrderBy(instance => GetLinkDisplayName(instance), StringComparer.OrdinalIgnoreCase)
            .ThenBy(instance => instance.Id.Value)
            .ToList();
    }

    /// <summary>
    /// The selected links an export cannot fully and stably cover: those not loaded, and those
    /// whose model has no model id. A selected link that no longer exists is not a problem here.
    /// Linked Forma Companion showcase documents are intentionally excluded from authoring export.
    /// </summary>
    public IReadOnlyList<LinkCoverageProblem> FindLinkCoverageProblems(LinkExportOptions? linkExportOptions)
    {
        List<LinkCoverageProblem> problems = new();
        if (linkExportOptions?.IncludeLinkedModels != true || linkExportOptions.SelectedLinkInstanceIds == null)
        {
            return problems;
        }

        foreach (long linkInstanceId in linkExportOptions.SelectedLinkInstanceIds.Distinct())
        {
            if (_document.GetElement(new ElementId(linkInstanceId)) is not RevitLinkInstance linkInstance)
            {
                continue;
            }

            Document? linkedDocument = linkInstance.GetLinkDocument();
            if (linkedDocument == null)
            {
                problems.Add(new LinkCoverageProblem(GetLinkDisplayName(linkInstance), LinkCoverageProblemKind.NotLoaded));
            }
            else if (RevitShowcaseElementFilter.IsShowcaseDocument(linkedDocument))
            {
                continue;
            }
            else if (RevitKey.IsDocumentModelKey(RevitModelKeyResolver.Resolve(linkedDocument)))
            {
                problems.Add(new LinkCoverageProblem(GetLinkDisplayName(linkInstance), LinkCoverageProblemKind.NoModelId));
            }
        }

        return problems;
    }

    private List<Floor> CollectFloorsInView(ElementId viewId, ClipRegion2D? clipRegion)
    {
        return new FilteredElementCollector(_document, viewId)
            .OfClass(typeof(Floor))
            .WhereElementIsNotElementType()
            .Cast<Floor>()
            .Where(element => !RevitShowcaseElementFilter.IsShowcaseElement(element))
            .Where(element => IsElementInClipRegion(element, clipRegion))
            .ToList();
    }

    private List<Opening> CollectHostOpeningsForLevel(
        ViewPlan view,
        Level level,
        ClipRegion2D? clipRegion,
        DocumentVerticalIndex hostIndex,
        ViewVisibilityFilterState viewVisibility)
    {
        Dictionary<long, Opening> openingsById = new();

        foreach (Opening opening in new FilteredElementCollector(_document, view.Id)
                     .OfClass(typeof(Opening))
                     .WhereElementIsNotElementType()
                     .Cast<Opening>())
        {
            if ((opening.Host is Floor || opening.Host == null) &&
                !RevitShowcaseElementFilter.IsShowcaseElement(opening) &&
                IsElementInClipRegion(opening, clipRegion) &&
                DoesOpeningOverlapLevel(opening, level, transformToHost: null))
            {
                openingsById[opening.Id.Value] = opening;
            }
        }

        // Document-wide pass ensures shaft and floor openings hidden by a plan view's graphics
        // template still cut the slab occlusion mask on levels they vertically intersect, while
        // respecting phase, design option, workset, and per-element hide rules.
        foreach (Opening opening in hostIndex.SlabOpenings)
        {
            if (openingsById.ContainsKey(opening.Id.Value))
            {
                continue;
            }

            if (viewVisibility.IsHostElementVisible(opening, checkCategoryVisibility: false) &&
                IsElementInClipRegion(opening, clipRegion) &&
                DoesOpeningOverlapLevel(opening, level, transformToHost: null))
            {
                openingsById[opening.Id.Value] = opening;
            }
        }

        return openingsById.Values.ToList();
    }

    /// <summary>
    /// A v2 handover can use a rectangular wall cut in place of a hosted door. Respect view filters on both
    /// the wall and the cut. Hiding the opening symbol category alone still allows the passage to be exported.
    /// </summary>
    private static List<Opening> CollectKanizuWallCutsForLevel(
        Level level,
        ClipRegion2D? clipRegion,
        DocumentVerticalIndex hostIndex,
        ViewVisibilityFilterState viewVisibility)
    {
        return hostIndex.KanizuWallCuts
            .Where(cut =>
                cut.Host is Wall wall &&
                wall.LevelId == level.Id &&
                viewVisibility.IsHostElementVisible(cut, checkCategoryVisibility: false) &&
                viewVisibility.IsHostElementVisible(wall, checkCategoryVisibility: true) &&
                IsElementInClipRegion(cut, clipRegion))
            .ToList();
    }

    private static List<Opening> CollectKanizuWallCutsInLink(
        DocumentVerticalIndex linkedIndex,
        Transform linkTransform,
        Level hostLevel,
        ClipRegion2D? clipRegion,
        ViewVisibilityFilterState viewVisibility,
        ElementId? linkedPhaseId)
    {
        return linkedIndex.KanizuWallCuts
            .Where(cut =>
                cut.Host is Wall wall &&
                wall.Document.GetElement(wall.LevelId) is Level wallLevel &&
                ProjectedHandoverV2WallCutExport.IsOnLevel(
                    linkTransform.OfPoint(new XYZ(0d, 0d, wallLevel.ProjectElevation)).Z,
                    hostLevel.ProjectElevation) &&
                viewVisibility.IsLinkedElementVisible(cut, linkedPhaseId, checkCategoryVisibility: false) &&
                viewVisibility.IsLinkedElementVisible(wall, linkedPhaseId, checkCategoryVisibility: true) &&
                IsLinkedElementInClipRegion(cut, linkTransform, clipRegion))
            .ToList();
    }

    private static bool IsKanizuWallCut(Opening opening) =>
        opening.Host is Wall &&
        opening.IsRectBoundary &&
        KanizuElementOwnershipStorage.TryRead(opening, out string? owner, out string? linkKey) &&
        ProjectedHandoverV2WallCutExport.IsKanizuWallCut(owner, linkKey);

    private List<Room> CollectRoomsInView(ElementId viewId, ClipRegion2D? clipRegion)
    {
        return new FilteredElementCollector(_document, viewId)
            .OfCategory(BuiltInCategory.OST_Rooms)
            .WhereElementIsNotElementType()
            .Cast<Room>()
            .Where(room => room.Area > 0d)
            .Where(element => !RevitShowcaseElementFilter.IsShowcaseElement(element))
            .Where(element => IsElementInClipRegion(element, clipRegion))
            .ToList();
    }

    private IReadOnlyList<ExcludedRoomDiagnostic> InspectExcludedHostRoomsForLevel(
        Level level,
        IReadOnlyList<Room> collectedRooms,
        ClipRegion2D? clipRegion,
        DocumentVerticalIndex hostIndex,
        ViewVisibilityFilterState viewVisibility)
    {
        if (hostIndex.Rooms.Count == 0)
        {
            return Array.Empty<ExcludedRoomDiagnostic>();
        }

        HashSet<long> collectedIds = new(collectedRooms.Select(room => room.Id.Value));
        List<RoomExclusionCandidate> candidates = new();
        foreach (Room room in hostIndex.Rooms)
        {
            if (room.LevelId != level.Id)
            {
                continue;
            }

            bool collected = collectedIds.Contains(room.Id.Value);
            bool isShowcase = RevitShowcaseElementFilter.IsShowcaseElement(room);
            if (collected || isShowcase)
            {
                continue;
            }

            (bool categoryHidden, bool elementHidden, bool filterHidden, bool phaseVisible, bool designOptionVisible, bool worksetVisible) =
                viewVisibility.InspectHostRoomVisibility(room);

            candidates.Add(new RoomExclusionCandidate(
                room.Id.Value,
                room.Number,
                room.Name,
                isShowcase: false,
                isPlaced: room.Location != null,
                areaSquareFeet: room.Area,
                wasCollectedInView: false,
                isRoomsCategoryHidden: categoryHidden,
                isHiddenPerElement: elementHidden,
                isHiddenByViewFilter: filterHidden,
                isPhaseVisible: phaseVisible,
                isDesignOptionVisible: designOptionVisible,
                isWorksetVisible: worksetVisible,
                isLinkVisible: true,
                isInClipRegion: IsElementInClipRegion(room, clipRegion)));
        }

        return ExcludedRoomAnalyzer.ClassifyExcludedRooms(candidates);
    }

    private static IReadOnlyList<ExcludedRoomDiagnostic> InspectExcludedLinkedRoomsForLevel(
        DocumentVerticalIndex linkedIndex,
        Transform linkTransform,
        Level hostLevel,
        string sourceDocumentName,
        IReadOnlyList<Room> collectedRooms,
        ClipRegion2D? clipRegion,
        ViewVisibilityFilterState viewVisibility,
        ElementId? linkedPhaseId,
        bool isLinkVisible)
    {
        if (linkedIndex.Rooms.Count == 0)
        {
            return Array.Empty<ExcludedRoomDiagnostic>();
        }

        HashSet<long> collectedIds = new(collectedRooms.Select(room => room.Id.Value));
        List<RoomExclusionCandidate> candidates = new();
        foreach (Room room in linkedIndex.Rooms)
        {
            if (room.LevelId == ElementId.InvalidElementId
                || room.Document.GetElement(room.LevelId) is not Level roomLevel
                || !ProjectedHandoverV2WallCutExport.IsOnLevel(
                    linkTransform.OfPoint(new XYZ(0d, 0d, roomLevel.ProjectElevation)).Z,
                    hostLevel.ProjectElevation))
            {
                continue;
            }

            bool collected = collectedIds.Contains(room.Id.Value);
            bool isShowcase = RevitShowcaseElementFilter.IsShowcaseElement(room);
            if (collected || isShowcase)
            {
                continue;
            }

            (bool categoryHidden, bool filterHidden, bool phaseVisible, bool designOptionVisible, bool worksetVisible) =
                viewVisibility.InspectLinkedRoomVisibility(room, linkedPhaseId);

            candidates.Add(new RoomExclusionCandidate(
                room.Id.Value,
                room.Number,
                room.Name,
                isShowcase: false,
                isPlaced: room.Location != null,
                areaSquareFeet: room.Area,
                wasCollectedInView: false,
                isRoomsCategoryHidden: categoryHidden,
                isHiddenPerElement: false,
                isHiddenByViewFilter: filterHidden,
                isPhaseVisible: phaseVisible,
                isDesignOptionVisible: designOptionVisible,
                isWorksetVisible: worksetVisible,
                isLinkVisible: isLinkVisible,
                isInClipRegion: IsLinkedElementInClipRegion(room, linkTransform, clipRegion)));
        }

        return ExcludedRoomAnalyzer.ClassifyExcludedRooms(candidates, sourceDocumentName);
    }

    /// <summary>
    /// Collects stairs from the pre-indexed document-wide set filtered by Revit view visibility
    /// rules (design options, phases, worksets, category &amp; per-element hide), 2D clip bounds,
    /// and vertical Z-span overlap with <paramref name="level"/>, bypassing only ViewDepth.
    /// </summary>
    private List<Stairs> CollectStairsForLevel(
        ViewPlan view,
        Level level,
        ClipRegion2D? clipRegion,
        DocumentVerticalIndex hostIndex,
        ViewVisibilityFilterState viewVisibility)
    {
        List<Stairs> collected = new();
        foreach (Stairs stair in hostIndex.Stairs)
        {
            if (viewVisibility.IsHostElementVisible(stair, checkCategoryVisibility: true) &&
                IsElementInClipRegion(stair, clipRegion) &&
                DoesStairOverlapLevel(stair, level, transformToHost: null))
            {
                collected.Add(stair);
            }
        }

        return collected;
    }

    private List<Element> CollectNonParametricStairsForLevel(
        ViewPlan view,
        Level level,
        ClipRegion2D? clipRegion,
        DocumentVerticalIndex hostIndex,
        ViewVisibilityFilterState viewVisibility)
    {
        List<Element> collected = new();
        double levelElevationMeters = level.ProjectElevation * FeetToMeters;
        foreach (Element element in hostIndex.NonParametricStairs)
        {
            if (viewVisibility.IsHostElementVisible(element, checkCategoryVisibility: true) &&
                IsElementInClipRegion(element, clipRegion) &&
                TryGetElementZSpanMeters(element, finalTransform: null, out double minMeters, out double maxMeters) &&
                VerticalSpanFilter.OverlapsLevel(minMeters, maxMeters, levelElevationMeters))
            {
                collected.Add(element);
            }
        }

        return collected;
    }

    private List<FamilyInstance> CollectFamilyUnitsForLevel(
        ViewPlan view,
        Level level,
        ZoneCatalog zoneCatalog,
        IReadOnlyDictionary<string, string> overrides,
        ClipRegion2D? clipRegion,
        DocumentVerticalIndex hostIndex,
        ViewVisibilityFilterState viewVisibility)
    {
        List<FamilyInstance> collected = new();
        HashSet<long> seenIds = new();

        // Regular family units remain view-scoped, while moving circulation (escalators and moving
        // walkways) is collected from the pre-indexed document-wide list below so ViewDepth never
        // drops arriving escalators while all other view filters still apply.
        foreach (FamilyInstance instance in new FilteredElementCollector(_document, view.Id)
                     .OfClass(typeof(FamilyInstance))
                     .WhereElementIsNotElementType()
                     .Cast<FamilyInstance>())
        {
            if (RevitShowcaseElementFilter.IsShowcaseElement(instance))
            {
                continue;
            }

            if (UnitExtractor.IsMovingCirculationFamilyInstance(instance, zoneCatalog, overrides) ||
                UnitExtractor.IsNonParametricStairElement(instance, zoneCatalog, overrides))
            {
                continue;
            }

            string familyName = UnitExtractor.GetFamilyName(instance);
            bool isMappedUnit = UnitExtractor.HasMappedGisKind(instance) ||
                                UnitExtractor.HasStandardCategory(instance) ||
                                zoneCatalog.TryGetFamilyInfo(familyName, out _) ||
                                overrides.ContainsKey(familyName);
            if (isMappedUnit &&
                IsElementInClipRegion(instance, clipRegion) &&
                seenIds.Add(instance.Id.Value))
            {
                collected.Add(instance);
            }
        }

        // Document-wide BBox + Z-span + view-visibility collection for escalators & moving walkways.
        foreach (FamilyInstance instance in hostIndex.MovingCirculation)
        {
            if (!viewVisibility.IsHostElementVisible(instance, checkCategoryVisibility: true) ||
                !IsElementInClipRegion(instance, clipRegion) ||
                !DoesEscalatorOverlapLevel(instance, level, transformToHost: null))
            {
                continue;
            }

            if (seenIds.Add(instance.Id.Value))
            {
                collected.Add(instance);
            }
        }

        return collected;
    }

    private List<FamilyInstance> CollectColumnsInView(
        ElementId viewId,
        ZoneCatalog zoneCatalog,
        IReadOnlyDictionary<string, string>? familyCategoryOverrides,
        ClipRegion2D? clipRegion)
    {
        IReadOnlyDictionary<string, string> overrides = familyCategoryOverrides ??
            new Dictionary<string, string>(StringComparer.Ordinal);
        return new FilteredElementCollector(_document, viewId)
            .OfClass(typeof(FamilyInstance))
            .WherePasses(ColumnCategoryFilter)
            .WhereElementIsNotElementType()
            .Cast<FamilyInstance>()
            .Where(instance => !RevitShowcaseElementFilter.IsShowcaseElement(instance))
            .Where(instance =>
            {
                // A column family already mapped as a family unit is collected by
                // CollectFamilyUnitsInView; the existing mapping wins to avoid double export.
                string familyName = UnitExtractor.GetFamilyName(instance);
                return !UnitExtractor.HasMappedGisKind(instance) &&
                       !UnitExtractor.HasStandardCategory(instance) &&
                       !zoneCatalog.TryGetFamilyInfo(familyName, out _) &&
                       !overrides.ContainsKey(familyName);
            })
            .Where(element => IsElementInClipRegion(element, clipRegion))
            .ToList();
    }

    private static ElementMulticategoryFilter ColumnCategoryFilter { get; } = new(
        new List<BuiltInCategory> { BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns });

    private List<FamilyInstance> CollectOpeningInstancesInView(
        ElementId viewId,
        IReadOnlyList<string>? acceptedOpeningFamilies,
        ClipRegion2D? clipRegion,
        int? standardVersion)
    {
        return new FilteredElementCollector(_document, viewId)
            .OfClass(typeof(FamilyInstance))
            .WhereElementIsNotElementType()
            .Cast<FamilyInstance>()
            .Where(instance => !RevitShowcaseElementFilter.IsShowcaseElement(instance))
            .Where(instance => OpeningFamilyClassifier.IsAcceptedOpening(instance, acceptedOpeningFamilies, standardVersion))
            .Where(element => IsElementInClipRegion(element, clipRegion))
            .ToList();
    }

    private List<FamilyInstance> CollectUnsupportedOpeningInstancesInView(
        ElementId viewId,
        IReadOnlyList<string>? acceptedOpeningFamilies,
        ClipRegion2D? clipRegion,
        int? standardVersion)
    {
        return new FilteredElementCollector(_document, viewId)
            .OfClass(typeof(FamilyInstance))
            .WhereElementIsNotElementType()
            .Cast<FamilyInstance>()
            .Where(instance => !RevitShowcaseElementFilter.IsShowcaseElement(instance))
            .Where(instance => IsUnsupportedOpening(instance, acceptedOpeningFamilies, standardVersion))
            .Where(element => IsElementInClipRegion(element, clipRegion))
            .ToList();
    }

    private List<CurveElement> CollectDetailCurvesInView(ElementId viewId, ClipRegion2D? clipRegion)
    {
        return new FilteredElementCollector(_document, viewId)
            .OfClass(typeof(CurveElement))
            .WhereElementIsNotElementType()
            .Cast<CurveElement>()
            .Where(element => !RevitShowcaseElementFilter.IsShowcaseElement(element))
            .Where(element => IsElementInClipRegion(element, clipRegion))
            .ToList();
    }

    private List<LinkedViewSourceContext> CollectLinkedSourcesInView(
        ViewPlan hostView,
        Level hostLevel,
        ZoneCatalog zoneCatalog,
        IReadOnlyDictionary<string, string> overrides,
        IReadOnlyList<string>? acceptedOpeningFamilies,
        LinkExportOptions? linkExportOptions,
        IReadOnlyList<RevitLinkInstance> loadedLinkInstances,
        ISet<long> selectedLinkIds,
        IReadOnlyDictionary<long, DocumentVerticalIndex> linkedVerticalIndices,
        ViewVisibilityFilterState viewVisibility,
        ClipRegion2D? clipRegion,
        ICollection<LinkCoverageProblem>? linkReadFailures)
    {
        if (linkExportOptions == null || !linkExportOptions.IncludeLinkedModels)
        {
            return new List<LinkedViewSourceContext>();
        }

        if (selectedLinkIds.Count == 0)
        {
            return new List<LinkedViewSourceContext>();
        }

        ElementId viewId = hostView.Id;
        List<LinkedViewSourceContext> linkedSources = new();
        foreach (RevitLinkInstance linkInstance in loadedLinkInstances)
        {
            if (!selectedLinkIds.Contains(linkInstance.Id.Value))
            {
                continue;
            }

            Document? linkedDocument = linkInstance.GetLinkDocument();
            if (linkedDocument == null)
            {
                continue;
            }

            if (RevitShowcaseElementFilter.IsShowcaseDocument(linkedDocument))
            {
                continue;
            }

            if (!linkedVerticalIndices.TryGetValue(linkInstance.Id.Value, out DocumentVerticalIndex? linkedIndex))
            {
                linkedIndex = BuildDocumentVerticalIndex(linkedDocument, zoneCatalog, overrides);
            }

            try
            {
                Transform linkTransform = linkInstance.GetTotalTransform();
                int? linkedStandardVersion = GisStandardStateReader.ReadStandardVersion(linkedDocument);
                bool isLinkVisible = viewVisibility.IsLinkInstanceVisible(linkInstance);
                ElementId? linkedPhaseId = viewVisibility.ResolveLinkedPhaseId(linkInstance, linkedDocument);
                List<FamilyInstance> linkedOpeningInstances =
                    CollectOpeningInstancesInLinkView(viewId, linkInstance.Id, acceptedOpeningFamilies, linkTransform, clipRegion, linkedStandardVersion);
                string sourceDocumentName = DocumentProjectKeyBuilder.CreateDisplayName(linkedDocument);
                List<Room> collectedLinkedRooms = CollectRoomsInLinkView(viewId, linkInstance.Id, linkTransform, clipRegion);
                IReadOnlyList<ExcludedRoomDiagnostic> excludedLinkedRooms = InspectExcludedLinkedRoomsForLevel(
                    linkedIndex,
                    linkTransform,
                    hostLevel,
                    sourceDocumentName,
                    collectedLinkedRooms,
                    clipRegion,
                    viewVisibility,
                    linkedPhaseId,
                    isLinkVisible);

                linkedSources.Add(
                    new LinkedViewSourceContext(
                        linkInstance,
                        linkedDocument,
                        linkTransform,
                        DocumentProjectKeyBuilder.Create(linkedDocument),
                        sourceDocumentName,
                        CollectFloorsInLinkView(viewId, linkInstance.Id, linkTransform, clipRegion),
                        collectedLinkedRooms,
                        isLinkVisible
                            ? CollectStairsInLink(linkedIndex, linkTransform, hostLevel, clipRegion, viewVisibility, linkedPhaseId)
                            : new List<Stairs>(),
                        CollectFamilyUnitsInLinkView(viewId, linkInstance.Id, linkedIndex, hostLevel, zoneCatalog, overrides, linkTransform, clipRegion, viewVisibility, linkedPhaseId, isLinkVisible),
                        linkedOpeningInstances,
                        CollectUnsupportedOpeningInstancesInLinkView(viewId, linkInstance.Id, acceptedOpeningFamilies, linkTransform, clipRegion, linkedStandardVersion),
                        CollectDetailCurvesInLinkView(viewId, linkInstance.Id, linkTransform, clipRegion),
                        CollectColumnsInLinkView(viewId, linkInstance.Id, zoneCatalog, overrides, linkTransform, clipRegion),
                        isLinkVisible
                            ? CollectSlabOpeningsInLink(linkedIndex, linkTransform, hostLevel, clipRegion, viewVisibility, linkedPhaseId)
                            : new List<Opening>(),
                        isLinkVisible
                            ? CollectNonParametricStairsInLink(linkedIndex, linkTransform, hostLevel, clipRegion, viewVisibility, linkedPhaseId)
                            : new List<Element>(),
                        isLinkVisible
                            ? CollectKanizuWallCutsInLink(linkedIndex, linkTransform, hostLevel, clipRegion, viewVisibility, linkedPhaseId)
                            : new List<Opening>(),
                        excludedRooms: excludedLinkedRooms));
            }
            catch (Exception ex)
            {
                // Some host view/link combinations cannot be queried with Revit's linked-view
                // collector. The link is skipped for this view; an export that must cover every
                // link stops on the recorded failure.
                linkReadFailures?.Add(new LinkCoverageProblem(
                    GetLinkDisplayName(linkInstance),
                    LinkCoverageProblemKind.ReadFailed,
                    $"view '{hostView.Name}': {ex.Message}"));
            }
        }

        return linkedSources;
    }

    private List<Floor> CollectFloorsInLinkView(
        ElementId viewId, ElementId linkInstanceId, Transform linkTransform, ClipRegion2D? clipRegion)
    {
        return new FilteredElementCollector(_document, viewId, linkInstanceId)
            .OfClass(typeof(Floor))
            .WhereElementIsNotElementType()
            .Cast<Floor>()
            .Where(element => !RevitShowcaseElementFilter.IsShowcaseElement(element))
            .Where(element => IsLinkedElementInClipRegion(element, linkTransform, clipRegion))
            .ToList();
    }

    private List<Room> CollectRoomsInLinkView(
        ElementId viewId, ElementId linkInstanceId, Transform linkTransform, ClipRegion2D? clipRegion)
    {
        return new FilteredElementCollector(_document, viewId, linkInstanceId)
            .OfCategory(BuiltInCategory.OST_Rooms)
            .WhereElementIsNotElementType()
            .Cast<Room>()
            .Where(room => room.Area > 0d)
            .Where(element => !RevitShowcaseElementFilter.IsShowcaseElement(element))
            .Where(element => IsLinkedElementInClipRegion(element, linkTransform, clipRegion))
            .ToList();
    }

    private List<Stairs> CollectStairsInLink(
        DocumentVerticalIndex linkedIndex,
        Transform linkTransform,
        Level hostLevel,
        ClipRegion2D? clipRegion,
        ViewVisibilityFilterState viewVisibility,
        ElementId? linkedPhaseId)
    {
        List<Stairs> collected = new();
        foreach (Stairs stair in linkedIndex.Stairs)
        {
            if (viewVisibility.IsLinkedElementVisible(stair, linkedPhaseId, checkCategoryVisibility: true) &&
                IsLinkedElementInClipRegion(stair, linkTransform, clipRegion) &&
                DoesStairOverlapLevel(stair, hostLevel, linkTransform))
            {
                collected.Add(stair);
            }
        }

        return collected;
    }

    private List<Element> CollectNonParametricStairsInLink(
        DocumentVerticalIndex linkedIndex,
        Transform linkTransform,
        Level hostLevel,
        ClipRegion2D? clipRegion,
        ViewVisibilityFilterState viewVisibility,
        ElementId? linkedPhaseId)
    {
        List<Element> collected = new();
        double levelElevationMeters = hostLevel.ProjectElevation * FeetToMeters;
        foreach (Element element in linkedIndex.NonParametricStairs)
        {
            if (viewVisibility.IsLinkedElementVisible(element, linkedPhaseId, checkCategoryVisibility: true) &&
                IsLinkedElementInClipRegion(element, linkTransform, clipRegion) &&
                TryGetElementZSpanMeters(element, linkTransform, out double minMeters, out double maxMeters) &&
                VerticalSpanFilter.OverlapsLevel(minMeters, maxMeters, levelElevationMeters))
            {
                collected.Add(element);
            }
        }

        return collected;
    }

    private List<Opening> CollectSlabOpeningsInLink(
        DocumentVerticalIndex linkedIndex,
        Transform linkTransform,
        Level hostLevel,
        ClipRegion2D? clipRegion,
        ViewVisibilityFilterState viewVisibility,
        ElementId? linkedPhaseId)
    {
        List<Opening> collected = new();
        foreach (Opening opening in linkedIndex.SlabOpenings)
        {
            if (viewVisibility.IsLinkedElementVisible(opening, linkedPhaseId, checkCategoryVisibility: false) &&
                IsLinkedElementInClipRegion(opening, linkTransform, clipRegion) &&
                DoesOpeningOverlapLevel(opening, hostLevel, linkTransform))
            {
                collected.Add(opening);
            }
        }

        return collected;
    }

    private List<FamilyInstance> CollectFamilyUnitsInLinkView(
        ElementId viewId,
        ElementId linkInstanceId,
        DocumentVerticalIndex linkedIndex,
        Level hostLevel,
        ZoneCatalog zoneCatalog,
        IReadOnlyDictionary<string, string> overrides,
        Transform linkTransform,
        ClipRegion2D? clipRegion,
        ViewVisibilityFilterState viewVisibility,
        ElementId? linkedPhaseId,
        bool isLinkVisible)
    {
        List<FamilyInstance> collected = new();
        HashSet<long> seenIds = new();

        foreach (FamilyInstance instance in new FilteredElementCollector(_document, viewId, linkInstanceId)
                     .OfClass(typeof(FamilyInstance))
                     .WhereElementIsNotElementType()
                     .Cast<FamilyInstance>())
        {
            if (RevitShowcaseElementFilter.IsShowcaseElement(instance) ||
                UnitExtractor.IsMovingCirculationFamilyInstance(instance, zoneCatalog, overrides) ||
                UnitExtractor.IsNonParametricStairElement(instance, zoneCatalog, overrides))
            {
                continue;
            }

            string familyName = UnitExtractor.GetFamilyName(instance);
            bool isMappedUnit = UnitExtractor.HasMappedGisKind(instance) ||
                                UnitExtractor.HasStandardCategory(instance) ||
                                zoneCatalog.TryGetFamilyInfo(familyName, out _) ||
                                overrides.ContainsKey(familyName);
            if (isMappedUnit &&
                IsLinkedElementInClipRegion(instance, linkTransform, clipRegion) &&
                seenIds.Add(instance.Id.Value))
            {
                collected.Add(instance);
            }
        }

        if (!isLinkVisible)
        {
            return collected;
        }

        // Document-wide BBox + Z-span + view-visibility collection for linked escalators & walkways.
        foreach (FamilyInstance instance in linkedIndex.MovingCirculation)
        {
            if (!viewVisibility.IsLinkedElementVisible(instance, linkedPhaseId, checkCategoryVisibility: true) ||
                !IsLinkedElementInClipRegion(instance, linkTransform, clipRegion) ||
                !DoesEscalatorOverlapLevel(instance, hostLevel, linkTransform))
            {
                continue;
            }

            if (seenIds.Add(instance.Id.Value))
            {
                collected.Add(instance);
            }
        }

        return collected;
    }

    private List<FamilyInstance> CollectColumnsInLinkView(
        ElementId viewId,
        ElementId linkInstanceId,
        ZoneCatalog zoneCatalog,
        IReadOnlyDictionary<string, string>? familyCategoryOverrides,
        Transform linkTransform,
        ClipRegion2D? clipRegion)
    {
        IReadOnlyDictionary<string, string> overrides = familyCategoryOverrides ??
            new Dictionary<string, string>(StringComparer.Ordinal);
        return new FilteredElementCollector(_document, viewId, linkInstanceId)
            .OfClass(typeof(FamilyInstance))
            .WherePasses(ColumnCategoryFilter)
            .WhereElementIsNotElementType()
            .Cast<FamilyInstance>()
            .Where(instance => !RevitShowcaseElementFilter.IsShowcaseElement(instance))
            .Where(instance =>
            {
                string familyName = UnitExtractor.GetFamilyName(instance);
                return !UnitExtractor.HasMappedGisKind(instance) &&
                       !UnitExtractor.HasStandardCategory(instance) &&
                       !zoneCatalog.TryGetFamilyInfo(familyName, out _) &&
                       !overrides.ContainsKey(familyName);
            })
            .Where(element => IsLinkedElementInClipRegion(element, linkTransform, clipRegion))
            .ToList();
    }

    private List<FamilyInstance> CollectOpeningInstancesInLinkView(
        ElementId viewId,
        ElementId linkInstanceId,
        IReadOnlyList<string>? acceptedOpeningFamilies,
        Transform linkTransform,
        ClipRegion2D? clipRegion,
        int? standardVersion)
    {
        return new FilteredElementCollector(_document, viewId, linkInstanceId)
            .OfClass(typeof(FamilyInstance))
            .WhereElementIsNotElementType()
            .Cast<FamilyInstance>()
            .Where(instance => !RevitShowcaseElementFilter.IsShowcaseElement(instance))
            .Where(instance => OpeningFamilyClassifier.IsAcceptedOpening(instance, acceptedOpeningFamilies, standardVersion))
            .Where(element => IsLinkedElementInClipRegion(element, linkTransform, clipRegion))
            .ToList();
    }

    private List<FamilyInstance> CollectUnsupportedOpeningInstancesInLinkView(
        ElementId viewId,
        ElementId linkInstanceId,
        IReadOnlyList<string>? acceptedOpeningFamilies,
        Transform linkTransform,
        ClipRegion2D? clipRegion,
        int? standardVersion)
    {
        return new FilteredElementCollector(_document, viewId, linkInstanceId)
            .OfClass(typeof(FamilyInstance))
            .WhereElementIsNotElementType()
            .Cast<FamilyInstance>()
            .Where(instance => !RevitShowcaseElementFilter.IsShowcaseElement(instance))
            .Where(instance => IsUnsupportedOpening(instance, acceptedOpeningFamilies, standardVersion))
            .Where(element => IsLinkedElementInClipRegion(element, linkTransform, clipRegion))
            .ToList();
    }

    private List<CurveElement> CollectDetailCurvesInLinkView(
        ElementId viewId, ElementId linkInstanceId, Transform linkTransform, ClipRegion2D? clipRegion)
    {
        return new FilteredElementCollector(_document, viewId, linkInstanceId)
            .OfClass(typeof(CurveElement))
            .WhereElementIsNotElementType()
            .Cast<CurveElement>()
            .Where(element => !RevitShowcaseElementFilter.IsShowcaseElement(element))
            .Where(element => IsLinkedElementInClipRegion(element, linkTransform, clipRegion))
            .ToList();
    }

    private static string GetLinkDisplayName(RevitLinkInstance linkInstance)
    {
        if (linkInstance == null)
        {
            return string.Empty;
        }

        string name = linkInstance.Name?.Trim() ?? string.Empty;
        if (name.Length > 0)
        {
            return name;
        }

        Document? linkedDocument = linkInstance.GetLinkDocument();
        return linkedDocument == null
            ? $"Link {linkInstance.Id.Value}"
            : DocumentProjectKeyBuilder.CreateDisplayName(linkedDocument);
    }

    private static bool IsUnsupportedOpening(
        FamilyInstance instance,
        IReadOnlyList<string>? acceptedOpeningFamilies,
        int? standardVersion)
    {
        if (instance == null)
        {
            return false;
        }

        Category? category = instance.Category;
        if (category == null)
        {
            return false;
        }

        BuiltInCategory categoryId = (BuiltInCategory)(int)category.Id.Value;
        bool isDoorOrWindow = categoryId == BuiltInCategory.OST_Doors || categoryId == BuiltInCategory.OST_Windows;
        return isDoorOrWindow && !OpeningFamilyClassifier.IsAcceptedOpening(instance, acceptedOpeningFamilies, standardVersion);
    }

    private static ClipRegion2D? TryGetSectionBoxClipRegion(View3D view3D)
    {
        if (view3D == null || !view3D.IsSectionBoxActive)
        {
            return null;
        }

        BoundingBoxXYZ? box;
        try
        {
            box = view3D.GetSectionBox();
        }
        catch (Exception)
        {
            return null;
        }

        if (box == null)
        {
            return null;
        }

        Transform t = box.Transform ?? Transform.Identity;
        XYZ[] corners =
        {
            t.OfPoint(new XYZ(box.Min.X, box.Min.Y, box.Min.Z)),
            t.OfPoint(new XYZ(box.Max.X, box.Min.Y, box.Min.Z)),
            t.OfPoint(new XYZ(box.Max.X, box.Max.Y, box.Min.Z)),
            t.OfPoint(new XYZ(box.Min.X, box.Max.Y, box.Min.Z)),
            t.OfPoint(new XYZ(box.Min.X, box.Min.Y, box.Max.Z)),
            t.OfPoint(new XYZ(box.Max.X, box.Min.Y, box.Max.Z)),
            t.OfPoint(new XYZ(box.Max.X, box.Max.Y, box.Max.Z)),
            t.OfPoint(new XYZ(box.Min.X, box.Max.Y, box.Max.Z)),
        };

        List<Point2D> xyPoints = corners
            .Select(c => new Point2D(c.X, c.Y))
            .Distinct()
            .ToList();

        if (xyPoints.Count < 3)
        {
            return null;
        }

        List<Point2D> hull = ComputeConvexHull(xyPoints);
        if (hull.Count < 3)
        {
            return null;
        }

        if (!ClipRegion2D.TryCreate(hull, out ClipRegion2D region))
        {
            return null;
        }

        return region.IsEmpty ? null : region;
    }

    private static List<Point2D> ComputeConvexHull(List<Point2D> points)
    {
        if (points.Count <= 3)
        {
            return points.ToList();
        }

        List<Point2D> sorted = points
            .OrderBy(p => p.X)
            .ThenBy(p => p.Y)
            .ToList();

        List<Point2D> lower = new();
        foreach (Point2D p in sorted)
        {
            while (lower.Count >= 2 && Cross(lower[lower.Count - 2], lower[lower.Count - 1], p) <= 0)
            {
                lower.RemoveAt(lower.Count - 1);
            }
            lower.Add(p);
        }

        List<Point2D> upper = new();
        for (int i = sorted.Count - 1; i >= 0; i--)
        {
            Point2D p = sorted[i];
            while (upper.Count >= 2 && Cross(upper[upper.Count - 2], upper[upper.Count - 1], p) <= 0)
            {
                upper.RemoveAt(upper.Count - 1);
            }
            upper.Add(p);
        }

        lower.RemoveAt(lower.Count - 1);
        upper.RemoveAt(upper.Count - 1);
        lower.AddRange(upper);
        return lower;
    }

    private static double Cross(Point2D o, Point2D a, Point2D b)
    {
        return ((a.X - o.X) * (b.Y - o.Y)) - ((a.Y - o.Y) * (b.X - o.X));
    }

    internal static ClipRegion2D? TryGetViewClipRegion(ViewPlan view)
    {
        if (view == null)
        {
            return null;
        }

        Element? scopeBox = Temp3DViewScope.TryGetScopeBoxElement(view);
        if (scopeBox != null &&
            ScopeBoxFootprintBuilder.TryBuild(
                Temp3DViewScope.TryGetScopeBoxGeometryEdges(scopeBox),
                MinUsefulClipExtentFeet,
                out ScopeBoxFootprint footprint))
        {
            ClipRegion2D scopeRegion = ClipRegion2D.FromFootprint(footprint);
            if (!scopeRegion.IsEmpty)
            {
                return scopeRegion;
            }
        }

        return TryGetViewCropBoxClipRegion(view);
    }

    private static ClipRegion2D? TryGetViewCropBoxClipRegion(ViewPlan view)
    {
        if (view == null || !view.CropBoxActive)
        {
            return null;
        }

        BoundingBoxXYZ cropBox = view.CropBox;
        Transform transform = cropBox.Transform ?? Transform.Identity;

        XYZ min = cropBox.Min;
        XYZ max = cropBox.Max;

        if (ClipRegion2D.TryCreate(
                new[]
                {
                    ToPoint2D(transform.OfPoint(new XYZ(min.X, min.Y, min.Z))),
                    ToPoint2D(transform.OfPoint(new XYZ(max.X, min.Y, min.Z))),
                    ToPoint2D(transform.OfPoint(new XYZ(max.X, max.Y, min.Z))),
                    ToPoint2D(transform.OfPoint(new XYZ(min.X, max.Y, min.Z))),
                },
                out ClipRegion2D region))
        {
            return region;
        }

        return null;
    }

    private static bool IsElementInClipRegion(Element element, ClipRegion2D? clipRegion)
    {
        if (clipRegion == null)
        {
            return true;
        }

        BoundingBoxXYZ? box = GetElementModelBounds(element);
        if (box == null)
        {
            return true;
        }

        if (!TryGetBoundingBoxXyBounds(
                box,
                finalTransform: null,
                out double minX,
                out double minY,
                out double maxX,
                out double maxY))
        {
            return true;
        }

        return clipRegion.Value.IntersectsBounds(minX, minY, maxX, maxY);
    }

    private static bool IsLinkedElementInClipRegion(
        Element element, Transform linkTransform, ClipRegion2D? clipRegion)
    {
        if (clipRegion == null)
        {
            return true;
        }

        BoundingBoxXYZ? localBox = GetElementModelBounds(element);
        if (localBox == null)
        {
            return true;
        }

        if (!TryGetBoundingBoxXyBounds(
                localBox,
                linkTransform,
                out double hostMinX,
                out double hostMinY,
                out double hostMaxX,
                out double hostMaxY))
        {
            return true;
        }

        return clipRegion.Value.IntersectsBounds(hostMinX, hostMinY, hostMaxX, hostMaxY);
    }

    private static BoundingBoxXYZ? GetElementModelBounds(Element element)
    {
        if (element == null)
        {
            return null;
        }

        try
        {
            return element.get_BoundingBox(null);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool TryGetBoundingBoxXyBounds(
        BoundingBoxXYZ box,
        Transform? finalTransform,
        out double minX,
        out double minY,
        out double maxX,
        out double maxY)
    {
        minX = double.MaxValue;
        minY = double.MaxValue;
        maxX = double.MinValue;
        maxY = double.MinValue;
        if (box == null)
        {
            return false;
        }

        Transform boxTransform = box.Transform ?? Transform.Identity;
        XYZ[] corners =
        {
            new(box.Min.X, box.Min.Y, box.Min.Z),
            new(box.Max.X, box.Min.Y, box.Min.Z),
            new(box.Max.X, box.Max.Y, box.Min.Z),
            new(box.Min.X, box.Max.Y, box.Min.Z),
            new(box.Min.X, box.Min.Y, box.Max.Z),
            new(box.Max.X, box.Min.Y, box.Max.Z),
            new(box.Max.X, box.Max.Y, box.Max.Z),
            new(box.Min.X, box.Max.Y, box.Max.Z),
        };

        foreach (XYZ localCorner in corners)
        {
            XYZ corner = boxTransform.OfPoint(localCorner);
            if (finalTransform != null)
            {
                corner = finalTransform.OfPoint(corner);
            }

            if (corner.X < minX) minX = corner.X;
            if (corner.Y < minY) minY = corner.Y;
            if (corner.X > maxX) maxX = corner.X;
            if (corner.Y > maxY) maxY = corner.Y;
        }

        return maxX >= minX && maxY >= minY;
    }

    private static Point2D ToPoint2D(XYZ point)
    {
        return new Point2D(point.X, point.Y);
    }

    private static bool IsElementHiddenInView(Element element, View view)
    {
        if (element == null || view == null)
        {
            return false;
        }

        try
        {
            return element.IsHidden(view);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool DoesStairOverlapLevel(Stairs stair, Level hostLevel, Transform? transformToHost)
    {
        if (stair == null || hostLevel == null)
        {
            return false;
        }

        Func<XYZ, XYZ> toHost = transformToHost == null
            ? (point => point)
            : (point => transformToHost.OfPoint(point));
        double levelElevationMeters = hostLevel.ProjectElevation * FeetToMeters;

        if (StairDrawingPieces.TryExpandMultistoryStoreys(stair, out IReadOnlyList<MultistoryStairStorey> storeys))
        {
            double linkZOffset = toHost(XYZ.Zero).Z;
            for (int i = 0; i < storeys.Count; i++)
            {
                MultistoryStairStorey storey = storeys[i];
                if (transformToHost == null &&
                    (storey.BaseLevelId == hostLevel.Id.Value || storey.TopLevelId == hostLevel.Id.Value))
                {
                    return true;
                }

                double minZMeters = (storey.BottomElevationFeet + linkZOffset) * FeetToMeters;
                double maxZMeters = (storey.TopElevationFeet + linkZOffset) * FeetToMeters;
                if (VerticalSpanFilter.OverlapsLevel(minZMeters, maxZMeters, levelElevationMeters))
                {
                    return true;
                }
            }

            return false;
        }

        if (transformToHost == null)
        {
            ElementId? baseLevelId = stair.get_Parameter(BuiltInParameter.STAIRS_BASE_LEVEL_PARAM)?.AsElementId();
            ElementId? topLevelId = stair.get_Parameter(BuiltInParameter.STAIRS_TOP_LEVEL_PARAM)?.AsElementId();
            if (baseLevelId == hostLevel.Id || topLevelId == hostLevel.Id)
            {
                return true;
            }
        }

        if (StairDrawingPieces.TryGetStairElevationSpanHostFeet(
                stair,
                toHost,
                storey: null,
                out double bottomFeet,
                out double topFeet))
        {
            return VerticalSpanFilter.OverlapsLevel(
                bottomFeet * FeetToMeters,
                topFeet * FeetToMeters,
                levelElevationMeters);
        }

        return TryGetElementZSpanMeters(stair, transformToHost, out double minMeters, out double maxMeters) &&
               VerticalSpanFilter.OverlapsLevel(minMeters, maxMeters, levelElevationMeters);
    }

    private static bool DoesEscalatorOverlapLevel(FamilyInstance escalator, Level hostLevel, Transform? transformToHost)
    {
        if (escalator == null || hostLevel == null)
        {
            return false;
        }

        bool hasSourceSpan = TryGetElementZSpanMeters(escalator, null, out double sourceMinMeters, out double sourceMaxMeters);
        double? sourceLowerLandingFeet = UnitExtractor.TryResolveEscalatorLowerLandingFeet(
            escalator,
            hasSourceSpan ? sourceMinMeters / FeetToMeters : (double?)null,
            hasSourceSpan ? sourceMaxMeters / FeetToMeters : (double?)null);

        if (!TryGetElementZSpanMeters(escalator, transformToHost, out double bboxMinMeters, out double bboxMaxMeters))
        {
            return transformToHost == null &&
                   sourceLowerLandingFeet.HasValue &&
                   Math.Abs((sourceLowerLandingFeet.Value - hostLevel.ProjectElevation) * FeetToMeters) <= VerticalSpanFilter.EscalatorLandingToleranceMeters;
        }

        double? baseLevelElevationMeters = null;
        if (sourceLowerLandingFeet.HasValue)
        {
            XYZ hostBasePoint = transformToHost == null
                ? new XYZ(0d, 0d, sourceLowerLandingFeet.Value)
                : transformToHost.OfPoint(new XYZ(0d, 0d, sourceLowerLandingFeet.Value));
            baseLevelElevationMeters = hostBasePoint.Z * FeetToMeters;
        }

        double effectiveMinMeters = VerticalSpanFilter.ResolveEscalatorEffectiveMinZ(
            bboxMinMeters,
            baseLevelElevationMeters);
        double levelElevationMeters = hostLevel.ProjectElevation * FeetToMeters;
        return VerticalSpanFilter.OverlapsLevel(effectiveMinMeters, bboxMaxMeters, levelElevationMeters);
    }

    private static bool DoesOpeningOverlapLevel(Opening opening, Level hostLevel, Transform? transformToHost)
    {
        if (opening == null || hostLevel == null)
        {
            return false;
        }

        if (opening.Host is Floor hostFloor && transformToHost == null && hostFloor.LevelId == hostLevel.Id)
        {
            return true;
        }

        if (!TryGetElementZSpanMeters(opening, transformToHost, out double minMeters, out double maxMeters))
        {
            return opening.Host is Floor;
        }

        double levelElevationMeters = hostLevel.ProjectElevation * FeetToMeters;
        return VerticalSpanFilter.OverlapsLevel(minMeters, maxMeters, levelElevationMeters);
    }

    private static bool TryGetElementZSpanMeters(
        Element element,
        Transform? finalTransform,
        out double minZMeters,
        out double maxZMeters)
    {
        minZMeters = 0d;
        maxZMeters = 0d;
        BoundingBoxXYZ? box = GetElementModelBounds(element);
        if (box == null)
        {
            return false;
        }

        Transform boxTransform = box.Transform ?? Transform.Identity;
        double minZ = double.MaxValue;
        double maxZ = double.MinValue;
        for (int i = 0; i < 8; i++)
        {
            XYZ localCorner = new(
                (i & 1) != 0 ? box.Max.X : box.Min.X,
                (i & 2) != 0 ? box.Max.Y : box.Min.Y,
                (i & 4) != 0 ? box.Max.Z : box.Min.Z);
            XYZ corner = boxTransform.OfPoint(localCorner);
            if (finalTransform != null)
            {
                corner = finalTransform.OfPoint(corner);
            }

            if (corner.Z < minZ) minZ = corner.Z;
            if (corner.Z > maxZ) maxZ = corner.Z;
        }

        if (maxZ < minZ)
        {
            return false;
        }

        minZMeters = minZ * FeetToMeters;
        maxZMeters = maxZ * FeetToMeters;
        return true;
    }

    private static DocumentVerticalIndex BuildDocumentVerticalIndex(
        Document document,
        ZoneCatalog zoneCatalog,
        IReadOnlyDictionary<string, string> overrides)
    {
        List<Stairs> stairs = new FilteredElementCollector(document)
            .OfClass(typeof(Stairs))
            .WhereElementIsNotElementType()
            .Cast<Stairs>()
            .Where(element => !RevitShowcaseElementFilter.IsShowcaseElement(element))
            .ToList();

        List<FamilyInstance> movingCirculation = new FilteredElementCollector(document)
            .OfClass(typeof(FamilyInstance))
            .WhereElementIsNotElementType()
            .Cast<FamilyInstance>()
            .Where(instance => !RevitShowcaseElementFilter.IsShowcaseElement(instance) &&
                               UnitExtractor.IsMovingCirculationFamilyInstance(instance, zoneCatalog, overrides))
            .ToList();

        List<Opening> openings = new FilteredElementCollector(document)
            .OfClass(typeof(Opening))
            .WhereElementIsNotElementType()
            .Cast<Opening>()
            .Where(opening => !RevitShowcaseElementFilter.IsShowcaseElement(opening))
            .ToList();
        List<Opening> slabOpenings = openings
            .Where(opening => opening.Host is Floor || opening.Host == null)
            .ToList();
        List<Opening> kanizuWallCuts = openings.Where(IsKanizuWallCut).ToList();

        List<Element> nonParametricStairs = new();
        foreach (DirectShape ds in new FilteredElementCollector(document)
                     .OfClass(typeof(DirectShape))
                     .WhereElementIsNotElementType()
                     .Cast<DirectShape>())
        {
            if (!RevitShowcaseElementFilter.IsShowcaseElement(ds) &&
                UnitExtractor.IsNonParametricStairElement(ds, zoneCatalog, overrides))
            {
                nonParametricStairs.Add(ds);
            }
        }

        foreach (FamilyInstance instance in new FilteredElementCollector(document)
                     .OfClass(typeof(FamilyInstance))
                     .WhereElementIsNotElementType()
                     .Cast<FamilyInstance>())
        {
            if (!RevitShowcaseElementFilter.IsShowcaseElement(instance) &&
                UnitExtractor.IsNonParametricStairElement(instance, zoneCatalog, overrides))
            {
                nonParametricStairs.Add(instance);
            }
        }

        List<Room> rooms = new FilteredElementCollector(document)
            .OfCategory(BuiltInCategory.OST_Rooms)
            .WhereElementIsNotElementType()
            .Cast<Room>()
            .ToList();

        return new DocumentVerticalIndex(stairs, movingCirculation, slabOpenings, nonParametricStairs, kanizuWallCuts, rooms);
    }

    private sealed class DocumentVerticalIndex
    {
        public DocumentVerticalIndex(
            IReadOnlyList<Stairs> stairs,
            IReadOnlyList<FamilyInstance> movingCirculation,
            IReadOnlyList<Opening> slabOpenings,
            IReadOnlyList<Element> nonParametricStairs,
            IReadOnlyList<Opening> kanizuWallCuts,
            IReadOnlyList<Room> rooms)
        {
            Stairs = stairs;
            MovingCirculation = movingCirculation;
            SlabOpenings = slabOpenings;
            NonParametricStairs = nonParametricStairs;
            KanizuWallCuts = kanizuWallCuts;
            Rooms = rooms;
        }

        public IReadOnlyList<Stairs> Stairs { get; }

        public IReadOnlyList<FamilyInstance> MovingCirculation { get; }

        public IReadOnlyList<Opening> SlabOpenings { get; }

        public IReadOnlyList<Element> NonParametricStairs { get; }

        /// <summary>Wall cuts a v2 handover sync built for hosted openings, on every level.</summary>
        public IReadOnlyList<Opening> KanizuWallCuts { get; }

        /// <summary>All Room elements in the document for excluded-room diagnostics per level.</summary>
        public IReadOnlyList<Room> Rooms { get; }
    }

    /// <summary>
    /// Evaluates Revit view visibility constraints (per-element hide, category hide, design
    /// options, phases/phase filter, and worksets) for document-wide vertical collectors so only
    /// ViewDepth is bypassed.
    /// </summary>
    private sealed class ViewVisibilityFilterState
    {
        private readonly Document _hostDocument;
        private readonly ViewPlan _hostView;
        private readonly ElementId? _hostPhaseId;
        private readonly string? _hostPhaseName;
        private readonly PhaseFilter? _phaseFilter;
        private readonly ElementId? _selectedDesignOptionId;
        private readonly ElementId? _selectedDesignOptionSetId;
        private readonly IReadOnlyList<HideParameterFilter> _hideParameterFilters;
        private readonly HashSet<long> _hiddenSelectionElementIds;

        private ViewVisibilityFilterState(
            Document hostDocument,
            ViewPlan hostView,
            ElementId? hostPhaseId,
            string? hostPhaseName,
            PhaseFilter? phaseFilter,
            ElementId? selectedDesignOptionId,
            ElementId? selectedDesignOptionSetId,
            IReadOnlyList<HideParameterFilter> hideParameterFilters,
            HashSet<long> hiddenSelectionElementIds)
        {
            _hostDocument = hostDocument;
            _hostView = hostView;
            _hostPhaseId = hostPhaseId;
            _hostPhaseName = hostPhaseName;
            _phaseFilter = phaseFilter;
            _selectedDesignOptionId = selectedDesignOptionId;
            _selectedDesignOptionSetId = selectedDesignOptionSetId;
            _hideParameterFilters = hideParameterFilters;
            _hiddenSelectionElementIds = hiddenSelectionElementIds;
        }

        public static ViewVisibilityFilterState Create(Document hostDocument, ViewPlan hostView)
        {
            ElementId? hostPhaseId = null;
            string? hostPhaseName = null;
            PhaseFilter? phaseFilter = null;
            ElementId? viewDesignOptionId = null;
            ElementId? activeDesignOptionId = null;

            try
            {
                ElementId? parsedPhase = hostView.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId();
                if (parsedPhase != null && parsedPhase != ElementId.InvalidElementId)
                {
                    hostPhaseId = parsedPhase;
                    hostPhaseName = (hostDocument.GetElement(parsedPhase) as Phase)?.Name?.Trim();
                }
            }
            catch (Exception)
            {
            }

            try
            {
                ElementId? filterId = hostView.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER)?.AsElementId();
                if (filterId != null && filterId != ElementId.InvalidElementId)
                {
                    phaseFilter = hostDocument.GetElement(filterId) as PhaseFilter;
                }
            }
            catch (Exception)
            {
            }

            try
            {
                ElementId? optionId = hostView.get_Parameter(BuiltInParameter.VIEWER_OPTION_VISIBILITY)?.AsElementId();
                if (optionId != null && optionId != ElementId.InvalidElementId)
                {
                    viewDesignOptionId = optionId;
                }
            }
            catch (Exception)
            {
            }

            try
            {
                ElementId activeOption = DesignOption.GetActiveDesignOptionId(hostDocument);
                if (activeOption != ElementId.InvalidElementId)
                {
                    activeDesignOptionId = activeOption;
                }
            }
            catch (Exception)
            {
            }

            ElementId? selectedDesignOptionId = viewDesignOptionId ?? activeDesignOptionId;
            ElementId? selectedDesignOptionSetId = null;
            if (selectedDesignOptionId != null &&
                selectedDesignOptionId != ElementId.InvalidElementId &&
                hostDocument.GetElement(selectedDesignOptionId) is DesignOption selectedOption)
            {
                selectedDesignOptionSetId = ReadDesignOptionSetId(selectedOption);
            }

            List<HideParameterFilter> hideParameterFilters = new();
            HashSet<long> hiddenSelectionElementIds = new();
            ReadEnabledHideViewFilters(hostDocument, hostView, hideParameterFilters, hiddenSelectionElementIds);

            return new ViewVisibilityFilterState(
                hostDocument,
                hostView,
                hostPhaseId,
                hostPhaseName,
                phaseFilter,
                selectedDesignOptionId,
                selectedDesignOptionSetId,
                hideParameterFilters,
                hiddenSelectionElementIds);
        }

        public bool IsHostElementVisible(Element element, bool checkCategoryVisibility)
        {
            if (element == null)
            {
                return false;
            }

            if (IsElementHiddenInView(element, _hostView))
            {
                return false;
            }

            if (checkCategoryVisibility && IsCategoryHiddenInHostView(element))
            {
                return false;
            }

            if ((checkCategoryVisibility || element is Opening { Host: Wall }) && IsHiddenByViewFilters(element, isLinked: false))
            {
                return false;
            }

            if (!IsDesignOptionVisible(element, isLinked: false))
            {
                return false;
            }

            if (!IsPhaseVisible(element, _hostPhaseId))
            {
                return false;
            }

            if (!IsHostWorksetVisible(element))
            {
                return false;
            }

            return true;
        }

        public bool IsLinkInstanceVisible(RevitLinkInstance linkInstance)
        {
            if (!IsHostElementVisible(linkInstance, checkCategoryVisibility: true))
            {
                return false;
            }

            View? linkTemplate = ResolveControlledTemplate(_hostDocument, _hostView, BuiltInParameter.VIS_GRAPHICS_RVT_LINKS);
            if (linkTemplate != null && IsElementHiddenInView(linkInstance, linkTemplate))
            {
                return false;
            }

            try
            {
                ElementId typeId = linkInstance.GetTypeId();
                if (typeId != ElementId.InvalidElementId &&
                    _hostDocument.GetElement(typeId) is Element linkType &&
                    (IsElementHiddenInView(linkType, _hostView) ||
                     (linkTemplate != null && IsElementHiddenInView(linkType, linkTemplate))))
                {
                    return false;
                }
            }
            catch (Exception)
            {
            }

            return true;
        }

        public bool IsLinkedElementVisible(Element element, ElementId? linkedPhaseId, bool checkCategoryVisibility)
        {
            if (element == null)
            {
                return false;
            }

            if (checkCategoryVisibility && IsCategoryHiddenInHostView(element))
            {
                return false;
            }

            if ((checkCategoryVisibility || element is Opening { Host: Wall }) && IsHiddenByViewFilters(element, isLinked: true))
            {
                return false;
            }

            if (!IsDesignOptionVisible(element, isLinked: true))
            {
                return false;
            }

            if (!IsPhaseVisible(element, linkedPhaseId))
            {
                return false;
            }

            if (!IsLinkedWorksetVisible(element))
            {
                return false;
            }

            return true;
        }

        public (bool CategoryHidden, bool ElementHidden, bool FilterHidden, bool PhaseVisible, bool DesignOptionVisible, bool WorksetVisible)
            InspectHostRoomVisibility(Room room)
        {
            return (
                IsCategoryHiddenInHostView(room),
                IsElementHiddenInView(room, _hostView),
                IsHiddenByViewFilters(room, isLinked: false),
                IsPhaseVisible(room, _hostPhaseId),
                IsDesignOptionVisible(room, isLinked: false),
                IsHostWorksetVisible(room));
        }

        public (bool CategoryHidden, bool FilterHidden, bool PhaseVisible, bool DesignOptionVisible, bool WorksetVisible)
            InspectLinkedRoomVisibility(Room room, ElementId? linkedPhaseId)
        {
            return (
                IsCategoryHiddenInHostView(room),
                IsHiddenByViewFilters(room, isLinked: true),
                IsPhaseVisible(room, linkedPhaseId),
                IsDesignOptionVisible(room, isLinked: true),
                IsLinkedWorksetVisible(room));
        }

        private static View? ResolveControlledTemplate(Document hostDocument, ViewPlan hostView, BuiltInParameter templateParam)
        {
            try
            {
                if (hostView.ViewTemplateId == ElementId.InvalidElementId)
                {
                    return null;
                }

                if (hostDocument.GetElement(hostView.ViewTemplateId) is not View template)
                {
                    return null;
                }

                ElementId paramId = new(templateParam);
                return template.GetNonControlledTemplateParameterIds().Contains(paramId) ? null : template;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void ReadEnabledHideViewFilters(
            Document hostDocument,
            ViewPlan hostView,
            ICollection<HideParameterFilter> parameterFilters,
            ISet<long> selectionElementIds)
        {
            try
            {
                View filterSource = ResolveControlledTemplate(hostDocument, hostView, BuiltInParameter.VIS_GRAPHICS_FILTERS) ?? hostView;

                ICollection<ElementId> filterIds = filterSource.GetFilters();
                foreach (ElementId filterId in filterIds)
                {
                    if (!filterSource.GetIsFilterEnabled(filterId) || filterSource.GetFilterVisibility(filterId))
                    {
                        continue;
                    }

                    Element? filterElement = hostDocument.GetElement(filterId);
                    if (filterElement is ParameterFilterElement paramFilter)
                    {
                        ICollection<ElementId> categoryIds = paramFilter.GetCategories();
                        if (categoryIds == null || categoryIds.Count == 0)
                        {
                            continue;
                        }

                        HashSet<long> categories = new(categoryIds.Select(id => id.Value));
                        ElementFilter? ruleFilter = paramFilter.GetElementFilter();
                        parameterFilters.Add(new HideParameterFilter(categories, ruleFilter));
                    }
                    else if (filterElement is SelectionFilterElement selectionFilter)
                    {
                        foreach (ElementId hiddenId in selectionFilter.GetElementIds())
                        {
                            selectionElementIds.Add(hiddenId.Value);
                        }
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        private bool IsHiddenByViewFilters(Element element, bool isLinked)
        {
            if (!isLinked && _hiddenSelectionElementIds.Contains(element.Id.Value))
            {
                return true;
            }

            if (_hideParameterFilters.Count == 0)
            {
                return false;
            }

            ElementId? categoryId = element.Category?.Id;
            if (categoryId == null || categoryId == ElementId.InvalidElementId)
            {
                return false;
            }

            long categoryValue = categoryId.Value;
            for (int i = 0; i < _hideParameterFilters.Count; i++)
            {
                HideParameterFilter filter = _hideParameterFilters[i];
                if (!filter.CategoryIds.Contains(categoryValue))
                {
                    continue;
                }

                if (filter.RuleFilter == null)
                {
                    return true;
                }

                try
                {
                    if (filter.RuleFilter.PassesFilter(element))
                    {
                        return true;
                    }
                }
                catch (Exception)
                {
                }
            }

            return false;
        }

        private readonly struct HideParameterFilter
        {
            public HideParameterFilter(HashSet<long> categoryIds, ElementFilter? ruleFilter)
            {
                CategoryIds = categoryIds;
                RuleFilter = ruleFilter;
            }

            public HashSet<long> CategoryIds { get; }

            public ElementFilter? RuleFilter { get; }
        }

        public ElementId? ResolveLinkedPhaseId(RevitLinkInstance linkInstance, Document linkedDocument)
        {
            try
            {
                if (_hostPhaseId == null || _hostPhaseId == ElementId.InvalidElementId)
                {
                    return null;
                }

                ElementId typeId = linkInstance.GetTypeId();
                if (typeId != ElementId.InvalidElementId &&
                    _hostDocument.GetElement(typeId) is RevitLinkType linkType)
                {
                    try
                    {
                        IDictionary<ElementId, ElementId>? phaseMap = linkType.GetPhaseMap();
                        if (phaseMap != null && phaseMap.Count > 0)
                        {
                            if (TryLookupMappedPhase(phaseMap, _hostPhaseId, out ElementId? mappedPhaseId))
                            {
                                return mappedPhaseId != null && mappedPhaseId != ElementId.InvalidElementId
                                    ? mappedPhaseId
                                    : ElementId.InvalidElementId;
                            }

                            // Host phase is explicitly absent from a populated link phase map (unmapped).
                            return ElementId.InvalidElementId;
                        }
                    }
                    catch (Exception)
                    {
                        // GetPhaseMap throws InvalidOperationException when the link has no valid phase map.
                        // Fall through to name-matching fallback below.
                    }
                }

                PhaseArray? linkedPhases = linkedDocument.Phases;
                if (linkedPhases == null || linkedPhases.IsEmpty)
                {
                    return null;
                }

                if (!string.IsNullOrWhiteSpace(_hostPhaseName))
                {
                    foreach (Phase phase in linkedPhases)
                    {
                        if (string.Equals(phase.Name?.Trim(), _hostPhaseName, StringComparison.OrdinalIgnoreCase))
                        {
                            return phase.Id;
                        }
                    }
                }

                // Fallback to the latest phase in the linked document when no phase map is available.
                Phase? lastPhase = null;
                foreach (Phase phase in linkedPhases)
                {
                    lastPhase = phase;
                }

                return lastPhase?.Id;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool TryLookupMappedPhase(
            IDictionary<ElementId, ElementId> phaseMap,
            ElementId hostPhaseId,
            out ElementId? mappedPhaseId)
        {
            if (phaseMap.TryGetValue(hostPhaseId, out mappedPhaseId))
            {
                return true;
            }

            long hostPhaseValue = hostPhaseId.Value;
            foreach (KeyValuePair<ElementId, ElementId> entry in phaseMap)
            {
                if (entry.Key != null && entry.Key.Value == hostPhaseValue)
                {
                    mappedPhaseId = entry.Value;
                    return true;
                }
            }

            mappedPhaseId = null;
            return false;
        }

        private bool IsCategoryHiddenInHostView(Element element)
        {
            try
            {
                ElementId? categoryId = element.Category?.Id;
                if (categoryId == null || categoryId == ElementId.InvalidElementId)
                {
                    return false;
                }

                return _hostView.GetCategoryHidden(categoryId);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static ElementId? ReadDesignOptionSetId(DesignOption option)
        {
            try
            {
                ElementId? setId = option.get_Parameter(BuiltInParameter.OPTION_SET_ID)?.AsElementId();
                return setId != null && setId != ElementId.InvalidElementId ? setId : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private bool IsDesignOptionVisible(Element element, bool isLinked)
        {
            try
            {
                DesignOption? option = element.DesignOption;
                if (option == null)
                {
                    return true;
                }

                if (isLinked)
                {
                    return option.IsPrimary;
                }

                if (_selectedDesignOptionId != null && _selectedDesignOptionId != ElementId.InvalidElementId)
                {
                    ElementId? elementOptionSetId = ReadDesignOptionSetId(option);
                    if (_selectedDesignOptionSetId != null && elementOptionSetId != null)
                    {
                        return elementOptionSetId == _selectedDesignOptionSetId
                            ? option.Id == _selectedDesignOptionId
                            : option.IsPrimary;
                    }

                    return option.Id == _selectedDesignOptionId;
                }

                return option.IsPrimary;
            }
            catch (Exception)
            {
                return true;
            }
        }

        private bool IsPhaseVisible(Element element, ElementId? phaseId)
        {
            if (phaseId == null)
            {
                return true;
            }

            try
            {
                if (element.CreatedPhaseId == ElementId.InvalidElementId &&
                    element.DemolishedPhaseId == ElementId.InvalidElementId)
                {
                    return true;
                }

                // Explicit unmapped phase (e.g., host phase mapped to <None> in RevitLinkType.GetPhaseMap()).
                if (phaseId == ElementId.InvalidElementId)
                {
                    return false;
                }

                ElementOnPhaseStatus status = element.GetPhaseStatus(phaseId);
                if (status == ElementOnPhaseStatus.None)
                {
                    return true;
                }

                if (status == ElementOnPhaseStatus.Future || status == ElementOnPhaseStatus.Past)
                {
                    return false;
                }

                if (_phaseFilter != null)
                {
                    return _phaseFilter.GetPhaseStatusPresentation(status) != PhaseStatusPresentation.DontShow;
                }

                return status != ElementOnPhaseStatus.Demolished && status != ElementOnPhaseStatus.Temporary;
            }
            catch (Exception)
            {
                return true;
            }
        }

        private bool IsHostWorksetVisible(Element element)
        {
            try
            {
                if (!_hostDocument.IsWorkshared)
                {
                    return true;
                }

                WorksetId worksetId = element.WorksetId;
                if (worksetId == WorksetId.InvalidWorksetId)
                {
                    return true;
                }

                Workset? workset = _hostDocument.GetWorksetTable().GetWorkset(worksetId);
                if (workset == null || workset.Kind != WorksetKind.UserWorkset)
                {
                    return true;
                }

                WorksetVisibility visibility = _hostView.GetWorksetVisibility(worksetId);
                return visibility switch
                {
                    WorksetVisibility.Hidden => false,
                    WorksetVisibility.Visible => true,
                    _ => _hostView.IsWorksetVisible(worksetId),
                };
            }
            catch (Exception)
            {
                return true;
            }
        }

        private static bool IsLinkedWorksetVisible(Element element)
        {
            try
            {
                Document doc = element.Document;
                if (!doc.IsWorkshared)
                {
                    return true;
                }

                WorksetId worksetId = element.WorksetId;
                if (worksetId == WorksetId.InvalidWorksetId)
                {
                    return true;
                }

                Workset? workset = doc.GetWorksetTable().GetWorkset(worksetId);
                if (workset == null || workset.Kind != WorksetKind.UserWorkset)
                {
                    return true;
                }

                return workset.IsOpen && workset.IsVisibleByDefault;
            }
            catch (Exception)
            {
                return true;
            }
        }
    }
}
