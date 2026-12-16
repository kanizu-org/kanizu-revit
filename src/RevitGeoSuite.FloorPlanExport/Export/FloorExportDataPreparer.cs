using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;
using NetTopologySuite.Operation.Union;
using NetTopologySuite.Precision;
using RevitGeoSuite.FloorPlanExport.Core.Assignments;
using RevitGeoSuite.FloorPlanExport.Core;
using RevitGeoSuite.FloorPlanExport.Core.Geometry;
using RevitGeoSuite.FloorPlanExport.Core.GisTools;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.FloorPlanExport.Core.Schema;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.FloorPlanExport.Extractors;
using RevitGeoSuite.FloorPlanExport.GisTools;
using RevitGeoSuite.Verticals.Attributes;
using RevitGeoSuite.Verticals.Escalators;
using RevitGeoSuite.Verticals.Geometry;
using RevitGeoSuite.Verticals.Handover;
using RevitGeoSuite.Verticals.Mesh;
using RevitGeoSuite.Verticals.Projection;
using RevitGeoSuite.Verticals.Specs;
using NetTopologySuite.Simplify;

namespace RevitGeoSuite.FloorPlanExport.Export;

public sealed class FloorExportDataPreparer
{
    private static readonly bool RawFloorOnlyDebugMode = false;
    private const double MinimumVerticalCirculationAreaSquareMeters = 0.05d;
    private const double FeetToMeters = 0.3048d;

    private static readonly GeometryFactory GeometryFactory = new();

    private readonly Document _document;
    private readonly LevelCollector _levelCollector;
    private readonly SharedCoordinateValidator _coordinateValidator;
    private readonly ZoneCatalog _zoneCatalog;
    private readonly ViewExportContextProvider _contextProvider;
    private StairDrawingSettings _stairDrawingSettings = StairDrawingSettings.Default;
    private FloorPartNumbering _floorParts = FloorPartHistory.None.StartExport();
    private StairProjectionProfile _stairProjectionProfile = StairProjectionProfile.ReferenceGdb;

    public FloorExportDataPreparer(
        Document document,
        ZoneCatalog? zoneCatalog = null,
        ViewExportContextProvider? contextProvider = null)
    {
        _document = document ?? throw new ArgumentNullException(nameof(document));
        _levelCollector = new LevelCollector();
        _coordinateValidator = new SharedCoordinateValidator();
        _zoneCatalog = zoneCatalog ?? ZoneCatalog.CreateDefault();
        _contextProvider = contextProvider ?? new ViewExportContextProvider(_document);
    }

    public FloorExportPreparationResult PrepareViews(
        IReadOnlyList<ViewPlan> selectedViews,
        ExportFeatureType featureTypes,
        IExportMetadataProvider metadataProvider,
        FloorExportPreparationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        FloorExportViewBatchPreparer batch = BeginPrepareViews(
            selectedViews,
            featureTypes,
            metadataProvider,
            options,
            cancellationToken);
        while (batch.HasMoreViews)
        {
            cancellationToken.ThrowIfCancellationRequested();
            batch.PrepareNextView(cancellationToken);
        }

        return batch.Finish(cancellationToken);
    }

    internal FloorExportViewBatchPreparer BeginPrepareViews(
        IReadOnlyList<ViewPlan> selectedViews,
        ExportFeatureType featureTypes,
        IExportMetadataProvider metadataProvider,
        FloorExportPreparationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (selectedViews is null)
        {
            throw new ArgumentNullException(nameof(selectedViews));
        }

        if (metadataProvider is null)
        {
            throw new ArgumentNullException(nameof(metadataProvider));
        }

        if (featureTypes == ExportFeatureType.None)
        {
            throw new ArgumentException("At least one feature type must be selected.", nameof(featureTypes));
        }

        cancellationToken.ThrowIfCancellationRequested();

        ShowcaseExportGuard.ThrowIfAuthoringExportBlocked(
            GisStandardStateReader.ReadModelRoleText(_document),
            "2D floor plan");

        List<ViewPlan> exportViews = selectedViews
            .Where(view => view != null && view.GenLevel != null)
            .GroupBy(view => view.Id.Value)
            .Select(group => group.First())
            .ToList();
        if (exportViews.Count == 0)
        {
            throw new InvalidOperationException("No valid plan views were selected.");
        }

        List<string> warnings = new();
        if (options?.InitialWarnings != null)
        {
            warnings.AddRange(options.InitialWarnings);
        }

        SharedCoordinateValidationResult validation = _coordinateValidator.Validate(_document);
        warnings.AddRange(validation.Warnings);

        IReadOnlyDictionary<string, string> floorCategoryOverrides =
            options?.FloorCategoryOverrides ?? EmptyOverrides();
        IReadOnlyDictionary<string, string> roomCategoryOverrides =
            options?.RoomCategoryOverrides ?? EmptyOverrides();
        IReadOnlyDictionary<string, string> familyCategoryOverrides =
            options?.FamilyCategoryOverrides ?? EmptyOverrides();
        IReadOnlyList<string> acceptedOpeningFamilies =
            options?.AcceptedOpeningFamilies ?? Array.Empty<string>();
        GeometryRepairOptions geometryRepairOptions =
            (options?.GeometryRepairOptions ?? new GeometryRepairOptions()).GetEffectiveOptions();
        FloorCategoryResolver floorCategoryResolver = new(_zoneCatalog, floorCategoryOverrides);
        RoomCategoryResolver roomCategoryResolver = new(_zoneCatalog, roomCategoryOverrides);
        IReadOnlyList<ViewExportContext> contexts =
            options?.ViewContexts ?? _contextProvider.BuildContexts(
                exportViews,
                _zoneCatalog,
                familyCategoryOverrides,
                acceptedOpeningFamilies,
                options?.LinkExportOptions,
                cancellationToken: cancellationToken);
        if (contexts.Count == 0)
        {
            throw new InvalidOperationException("Selected views did not contain any exportable level context.");
        }

        IReadOnlyList<Level> allLevels = _levelCollector.GetAllLevels(_document);
        (IReadOnlyDictionary<long, int> ordinalByLevelId, IReadOnlyList<string> ordinalWarnings) = LevelOrdinals.Resolve(
            (allLevels.Count > 0 ? allLevels : contexts.Select(x => x.Level).ToList())
                .Select(level => new LevelOrdinalInput(level.Id.Value, level.Name ?? string.Empty, level.Elevation, ModelSnapshotReader.ReadInteger(level, GisSharedParameters.Ordinal))),
            new HashSet<long>(contexts.Select(x => x.Level.Id.Value)));
        warnings.AddRange(ordinalWarnings);
        SchemaProfile activeSchemaProfile = options?.ActiveSchemaProfile?.Clone() ?? SchemaProfile.CreateCoreProfile();
        UnitGeometrySource unitGeometrySource = UnitExportSettingsResolver.ResolveGeometrySource(
            options?.UnitSource ?? UnitSource.Floors,
            options?.UnitGeometrySource ?? UnitGeometrySource.Unset);
        UnitAttributeSource unitAttributeSource = UnitExportSettingsResolver.ResolveAttributeSource(
            options?.UnitSource ?? UnitSource.Floors,
            unitGeometrySource,
            options?.UnitAttributeSource ?? UnitAttributeSource.Unset);
        string hostSourceDocumentKey = DocumentProjectKeyBuilder.Create(_document);
        string hostSourceDocumentName = DocumentProjectKeyBuilder.CreateDisplayName(_document);

        int? hostStandardVersion = GisStandardStateReader.ReadStandardVersion(_document);
        string sourceModelName = GetSourceModelName(_document);
        ExportSourceDescriptor hostSourceDescriptor = ExportSourceDescriptor.CreateHost(_document);
        UnitExtractor unitExtractor = new(
            _document,
            _zoneCatalog,
            metadataProvider,
            sourceModelName,
            floorCategoryResolver,
            roomCategoryResolver,
            familyCategoryOverrides,
            hostSourceDescriptor,
            activeSchemaProfile,
            simplifyEscalatorUnits: options?.SimplifyEscalatorUnits == true);
        DetailExtractor detailExtractor = new(_document, geometryRepairOptions, hostSourceDescriptor, activeSchemaProfile);
        _stairDrawingSettings = options?.StairDrawingSettings ?? StairDrawingSettings.Default;
        _floorParts = (options?.FloorPartHistory ?? FloorPartHistory.None).StartExport();
        _stairProjectionProfile = options?.StairProjectionProfile ?? StairProjectionProfile.ReferenceGdb;
        bool emitStairMouthOpenings = options?.EmitStairMouthOpenings ?? true;
        bool subtractEscalatorOpenSoffit = options?.SubtractEscalatorOpenSoffit == true;
        EscalatorProfileCatalog escalatorProfiles = RevitEscalatorAdapter.LoadProfileCatalog(
            _document,
            options?.EscalatorProfilesPath,
            warnings);
        IReadOnlyList<KnownLevelElevation> knownHostLevels = RevitMeshStairCollector.CollectKnownLevels(_document);
        Dictionary<(long SourceKey, long ElementId), MeshStairAnalysisResult> meshStairAnalysisCache = new();
        Dictionary<(long SourceKey, long ElementId), EscalatorEnvelopeResult> escalatorEnvelopeCache = new();
        Dictionary<string, VerticalHandoverStairInput> handoverStairsByKey = new(StringComparer.Ordinal);
        Dictionary<string, VerticalHandoverEscalatorInput> handoverEscalatorsByKey = new(StringComparer.Ordinal);
        IReadOnlyList<Level> referenceLevels = allLevels.Count > 0 ? allLevels : contexts.Select(x => x.Level).ToList();
        unitExtractor.StairDrawingSettings = _stairDrawingSettings;
        unitExtractor.FloorParts = _floorParts;
        unitExtractor.StairProjectionProfile = _stairProjectionProfile;
        unitExtractor.SubtractEscalatorOpenSoffit = subtractEscalatorOpenSoffit;
        unitExtractor.EscalatorProfiles = escalatorProfiles;
        unitExtractor.ExportedLevelIds = new HashSet<long>(contexts.Select(x => x.Level.Id.Value));
        detailExtractor.StairDrawingSettings = _stairDrawingSettings;
        detailExtractor.StairProjectionProfile = _stairProjectionProfile;
        OpeningExtractor openingExtractor = new(
            _document,
            metadataProvider,
            _zoneCatalog,
            geometryRepairOptions,
            hostSourceDescriptor,
            activeSchemaProfile,
            hostStandardVersion);
        LevelBoundaryBuilder levelBoundaryBuilder = new();

        List<PreparedViewExportData> preparedViews = new(contexts.Count);

        void PrepareSingleView(ViewExportContext context, CancellationToken viewCancellationToken)
        {
            viewCancellationToken.ThrowIfCancellationRequested();
            _floorParts.BeginView();
            unitExtractor.SetGeometryViewContext(context.GeometryView, context.GetOrCreateVerticalFallbackGeometryView);
            detailExtractor.SetGeometryViewContext(context.GeometryView, context.GetOrCreateVerticalFallbackGeometryView);
            List<string> viewWarnings = new();
            GeometryRepairResult geometryRepair = new();
            ExportLevelMetadata levelMetadata = metadataProvider.GetLevelMetadata(context.Level, viewWarnings);
            string levelId = levelMetadata.ExportId;
            if (string.IsNullOrWhiteSpace(levelId))
            {
                viewWarnings.Add(
                    $"View '{context.View.Name}' level '{context.Level.Name}' is missing level_id. Skipping view.");
                warnings.AddRange(viewWarnings);
                return;
            }

            List<ExportPolygon> unitFeatures = new();
            ExportLayer? unitLayer = null;
            ExportLayer? fixtureLayer = featureTypes.HasFlag(ExportFeatureType.Fixture)
                ? LayerDefinition.CreateFixtureLayer(activeSchemaProfile, viewWarnings)
                : null;
            List<ExportPolygon> hostVerticalCirculationFeatures = new();
            HashSet<long> precomputedHostVerticalIds = new();
            Dictionary<long, IReadOnlyList<StairStoreyVisibilityResult>> hostStairVisibilityResults = new();
            IReadOnlyList<NonParametricStairVisibilityResult> hostNonParametricStairResults = Array.Empty<NonParametricStairVisibilityResult>();
            List<EscalatorVisibilityResult> hostEscalatorMouthResults = new();
            List<Geometry> escalatorOpenSoffitSubtractions = new();
            Dictionary<long, Dictionary<long, IReadOnlyList<StairStoreyVisibilityResult>>> linkedStairVisibilityByLinkId = new();
            Dictionary<long, IReadOnlyList<NonParametricStairVisibilityResult>> linkedNonParametricStairsByLinkId = new();
            Dictionary<long, Dictionary<long, VerticalCirculationVisibilityResult>> linkedEscalatorVisibilityByLinkId = new();
            Dictionary<long, List<EscalatorVisibilityResult>> linkedEscalatorMouthsByLinkId = new();
            Dictionary<long, HashSet<long>> handledLinkedMovingIdsByLinkId = new();
            Dictionary<long, UnitExtractor> linkedExtractorsByLinkId = new();
            HostStairOcclusionContext combinedOcclusionContext = HostStairOcclusionContext.Empty;
            if (!RawFloorOnlyDebugMode &&
                (NeedsUnitContext(featureTypes) || featureTypes.HasFlag(ExportFeatureType.Detail)))
            {
                // Prepare linked extractors once per view so linked floor slabs feed BOTH host
                // occlusion and sibling-link occlusion, and linked stair visibility feeds detail step lines.
                foreach (LinkedViewSourceContext linkedSource in context.LinkedSources)
                {
                    if (RevitShowcaseElementFilter.IsShowcaseDocument(linkedSource.LinkedDocument))
                    {
                        continue;
                    }

                    ExportSourceDescriptor linkedDescriptor = ExportSourceDescriptor.CreateLinked(_document, linkedSource);
                    UnitExtractor linkedExtractor = new(
                        linkedSource.LinkedDocument,
                        _zoneCatalog,
                        metadataProvider,
                        linkedSource.SourceDocumentName,
                        floorCategoryResolver,
                        roomCategoryResolver,
                        familyCategoryOverrides,
                        linkedDescriptor,
                        activeSchemaProfile,
                        simplifyEscalatorUnits: options?.SimplifyEscalatorUnits == true)
                    {
                        StairDrawingSettings = _stairDrawingSettings,
                        StairProjectionProfile = _stairProjectionProfile,
                        SubtractEscalatorOpenSoffit = subtractEscalatorOpenSoffit,
                        EscalatorProfiles = escalatorProfiles,
                        FloorParts = _floorParts,
                    };
                    linkedExtractor.SetGeometryViewContext(context.GeometryView, context.GetOrCreateVerticalFallbackGeometryView);
                    linkedExtractorsByLinkId[linkedSource.LinkInstance.Id.Value] = linkedExtractor;
                }

                combinedOcclusionContext = BuildCombinedStairOcclusionContext(
                    levelId,
                    context,
                    unitExtractor,
                    linkedExtractorsByLinkId,
                    hostSourceDescriptor,
                    viewWarnings);
                hostStairVisibilityResults = BuildHostStairVisibilityResults(
                    levelId,
                    context.View,
                    context.Stairs,
                    unitExtractor,
                    combinedOcclusionContext,
                    viewWarnings,
                    options?.SimplifyStairUnits == true);
                Dictionary<long, VerticalCirculationVisibilityResult> hostEscalatorVisibilityResults = BuildEscalatorVisibilityResults(
                    levelId,
                    context.View,
                    _document,
                    context.FamilyUnits,
                    unitExtractor,
                    knownHostLevels,
                    escalatorProfiles,
                    combinedOcclusionContext,
                    transformToHost: null,
                    viewWarnings,
                    precomputedHostVerticalIds,
                    hostEscalatorMouthResults,
                    escalatorOpenSoffitSubtractions,
                    sourceCacheKey: 0L,
                    escalatorEnvelopeCache,
                    linkZOffset: null);
                hostNonParametricStairResults = BuildNonParametricStairVisibilityResults(
                    levelId,
                    context.View,
                    context.NonParametricStairs,
                    unitExtractor,
                    knownHostLevels,
                    combinedOcclusionContext,
                    viewWarnings,
                    precomputedHostVerticalIds,
                    sourceCacheKey: 0L,
                    meshStairAnalysisCache,
                    excludedElementIds: precomputedHostVerticalIds);
                foreach (KeyValuePair<long, IReadOnlyList<StairStoreyVisibilityResult>> kvp in hostStairVisibilityResults)
                {
                    precomputedHostVerticalIds.Add(kvp.Key);
                    for (int s = 0; s < kvp.Value.Count; s++)
                    {
                        VerticalCirculationVisibilityResult stairVis = kvp.Value[s].Visibility;
                        if (stairVis.ExportFeature is ExportPolygon stairFeature)
                        {
                            hostVerticalCirculationFeatures.Add(stairFeature);
                            TryRegisterHandoverStair(handoverStairsByKey, stairFeature, stairVis, referenceLevels);
                        }
                    }
                }

                for (int m = 0; m < hostNonParametricStairResults.Count; m++)
                {
                    VerticalCirculationVisibilityResult meshVis = hostNonParametricStairResults[m].Visibility;
                    if (meshVis.ExportFeature is ExportPolygon meshStairFeature)
                    {
                        hostVerticalCirculationFeatures.Add(meshStairFeature);
                        TryRegisterHandoverStair(handoverStairsByKey, meshStairFeature, meshVis, referenceLevels);
                    }
                }

                foreach (KeyValuePair<long, VerticalCirculationVisibilityResult> kvp in hostEscalatorVisibilityResults)
                {
                    precomputedHostVerticalIds.Add(kvp.Key);
                    if (kvp.Value.ExportFeature is ExportPolygon escalatorFeature)
                    {
                        hostVerticalCirculationFeatures.Add(escalatorFeature);
                        TryRegisterHandoverEscalator(handoverEscalatorsByKey, escalatorFeature, kvp.Value, referenceLevels);
                    }
                }

                foreach (LinkedViewSourceContext linkedSource in context.LinkedSources)
                {
                    viewCancellationToken.ThrowIfCancellationRequested();
                    long linkId = linkedSource.LinkInstance.Id.Value;
                    if (!linkedExtractorsByLinkId.TryGetValue(linkId, out UnitExtractor? linkedUnitExtractor))
                    {
                        continue;
                    }

                    linkedStairVisibilityByLinkId[linkId] = BuildLinkedStairVisibilityResults(
                        levelId,
                        context.View,
                        linkedSource.Stairs,
                        linkedUnitExtractor,
                        linkedSource.TransformToHost,
                        combinedOcclusionContext,
                        viewWarnings,
                        options?.SimplifyStairUnits == true);
                    HashSet<long> handledLinkedMovingIds = new();
                    List<EscalatorVisibilityResult> linkedEscMouths = new();
                    linkedEscalatorVisibilityByLinkId[linkId] = BuildEscalatorVisibilityResults(
                        levelId,
                        context.View,
                        linkedSource.LinkedDocument,
                        linkedSource.FamilyUnits,
                        linkedUnitExtractor,
                        knownHostLevels,
                        escalatorProfiles,
                        combinedOcclusionContext,
                        linkedSource.TransformToHost,
                        viewWarnings,
                        handledLinkedMovingIds,
                        linkedEscMouths,
                        escalatorOpenSoffitSubtractions,
                        sourceCacheKey: linkId,
                        escalatorEnvelopeCache,
                        linkZOffset: linkedSource.TransformToHost.Origin.Z);
                    linkedEscalatorMouthsByLinkId[linkId] = linkedEscMouths;
                    handledLinkedMovingIdsByLinkId[linkId] = handledLinkedMovingIds;

                    linkedNonParametricStairsByLinkId[linkId] = BuildNonParametricStairVisibilityResults(
                        levelId,
                        context.View,
                        linkedSource.NonParametricStairs,
                        linkedUnitExtractor,
                        knownHostLevels,
                        combinedOcclusionContext,
                        viewWarnings,
                        handledIds: null,
                        sourceCacheKey: linkId,
                        meshStairAnalysisCache,
                        excludedElementIds: handledLinkedMovingIds);

                    foreach (IReadOnlyList<StairStoreyVisibilityResult> linkedStairEntries in linkedStairVisibilityByLinkId[linkId].Values)
                    {
                        for (int s = 0; s < linkedStairEntries.Count; s++)
                        {
                            if (linkedStairEntries[s].Visibility.ExportFeature is ExportPolygon linkedStairFeature)
                            {
                                TryRegisterHandoverStair(handoverStairsByKey, linkedStairFeature, linkedStairEntries[s].Visibility, referenceLevels);
                            }
                        }
                    }

                    foreach (NonParametricStairVisibilityResult linkedMesh in linkedNonParametricStairsByLinkId[linkId])
                    {
                        if (linkedMesh.Visibility.ExportFeature is ExportPolygon linkedMeshFeature)
                        {
                            TryRegisterHandoverStair(handoverStairsByKey, linkedMeshFeature, linkedMesh.Visibility, referenceLevels);
                        }
                    }

                    foreach (VerticalCirculationVisibilityResult linkedEsc in linkedEscalatorVisibilityByLinkId[linkId].Values)
                    {
                        if (linkedEsc.ExportFeature is ExportPolygon linkedEscFeature)
                        {
                            TryRegisterHandoverEscalator(handoverEscalatorsByKey, linkedEscFeature, linkedEsc, referenceLevels);
                        }
                    }
                }
            }

            if (NeedsUnitContext(featureTypes))
            {
                bool collectFloorCandidates =
                    unitGeometrySource == UnitGeometrySource.Floors ||
                    unitAttributeSource == UnitAttributeSource.Floors ||
                    (unitAttributeSource == UnitAttributeSource.Hybrid && unitGeometrySource == UnitGeometrySource.Floors);
                bool collectRoomCandidates =
                    unitGeometrySource == UnitGeometrySource.Rooms ||
                    unitAttributeSource == UnitAttributeSource.Rooms ||
                    unitAttributeSource == UnitAttributeSource.Hybrid;

                ExportLayer rawFloorUnitLayer = LayerDefinition.CreateUnitLayer(activeSchemaProfile, viewWarnings);
                ExportLayer rawRoomUnitLayer = LayerDefinition.CreateUnitLayer(activeSchemaProfile, viewWarnings);
                ExportLayer supplementalUnitLayer = LayerDefinition.CreateUnitLayer(activeSchemaProfile, viewWarnings);

                if (collectRoomCandidates)
                {
                    AddRoomUnits(
                        levelId,
                        context.Rooms,
                        unitExtractor,
                        rawRoomUnitLayer,
                        options?.RoomCategoryParameterName ?? "Name",
                        context.View.Name,
                        viewWarnings);
                    foreach (string excludedRoomWarning in ExcludedRoomAnalyzer.FormatWarnings(
                        context.View.Name,
                        context.Level.Name,
                        context.ExcludedRooms))
                    {
                        viewWarnings.Add(excludedRoomWarning);
                    }
                }

                if (collectFloorCandidates)
                {
                    AddFloorUnits(levelId, context.Floors, unitExtractor, rawFloorUnitLayer, context.View.Name, viewWarnings);
                }

                if (!RawFloorOnlyDebugMode)
                {
                    AddVerticalCirculationUnits(
                        hostVerticalCirculationFeatures,
                        supplementalUnitLayer);
                    AddFamilyUnits(
                        levelId,
                        context.View,
                        context.FamilyUnits,
                        unitExtractor,
                        supplementalUnitLayer,
                        fixtureLayer,
                        activeSchemaProfile,
                        hostStandardVersion,
                        viewWarnings,
                        precomputedHostVerticalIds);
                    AddColumns(levelId, context.View, context.Columns, unitExtractor, supplementalUnitLayer, viewWarnings);
                }

                AddLinkedUnitFeatures(
                    context,
                    levelId,
                    metadataProvider,
                    floorCategoryResolver,
                    roomCategoryResolver,
                    familyCategoryOverrides,
                    options?.RoomCategoryParameterName ?? "Name",
                    activeSchemaProfile,
                    combinedOcclusionContext,
                    linkedExtractorsByLinkId,
                    linkedStairVisibilityByLinkId,
                    linkedNonParametricStairsByLinkId,
                    linkedEscalatorVisibilityByLinkId,
                    handledLinkedMovingIdsByLinkId,
                    collectFloorCandidates ? rawFloorUnitLayer : null,
                    collectRoomCandidates ? rawRoomUnitLayer : null,
                    RawFloorOnlyDebugMode ? null : supplementalUnitLayer,
                    fixtureLayer,
                    viewWarnings,
                    options?.SimplifyStairUnits == true,
                    options?.SimplifyEscalatorUnits == true);

                List<ExportPolygon> rawUnitFeatures = UnitFeatureComposer.Compose(
                        rawFloorUnitLayer.Features.OfType<ExportPolygon>().ToList(),
                        rawRoomUnitLayer.Features.OfType<ExportPolygon>().ToList(),
                        unitGeometrySource,
                        unitAttributeSource)
                    .ToList();
                rawUnitFeatures.AddRange(supplementalUnitLayer.Features.OfType<ExportPolygon>());
                unitFeatures = RawFloorOnlyDebugMode
                    ? rawUnitFeatures
                    : NormalizeUnitFeatures(
                        rawUnitFeatures,
                        geometryRepairOptions,
                        geometryRepair,
                        viewWarnings,
                        escalatorOpenSoffitSubtractions);

                unitLayer = LayerDefinition.CreateUnitLayer(activeSchemaProfile, viewWarnings);
                foreach (ExportPolygon feature in unitFeatures)
                {
                    if (UnitCategoryFilter.ShouldInclude(GetCategory(feature), options?.UnitCategories))
                    {
                        unitLayer.AddFeature(feature);
                    }
                }
            }

            ExportLayer? detailLayer = null;
            if (featureTypes.HasFlag(ExportFeatureType.Detail))
            {
                detailLayer = LayerDefinition.CreateDetailLayer(activeSchemaProfile, viewWarnings);
                foreach (ExportLineString detailFeature in detailExtractor.ExtractForLevel(
                             context.Level,
                             levelId,
                             context.DetailCurves,
                             context.Stairs,
                             geometryRepair,
                             viewWarnings,
                             context.View,
                             context.View.Name,
                             hostStairVisibilityResults,
                             skipLevelFilter: false,
                             nonParametricStairResults: hostNonParametricStairResults,
                             escalatorVisibilityResults: hostEscalatorMouthResults))
                {
                    detailLayer.AddFeature(detailFeature);
                }

                AddLinkedDetailFeatures(
                    context,
                    levelId,
                    geometryRepairOptions,
                    geometryRepair,
                    detailLayer,
                    activeSchemaProfile,
                    linkedStairVisibilityByLinkId,
                    linkedNonParametricStairsByLinkId,
                    linkedEscalatorMouthsByLinkId,
                    viewWarnings);
            }

            ExportLayer? openingLayer = null;
            if (featureTypes.HasFlag(ExportFeatureType.Opening))
            {
                openingLayer = LayerDefinition.CreateOpeningLayer(activeSchemaProfile, viewWarnings);
                foreach (ExportLineString openingFeature in openingExtractor.ExtractForLevel(
                             context.Level,
                             levelId,
                             context.Openings,
                             unitFeatures,
                             geometryRepair,
                             viewWarnings,
                             context.View.Name,
                             skipLevelFilter: false,
                             context.Stairs,
                             hostStairVisibilityResults,
                             hostNonParametricStairResults,
                             emitStairMouthOpenings,
                             hostEscalatorMouthResults,
                             context.WallCuts))
                {
                    openingLayer.AddFeature(openingFeature);
                }

                AddLinkedOpeningFeatures(
                    context,
                    levelId,
                    metadataProvider,
                    geometryRepairOptions,
                    unitFeatures,
                    geometryRepair,
                    openingLayer,
                    activeSchemaProfile,
                    linkedStairVisibilityByLinkId,
                    linkedNonParametricStairsByLinkId,
                    linkedEscalatorMouthsByLinkId,
                    emitStairMouthOpenings,
                    viewWarnings);
            }

            int levelOrdinal = ordinalByLevelId.TryGetValue(context.Level.Id.Value, out int computedOrdinal)
                ? computedOrdinal
                : 0;
            ExportLayer? levelLayer = null;
            if (featureTypes.HasFlag(ExportFeatureType.Level))
            {
                levelLayer = LayerDefinition.CreateLevelLayer(activeSchemaProfile, viewWarnings);
                if (levelBoundaryBuilder.TryBuild(
                        context.Level,
                        levelId,
                        levelOrdinal,
                        unitFeatures,
                        hostSourceDocumentKey,
                        hostSourceDocumentName,
                        levelMetadata.HasPersistedId,
                        activeSchemaProfile,
                        context.View.Name,
                        geometryRepairOptions.LevelBoundaryGapClosingThresholdMeters,
                        geometryRepairOptions.LevelBoundaryMaxHoleSizeMeters,
                        viewWarnings,
                        out ExportPolygon? levelBoundary) &&
                    levelBoundary != null)
                {
                    levelLayer.AddFeature(levelBoundary);
                }
                else
                {
                    viewWarnings.Add($"Level boundary could not be derived for view '{context.View.Name}'.");
                }
            }

            ExportLayer? uniqueUnitLayer = EnsureUniqueUnitKeys(
                unitLayer,
                handoverStairsByKey,
                handoverEscalatorsByKey);
            warnings.AddRange(viewWarnings);
            preparedViews.Add(
                new PreparedViewExportData(
                    context.View,
                    context.Level,
                    levelId,
                    levelOrdinal,
                    uniqueUnitLayer,
                    EnsureUniqueKeys(detailLayer),
                    EnsureUniqueKeys(openingLayer),
                    EnsureUniqueKeys(levelLayer),
                    EnsureUniqueKeys(fixtureLayer),
                    geometryRepair,
                    viewWarnings.ToList()));
        }

        FloorExportPreparationResult Finish(CancellationToken finishCancellationToken)
        {
            finishCancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<VerticalHandoverShaftInput> handoverShafts = BuildHandoverShafts(
                preparedViews,
                referenceLevels,
                metadataProvider,
                warnings);
            return new FloorExportPreparationResult(
                preparedViews,
                warnings,
                handoverStairsByKey.Values.ToList(),
                handoverEscalatorsByKey.Values.ToList(),
                handoverShafts);
        }

        return new FloorExportViewBatchPreparer(contexts, PrepareSingleView, Finish);
    }

    internal sealed class FloorExportViewBatchPreparer
    {
        private readonly IReadOnlyList<ViewExportContext> _contexts;
        private readonly string[] _viewNames;
        private readonly Action<ViewExportContext, CancellationToken> _prepareOne;
        private readonly Func<CancellationToken, FloorExportPreparationResult> _finish;
        private int _nextIndex;

        public FloorExportViewBatchPreparer(
            IReadOnlyList<ViewExportContext> contexts,
            Action<ViewExportContext, CancellationToken> prepareOne,
            Func<CancellationToken, FloorExportPreparationResult> finish)
        {
            _contexts = contexts;
            _viewNames = contexts.Select(context => context.View.Name ?? string.Empty).ToArray();
            _prepareOne = prepareOne;
            _finish = finish;
        }

        public int TotalCount => _contexts.Count;

        public int CompletedCount => _nextIndex;

        public bool HasMoreViews => _nextIndex < _contexts.Count;

        public string? CurrentViewName => HasMoreViews ? _viewNames[_nextIndex] : null;

        public void PrepareNextView(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!HasMoreViews)
            {
                return;
            }

            ViewExportContext context = _contexts[_nextIndex++];
            _prepareOne(context, cancellationToken);
        }

        public FloorExportPreparationResult Finish(CancellationToken cancellationToken = default)
        {
            return _finish(cancellationToken);
        }
    }

    public PreparedViewExportData PrepareView(
        ViewPlan view,
        ExportFeatureType featureTypes,
        IExportMetadataProvider metadataProvider,
        FloorExportPreparationOptions? options = null)
    {
        FloorExportPreparationResult result = PrepareViews(new[] { view }, featureTypes, metadataProvider, options);
        if (result.Views.Count == 0)
        {
            throw new InvalidOperationException("The selected view did not produce any prepared export data.");
        }

        return result.Views[0];
    }

    private static ExportLayer? EnsureUniqueKeys(ExportLayer? layer)
    {
        return layer == null ? null : RevitKey.EnsureUnique(layer);
    }

    private static ExportLayer? EnsureUniqueUnitKeys(
        ExportLayer? unitLayer,
        IDictionary<string, VerticalHandoverStairInput> handoverStairsByKey,
        IDictionary<string, VerticalHandoverEscalatorInput> handoverEscalatorsByKey)
    {
        if (unitLayer == null)
        {
            return null;
        }

        ExportLayer reconciled = VerticalKeyReconciler.EnsureUniqueAndReconcile(
            unitLayer,
            out IReadOnlyDictionary<string, string> rekeyedGroups);

        foreach (KeyValuePair<string, string> kvp in rekeyedGroups)
        {
            if (handoverStairsByKey.TryGetValue(kvp.Key, out VerticalHandoverStairInput? stair) &&
                !handoverStairsByKey.ContainsKey(kvp.Value))
            {
                handoverStairsByKey.Remove(kvp.Key);
                handoverStairsByKey[kvp.Value] = new VerticalHandoverStairInput(
                    groupKey: kvp.Value,
                    spec: stair.Spec,
                    baseLevelLabel: stair.BaseLevelLabel,
                    topLevelLabel: stair.TopLevelLabel,
                    stairsTypeName: stair.StairsTypeName);
            }

            if (handoverEscalatorsByKey.TryGetValue(kvp.Key, out VerticalHandoverEscalatorInput? escalator) &&
                !handoverEscalatorsByKey.ContainsKey(kvp.Value))
            {
                handoverEscalatorsByKey.Remove(kvp.Key);
                handoverEscalatorsByKey[kvp.Value] = escalator.WithGroupKey(kvp.Value);
            }
        }

        return reconciled;
    }

    private static bool NeedsUnitContext(ExportFeatureType featureTypes)
    {
        return featureTypes.HasFlag(ExportFeatureType.Unit) ||
               featureTypes.HasFlag(ExportFeatureType.Opening) ||
               featureTypes.HasFlag(ExportFeatureType.Level) ||
               featureTypes.HasFlag(ExportFeatureType.Fixture);
    }


    private static void AddRoomUnits(
        string levelId,
        IReadOnlyList<Room> rooms,
        UnitExtractor extractor,
        ExportLayer unitLayer,
        string roomCategoryParameterName,
        string? viewName,
        ICollection<string> warnings)
    {
        foreach (Room room in rooms)
        {
            if (!extractor.TryCreateRoomUnit(room, levelId, roomCategoryParameterName, viewName, warnings, out ExportPolygon? feature) ||
                feature == null)
            {
                continue;
            }

            unitLayer.AddFeature(feature);
        }
    }

    private static void AddFloorUnits(
        string levelId,
        IReadOnlyList<Floor> floors,
        UnitExtractor extractor,
        ExportLayer unitLayer,
        string? viewName,
        ICollection<string> warnings)
    {
        foreach (Floor floor in floors)
        {
            if (!extractor.TryCreateFloorUnits(
                    floor,
                    levelId,
                    viewName,
                    warnings,
                    out IReadOnlyList<ExportPolygon> features))
            {
                continue;
            }

            foreach (ExportPolygon feature in features)
            {
                unitLayer.AddFeature(feature);
            }
        }
    }

    private static void AddVerticalCirculationUnits(
        IEnumerable<ExportPolygon> features,
        ExportLayer unitLayer)
    {
        foreach (ExportPolygon feature in features)
        {
            unitLayer.AddFeature(feature);
        }
    }

    private static void AddFamilyUnits(
        string levelId,
        ViewPlan view,
        IReadOnlyList<FamilyInstance> familyUnits,
        UnitExtractor extractor,
        ExportLayer unitLayer,
        ExportLayer? fixtureLayer,
        SchemaProfile schemaProfile,
        int? standardVersion,
        ICollection<string> warnings,
        ICollection<long>? skippedSourceElementIds = null)
    {
        foreach (FamilyInstance familyUnit in familyUnits)
        {
            if (skippedSourceElementIds != null && skippedSourceElementIds.Contains(familyUnit.Id.Value))
            {
                continue;
            }

            if (extractor.TryCreateFamilyUnit(familyUnit, view, levelId, warnings, out ExportPolygon? feature, out string? resolvedCategory) &&
                feature != null)
            {
                bool isFixture = string.Equals(resolvedCategory, "fixture", StringComparison.OrdinalIgnoreCase);
                if (isFixture)
                {
                    if (fixtureLayer != null)
                    {
                        fixtureLayer.AddFeature(RemapToFixtureAttributes(feature, familyUnit, view.Name, schemaProfile, standardVersion, warnings));
                    }
                }
                else
                {
                    unitLayer.AddFeature(feature);
                }
            }
        }
    }

    private static void AddColumns(
        string levelId,
        ViewPlan view,
        IReadOnlyList<FamilyInstance> columns,
        UnitExtractor extractor,
        ExportLayer unitLayer,
        ICollection<string> warnings)
    {
        foreach (FamilyInstance column in columns)
        {
            if (extractor.TryCreateColumnUnit(column, view, levelId, warnings, out ExportPolygon? feature) &&
                feature != null)
            {
                unitLayer.AddFeature(feature);
            }
        }
    }

    private static List<SlabOcclusionInput> BuildFloorSlabEntries(
        string levelId,
        IReadOnlyList<Floor> floors,
        IReadOnlyDictionary<long, Geometry> floorHostedOpeningMasks,
        UnitExtractor extractor,
        Transform? transformToHost,
        double fallbackLevelElevationMeters,
        string? viewName,
        ICollection<string> warnings)
    {
        List<SlabOcclusionInput> entries = new();
        if (floors.Count == 0)
        {
            return entries;
        }

        foreach (Floor floor in floors)
        {
            if (!extractor.TryCreateFloorUnits(floor, levelId, viewName, warnings, out IReadOnlyList<ExportPolygon> features))
            {
                continue;
            }

            List<Geometry> geometries = new();
            for (int i = 0; i < features.Count; i++)
            {
                Geometry geometry = ToMultiPolygonGeometry(features[i]);
                if (!geometry.IsEmpty)
                {
                    geometries.Add(geometry);
                }
            }

            if (geometries.Count == 0)
            {
                continue;
            }

            Geometry unioned = SafeUnion(geometries, warnings);
            if (unioned.IsEmpty)
            {
                continue;
            }

            double slabTopZMeters = TryGetFloorTopElevationHostMeters(floor, transformToHost) ?? fallbackLevelElevationMeters;
            floorHostedOpeningMasks.TryGetValue(floor.Id.Value, out Geometry? hostedOpeningMask);
            entries.Add(new SlabOcclusionInput(unioned, slabTopZMeters, hostedOpeningMask));
        }

        return entries;
    }

    private HostStairOcclusionContext BuildCombinedStairOcclusionContext(
        string levelId,
        ViewExportContext context,
        UnitExtractor hostExtractor,
        IReadOnlyDictionary<long, UnitExtractor> linkedExtractorsByLinkId,
        ExportSourceDescriptor hostSourceDescriptor,
        ICollection<string> warnings)
    {
        double levelElevationMeters = context.Level.ProjectElevation * FeetToMeters;
        SharedCoordinateProjector hostProjector = new(hostSourceDescriptor.ProjectionProjectLocation);

        List<ShaftOpeningInput> shaftOpenings = new();
        Dictionary<long, Geometry> hostFloorOpenings = CollectDocumentSlabOpenings(
            context.HostOpenings,
            point => hostProjector.ProjectPoint(point),
            transformToHost: null,
            shaftOpenings,
            warnings);

        List<SlabOcclusionInput> slabEntries = BuildFloorSlabEntries(
            levelId,
            context.Floors,
            hostFloorOpenings,
            hostExtractor,
            transformToHost: null,
            levelElevationMeters,
            context.View.Name,
            warnings);

        foreach (LinkedViewSourceContext linkedSource in context.LinkedSources)
        {
            if (RevitShowcaseElementFilter.IsShowcaseDocument(linkedSource.LinkedDocument))
            {
                continue;
            }

            Transform linkTransform = linkedSource.TransformToHost;
            Dictionary<long, Geometry> linkedFloorOpenings = CollectDocumentSlabOpenings(
                linkedSource.SlabOpenings,
                point => hostProjector.ProjectPoint(linkTransform.OfPoint(point)),
                linkTransform,
                shaftOpenings,
                warnings);

            if (linkedSource.Floors.Count == 0 ||
                !linkedExtractorsByLinkId.TryGetValue(linkedSource.LinkInstance.Id.Value, out UnitExtractor? linkedExtractor))
            {
                continue;
            }

            slabEntries.AddRange(BuildFloorSlabEntries(
                levelId,
                linkedSource.Floors,
                linkedFloorOpenings,
                linkedExtractor,
                linkTransform,
                levelElevationMeters,
                context.View.Name,
                warnings));
        }

        return new HostStairOcclusionContext(slabEntries, shaftOpenings);
    }

    private Dictionary<long, IReadOnlyList<StairStoreyVisibilityResult>> BuildHostStairVisibilityResults(
        string levelId,
        ViewPlan view,
        IReadOnlyList<Stairs> stairs,
        UnitExtractor extractor,
        HostStairOcclusionContext occlusionContext,
        ICollection<string> warnings,
        bool simplifyStairUnits)
    {
        Dictionary<long, IReadOnlyList<StairStoreyVisibilityResult>> results = new();
        double fallbackLevelElevationMeters = (view.GenLevel?.ProjectElevation ?? 0d) * FeetToMeters;
        Dictionary<long, IReadOnlyList<(MultistoryStairStorey Storey, StairFloorSide Side)>> activeMultistoryByStairId = new();
        for (int i = 0; i < stairs.Count; i++)
        {
            if (StairDrawingPieces.TryExpandMultistoryStoreys(stairs[i], out IReadOnlyList<MultistoryStairStorey> expanded))
            {
                activeMultistoryByStairId[stairs[i].Id.Value] =
                    StairDrawingPieces.ResolveActiveMultistoryStoreys(stairs[i], view, point => point, expanded);
            }
        }

        // Unified ProjectStack batch across ALL host stairs on this level (pinned multistory storeys,
        // unpinned multistory members sharing MultistoryStairsId, and single-storey stairs).
        Dictionary<StairStoreySlotKey, VerticalCirculationVisibilityResult> unifiedStacked =
            extractor.ResolveAllParametricStairsBatchVisibility(stairs, activeMultistoryByStairId, view);

        foreach (Stairs stair in stairs)
        {
            List<StairStoreyVisibilityResult> stairEntries = new();
            if (activeMultistoryByStairId.TryGetValue(stair.Id.Value, out IReadOnlyList<(MultistoryStairStorey Storey, StairFloorSide Side)>? activeStoreys))
            {
                foreach ((MultistoryStairStorey storey, StairFloorSide side) in activeStoreys)
                {
                    StairStoreySlotKey slotKey = new(stair.Id.Value, storey.BaseLevelId);
                    if (!unifiedStacked.TryGetValue(slotKey, out VerticalCirculationVisibilityResult? visibility) &&
                        !extractor.TryResolveStairVisibilityForSide(stair, view, side, warnings, out visibility))
                    {
                        continue;
                    }

                    double minZMeters = storey.BottomElevationFeet * FeetToMeters;
                    double maxZMeters = storey.TopElevationFeet * FeetToMeters;
                    StairStoreyVisibilityResult? entry = FinalizeHostStairStorey(
                        stair,
                        storey,
                        side,
                        minZMeters,
                        maxZMeters,
                        levelId,
                        view,
                        visibility,
                        extractor,
                        occlusionContext,
                        warnings,
                        simplifyStairUnits);
                    if (entry != null)
                    {
                        stairEntries.Add(entry);
                    }
                }
            }
            else
            {
                StairStoreySlotKey singleSlot = new(stair.Id.Value, multistoryBaseLevelId: null);
                if (unifiedStacked.TryGetValue(singleSlot, out VerticalCirculationVisibilityResult? visibility) ||
                    extractor.TryResolveStairVisibility(stair, view, warnings, out visibility))
                {
                    double minZMeters = fallbackLevelElevationMeters;
                    double maxZMeters = fallbackLevelElevationMeters;
                    if (StairDrawingPieces.TryGetStairElevationSpanHostFeet(
                            stair,
                            point => point,
                            storey: null,
                            out double bottomFeet,
                            out double topFeet))
                    {
                        minZMeters = bottomFeet * FeetToMeters;
                        maxZMeters = topFeet * FeetToMeters;
                    }

                    StairStoreyVisibilityResult? entry = FinalizeHostStairStorey(
                        stair,
                        multistoryStorey: null,
                        forcedSide: null,
                        minZMeters,
                        maxZMeters,
                        levelId,
                        view,
                        visibility,
                        extractor,
                        occlusionContext,
                        warnings,
                        simplifyStairUnits);
                    if (entry != null)
                    {
                        stairEntries.Add(entry);
                    }
                }
            }

            if (stairEntries.Count > 0)
            {
                results[stair.Id.Value] = stairEntries;
            }
        }

        return results;
    }

    private static IReadOnlyList<NonParametricStairVisibilityResult> BuildNonParametricStairVisibilityResults(
        string levelId,
        ViewPlan view,
        IReadOnlyList<Element> nonParametricStairs,
        UnitExtractor extractor,
        IReadOnlyList<KnownLevelElevation> knownHostLevels,
        HostStairOcclusionContext occlusionContext,
        ICollection<string> warnings,
        ISet<long>? handledIds,
        long sourceCacheKey,
        IDictionary<(long SourceKey, long ElementId), MeshStairAnalysisResult> analysisCache,
        ISet<long>? excludedElementIds = null)
    {
        List<NonParametricStairVisibilityResult> finalized = new();
        if (nonParametricStairs == null || nonParametricStairs.Count == 0)
        {
            return finalized;
        }

        // Skip any element already consumed as a moving-circulation parent or disaggregated subcomponent.
        List<Element> eligible = new(nonParametricStairs.Count);
        for (int i = 0; i < nonParametricStairs.Count; i++)
        {
            Element? elem = nonParametricStairs[i];
            if (elem == null)
            {
                continue;
            }

            if (excludedElementIds != null && excludedElementIds.Contains(elem.Id.Value))
            {
                continue;
            }

            eligible.Add(elem);
            handledIds?.Add(elem.Id.Value);
        }

        if (eligible.Count == 0)
        {
            return finalized;
        }

        IReadOnlyList<NonParametricStairVisibilityResult> projected = extractor.ResolveNonParametricStairsForLevel(
            eligible,
            view,
            knownHostLevels,
            warnings,
            sourceCacheKey,
            analysisCache);

        for (int i = 0; i < projected.Count; i++)
        {
            NonParametricStairVisibilityResult entry = projected[i];

            VerticalCirculationVisibilityResult? occluded = ApplyDirectionalVerticalOcclusion(
                "Stairs",
                entry.SourceElement.Id.Value,
                stair: null,
                entry.MinElevationMeters,
                entry.MaxElevationMeters,
                view.GenLevel,
                levelId,
                entry.Visibility,
                occlusionContext,
                extractor,
                warnings);
            if (occluded == null)
            {
                continue;
            }

            if (!extractor.TryCreateNonParametricStairUnit(
                    entry.SourceElement,
                    occluded.VisiblePolygons,
                    levelId,
                    view.Name,
                    warnings,
                    out ExportPolygon? feature,
                    entry.MinElevationMeters,
                    entry.MaxElevationMeters) ||
                feature == null)
            {
                continue;
            }

            // Sync VisiblePolygons and Geometry with any 3D section-box clip applied to feature.Polygons
            // so DetailExtractor and OpeningExtractor clip risers, break lines, and mouths identically.
            Geometry? clippedGeometry = UnionPolygonsToGeometry(feature.Polygons, warnings);
            VerticalCirculationVisibilityResult syncedVisibility =
                clippedGeometry != null && !clippedGeometry.IsEmpty
                    ? occluded.WithClippedPolygons(feature.Polygons, clippedGeometry)
                    : occluded;

            ExportPolygon attributedFeature = ApplyVerticalCirculationVisibilityAttributes(
                feature,
                syncedVisibility,
                out VerticalCirculationExportAttributes? exportAttributes);
            finalized.Add(new NonParametricStairVisibilityResult(
                entry.SourceElement,
                syncedVisibility.WithExportFeature(attributedFeature, exportAttributes),
                entry.MinElevationMeters,
                entry.MaxElevationMeters));
        }

        return finalized;
    }

    private StairStoreyVisibilityResult? FinalizeHostStairStorey(
        Stairs stair,
        MultistoryStairStorey? multistoryStorey,
        StairFloorSide? forcedSide,
        double elementMinZMeters,
        double elementMaxZMeters,
        string levelId,
        ViewPlan view,
        VerticalCirculationVisibilityResult visibility,
        UnitExtractor extractor,
        HostStairOcclusionContext occlusionContext,
        ICollection<string> warnings,
        bool simplifyStairUnits)
    {
        VerticalCirculationVisibilityResult? occludedVisibility = ApplyDirectionalVerticalOcclusion(
            "Stairs",
            stair.Id.Value,
            stair,
            elementMinZMeters,
            elementMaxZMeters,
            view.GenLevel,
            levelId,
            visibility,
            occlusionContext,
            extractor,
            warnings);
        if (occludedVisibility == null)
        {
            return null;
        }

        VerticalCirculationVisibilityResult finalVisibility = occludedVisibility;

        // The drawing rule already gives single-path stairs their final shape. Run multi-run
        // simplification whenever SimplifyStairUnits is requested OR as a parametric fallback
        // for branching T/Y stairs (parallel runs) and non-DrawingRule multistory storeys.
        bool shouldSimplifyFallback = !simplifyStairUnits &&
                                      (forcedSide.HasValue || StairDrawingPieces.HasParallelRuns(stair));
        if ((simplifyStairUnits || shouldSimplifyFallback) &&
            finalVisibility.SourceKind != VerticalCirculationVisibilitySourceKind.DrawingRule &&
            finalVisibility.SourceKind != VerticalCirculationVisibilitySourceKind.MeshFallback)
        {
            List<Polygon2D>? simplified = extractor.TrySimplifyStairPolygons(
                stair,
                view.GenLevel,
                finalVisibility.VisiblePolygons,
                warnings,
                forcedSide);
            if (simplified == null || simplified.Count == 0)
            {
                if (simplifyStairUnits)
                {
                    return null;
                }
            }
            else
            {
                Geometry? simplifiedGeometry = UnionPolygonsToGeometry(simplified, warnings);
                if (simplifiedGeometry == null || simplifiedGeometry.IsEmpty)
                {
                    if (simplifyStairUnits)
                    {
                        warnings.Add($"Stairs {stair.Id.Value} simplified geometry could not be unioned; skipping.");
                        return null;
                    }
                }
                else
                {
                    finalVisibility = new VerticalCirculationVisibilityResult(
                        simplified,
                        finalVisibility.SourceKind,
                        simplifiedGeometry.Area,
                        finalVisibility.EvidenceCount,
                        finalVisibility.CoveredEvidenceCount,
                        finalVisibility.EvidenceCoverageRatio,
                        finalVisibility.CandidateCount,
                        finalVisibility.MaskApplied,
                        finalVisibility.Warning,
                        simplifiedGeometry,
                        finalVisibility.Evidence,
                        finalVisibility.OverCoverageArea);
                }
            }
        }

        if (!extractor.TryCreateStairsUnit(
                stair,
                finalVisibility.VisiblePolygons,
                levelId,
                view.Name,
                warnings,
                out ExportPolygon? feature,
                multistoryStorey) ||
            feature == null)
        {
            return null;
        }

        // Sync VisiblePolygons and Geometry with any 3D section-box clip applied inside TryCreateStairsUnit
        // so DetailExtractor and OpeningExtractor clip risers, break lines, and mouths identically.
        Geometry? clippedGeometry = UnionPolygonsToGeometry(feature.Polygons, warnings);
        if (clippedGeometry != null && !clippedGeometry.IsEmpty)
        {
            finalVisibility = finalVisibility.WithClippedPolygons(feature.Polygons, clippedGeometry);
        }

        ExportPolygon attributedFeature = ApplyVerticalCirculationVisibilityAttributes(
            feature,
            finalVisibility,
            out VerticalCirculationExportAttributes? exportAttributes);
        return new StairStoreyVisibilityResult(
            finalVisibility.WithExportFeature(attributedFeature, exportAttributes),
            multistoryStorey,
            forcedSide);
    }

    private Dictionary<long, VerticalCirculationVisibilityResult> BuildEscalatorVisibilityResults(
        string levelId,
        ViewPlan view,
        Document sourceDocument,
        IReadOnlyList<FamilyInstance> familyUnits,
        UnitExtractor extractor,
        IReadOnlyList<KnownLevelElevation> knownHostLevels,
        EscalatorProfileCatalog profileCatalog,
        HostStairOcclusionContext occlusionContext,
        Transform? transformToHost,
        ICollection<string> warnings,
        ISet<long> handledMovingCirculationIds,
        ICollection<EscalatorVisibilityResult> mouthResults,
        ICollection<Geometry> openSoffitSubtractions,
        long sourceCacheKey,
        IDictionary<(long SourceKey, long ElementId), EscalatorEnvelopeResult> envelopeCache,
        double? linkZOffset)
    {
        Dictionary<long, VerticalCirculationVisibilityResult> results = new();
        IReadOnlyList<ResolvedRevitEscalatorTarget> targets = RevitEscalatorAdapter.ExpandMovingCirculationTargets(
            familyUnits,
            sourceDocument,
            extractor,
            handledMovingCirculationIds,
            profileCatalog);
        if (targets.Count == 0)
        {
            return results;
        }

        string? hostLevelKey = view?.GenLevel != null
            ? RevitMeshStairCollector.FormatLevelId(view.GenLevel.Id.Value)
            : null;
        double viewLevelMeters = (view?.GenLevel?.ProjectElevation ?? 0d) * FeetToMeters;
        EscalatorAnalysisOptions solverOptions = extractor.BuildEscalatorAnalysisOptions();
        Func<XYZ, Point2D> projectPoint = extractor.GetProjectPointDelegate();
        Func<XYZ, XYZ> toHost = extractor.GetTransformToHostDelegate();

        // Pre-solve targets and track disaggregated banks so if EVERY child lane of a parent
        // fails TrySolveEnvelope (e.g. non-walkable nested subcomponents), we fall back to solving
        // the parent instance instead of dropping the escalator.
        List<(ResolvedRevitEscalatorTarget Target, bool SolvedByEnvelope, EscalatorEnvelopeResult? Envelope)> resolvedRuns = new(targets.Count);
        Dictionary<long, (ResolvedRevitEscalatorTarget ParentTarget, int SolvedCount)> disaggregatedBankStates = new();

        for (int i = 0; i < targets.Count; i++)
        {
            ResolvedRevitEscalatorTarget target = targets[i];
            handledMovingCirculationIds.Add(target.Instance.Id.Value);

            bool solvedByEnvelope = RevitEscalatorAdapter.TrySolveEnvelope(
                target,
                projectPoint,
                toHost,
                knownHostLevels,
                profileCatalog,
                solverOptions,
                warnings,
                sourceCacheKey,
                envelopeCache,
                out EscalatorEnvelopeResult envelope);

            resolvedRuns.Add((target, solvedByEnvelope, envelope));

            if (target.DisaggregatedFromParentId.HasValue && target.ParentInstance != null)
            {
                long parentId = target.DisaggregatedFromParentId.Value;
                if (!disaggregatedBankStates.TryGetValue(parentId, out var bankState))
                {
                    ResolvedRevitEscalatorTarget parentTarget = new(
                        instance: target.ParentInstance,
                        familyName: target.ParentFamilyName ?? UnitExtractor.GetFamilyName(target.ParentInstance),
                        category: target.ParentCategory ?? target.Category,
                        effectiveDirection: target.ParentDirection,
                        disaggregatedFromParentId: null,
                        bankIndex: 0,
                        bankCount: 1);
                    bankState = (parentTarget, 0);
                }

                if (solvedByEnvelope && envelope.Success)
                {
                    bankState.SolvedCount++;
                }

                disaggregatedBankStates[parentId] = bankState;
            }
        }

        HashSet<long> failedDisaggregatedParentIds = new();
        foreach (KeyValuePair<long, (ResolvedRevitEscalatorTarget ParentTarget, int SolvedCount)> kvp in disaggregatedBankStates)
        {
            if (kvp.Value.SolvedCount == 0)
            {
                failedDisaggregatedParentIds.Add(kvp.Key);
                ResolvedRevitEscalatorTarget parentTarget = kvp.Value.ParentTarget;
                bool parentSolved = RevitEscalatorAdapter.TrySolveEnvelope(
                    parentTarget,
                    projectPoint,
                    toHost,
                    knownHostLevels,
                    profileCatalog,
                    solverOptions,
                    warnings,
                    sourceCacheKey,
                    envelopeCache,
                    out EscalatorEnvelopeResult parentEnvelope);
                resolvedRuns.Add((parentTarget, parentSolved, parentEnvelope));
            }
        }

        for (int i = 0; i < resolvedRuns.Count; i++)
        {
            (ResolvedRevitEscalatorTarget target, bool solvedByEnvelope, EscalatorEnvelopeResult? envelope) = resolvedRuns[i];
            if (target.DisaggregatedFromParentId.HasValue &&
                failedDisaggregatedParentIds.Contains(target.DisaggregatedFromParentId.Value))
            {
                continue;
            }

            FamilyInstance familyUnit = target.Instance;

            ExportPolygon? feature = null;
            VerticalCirculationVisibilityResult? visibility = null;
            EscalatorFloorProjection? floorProjection = null;
            double minZMeters = 0d;
            double maxZMeters = 0d;
            bool hasSpan = false;
            bool isEscalator = string.Equals(target.Category, VerticalCirculation.EscalatorCategory, StringComparison.OrdinalIgnoreCase);

            if (solvedByEnvelope && envelope != null && envelope.Success)
            {
                floorProjection = envelope.FindProjectionForLevel(hostLevelKey, viewLevelMeters);
                if (floorProjection == null)
                {
                    // Express-atrium intermediate skipped floor: emit 0 units and 0 openings.
                    continue;
                }

                if (!extractor.TryCreateEscalatorUnitFromProjection(
                        target,
                        floorProjection,
                        levelId,
                        _document,
                        view?.Name,
                        warnings,
                        out feature,
                        out visibility) ||
                    feature == null ||
                    visibility == null)
                {
                    continue;
                }

                isEscalator = !floorProjection.IsSingleFloorMovingWalkway;
                // On the upper arrival floor, pass the arrival floor elevation as elementMinZMeters so
                // the same-level arrival slab flush with the top comb deck never occludes the upper landing
                // or clips away the exit mouth, while higher slabs above this floor still occlude.
                minZMeters = floorProjection.IsUpperFloor && !floorProjection.IsLowerFloor
                    ? floorProjection.LevelElevationMeters
                    : envelope.BaseElevationMeters;
                maxZMeters = envelope.TopElevationMeters;
                hasSpan = maxZMeters > envelope.BaseElevationMeters + 0.10d;
            }
            else
            {
                // Graceful legacy fallback when an instance has no usable profile or walkable faces.
                ZoneInfo resolvedZoneInfo = extractor.ResolveMovingCirculationZoneInfo(target);
                if (!extractor.TryResolveEscalatorVisibility(familyUnit, view, warnings, out VerticalCirculationVisibilityResult? legacyVisibility) ||
                    !extractor.TryCreateEscalatorUnit(
                        familyUnit,
                        legacyVisibility.VisiblePolygons,
                        levelId,
                        view?.Name,
                        warnings,
                        out feature,
                        view,
                        linkZOffset,
                        zoneInfoOverride: resolvedZoneInfo,
                        directionOverride: target.EffectiveDirection,
                        parentInstance: target.ParentInstance) ||
                    feature == null)
                {
                    continue;
                }

                visibility = legacyVisibility;
                hasSpan = isEscalator && TryGetEscalatorElevationSpanHostMeters(familyUnit, transformToHost, out minZMeters, out maxZMeters);
            }

            VerticalCirculationVisibilityResult finalVisibility = visibility;
            if (isEscalator && hasSpan)
            {
                Geometry? unitGeometry = UnionPolygonsToGeometry(feature.Polygons, warnings);
                if (unitGeometry != null && !unitGeometry.IsEmpty)
                {
                    VerticalCirculationVisibilityResult unitVisibility = new(
                        feature.Polygons,
                        visibility.SourceKind,
                        unitGeometry.Area,
                        visibility.EvidenceCount,
                        visibility.CoveredEvidenceCount,
                        visibility.EvidenceCoverageRatio,
                        visibility.CandidateCount,
                        visibility.MaskApplied,
                        visibility.Warning,
                        unitGeometry,
                        visibility.Evidence,
                        visibility.OverCoverageArea,
                        exportFeature: feature,
                        stairProjection: null,
                        escalatorProjection: floorProjection,
                        stairSpec: null,
                        escalatorEnvelope: envelope);
                    VerticalCirculationVisibilityResult? occluded = ApplyDirectionalVerticalOcclusion(
                        "Escalator",
                        familyUnit.Id.Value,
                        stair: null,
                        minZMeters,
                        maxZMeters,
                        view?.GenLevel,
                        levelId,
                        unitVisibility,
                        occlusionContext,
                        extractor,
                        warnings,
                        aboveArrivalToleranceMeters: VerticalSpanFilter.EscalatorBalustradeHeadroomMeters);
                    if (occluded == null)
                    {
                        continue;
                    }

                    finalVisibility = occluded;
                    if (finalVisibility.MaskApplied)
                    {
                        feature = new ExportPolygon(finalVisibility.VisiblePolygons, feature.Attributes);
                    }
                }
            }

            VerticalCirculationVisibilityResult visibilityWithEnvelope =
                finalVisibility.EscalatorEnvelope == null && envelope != null
                    ? new VerticalCirculationVisibilityResult(
                        finalVisibility.VisiblePolygons,
                        finalVisibility.SourceKind,
                        finalVisibility.Area,
                        finalVisibility.EvidenceCount,
                        finalVisibility.CoveredEvidenceCount,
                        finalVisibility.EvidenceCoverageRatio,
                        finalVisibility.CandidateCount,
                        finalVisibility.MaskApplied,
                        finalVisibility.Warning,
                        finalVisibility.Geometry,
                        finalVisibility.Evidence,
                        finalVisibility.OverCoverageArea,
                        exportFeature: feature,
                        stairProjection: finalVisibility.StairProjection,
                        escalatorProjection: floorProjection ?? finalVisibility.EscalatorProjection,
                        stairSpec: finalVisibility.StairSpec,
                        escalatorEnvelope: envelope)
                    : finalVisibility;

            ExportPolygon attributedFeature = ApplyVerticalCirculationVisibilityAttributes(
                feature,
                visibilityWithEnvelope,
                out VerticalCirculationExportAttributes? exportAttributes);
            VerticalCirculationVisibilityResult stored = visibilityWithEnvelope.WithExportFeature(
                attributedFeature, exportAttributes, ReadUpperBridgeFeet(familyUnit, warnings));
            results[familyUnit.Id.Value] = stored;

            if (floorProjection != null && envelope != null)
            {
                mouthResults.Add(new EscalatorVisibilityResult(familyUnit, stored, envelope, floorProjection));
                if (floorProjection.LowHeadroomSoffitFootprint != null)
                {
                    Geometry? soffitGeom = extractor.TryBuildClippedSoffitGeometry(
                        floorProjection.LowHeadroomSoffitFootprint,
                        familyUnit.Id.Value,
                        warnings);
                    if (soffitGeom != null && !soffitGeom.IsEmpty)
                    {
                        openSoffitSubtractions.Add(soffitGeom);
                    }
                }
            }
        }

        return results;
    }

    private Dictionary<long, IReadOnlyList<StairStoreyVisibilityResult>> BuildLinkedStairVisibilityResults(
        string levelId,
        ViewPlan view,
        IReadOnlyList<Stairs> stairs,
        UnitExtractor extractor,
        Transform transformToHost,
        HostStairOcclusionContext occlusionContext,
        ICollection<string> warnings,
        bool simplifyStairUnits)
    {
        Dictionary<long, IReadOnlyList<StairStoreyVisibilityResult>> results = new();
        double fallbackLevelElevationMeters = (view.GenLevel?.ProjectElevation ?? 0d) * FeetToMeters;
        Func<XYZ, XYZ> toHost = point => transformToHost.OfPoint(point);

        Dictionary<long, IReadOnlyList<(MultistoryStairStorey Storey, StairFloorSide Side)>> activeMultistoryByStairId = new();
        for (int i = 0; i < stairs.Count; i++)
        {
            if (StairDrawingPieces.TryExpandMultistoryStoreys(stairs[i], out IReadOnlyList<MultistoryStairStorey> expanded))
            {
                activeMultistoryByStairId[stairs[i].Id.Value] =
                    StairDrawingPieces.ResolveActiveMultistoryStoreys(stairs[i], view, toHost, expanded);
            }
        }

        Dictionary<StairStoreySlotKey, VerticalCirculationVisibilityResult> unifiedStacked =
            extractor.ResolveAllParametricStairsBatchVisibility(stairs, activeMultistoryByStairId, view);

        foreach (Stairs stair in stairs)
        {
            List<StairStoreyVisibilityResult> stairEntries = new();
            if (activeMultistoryByStairId.TryGetValue(stair.Id.Value, out IReadOnlyList<(MultistoryStairStorey Storey, StairFloorSide Side)>? activeStoreys))
            {
                double linkZOffset = toHost(XYZ.Zero).Z;
                foreach ((MultistoryStairStorey storey, StairFloorSide side) in activeStoreys)
                {
                    StairStoreySlotKey slotKey = new(stair.Id.Value, storey.BaseLevelId);
                    if (!unifiedStacked.TryGetValue(slotKey, out VerticalCirculationVisibilityResult? visibility) &&
                        !extractor.TryResolveStairVisibilityForSide(stair, view, side, warnings, out visibility))
                    {
                        continue;
                    }

                    double minZMeters = (storey.BottomElevationFeet + linkZOffset) * FeetToMeters;
                    double maxZMeters = (storey.TopElevationFeet + linkZOffset) * FeetToMeters;
                    StairStoreyVisibilityResult? entry = FinalizeHostStairStorey(
                        stair,
                        storey,
                        side,
                        minZMeters,
                        maxZMeters,
                        levelId,
                        view,
                        visibility,
                        extractor,
                        occlusionContext,
                        warnings,
                        simplifyStairUnits);
                    if (entry != null)
                    {
                        stairEntries.Add(entry);
                    }
                }
            }
            else
            {
                StairStoreySlotKey singleSlot = new(stair.Id.Value, multistoryBaseLevelId: null);
                if (unifiedStacked.TryGetValue(singleSlot, out VerticalCirculationVisibilityResult? singleVisibility) ||
                    extractor.TryResolveStairVisibility(stair, view, warnings, out singleVisibility))
                {
                    double singleMinZMeters = fallbackLevelElevationMeters;
                    double singleMaxZMeters = fallbackLevelElevationMeters;
                    if (StairDrawingPieces.TryGetStairElevationSpanHostFeet(
                            stair,
                            toHost,
                            storey: null,
                            out double bottomFeet,
                            out double topFeet))
                    {
                        singleMinZMeters = bottomFeet * FeetToMeters;
                        singleMaxZMeters = topFeet * FeetToMeters;
                    }

                    StairStoreyVisibilityResult? singleEntry = FinalizeHostStairStorey(
                        stair,
                        multistoryStorey: null,
                        forcedSide: null,
                        singleMinZMeters,
                        singleMaxZMeters,
                        levelId,
                        view,
                        singleVisibility,
                        extractor,
                        occlusionContext,
                        warnings,
                        simplifyStairUnits);
                    if (singleEntry != null)
                    {
                        stairEntries.Add(singleEntry);
                    }
                }
            }

            if (stairEntries.Count > 0)
            {
                results[stair.Id.Value] = stairEntries;
            }
        }

        return results;
    }

    private static VerticalCirculationVisibilityResult? ApplyDirectionalVerticalOcclusion(
        string elementLabel,
        long elementId,
        Stairs? stair,
        double elementMinZMeters,
        double elementMaxZMeters,
        Level? viewLevel,
        string levelId,
        VerticalCirculationVisibilityResult visibility,
        HostStairOcclusionContext occlusionContext,
        UnitExtractor extractor,
        ICollection<string> warnings,
        double aboveArrivalToleranceMeters = VerticalOcclusionPolicy.ArrivalAboveToleranceMeters)
    {
        DirectionalOcclusionMasks masks = occlusionContext.BuildDirectionalMasks(elementMinZMeters);
        if (!masks.HasOccludingSlabs)
        {
            return visibility;
        }

        Geometry? occludingFloorMask = masks.OccludingFloorMask;
        Geometry? occlusionMask = masks.OcclusionMask;
        Geometry? effectiveOpeningMask = masks.EffectiveOpeningMask;

        double levelElevationMeters = (viewLevel?.ProjectElevation ?? 0d) * FeetToMeters;
        if (occlusionMask != null && !occlusionMask.IsEmpty && visibility.Area > MinimumVerticalCirculationAreaSquareMeters)
        {
            Geometry slabOverlap = SafeOverlay(
                visibility.Geometry,
                occlusionMask,
                (a, b) => a.Intersection(b).Buffer(0d),
                warnings);
            double openingOverlapArea = 0d;
            if (effectiveOpeningMask != null && !effectiveOpeningMask.IsEmpty)
            {
                Geometry openingOverlap = SafeOverlay(
                    visibility.Geometry,
                    effectiveOpeningMask,
                    (a, b) => a.Intersection(b).Buffer(0d),
                    warnings);
                openingOverlapArea = openingOverlap.IsEmpty ? 0d : openingOverlap.Area;
            }

            if (VerticalOcclusionPolicy.ShouldWarnMissingSlabOpening(
                    elementMinZMeters,
                    elementMaxZMeters,
                    levelElevationMeters,
                    visibility.Area,
                    slabOverlap.IsEmpty ? 0d : slabOverlap.Area,
                    openingOverlapArea,
                    aboveArrivalToleranceMeters: aboveArrivalToleranceMeters))
            {
                string missingOpeningWarning = VerticalOcclusionPolicy.FormatMissingSlabOpeningWarning(
                    elementLabel,
                    elementId,
                    viewLevel?.Name,
                    levelId,
                    slabOverlap.Area / visibility.Area);
                warnings.Add(missingOpeningWarning);
                visibility = visibility.WithWarning(missingOpeningWarning);
            }
        }

        VerticalCirculationVisibilityResult? shaftClipped = TryApplyShaftOpeningClip(
            elementLabel,
            elementId,
            visibility,
            occludingFloorMask,
            effectiveOpeningMask,
            warnings);
        if (shaftClipped != null)
        {
            return shaftClipped;
        }

        return stair != null
            ? extractor.ApplyStairOcclusionMask(stair, visibility, occlusionMask, warnings)
            : ApplyHostVerticalCirculationOcclusionMask(elementLabel, elementId, visibility, occlusionMask, warnings);
    }

    private static double? TryGetFloorTopElevationHostMeters(Floor floor, Transform? transformToHost)
    {
        BoundingBoxXYZ? box;
        try
        {
            box = floor.get_BoundingBox(null);
        }
        catch (Exception)
        {
            return null;
        }

        if (box == null)
        {
            return null;
        }

        Transform boxTransform = box.Transform ?? Transform.Identity;
        double maxZ = double.MinValue;
        for (int i = 0; i < 8; i++)
        {
            XYZ corner = boxTransform.OfPoint(new XYZ(
                (i & 1) != 0 ? box.Max.X : box.Min.X,
                (i & 2) != 0 ? box.Max.Y : box.Min.Y,
                (i & 4) != 0 ? box.Max.Z : box.Min.Z));
            if (transformToHost != null)
            {
                corner = transformToHost.OfPoint(corner);
            }

            if (corner.Z > maxZ)
            {
                maxZ = corner.Z;
            }
        }

        return maxZ > double.MinValue ? maxZ * FeetToMeters : (double?)null;
    }

    private static bool TryGetEscalatorElevationSpanHostMeters(
        FamilyInstance escalator,
        Transform? transformToHost,
        out double minZMeters,
        out double maxZMeters)
    {
        minZMeters = 0d;
        maxZMeters = 0d;
        BoundingBoxXYZ? box;
        try
        {
            box = escalator.get_BoundingBox(null);
        }
        catch (Exception)
        {
            return false;
        }

        if (box == null)
        {
            return false;
        }

        Transform boxTransform = box.Transform ?? Transform.Identity;
        double sourceMinZ = double.MaxValue;
        double sourceMaxZ = double.MinValue;
        double minZ = double.MaxValue;
        double maxZ = double.MinValue;
        for (int i = 0; i < 8; i++)
        {
            XYZ sourceCorner = boxTransform.OfPoint(new XYZ(
                (i & 1) != 0 ? box.Max.X : box.Min.X,
                (i & 2) != 0 ? box.Max.Y : box.Min.Y,
                (i & 4) != 0 ? box.Max.Z : box.Min.Z));
            if (sourceCorner.Z < sourceMinZ) sourceMinZ = sourceCorner.Z;
            if (sourceCorner.Z > sourceMaxZ) sourceMaxZ = sourceCorner.Z;

            XYZ hostCorner = transformToHost != null ? transformToHost.OfPoint(sourceCorner) : sourceCorner;
            if (hostCorner.Z < minZ) minZ = hostCorner.Z;
            if (hostCorner.Z > maxZ) maxZ = hostCorner.Z;
        }

        if (maxZ < minZ)
        {
            return false;
        }

        double? baseLevelMeters = null;
        double? sourceLowerLandingFeet = UnitExtractor.TryResolveEscalatorLowerLandingFeet(escalator, sourceMinZ, sourceMaxZ);
        if (sourceLowerLandingFeet.HasValue)
        {
            XYZ basePoint = new(0d, 0d, sourceLowerLandingFeet.Value);
            if (transformToHost != null)
            {
                basePoint = transformToHost.OfPoint(basePoint);
            }

            baseLevelMeters = basePoint.Z * FeetToMeters;
        }

        // Clamp mechanical pit geometry directly to the departing lower-landing elevation
        // (pitClampToleranceMeters: 0d) so same-level finish floors with small positive Height
        // Offset From Level stay within VerticalOcclusionPolicy.SameLevelSurfaceToleranceMeters
        // and never occlude a departing escalator on its own floor.
        minZMeters = VerticalSpanFilter.ResolveEscalatorEffectiveMinZ(
            minZ * FeetToMeters,
            baseLevelMeters,
            pitClampToleranceMeters: 0d);
        maxZMeters = maxZ * FeetToMeters;
        if (maxZMeters < minZMeters)
        {
            maxZMeters = minZMeters;
        }

        return true;
    }

    private static Dictionary<long, Geometry> CollectDocumentSlabOpenings(
        IReadOnlyList<Opening> openings,
        Func<XYZ, Point2D> projectPoint,
        Transform? transformToHost,
        ICollection<ShaftOpeningInput> shaftOpenings,
        ICollection<string> warnings)
    {
        Dictionary<long, List<Geometry>> byHostFloorId = new();
        for (int i = 0; i < openings.Count; i++)
        {
            Opening opening = openings[i];
            if (!TryExtractOpeningCoverageGeometry(opening, projectPoint, out Geometry? geometry) ||
                geometry == null ||
                geometry.IsEmpty)
            {
                warnings.Add($"Opening {opening.Id.Value} coverage could not be extracted for stair visibility.");
                continue;
            }

            if (opening.Host is Floor hostFloor)
            {
                long hostId = hostFloor.Id.Value;
                if (!byHostFloorId.TryGetValue(hostId, out List<Geometry>? list))
                {
                    list = new List<Geometry>();
                    byHostFloorId[hostId] = list;
                }

                list.Add(geometry);
            }
            else
            {
                bool hasSpan = TryGetOpeningZSpanHostMeters(opening, transformToHost, out double minZ, out double maxZ);
                shaftOpenings.Add(new ShaftOpeningInput(
                    geometry,
                    hasSpan ? minZ : (double?)null,
                    hasSpan ? maxZ : (double?)null));
            }
        }

        Dictionary<long, Geometry> unionedByFloorId = new(byHostFloorId.Count);
        foreach (KeyValuePair<long, List<Geometry>> kvp in byHostFloorId)
        {
            Geometry unioned = SafeUnion(kvp.Value, warnings);
            if (!unioned.IsEmpty)
            {
                unionedByFloorId[kvp.Key] = unioned;
            }
        }

        return unionedByFloorId;
    }

    private static bool TryGetOpeningZSpanHostMeters(
        Opening opening,
        Transform? transformToHost,
        out double minZMeters,
        out double maxZMeters)
    {
        minZMeters = 0d;
        maxZMeters = 0d;
        BoundingBoxXYZ? box;
        try
        {
            box = opening.get_BoundingBox(null);
        }
        catch (Exception)
        {
            return false;
        }

        if (box == null)
        {
            return false;
        }

        Transform boxTransform = box.Transform ?? Transform.Identity;
        double minZ = double.MaxValue;
        double maxZ = double.MinValue;
        for (int i = 0; i < 8; i++)
        {
            XYZ corner = boxTransform.OfPoint(new XYZ(
                (i & 1) != 0 ? box.Max.X : box.Min.X,
                (i & 2) != 0 ? box.Max.Y : box.Min.Y,
                (i & 4) != 0 ? box.Max.Z : box.Min.Z));
            if (transformToHost != null)
            {
                corner = transformToHost.OfPoint(corner);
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

    private static bool TryExtractOpeningCoverageGeometry(
        Opening opening,
        Func<XYZ, Point2D> projectPoint,
        out Geometry? geometry)
    {
        geometry = null;
        if (opening == null)
        {
            return false;
        }

        if (TryExtractOpeningCoverageGeometryFromSketch(opening, projectPoint, out Geometry? sketchGeometry) &&
            sketchGeometry != null &&
            !sketchGeometry.IsEmpty)
        {
            geometry = sketchGeometry;
            return true;
        }

        CurveArray? boundaryCurves = opening.BoundaryCurves;
        if (boundaryCurves != null &&
            TryCreatePolygonFromCurveArray(boundaryCurves, projectPoint, out Polygon2D polygonFromCurves))
        {
            geometry = ToMultiPolygonGeometry(new ExportPolygon(new[] { polygonFromCurves }, new Dictionary<string, object?>()));
            return !geometry.IsEmpty;
        }

        IList<XYZ>? boundaryRect = opening.BoundaryRect;
        if (boundaryRect == null || boundaryRect.Count == 0)
        {
            return false;
        }

        if (!TryCreatePolygonFromOpeningRect(boundaryRect, projectPoint, out Polygon2D polygonFromRect))
        {
            return false;
        }

        geometry = ToMultiPolygonGeometry(new ExportPolygon(new[] { polygonFromRect }, new Dictionary<string, object?>()));
        return !geometry.IsEmpty;
    }

    private static bool TryExtractOpeningCoverageGeometryFromSketch(
        Opening opening,
        Func<XYZ, Point2D> projectPoint,
        out Geometry? geometry)
    {
        geometry = null;
        if (opening.SketchId == ElementId.InvalidElementId)
        {
            return false;
        }

        if (opening.Document.GetElement(opening.SketchId) is not Sketch sketch)
        {
            return false;
        }

        List<Geometry> geometries = new();
        foreach (CurveArray curveArray in sketch.Profile)
        {
            if (TryCreatePolygonFromCurveArray(curveArray, projectPoint, out Polygon2D polygon))
            {
                Geometry polygonGeometry = ToMultiPolygonGeometry(
                    new ExportPolygon(new[] { polygon }, new Dictionary<string, object?>()));
                if (!polygonGeometry.IsEmpty)
                {
                    geometries.Add(polygonGeometry);
                }
            }
        }

        if (geometries.Count == 0)
        {
            return false;
        }

        Geometry unioned = SafeUnion(geometries, new List<string>());
        if (unioned.IsEmpty)
        {
            return false;
        }

        geometry = unioned;
        return true;
    }

    private static bool TryCreatePolygonFromCurveArray(
        CurveArray boundaryCurves,
        Func<XYZ, Point2D> projectPoint,
        out Polygon2D polygon)
    {
        polygon = null!;
        List<Point2D> points = new();
        foreach (Curve curve in boundaryCurves)
        {
            IList<XYZ> tessellated = curve.Tessellate();
            if (tessellated.Count == 0)
            {
                tessellated = new[] { curve.GetEndPoint(0), curve.GetEndPoint(1) };
            }

            for (int i = 0; i < tessellated.Count; i++)
            {
                if (points.Count > 0 && i == 0)
                {
                    continue;
                }

                Point2D projected = projectPoint(tessellated[i]);
                if (points.Count == 0 || !IsSamePoint(points[points.Count - 1], projected))
                {
                    points.Add(projected);
                }
            }
        }

        return TryCreatePolygonFromPoints(points, out polygon);
    }

    private static bool TryCreatePolygonFromOpeningRect(
        IList<XYZ> boundaryRect,
        Func<XYZ, Point2D> projectPoint,
        out Polygon2D polygon)
    {
        polygon = null!;
        List<Point2D> points = boundaryRect
            .Select(projectPoint)
            .ToList();
        if (TryCreatePolygonFromPoints(points, out polygon))
        {
            return true;
        }

        if (boundaryRect.Count < 2)
        {
            return false;
        }

        XYZ first = boundaryRect[0];
        XYZ second = boundaryRect[1];
        double midZ = (first.Z + second.Z) * 0.5d;
        List<Point2D> rectangle = new()
        {
            projectPoint(new XYZ(first.X, first.Y, midZ)),
            projectPoint(new XYZ(second.X, first.Y, midZ)),
            projectPoint(new XYZ(second.X, second.Y, midZ)),
            projectPoint(new XYZ(first.X, second.Y, midZ)),
        };

        return TryCreatePolygonFromPoints(rectangle, out polygon);
    }

    private static bool TryCreatePolygonFromPoints(
        IReadOnlyList<Point2D> rawPoints,
        out Polygon2D polygon)
    {
        polygon = null!;
        if (rawPoints == null || rawPoints.Count < 3)
        {
            return false;
        }

        List<Point2D> points = new(rawPoints.Count + 1);
        for (int i = 0; i < rawPoints.Count; i++)
        {
            Point2D point = rawPoints[i];
            if (points.Count == 0 || !IsSamePoint(points[points.Count - 1], point))
            {
                points.Add(point);
            }
        }

        if (points.Count < 3)
        {
            return false;
        }

        if (!IsSamePoint(points[0], points[points.Count - 1]))
        {
            points.Add(points[0]);
        }

        if (points.Count < 4)
        {
            return false;
        }

        polygon = new Polygon2D(points);
        return true;
    }

    private static bool IsSamePoint(Point2D a, Point2D b)
    {
        const double tolerance = 1e-6d;
        return Math.Abs(a.X - b.X) <= tolerance &&
               Math.Abs(a.Y - b.Y) <= tolerance;
    }

    private static ExportPolygon RemapToFixtureAttributes(
        ExportPolygon unitFeature,
        FamilyInstance sourceElement,
        string? viewName,
        SchemaProfile schemaProfile,
        int? standardVersion,
        ICollection<string> warnings)
    {
        string? gisFixtureType = OpeningFamilyRules.IsStandardV3OrNewer(standardVersion)
            ? GisStandardStateReader.ReadSharedTypeParameterRaw(sourceElement, GisSharedParameters.GisFixtureType)
            : null;
        Dictionary<string, object?> attributes = FixtureFeatureAttributes.FromUnit(
            unitFeature.Attributes,
            gisFixtureType,
            standardVersion);
        // Mappings read the full unit values, so a fixture field can use any derived value.
        SchemaAttributeMapper.ApplyMappings(
            schemaProfile,
            SchemaLayerType.Fixture,
            attributes,
            sourceElement,
            viewName,
            warnings,
            unitFeature.Attributes.ToDictionary(entry => entry.Key, entry => entry.Value));

        return new ExportPolygon(unitFeature.Polygons, attributes);
    }

    private const double ShaftOpeningClipMinimumFloorCoverageRatio = 0.90d;

    private static VerticalCirculationVisibilityResult? TryApplyShaftOpeningClip(
        string elementLabel,
        long elementId,
        VerticalCirculationVisibilityResult visibility,
        Geometry? floorCoverageMask,
        Geometry? openingMask,
        ICollection<string> warnings)
    {
        if (floorCoverageMask == null || floorCoverageMask.IsEmpty ||
            openingMask == null || openingMask.IsEmpty)
        {
            return null;
        }

        Geometry source = visibility.Geometry;
        double sourceArea = source.Area;
        if (sourceArea <= MinimumVerticalCirculationAreaSquareMeters)
        {
            return null;
        }

        Geometry floorIntersection = SafeOverlay(
            source,
            floorCoverageMask,
            (a, b) => a.Intersection(b).Buffer(0d),
            warnings);
        if (floorIntersection.IsEmpty)
        {
            return null;
        }

        double coverageRatio = floorIntersection.Area / sourceArea;
        if (coverageRatio < ShaftOpeningClipMinimumFloorCoverageRatio)
        {
            return null;
        }

        Geometry openingIntersection = SafeOverlay(
            source,
            openingMask,
            (a, b) => a.Intersection(b).Buffer(0d),
            warnings);
        if (openingIntersection.IsEmpty ||
            openingIntersection.Area < MinimumVerticalCirculationAreaSquareMeters)
        {
            return null;
        }

        List<Polygon2D> polygons = ExtractPolygons(openingIntersection, 0d, new GeometryRepairResult(), 0d);
        if (polygons.Count == 0)
        {
            return null;
        }

        string warning =
            $"{elementLabel} {elementId} shaft-opening clip applied " +
            $"(floor coverage {coverageRatio:P0}, clipped area {openingIntersection.Area:0.00} m\u00B2).";
        warnings.Add(warning);

        return visibility.WithMaskApplied(
            polygons,
            openingIntersection,
            openingIntersection.Area,
            visibility.CoveredEvidenceCount,
            visibility.EvidenceCoverageRatio,
            visibility.OverCoverageArea,
            warning);
    }

    private static VerticalCirculationVisibilityResult? ApplyHostVerticalCirculationOcclusionMask(
        string elementLabel,
        long elementId,
        VerticalCirculationVisibilityResult visibility,
        Geometry? verticalCirculationOcclusionMask,
        ICollection<string> warnings)
    {
        if (verticalCirculationOcclusionMask == null || verticalCirculationOcclusionMask.IsEmpty)
        {
            return visibility;
        }

        Geometry clipped = SafeOverlay(
            visibility.Geometry,
            verticalCirculationOcclusionMask,
            (a, b) => a.Difference(b).Buffer(0d),
            warnings);
        if (clipped.IsEmpty)
        {
            return HandleCollapsedHostVerticalCirculationOcclusion(elementLabel, elementId, warnings);
        }

        List<Polygon2D> polygons = ExtractPolygons(clipped, 0d, new GeometryRepairResult(), 0d);
        if (polygons.Count == 0 || clipped.Area < MinimumVerticalCirculationAreaSquareMeters)
        {
            return HandleCollapsedHostVerticalCirculationOcclusion(
                elementLabel,
                elementId,
                warnings,
                clipped.Area < MinimumVerticalCirculationAreaSquareMeters
                    ? "collapsed below minimum area"
                    : "produced no valid polygons");
        }

        if (Math.Abs(clipped.Area - visibility.Area) <= 1e-6d)
        {
            return visibility;
        }

        return visibility.WithMaskApplied(
            polygons,
            clipped,
            clipped.Area,
            visibility.CoveredEvidenceCount,
            visibility.EvidenceCoverageRatio,
            visibility.OverCoverageArea,
            null);
    }

    private static VerticalCirculationVisibilityResult? HandleCollapsedHostVerticalCirculationOcclusion(
        string elementLabel,
        long elementId,
        ICollection<string> warnings,
        string collapseReason = "removed the clipped footprint")
    {
        string warning =
            $"{elementLabel} {elementId} is fully occluded by an upper floor slab ({collapseReason}); omitting from this floor.";
        warnings.Add(warning);
        return null;
    }

    private static ExportPolygon ApplyVerticalCirculationVisibilityAttributes(
        ExportPolygon feature,
        VerticalCirculationVisibilityResult visibility,
        out VerticalCirculationExportAttributes? exportAttributes)
    {
        Dictionary<string, object?> attributes = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> kvp in feature.Attributes)
        {
            attributes[kvp.Key] = kvp.Value;
        }

        foreach (KeyValuePair<string, object?> kvp in visibility.BuildDebugAttributes())
        {
            attributes[kvp.Key] = kvp.Value;
        }

        string? groupKey = attributes.TryGetValue(RevitKey.AttributeName, out object? rawKey)
            ? rawKey?.ToString()
            : null;
        if (string.IsNullOrWhiteSpace(groupKey) && attributes.TryGetValue("id", out object? rawId))
        {
            groupKey = rawId?.ToString();
        }

        exportAttributes = visibility.ExportAttributes;
        if (exportAttributes == null)
        {
            if (visibility.StairProjection != null)
            {
                exportAttributes = VerticalCirculationExportAttributes.FromStairProjection(
                    visibility.StairProjection,
                    groupIdOverride: groupKey);
            }
            else if (visibility.EscalatorEnvelope != null && visibility.EscalatorProjection != null)
            {
                exportAttributes = VerticalCirculationExportAttributes.FromEscalatorProjection(
                    visibility.EscalatorEnvelope,
                    visibility.EscalatorProjection,
                    groupIdOverride: groupKey);
            }
        }

        exportAttributes?.ApplyTo(attributes);
        return new ExportPolygon(feature.Polygons, attributes);
    }

    private static void TryRegisterHandoverStair(
        IDictionary<string, VerticalHandoverStairInput> target,
        ExportPolygon feature,
        VerticalCirculationVisibilityResult visibility,
        IReadOnlyList<Level> referenceLevels)
    {
        if (visibility.StairSpec == null)
        {
            return;
        }

        string? groupKey = visibility.ExportAttributes?.GroupId;
        if (string.IsNullOrWhiteSpace(groupKey) && feature.Attributes.TryGetValue(RevitKey.AttributeName, out object? rawKey))
        {
            groupKey = rawKey?.ToString();
        }

        if (string.IsNullOrWhiteSpace(groupKey))
        {
            groupKey = visibility.StairSpec.GroupId;
        }

        if (target.ContainsKey(groupKey!))
        {
            return;
        }

        string baseLabel = ResolveLevelLabelByElevation(referenceLevels, visibility.StairSpec.BaseElevationMeters, visibility.StairSpec.BaseLevelId);
        string topLabel = ResolveLevelLabelByElevation(referenceLevels, visibility.StairSpec.TopElevationMeters, visibility.StairSpec.TopLevelId);
        string? stairsType = feature.Attributes.TryGetValue("source_label", out object? rawSource)
            ? rawSource?.ToString()
            : null;
        if (string.Equals(stairsType, "stairs", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(stairsType, "stairs-mesh-fallback", StringComparison.OrdinalIgnoreCase))
        {
            stairsType = null;
        }

        target[groupKey!] = new VerticalHandoverStairInput(
            groupKey: groupKey!,
            spec: visibility.StairSpec,
            baseLevelLabel: baseLabel,
            topLevelLabel: topLabel,
            stairsTypeName: stairsType);
    }

    // Forward placement stores UpperBridgeLength on the type. Read the actual family
    // (including linked instances) and keep the value out of the GIS attribute table.
    private static double? ReadUpperBridgeFeet(FamilyInstance instance, ICollection<string> warnings)
    {
        const string name = "UpperBridgeLength";
        try
        {
            var parameters = instance.Symbol?.GetParameters(name);
            if (parameters == null || parameters.Count == 0)
            {
                return null;
            }

            if (parameters.Count == 1 && parameters[0].HasValue &&
                parameters[0].StorageType == StorageType.Double &&
                parameters[0].Definition.GetDataType().Equals(SpecTypeId.Length))
            {
                double length = parameters[0].AsDouble();
                if (length >= 0d && !double.IsInfinity(length))
                {
                    return length;
                }
            }
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            // The family type is unavailable in this document.
        }

        warnings.Add($"Escalator {instance.Id.Value}: could not verify {name}. Its bridge length was omitted from the handover.");
        return null;
    }

    private static void TryRegisterHandoverEscalator(
        IDictionary<string, VerticalHandoverEscalatorInput> target,
        ExportPolygon feature,
        VerticalCirculationVisibilityResult visibility,
        IReadOnlyList<Level> referenceLevels)
    {
        if (visibility.EscalatorEnvelope == null || !visibility.EscalatorEnvelope.Success)
        {
            return;
        }

        List<(string LevelId, string Name, double ElevationMeters)> levelRefs = new(referenceLevels.Count);
        for (int i = 0; i < referenceLevels.Count; i++)
        {
            Level level = referenceLevels[i];
            if (level == null)
            {
                continue;
            }

            levelRefs.Add((
                RevitMeshStairCollector.FormatLevelId(level.Id.Value),
                level.Name ?? string.Empty,
                level.ProjectElevation * FeetToMeters));
        }

        VerticalHandoverEscalatorInput? input = BuildHandoverEscalatorInput(
            feature,
            visibility.EscalatorEnvelope,
            visibility.ExportAttributes,
            levelRefs,
            visibility.UpperBridgeFeet);
        if (input == null || target.ContainsKey(input.GroupKey))
        {
            return;
        }

        target[input.GroupKey] = input;
    }

    internal static VerticalHandoverEscalatorInput? BuildHandoverEscalatorInput(
        ExportPolygon feature,
        EscalatorEnvelopeResult? envelope,
        VerticalCirculationExportAttributes? exportAttributes,
        IReadOnlyList<(string LevelId, string Name, double ElevationMeters)> referenceLevels,
        double? upperBridgeFeet = null)
    {
        if (feature == null || envelope == null || !envelope.Success)
        {
            return null;
        }

        string? groupKey = exportAttributes?.GroupId;
        if (string.IsNullOrWhiteSpace(groupKey) && feature.Attributes.TryGetValue(RevitKey.AttributeName, out object? rawKey))
        {
            groupKey = rawKey?.ToString();
        }

        if (string.IsNullOrWhiteSpace(groupKey))
        {
            groupKey = envelope.ElementKey;
        }

        if (string.IsNullOrWhiteSpace(groupKey))
        {
            return null;
        }

        (string baseLabel, double? baseLevelElevationMeters) = ResolveHandoverLevel(
            referenceLevels,
            envelope.BaseLevelId,
            envelope.BaseElevationMeters,
            envelope.BaseSnapStatus,
            fallbackLabel: string.IsNullOrWhiteSpace(envelope.BaseLevelId) ? "L0" : envelope.BaseLevelId!.Trim(),
            allowEmptyWhenUnresolved: false);

        string upperLabel;
        if (envelope.IsFlatMovingWalkway)
        {
            upperLabel = string.Empty;
        }
        else
        {
            (upperLabel, _) = ResolveHandoverLevel(
                referenceLevels,
                envelope.TopLevelId,
                envelope.TopElevationMeters,
                envelope.TopSnapStatus,
                fallbackLabel: string.IsNullOrWhiteSpace(envelope.TopLevelId) ? string.Empty : envelope.TopLevelId!.Trim(),
                allowEmptyWhenUnresolved: true);
        }

        string? sourceFamilyName = feature.Attributes.TryGetValue("source_label", out object? rawFamily)
            ? rawFamily?.ToString()
            : null;
        if (string.IsNullOrWhiteSpace(sourceFamilyName))
        {
            sourceFamilyName = null;
        }
        else
        {
            sourceFamilyName = sourceFamilyName!.Trim();
        }

        string canonicalFamily = VerticalHandoverEscalatorInput.ResolveCanonicalFamilyName(
            envelope.Kind,
            envelope.IsFlatMovingWalkway,
            sourceFamilyName);

        string? directionOverride = null;
        if (string.IsNullOrWhiteSpace(envelope.Direction) &&
            feature.Attributes.TryGetValue(VerticalCirculation.DirectionAttributeName, out object? rawDirection))
        {
            string? candidateDir = rawDirection?.ToString()?.Trim();
            if (!string.IsNullOrWhiteSpace(candidateDir))
            {
                directionOverride = candidateDir;
            }
        }

        double? upperBridgeMeters = upperBridgeFeet * FeetToMeters
            ?? TryReadNonNegativeFiniteDoubleAttribute(feature.Attributes, "upper_bridge_s_m");

        return new VerticalHandoverEscalatorInput(
            groupKey: groupKey!,
            envelope: envelope,
            baseLevelLabel: baseLabel,
            upperLevelLabel: upperLabel,
            familyName: canonicalFamily,
            adoptsKey: null,
            baseLevelElevationMeters: baseLevelElevationMeters,
            upperBridgeMeters: upperBridgeMeters,
            sourceFamilyName: sourceFamilyName,
            directionOverride: directionOverride);
    }

    private static (string Label, double? ElevationMeters) ResolveHandoverLevel(
        IReadOnlyList<(string LevelId, string Name, double ElevationMeters)> levels,
        string? levelIdHint,
        double elevationMeters,
        EscalatorLevelSnapStatus snapStatus,
        string fallbackLabel,
        bool allowEmptyWhenUnresolved)
    {
        if (levels != null && levels.Count > 0)
        {
            if (snapStatus != EscalatorLevelSnapStatus.Unresolved && !string.IsNullOrWhiteSpace(levelIdHint))
            {
                string trimmedHint = levelIdHint!.Trim();
                for (int i = 0; i < levels.Count; i++)
                {
                    var level = levels[i];
                    if (string.Equals(level.LevelId, trimmedHint, StringComparison.Ordinal) ||
                        (!string.IsNullOrWhiteSpace(level.Name) &&
                         string.Equals(level.Name.Trim(), trimmedHint, StringComparison.Ordinal)))
                    {
                        string matchedLabel = string.IsNullOrWhiteSpace(level.Name) ? fallbackLabel : level.Name.Trim();
                        return (matchedLabel, level.ElevationMeters);
                    }
                }
            }

            (string LevelId, string Name, double ElevationMeters)? best = null;
            double bestDiff = double.PositiveInfinity;
            for (int i = 0; i < levels.Count; i++)
            {
                var level = levels[i];
                double diff = Math.Abs(level.ElevationMeters - elevationMeters);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    best = level;
                }
            }

            if (best.HasValue && bestDiff <= 0.50d && !string.IsNullOrWhiteSpace(best.Value.Name))
            {
                return (best.Value.Name.Trim(), best.Value.ElevationMeters);
            }
        }

        if (allowEmptyWhenUnresolved && snapStatus == EscalatorLevelSnapStatus.Unresolved)
        {
            return (string.Empty, null);
        }

        return (fallbackLabel, null);
    }

    private static double? TryReadNonNegativeFiniteDoubleAttribute(
        IReadOnlyDictionary<string, object?> attributes,
        string key)
    {
        if (attributes == null || !attributes.TryGetValue(key, out object? raw) || raw == null)
        {
            return null;
        }

        double value;
        switch (raw)
        {
            case double d:
                value = d;
                break;
            case float f:
                value = f;
                break;
            case decimal dec:
                value = (double)dec;
                break;
            case int i:
                value = i;
                break;
            case long l:
                value = l;
                break;
            case string s when double.TryParse(
                s,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out double parsed):
                value = parsed;
                break;
            default:
                return null;
        }

        if (double.IsNaN(value) || double.IsInfinity(value) || value < 0d)
        {
            return null;
        }

        return value;
    }

    private static IReadOnlyList<VerticalHandoverShaftInput> BuildHandoverShafts(
        IReadOnlyList<PreparedViewExportData> preparedViews,
        IReadOnlyList<Level> referenceLevels,
        IExportMetadataProvider metadataProvider,
        ICollection<string> warnings)
    {
        Dictionary<string, (string Name, double ElevationMeters)> levelByExportId = new(StringComparer.Ordinal);
        for (int i = 0; i < preparedViews.Count; i++)
        {
            PreparedViewExportData view = preparedViews[i];
            if (!string.IsNullOrWhiteSpace(view.LevelId) && !levelByExportId.ContainsKey(view.LevelId))
            {
                string label = string.IsNullOrWhiteSpace(view.Level?.Name) ? view.LevelId : view.Level!.Name;
                double elevM = (view.Level?.ProjectElevation ?? 0d) * FeetToMeters;
                levelByExportId[view.LevelId] = (label, elevM);
            }
        }

        for (int i = 0; i < referenceLevels.Count; i++)
        {
            Level level = referenceLevels[i];
            if (level == null)
            {
                continue;
            }

            string? exportId = metadataProvider.GetReferencedLevelId(level, warnings);
            string label = string.IsNullOrWhiteSpace(level.Name)
                ? (exportId ?? level.Id.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))
                : level.Name;
            double elevM = level.ProjectElevation * FeetToMeters;
            if (!string.IsNullOrWhiteSpace(exportId) && !levelByExportId.ContainsKey(exportId!))
            {
                levelByExportId[exportId!] = (label, elevM);
            }

            if (!string.IsNullOrWhiteSpace(level.Name) && !levelByExportId.ContainsKey(level.Name))
            {
                levelByExportId[level.Name] = (label, elevM);
            }
        }

        Dictionary<string, VerticalHandoverShaftInput> shaftsByKey = new(StringComparer.Ordinal);
        HashSet<string> warnedUnresolvedStops = new(StringComparer.Ordinal);
        for (int i = 0; i < preparedViews.Count; i++)
        {
            ExportLayer? unitLayer = preparedViews[i].UnitLayer;
            if (unitLayer == null)
            {
                continue;
            }

            foreach (ExportPolygon poly in unitLayer.Features.OfType<ExportPolygon>())
            {
                if (!string.Equals(GetCategory(poly), VerticalCirculation.ElevatorCategory, StringComparison.OrdinalIgnoreCase) ||
                    poly.Polygons.Count == 0 ||
                    poly.Polygons[0].ExteriorRing.Count < 3)
                {
                    continue;
                }

                string? rawStops = poly.Attributes.TryGetValue(VerticalCirculation.LevelsServedAttributeName, out object? rawStopsObj)
                    ? rawStopsObj?.ToString()
                    : null;
                if (string.IsNullOrWhiteSpace(rawStops))
                {
                    continue;
                }

                string? groupKey = VerticalKeyReconciler.ResolveShaftGroupKey(poly);
                if (string.IsNullOrWhiteSpace(groupKey) || shaftsByKey.ContainsKey(groupKey!))
                {
                    continue;
                }

                List<(string Label, double ElevationMeters)> stopInfos = new();
                foreach (string token in rawStops!.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string trimmed = token.Trim();
                    if (trimmed.Length == 0)
                    {
                        continue;
                    }

                    if (levelByExportId.TryGetValue(trimmed, out var info))
                    {
                        stopInfos.Add(info);
                    }
                    else if (warnedUnresolvedStops.Add(trimmed))
                    {
                        warnings.Add(
                            $"Vertical handover shaft '{groupKey}' references level '{trimmed}' which could not be resolved to any document level; skipping unresolved stop.");
                    }
                }

                if (stopInfos.Count < 2)
                {
                    continue;
                }

                double minZ = stopInfos.Min(s => s.ElevationMeters);
                double maxZ = stopInfos.Max(s => s.ElevationMeters);
                double heightM = Math.Max(3.0d, maxZ - minZ);
                string baseLabel = stopInfos.OrderBy(s => s.ElevationMeters).First().Label;
                List<string> orderedStops = stopInfos
                    .OrderBy(s => s.ElevationMeters)
                    .Select(s => s.Label)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                if (orderedStops.Count < 2)
                {
                    continue;
                }

                List<VerticalPoint2D> ring = poly.Polygons[0].ExteriorRing
                    .Select(p => new VerticalPoint2D(p.X, p.Y))
                    .ToList();
                shaftsByKey[groupKey!] = new VerticalHandoverShaftInput(
                    groupKey: groupKey!,
                    baseLevelLabel: baseLabel,
                    baseElevationMeters: minZ,
                    heightMeters: heightM,
                    ring: ring,
                    stops: orderedStops);
            }
        }

        return shaftsByKey.Values.ToList();
    }

    private static string ResolveLevelLabelByElevation(
        IReadOnlyList<Level> levels,
        double elevationMeters,
        string fallbackId)
    {
        Level? best = null;
        double bestDiff = double.PositiveInfinity;
        for (int i = 0; i < levels.Count; i++)
        {
            Level level = levels[i];
            if (level == null)
            {
                continue;
            }

            double diff = Math.Abs((level.ProjectElevation * FeetToMeters) - elevationMeters);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = level;
            }
        }

        if (best != null && bestDiff <= 0.50d && !string.IsNullOrWhiteSpace(best.Name))
        {
            return best.Name.Trim();
        }

        return string.IsNullOrWhiteSpace(fallbackId) ? "L0" : fallbackId.Trim();
    }

    private void AddLinkedUnitFeatures(
        ViewExportContext context,
        string levelId,
        IExportMetadataProvider metadataProvider,
        FloorCategoryResolver floorCategoryResolver,
        RoomCategoryResolver roomCategoryResolver,
        IReadOnlyDictionary<string, string> familyCategoryOverrides,
        string roomCategoryParameterName,
        SchemaProfile activeSchemaProfile,
        HostStairOcclusionContext combinedOcclusionContext,
        IReadOnlyDictionary<long, UnitExtractor> linkedExtractorsByLinkId,
        IReadOnlyDictionary<long, Dictionary<long, IReadOnlyList<StairStoreyVisibilityResult>>> linkedStairVisibilityByLinkId,
        IReadOnlyDictionary<long, IReadOnlyList<NonParametricStairVisibilityResult>> linkedNonParametricStairsByLinkId,
        IReadOnlyDictionary<long, Dictionary<long, VerticalCirculationVisibilityResult>> linkedEscalatorVisibilityByLinkId,
        IReadOnlyDictionary<long, HashSet<long>> handledLinkedMovingIdsByLinkId,
        ExportLayer? floorUnitLayer,
        ExportLayer? roomUnitLayer,
        ExportLayer? supplementalUnitLayer,
        ExportLayer? fixtureLayer,
        ICollection<string> warnings,
        bool simplifyStairUnits,
        bool simplifyEscalatorUnits)
    {
        if (context.LinkedSources.Count == 0)
        {
            return;
        }

        foreach (LinkedViewSourceContext linkedSource in context.LinkedSources)
        {
            if (RevitShowcaseElementFilter.IsShowcaseDocument(linkedSource.LinkedDocument))
            {
                continue;
            }

            if (!linkedExtractorsByLinkId.TryGetValue(linkedSource.LinkInstance.Id.Value, out UnitExtractor? linkedUnitExtractor))
            {
                ExportSourceDescriptor sourceDescriptor = ExportSourceDescriptor.CreateLinked(_document, linkedSource);
                linkedUnitExtractor = new UnitExtractor(
                    linkedSource.LinkedDocument,
                    _zoneCatalog,
                    metadataProvider,
                    linkedSource.SourceDocumentName,
                    floorCategoryResolver,
                    roomCategoryResolver,
                    familyCategoryOverrides,
                    sourceDescriptor,
                    activeSchemaProfile,
                    simplifyEscalatorUnits: simplifyEscalatorUnits)
                {
                    StairDrawingSettings = _stairDrawingSettings,
                    StairProjectionProfile = _stairProjectionProfile,
                };
            }

            if (roomUnitLayer != null)
            {
                AddRoomUnits(
                    levelId,
                    linkedSource.Rooms,
                    linkedUnitExtractor,
                    roomUnitLayer,
                    roomCategoryParameterName,
                    context.View.Name,
                    warnings);
                foreach (string excludedRoomWarning in ExcludedRoomAnalyzer.FormatWarnings(
                    context.View.Name,
                    context.Level.Name,
                    linkedSource.ExcludedRooms))
                {
                    warnings.Add(excludedRoomWarning);
                }
            }

            if (floorUnitLayer != null)
            {
                AddFloorUnits(levelId, linkedSource.Floors, linkedUnitExtractor, floorUnitLayer, context.View.Name, warnings);
            }

            if (RawFloorOnlyDebugMode || supplementalUnitLayer == null)
            {
                continue;
            }

            List<ExportPolygon> linkedStairVisibilityFeatures = new();
            if (linkedStairVisibilityByLinkId.TryGetValue(
                    linkedSource.LinkInstance.Id.Value,
                    out Dictionary<long, IReadOnlyList<StairStoreyVisibilityResult>>? precomputedLinkedStairs))
            {
                foreach (IReadOnlyList<StairStoreyVisibilityResult> entries in precomputedLinkedStairs.Values)
                {
                    for (int s = 0; s < entries.Count; s++)
                    {
                        if (entries[s].Visibility.ExportFeature is ExportPolygon stairFeature)
                        {
                            linkedStairVisibilityFeatures.Add(stairFeature);
                        }
                    }
                }
            }

            HashSet<long> handledLinkedMovingCirculationIds =
                handledLinkedMovingIdsByLinkId.TryGetValue(linkedSource.LinkInstance.Id.Value, out HashSet<long>? preHandled)
                    ? new HashSet<long>(preHandled)
                    : new HashSet<long>();
            for (int m = 0; m < linkedSource.NonParametricStairs.Count; m++)
            {
                if (linkedSource.NonParametricStairs[m] != null)
                {
                    handledLinkedMovingCirculationIds.Add(linkedSource.NonParametricStairs[m].Id.Value);
                }
            }

            if (linkedNonParametricStairsByLinkId.TryGetValue(
                    linkedSource.LinkInstance.Id.Value,
                    out IReadOnlyList<NonParametricStairVisibilityResult>? precomputedLinkedMeshStairs))
            {
                for (int m = 0; m < precomputedLinkedMeshStairs.Count; m++)
                {
                    handledLinkedMovingCirculationIds.Add(precomputedLinkedMeshStairs[m].SourceElement.Id.Value);
                    if (precomputedLinkedMeshStairs[m].Visibility.ExportFeature is ExportPolygon meshFeature)
                    {
                        linkedStairVisibilityFeatures.Add(meshFeature);
                    }
                }
            }

            List<ExportPolygon> linkedEscalatorVisibilityFeatures = new();
            if (linkedEscalatorVisibilityByLinkId.TryGetValue(
                    linkedSource.LinkInstance.Id.Value,
                    out Dictionary<long, VerticalCirculationVisibilityResult>? precomputedLinkedEscalators))
            {
                foreach (KeyValuePair<long, VerticalCirculationVisibilityResult> kvp in precomputedLinkedEscalators)
                {
                    handledLinkedMovingCirculationIds.Add(kvp.Key);
                    if (kvp.Value.ExportFeature is ExportPolygon escFeature)
                    {
                        linkedEscalatorVisibilityFeatures.Add(escFeature);
                    }
                }
            }

            AddVerticalCirculationUnits(
                linkedStairVisibilityFeatures.Concat(linkedEscalatorVisibilityFeatures),
                supplementalUnitLayer);
            int? linkedStandardVersion = GisStandardStateReader.ReadStandardVersion(linkedSource.LinkedDocument);
            AddFamilyUnits(
                levelId,
                context.View,
                linkedSource.FamilyUnits,
                linkedUnitExtractor,
                supplementalUnitLayer,
                fixtureLayer,
                activeSchemaProfile,
                linkedStandardVersion,
                warnings,
                handledLinkedMovingCirculationIds);
            AddColumns(levelId, context.View, linkedSource.Columns, linkedUnitExtractor, supplementalUnitLayer, warnings);
        }
    }

    private void AddLinkedDetailFeatures(
        ViewExportContext context,
        string levelId,
        GeometryRepairOptions geometryRepairOptions,
        GeometryRepairResult geometryRepair,
        ExportLayer detailLayer,
        SchemaProfile activeSchemaProfile,
        IReadOnlyDictionary<long, Dictionary<long, IReadOnlyList<StairStoreyVisibilityResult>>> linkedStairVisibilityByLinkId,
        IReadOnlyDictionary<long, IReadOnlyList<NonParametricStairVisibilityResult>> linkedNonParametricStairsByLinkId,
        IReadOnlyDictionary<long, List<EscalatorVisibilityResult>> linkedEscalatorResultsByLinkId,
        ICollection<string> warnings)
    {
        if (context.LinkedSources.Count == 0)
        {
            return;
        }

        foreach (LinkedViewSourceContext linkedSource in context.LinkedSources)
        {
            if (RevitShowcaseElementFilter.IsShowcaseDocument(linkedSource.LinkedDocument))
            {
                continue;
            }

            DetailExtractor linkedDetailExtractor = new(
                linkedSource.LinkedDocument,
                geometryRepairOptions,
                ExportSourceDescriptor.CreateLinked(_document, linkedSource),
                activeSchemaProfile)
            {
                StairDrawingSettings = _stairDrawingSettings,
                StairProjectionProfile = _stairProjectionProfile,
            };
            IReadOnlyDictionary<long, IReadOnlyList<StairStoreyVisibilityResult>>? linkedVisibilityResults =
                linkedStairVisibilityByLinkId.TryGetValue(
                    linkedSource.LinkInstance.Id.Value,
                    out Dictionary<long, IReadOnlyList<StairStoreyVisibilityResult>>? resolved)
                    ? resolved
                    : null;
            IReadOnlyList<NonParametricStairVisibilityResult>? linkedMeshResults =
                linkedNonParametricStairsByLinkId.TryGetValue(
                    linkedSource.LinkInstance.Id.Value,
                    out IReadOnlyList<NonParametricStairVisibilityResult>? meshResolved)
                    ? meshResolved
                    : null;
            IReadOnlyList<EscalatorVisibilityResult>? linkedEscResults =
                linkedEscalatorResultsByLinkId.TryGetValue(
                    linkedSource.LinkInstance.Id.Value,
                    out List<EscalatorVisibilityResult>? escResolved)
                    ? escResolved
                    : null;
            foreach (ExportLineString detailFeature in linkedDetailExtractor.ExtractForLevel(
                         context.Level,
                         levelId,
                         linkedSource.DetailCurves,
                         linkedSource.Stairs,
                         geometryRepair,
                         warnings,
                         // The host view only picks the stair drawing rule's floor; every other
                         // use of the view checks that it belongs to the linked document.
                         view: context.View,
                         viewName: context.View.Name,
                         stairVisibilityResults: linkedVisibilityResults,
                         skipLevelFilter: true,
                         nonParametricStairResults: linkedMeshResults,
                         escalatorVisibilityResults: linkedEscResults))
            {
                detailLayer.AddFeature(detailFeature);
            }
        }
    }

    private void AddLinkedOpeningFeatures(
        ViewExportContext context,
        string levelId,
        IExportMetadataProvider metadataProvider,
        GeometryRepairOptions geometryRepairOptions,
        IReadOnlyList<ExportPolygon> unitFeatures,
        GeometryRepairResult geometryRepair,
        ExportLayer openingLayer,
        SchemaProfile activeSchemaProfile,
        IReadOnlyDictionary<long, Dictionary<long, IReadOnlyList<StairStoreyVisibilityResult>>> linkedStairVisibilityByLinkId,
        IReadOnlyDictionary<long, IReadOnlyList<NonParametricStairVisibilityResult>> linkedNonParametricStairsByLinkId,
        IReadOnlyDictionary<long, List<EscalatorVisibilityResult>> linkedEscalatorMouthsByLinkId,
        bool emitStairMouthOpenings,
        ICollection<string> warnings)
    {
        if (context.LinkedSources.Count == 0)
        {
            return;
        }

        foreach (LinkedViewSourceContext linkedSource in context.LinkedSources)
        {
            if (RevitShowcaseElementFilter.IsShowcaseDocument(linkedSource.LinkedDocument))
            {
                continue;
            }

            int? linkedStandardVersion = GisStandardStateReader.ReadStandardVersion(linkedSource.LinkedDocument);
            OpeningExtractor linkedOpeningExtractor = new(
                linkedSource.LinkedDocument,
                metadataProvider,
                _zoneCatalog,
                geometryRepairOptions,
                ExportSourceDescriptor.CreateLinked(_document, linkedSource),
                activeSchemaProfile,
                linkedStandardVersion);
            IReadOnlyDictionary<long, IReadOnlyList<StairStoreyVisibilityResult>>? linkedVisibilityResults =
                linkedStairVisibilityByLinkId.TryGetValue(
                    linkedSource.LinkInstance.Id.Value,
                    out Dictionary<long, IReadOnlyList<StairStoreyVisibilityResult>>? resolved)
                    ? resolved
                    : null;
            IReadOnlyList<NonParametricStairVisibilityResult>? linkedMeshResults =
                linkedNonParametricStairsByLinkId.TryGetValue(
                    linkedSource.LinkInstance.Id.Value,
                    out IReadOnlyList<NonParametricStairVisibilityResult>? meshResolved)
                    ? meshResolved
                    : null;
            IReadOnlyList<EscalatorVisibilityResult>? linkedEscResults =
                linkedEscalatorMouthsByLinkId.TryGetValue(
                    linkedSource.LinkInstance.Id.Value,
                    out List<EscalatorVisibilityResult>? escResolved)
                    ? escResolved
                    : null;
            foreach (ExportLineString openingFeature in linkedOpeningExtractor.ExtractForLevel(
                         context.Level,
                         levelId,
                         linkedSource.Openings,
                         unitFeatures,
                         geometryRepair,
                         warnings,
                         context.View.Name,
                         skipLevelFilter: true,
                         linkedSource.Stairs,
                         linkedVisibilityResults,
                         linkedMeshResults,
                         emitStairMouthOpenings,
                         linkedEscResults,
                         linkedSource.WallCuts))
            {
                openingLayer.AddFeature(openingFeature);
            }
        }
    }

    private static List<ExportPolygon> NormalizeUnitFeatures(
        IReadOnlyList<ExportPolygon> unitFeatures,
        GeometryRepairOptions geometryRepairOptions,
        GeometryRepairResult geometryRepair,
        ICollection<string> warnings,
        IReadOnlyList<Geometry>? additionalNonWalkableSubtractions = null)
    {
        if (unitFeatures.Count == 0)
        {
            return new List<ExportPolygon>();
        }

        List<UnitGeometryRecord> converted = new(unitFeatures.Count);
        List<Geometry> verticalGeometries = new();
        List<Geometry> nonWalkableVoidGeometries = new();
        if (additionalNonWalkableSubtractions != null)
        {
            for (int s = 0; s < additionalNonWalkableSubtractions.Count; s++)
            {
                Geometry? sub = additionalNonWalkableSubtractions[s];
                if (sub != null && !sub.IsEmpty)
                {
                    nonWalkableVoidGeometries.Add(sub);
                }
            }
        }

        for (int i = 0; i < unitFeatures.Count; i++)
        {
            ExportPolygon feature = unitFeatures[i];
            Geometry geometry = ToMultiPolygonGeometry(feature);
            if (geometry.IsEmpty)
            {
                continue;
            }

            if (geometryRepairOptions.Enabled && geometryRepairOptions.SimplifyToleranceMeters > 0d)
            {
                Geometry simplified = TopologyPreservingSimplifier.Simplify(geometry, geometryRepairOptions.SimplifyToleranceMeters);
                if (!simplified.IsEmpty)
                {
                    geometry = simplified;
                    geometryRepair.SimplifiedPolygons++;
                }
            }

            string category = GetCategory(feature);
            UnitGeometryRecord record = new(feature.Attributes, category, geometry);
            converted.Add(record);
            if (IsVerticalFillCategory(category))
            {
                verticalGeometries.Add(geometry);
            }
        }

        if (converted.Count == 0)
        {
            return new List<ExportPolygon>();
        }

        Geometry globalVertical = Geometry.DefaultFactory.CreateGeometryCollection(Array.Empty<Geometry>());
        if (verticalGeometries.Count > 0)
        {
            try
            {
                globalVertical = UnaryUnionOp.Union(verticalGeometries).Buffer(0d);
            }
            catch (TopologyException)
            {
                try
                {
                    GeometryPrecisionReducer reducer = new(new PrecisionModel(100_000d));
                    List<Geometry> reduced = verticalGeometries.Select(g => reducer.Reduce(g)).ToList();
                    globalVertical = UnaryUnionOp.Union(reduced).Buffer(0d);
                    warnings.Add("Global vertical unit union required reduced precision.");
                }
                catch (TopologyException)
                {
                    warnings.Add("Global vertical unit union failed.");
                }
            }
        }

        Geometry? additionalNonWalkableUnion = nonWalkableVoidGeometries.Count > 0
            ? SafeUnion(nonWalkableVoidGeometries, warnings)
            : null;
        if (additionalNonWalkableUnion != null && additionalNonWalkableUnion.IsEmpty)
        {
            additionalNonWalkableUnion = null;
        }

        for (int i = 0; i < converted.Count; i++)
        {
            UnitGeometryRecord record = converted[i];
            if (!IsVerticalFillCategory(record.Category))
            {
                Geometry current = record.Geometry;
                Geometry? removedByVerticalUnits = null;

                if (!globalVertical.IsEmpty)
                {
                    removedByVerticalUnits = SafeOverlay(
                        current,
                        globalVertical,
                        (a, b) => a.Intersection(b).Buffer(0d),
                        warnings);
                    current = SafeOverlay(
                        current,
                        globalVertical,
                        (a, b) => a.Difference(b).Buffer(0d),
                        warnings);
                }

                // Subtract intentional non-walkable open-soffit regions (< 2.0 m clearance) separately
                // from RemovedByVertical so ApplyVerticalDifferenceConsistencyCheck never mistakes them
                // for dropped vertical units and restores them back into the concourse polygon.
                if (additionalNonWalkableUnion != null && !current.IsEmpty)
                {
                    current = SafeOverlay(
                        current,
                        additionalNonWalkableUnion,
                        (a, b) => a.Difference(b).Buffer(0d),
                        warnings);
                }

                if (removedByVerticalUnits != null || additionalNonWalkableUnion != null)
                {
                    converted[i] = new UnitGeometryRecord(record.Attributes, record.Category, current, removedByVerticalUnits);
                }
            }
        }

        if (geometryRepairOptions.Enabled)
        {
            CloseSmallGaps(converted, geometryRepairOptions.MergeNearbyBoundaryThresholdMeters, additionalNonWalkableUnion);
        }

        List<ExportPolygon> exported = BuildExportPolygons(
            converted,
            geometryRepairOptions.MinimumPolygonAreaSquareMeters,
            geometryRepairOptions.MaxHoleSizeMeters,
            geometryRepair,
            additionalNonWalkableUnion);
        ApplyVerticalDifferenceConsistencyCheck(
            converted,
            exported,
            geometryRepairOptions.MinimumPolygonAreaSquareMeters,
            geometryRepairOptions.MaxHoleSizeMeters,
            geometryRepair,
            warnings,
            additionalNonWalkableUnion);

        return exported;
    }

    private static void ApplyVerticalDifferenceConsistencyCheck(
        List<UnitGeometryRecord> records,
        List<ExportPolygon> exported,
        double minimumPolygonAreaSquareMeters,
        double maxHoleSizeMeters,
        GeometryRepairResult geometryRepair,
        ICollection<string> warnings,
        Geometry? preservedVoidMask = null)
    {
        List<Geometry> removedByVertical = records
            .Where(r => !IsVerticalFillCategory(r.Category) && r.RemovedByVertical != null && !r.RemovedByVertical.IsEmpty)
            .Select(r => r.RemovedByVertical!)
            .ToList();
        if (removedByVertical.Count == 0)
        {
            return;
        }

        Geometry removedUnion = SafeUnion(removedByVertical, warnings);
        if (removedUnion.IsEmpty)
        {
            return;
        }

        List<Geometry> survivingVertical = exported
            .Where(f => IsVerticalFillCategory(GetCategory(f)))
            .Select(ToMultiPolygonGeometry)
            .Where(g => !g.IsEmpty)
            .ToList();
        Geometry survivingVerticalUnion = survivingVertical.Count == 0
            ? GeometryFactory.CreateGeometryCollection(Array.Empty<Geometry>())
            : SafeUnion(survivingVertical, warnings);

        Geometry orphanRemoved = survivingVerticalUnion.IsEmpty
            ? removedUnion
            : SafeOverlay(removedUnion, survivingVerticalUnion, (a, b) => a.Difference(b).Buffer(0d), warnings);
        if (orphanRemoved.IsEmpty || orphanRemoved.Area <= 1e-8d)
        {
            return;
        }

        Dictionary<string, int> sourceCategoryCounts = CountCategories(records.Select(r => r.Category));
        Dictionary<string, int> exportedCategoryCounts = CountCategories(exported.Select(GetCategory));
        warnings.Add(
            $"Vertical subtraction mismatch detected (source features: {FormatCategoryCounts(sourceCategoryCounts)}; " +
            $"surviving features: {FormatCategoryCounts(exportedCategoryCounts)}). " +
            "Restoring dropped vertical void regions to keep boundaries consistent.");

        for (int i = 0; i < records.Count; i++)
        {
            UnitGeometryRecord record = records[i];
            if (IsVerticalFillCategory(record.Category) || record.RemovedByVertical == null || record.RemovedByVertical.IsEmpty)
            {
                continue;
            }

            Geometry restore = SafeOverlay(record.RemovedByVertical, orphanRemoved, (a, b) => a.Intersection(b).Buffer(0d), warnings);
            if (restore.IsEmpty)
            {
                continue;
            }

            Geometry restoredGeometry = SafeOverlay(record.Geometry, restore, (a, b) => a.Union(b).Buffer(0d), warnings);
            records[i] = new UnitGeometryRecord(record.Attributes, record.Category, restoredGeometry);
        }

        exported.Clear();
        exported.AddRange(BuildExportPolygons(records, minimumPolygonAreaSquareMeters, maxHoleSizeMeters, geometryRepair, preservedVoidMask));
    }

    private static List<ExportPolygon> BuildExportPolygons(
        IReadOnlyList<UnitGeometryRecord> records,
        double minimumPolygonAreaSquareMeters,
        double maxHoleSizeMeters,
        GeometryRepairResult geometryRepair,
        Geometry? preservedVoidMask = null)
    {
        List<ExportPolygon> exported = new(records.Count);
        for (int i = 0; i < records.Count; i++)
        {
            ExportPolygon? feature = ToExportPolygon(
                records[i].Geometry,
                records[i].Attributes,
                minimumPolygonAreaSquareMeters,
                maxHoleSizeMeters,
                geometryRepair,
                preservedVoidMask);
            if (feature != null)
            {
                exported.Add(feature);
            }
        }

        return exported;
    }

    private static void CloseSmallGaps(
        List<UnitGeometryRecord> records,
        double gapThresholdMeters,
        Geometry? additionalNonWalkableUnion = null)
    {
        if (gapThresholdMeters <= 0d)
        {
            return;
        }

        double halfGap = gapThresholdMeters / 2d;
        List<Geometry> originals = records.Select(r => r.Geometry).ToList();
        STRtree<int> originalIndex = new();
        for (int i = 0; i < originals.Count; i++)
        {
            Envelope envelope = originals[i].EnvelopeInternal;
            if (envelope != null && !envelope.IsNull)
            {
                originalIndex.Insert(envelope, i);
            }
        }

        for (int i = 0; i < records.Count; i++)
        {
            if (IsVerticalFillCategory(records[i].Category))
            {
                continue;
            }

            Geometry buffered = records[i].Geometry.Buffer(halfGap);
            Envelope bufferedEnvelope = buffered.EnvelopeInternal;
            if (bufferedEnvelope == null || bufferedEnvelope.IsNull)
            {
                continue;
            }

            foreach (int j in originalIndex.Query(bufferedEnvelope))
            {
                if (j == i)
                {
                    continue;
                }

                buffered = SafeOverlay(buffered, originals[j], (a, b) => a.Difference(b));
            }

            if (additionalNonWalkableUnion != null && !additionalNonWalkableUnion.IsEmpty)
            {
                buffered = SafeOverlay(buffered, additionalNonWalkableUnion, (a, b) => a.Difference(b));
            }

            buffered = buffered.Buffer(0d);
            if (!buffered.IsEmpty)
            {
                UnitGeometryRecord current = records[i];
                records[i] = new UnitGeometryRecord(current.Attributes, current.Category, buffered, current.RemovedByVertical);
            }
        }
    }

    private static Dictionary<string, int> CountCategories(IEnumerable<string> categories)
    {
        Dictionary<string, int> counts = new(StringComparer.OrdinalIgnoreCase);
        foreach (string category in categories)
        {
            string key = string.IsNullOrWhiteSpace(category) ? "(uncategorized)" : category.Trim();
            counts[key] = counts.TryGetValue(key, out int count) ? count + 1 : 1;
        }

        return counts;
    }

    private static string FormatCategoryCounts(IReadOnlyDictionary<string, int> counts)
    {
        return string.Join(", ", counts
            .OrderBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kvp => $"{kvp.Key}={kvp.Value}"));
    }

    private static Geometry SafeUnion(IReadOnlyList<Geometry> geometries, ICollection<string> warnings)
    {
        try
        {
            return UnaryUnionOp.Union(geometries).Buffer(0d);
        }
        catch (TopologyException)
        {
            try
            {
                GeometryPrecisionReducer reducer = new(new PrecisionModel(100_000d));
                List<Geometry> reduced = geometries.Select(g => reducer.Reduce(g)).ToList();
                warnings.Add("A geometry union required reduced precision and may be slightly approximated.");
                return UnaryUnionOp.Union(reduced).Buffer(0d);
            }
            catch (TopologyException)
            {
                warnings.Add("A geometry union failed; keeping original geometry set.");
                return GeometryFactory.CreateGeometryCollection(Array.Empty<Geometry>());
            }
        }
    }

    private static ExportPolygon? ToExportPolygon(
        Geometry geometry,
        IReadOnlyDictionary<string, object?> attributes,
        double minimumPolygonAreaSquareMeters,
        double maxHoleSizeMeters,
        GeometryRepairResult geometryRepair,
        Geometry? preservedVoidMask = null)
    {
        if (geometry == null || geometry.IsEmpty)
        {
            return null;
        }

        List<Polygon2D> polygons = ExtractPolygons(geometry, minimumPolygonAreaSquareMeters, geometryRepair, maxHoleSizeMeters, preservedVoidMask);
        if (polygons.Count == 0)
        {
            return null;
        }

        Dictionary<string, object?> copiedAttributes = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> kvp in attributes)
        {
            copiedAttributes[kvp.Key] = kvp.Value;
        }

        return new ExportPolygon(polygons, copiedAttributes);
    }

    private static Geometry ToMultiPolygonGeometry(ExportPolygon feature)
    {
        List<Geometry> geometries = new();
        foreach (Polygon2D polygon in feature.Polygons)
        {
            Geometry? nts = ToNtsGeometry(polygon);
            if (nts != null && !nts.IsEmpty)
            {
                AddPolygonGeometryParts(geometries, nts);
            }
        }

        return geometries.Count switch
        {
            0 => GeometryFactory.CreateGeometryCollection(),
            1 => geometries[0],
            _ => UnaryUnionOp.Union(geometries).Buffer(0d),
        };
    }

    private static Geometry? ToNtsGeometry(Polygon2D polygon)
    {
        if (!TryCreateLinearRing(polygon.ExteriorRing, out LinearRing? shell))
        {
            return null;
        }

        List<LinearRing> holes = new();
        for (int i = 0; i < polygon.InteriorRings.Count; i++)
        {
            if (TryCreateLinearRing(polygon.InteriorRings[i], out LinearRing? hole) && hole != null)
            {
                holes.Add(hole);
            }
        }

        Polygon created = GeometryFactory.CreatePolygon(shell, holes.ToArray());
        return created.IsValid ? created : created.Buffer(0d);
    }

    private static Geometry? UnionPolygonsToGeometry(
        IReadOnlyList<Polygon2D> polygons,
        ICollection<string> warnings)
    {
        if (polygons == null || polygons.Count == 0)
        {
            return null;
        }

        List<Geometry> geoms = new();
        foreach (Polygon2D polygon in polygons)
        {
            Geometry? geom = ToNtsGeometry(polygon);
            if (geom != null && !geom.IsEmpty)
            {
                geoms.Add(geom);
            }
        }

        if (geoms.Count == 0)
        {
            return null;
        }

        try
        {
            return geoms.Count == 1 ? geoms[0] : UnaryUnionOp.Union(geoms).Buffer(0d);
        }
        catch (TopologyException ex)
        {
            warnings.Add($"Polygon union failed: {ex.Message}");
            return null;
        }
    }

    private static void AddPolygonGeometryParts(ICollection<Geometry> target, Geometry geometry)
    {
        if (geometry == null || geometry.IsEmpty)
        {
            return;
        }

        switch (geometry)
        {
            case Polygon polygon:
                target.Add(polygon);
                break;
            case MultiPolygon multiPolygon:
                for (int i = 0; i < multiPolygon.NumGeometries; i++)
                {
                    AddPolygonGeometryParts(target, multiPolygon.GetGeometryN(i));
                }

                break;
            case GeometryCollection collection:
                for (int i = 0; i < collection.NumGeometries; i++)
                {
                    AddPolygonGeometryParts(target, collection.GetGeometryN(i));
                }

                break;
        }
    }

    private static Geometry ToOverlayPolygonalGeometry(Geometry geometry)
    {
        if (geometry == null || geometry.IsEmpty)
        {
            return GeometryFactory.CreateGeometryCollection(Array.Empty<Geometry>());
        }

        if (geometry is Polygon || geometry is MultiPolygon)
        {
            return geometry;
        }

        List<Geometry> polygons = new();
        AddPolygonGeometryParts(polygons, geometry);
        if (polygons.Count == 0)
        {
            return GeometryFactory.CreateGeometryCollection(Array.Empty<Geometry>());
        }

        if (polygons.Count == 1)
        {
            return polygons[0];
        }

        try
        {
            return UnaryUnionOp.Union(polygons).Buffer(0d);
        }
        catch (TopologyException)
        {
            try
            {
                GeometryPrecisionReducer reducer = new(new PrecisionModel(100_000d));
                List<Geometry> reduced = polygons.Select(g => reducer.Reduce(g)).ToList();
                return UnaryUnionOp.Union(reduced).Buffer(0d);
            }
            catch (TopologyException)
            {
                return polygons[0];
            }
        }
    }

    private static bool TryCreateLinearRing(IReadOnlyList<Point2D> ringPoints, out LinearRing? ring)
    {
        ring = null;
        if (ringPoints == null || ringPoints.Count < 4)
        {
            return false;
        }

        List<Coordinate> coords = new(ringPoints.Count + 1);
        for (int i = 0; i < ringPoints.Count; i++)
        {
            coords.Add(new Coordinate(ringPoints[i].X, ringPoints[i].Y));
        }

        Coordinate first = coords[0];
        Coordinate last = coords[coords.Count - 1];
        if (!first.Equals2D(last))
        {
            coords.Add(new Coordinate(first.X, first.Y));
        }

        if (coords.Count < 4)
        {
            return false;
        }

        ring = GeometryFactory.CreateLinearRing(coords.ToArray());
        return !ring.IsEmpty;
    }

    private static List<Polygon2D> ExtractPolygons(
        Geometry geometry,
        double minimumPolygonAreaSquareMeters,
        GeometryRepairResult geometryRepair,
        double maxHoleSizeMeters,
        Geometry? preservedVoidMask = null)
    {
        List<Polygon2D> polygons = new();
        switch (geometry)
        {
            case Polygon polygon:
                AddPolygonIfValid(polygons, polygon, minimumPolygonAreaSquareMeters, geometryRepair, maxHoleSizeMeters, preservedVoidMask);
                break;
            case MultiPolygon multiPolygon:
                for (int i = 0; i < multiPolygon.NumGeometries; i++)
                {
                    if (multiPolygon.GetGeometryN(i) is Polygon child)
                    {
                        AddPolygonIfValid(polygons, child, minimumPolygonAreaSquareMeters, geometryRepair, maxHoleSizeMeters, preservedVoidMask);
                    }
                }

                break;
            case GeometryCollection collection:
                for (int i = 0; i < collection.NumGeometries; i++)
                {
                    polygons.AddRange(ExtractPolygons(collection.GetGeometryN(i), minimumPolygonAreaSquareMeters, geometryRepair, maxHoleSizeMeters, preservedVoidMask));
                }

                break;
        }

        return polygons;
    }

    private static void AddPolygonIfValid(
        ICollection<Polygon2D> target,
        Polygon polygon,
        double minimumPolygonAreaSquareMeters,
        GeometryRepairResult geometryRepair,
        double maxHoleSizeMeters,
        Geometry? preservedVoidMask = null)
    {
        if (polygon.IsEmpty || polygon.Area < minimumPolygonAreaSquareMeters)
        {
            geometryRepair.DroppedPolygons++;
            return;
        }

        Polygon2D? converted = ToPolygon2D(polygon, maxHoleSizeMeters, preservedVoidMask);
        if (converted != null)
        {
            target.Add(converted);
        }
    }

    private static Polygon2D? ToPolygon2D(Polygon polygon, double maxHoleSizeMeters, Geometry? preservedVoidMask = null)
    {
        IReadOnlyList<Point2D>? exterior = ToPointList(polygon.ExteriorRing.Coordinates);
        if (exterior == null)
        {
            return null;
        }

        List<IReadOnlyList<Point2D>> interior = new();
        for (int i = 0; i < polygon.NumInteriorRings; i++)
        {
            LineString holeRing = polygon.GetInteriorRingN(i);
            if (maxHoleSizeMeters > 0d &&
                IsSmallHole(holeRing, maxHoleSizeMeters) &&
                !IsPreservedVoidHole(holeRing, preservedVoidMask))
            {
                continue;
            }

            IReadOnlyList<Point2D>? ring = ToPointList(holeRing.Coordinates);
            if (ring != null)
            {
                interior.Add(ring);
            }
        }

        return new Polygon2D(exterior, interior);
    }

    private static bool IsPreservedVoidHole(LineString holeRing, Geometry? preservedVoidMask)
    {
        if (preservedVoidMask == null || preservedVoidMask.IsEmpty || holeRing == null || holeRing.NumPoints < 4)
        {
            return false;
        }

        try
        {
            if (!preservedVoidMask.EnvelopeInternal.Intersects(holeRing.EnvelopeInternal))
            {
                return false;
            }

            LinearRing ring = GeometryFactory.CreateLinearRing(holeRing.Coordinates);
            Polygon holePoly = GeometryFactory.CreatePolygon(ring);
            return !holePoly.IsEmpty && holePoly.Intersects(preservedVoidMask);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsSmallHole(LineString ring, double maxHoleSizeMeters)
    {
        Envelope envelope = ring.EnvelopeInternal;
        if (envelope == null || envelope.IsNull)
        {
            return false;
        }

        return Math.Max(envelope.Width, envelope.Height) <= maxHoleSizeMeters;
    }

    private static IReadOnlyList<Point2D>? ToPointList(Coordinate[] coordinates)
    {
        if (coordinates == null || coordinates.Length < 4)
        {
            return null;
        }

        List<Point2D> points = new(coordinates.Length);
        for (int i = 0; i < coordinates.Length; i++)
        {
            points.Add(new Point2D(coordinates[i].X, coordinates[i].Y));
        }

        return points;
    }

    private static string GetCategory(ExportPolygon feature)
    {
        if (feature.Attributes.TryGetValue("category", out object? value))
        {
            return value?.ToString()?.Trim() ?? string.Empty;
        }

        return string.Empty;
    }

    private static bool IsVerticalFillCategory(string category)
    {
        return string.Equals(category, "stairs", StringComparison.OrdinalIgnoreCase) ||
               VerticalCirculation.IsMovingCirculation(category) ||
               string.Equals(category, "elevator", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(category, "column", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyDictionary<string, string> EmptyOverrides()
    {
        return new Dictionary<string, string>(StringComparer.Ordinal);
    }

    private static string GetSourceModelName(Document document)
    {
        string title = document.Title ?? string.Empty;
        if (string.IsNullOrWhiteSpace(title))
        {
            return "Model";
        }

        string withoutExtension = System.IO.Path.GetFileNameWithoutExtension(title);
        return string.IsNullOrWhiteSpace(withoutExtension) ? title.Trim() : withoutExtension.Trim();
    }

    private static Geometry SafeOverlay(
        Geometry a,
        Geometry b,
        Func<Geometry, Geometry, Geometry> operation,
        ICollection<string>? warnings = null)
    {
        try
        {
            return operation(a, b);
        }
        catch (Exception ex) when (ex is TopologyException || ex is ArgumentException)
        {
            try
            {
                GeometryPrecisionReducer reducer = new(new PrecisionModel(100_000d));
                Geometry reducedA = reducer.Reduce(ToOverlayPolygonalGeometry(a));
                Geometry reducedB = reducer.Reduce(ToOverlayPolygonalGeometry(b));
                Geometry result = operation(reducedA, reducedB);
                warnings?.Add(
                    ex is ArgumentException
                        ? "A geometry overlay normalized GeometryCollection inputs to polygonal geometry."
                        : "A geometry overlay required reduced precision and may be slightly approximated.");
                return result;
            }
            catch (Exception reducedEx) when (reducedEx is TopologyException || reducedEx is ArgumentException)
            {
                warnings?.Add("A geometry overlay failed even with reduced precision; the original geometry was kept unchanged.");
                return a;
            }
        }
    }

    private readonly struct HostStairOcclusionContext
    {
        public static HostStairOcclusionContext Empty { get; } = new(
            Array.Empty<SlabOcclusionInput>(),
            Array.Empty<ShaftOpeningInput>());

        public HostStairOcclusionContext(
            IReadOnlyList<SlabOcclusionInput> slabEntries,
            IReadOnlyList<ShaftOpeningInput> shaftOpenings)
        {
            SlabEntries = slabEntries ?? Array.Empty<SlabOcclusionInput>();
            ShaftOpenings = shaftOpenings ?? Array.Empty<ShaftOpeningInput>();
        }

        public IReadOnlyList<SlabOcclusionInput> SlabEntries { get; }

        public IReadOnlyList<ShaftOpeningInput> ShaftOpenings { get; }

        public DirectionalOcclusionMasks BuildDirectionalMasks(double elementMinZMeters)
        {
            return VerticalOcclusionPolicy.ComposeDirectionalOcclusion(
                elementMinZMeters,
                SlabEntries,
                ShaftOpenings);
        }
    }

    private readonly struct UnitGeometryRecord
    {
        public UnitGeometryRecord(
            IReadOnlyDictionary<string, object?> attributes,
            string category,
            Geometry geometry,
            Geometry? removedByVertical = null)
        {
            Attributes = attributes;
            Category = category;
            Geometry = geometry;
            RemovedByVertical = removedByVertical;
        }

        public IReadOnlyDictionary<string, object?> Attributes { get; }

        public string Category { get; }

        public Geometry Geometry { get; }

        public Geometry? RemovedByVertical { get; }
    }
}
