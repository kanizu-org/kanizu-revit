using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.Operation.Polygonize;
using NetTopologySuite.Operation.Union;
using NetTopologySuite.Precision;
using RevitGeoSuite.FloorPlanExport.Core;
using RevitGeoSuite.FloorPlanExport.Core.Assignments;
using RevitGeoSuite.FloorPlanExport.Core.Coordinates;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.FloorPlanExport.Core.Preview;
using RevitGeoSuite.FloorPlanExport.Core.Schema;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.FloorPlanExport.Core.Utilities;
using RevitGeoSuite.FloorPlanExport.Export;
using RevitGeoSuite.Verticals.Attributes;
using RevitGeoSuite.Verticals.Escalators;
using RevitGeoSuite.Verticals.Geometry;
using RevitGeoSuite.Verticals.Mesh;
using RevitGeoSuite.Verticals.Projection;

namespace RevitGeoSuite.FloorPlanExport.Extractors;

public sealed class UnitExtractor
{
    private const double MinSplitAreaSquareMeters = 0.05d;
    private const double SquareFeetToSquareMeters = 0.09290304d;
    private const double FloorAreaFallbackRatio = 0.85d;
    private const double MinFloorAreaForSanityCheckSquareMeters = 0.25d;
    private const double ProjectedTriangleMinAreaSquareMeters = 1e-8d;
    private static readonly string[] FloorNamePrefixes = { "j ", "j　", "j" };
    private static readonly string[] FloorNameSuffixes =
    {
        ZoneNameParser.DefaultSuffix,
        "_床",
        "＿床",
    };

    private static readonly GeometryFactory GeometryFactory =
        new(new PrecisionModel(1_000_000d));

    private readonly Document _document;
    private readonly SharedCoordinateProjector _sharedCoordinateProjector;
    private readonly ExportSourceDescriptor _sourceDescriptor;
    private readonly ZoneCatalog _zoneCatalog;
    private readonly IExportMetadataProvider _metadataProvider;
    private IReadOnlyList<ElevatorStop>? _elevatorStops;
    private IReadOnlyDictionary<long, IReadOnlyList<ElevatorCar>>? _elevatorShafts;
    private const double FeetToMeters = 0.3048d;

    // Elevator warnings already given in this export: the views each have their own warning list.
    private readonly HashSet<string> _reportedLevelsServed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reportedAmbiguousLevelsServed = new(StringComparer.Ordinal);
    private readonly HashSet<long> _reportedLoneShafts = new();
    private readonly FloorCategoryResolver _floorCategoryResolver;
    private readonly RoomCategoryResolver _roomCategoryResolver;
    private readonly IReadOnlyDictionary<string, string> _familyCategoryOverrides;
    private readonly string _source;
    private readonly string _modelKey;
    private readonly SchemaProfile _schemaProfile;
    private readonly PreviewPaletteResolver _paletteResolver = new();
    private readonly StairVisibilityResolver _stairVisibilityResolver;

    private View3D? _explicitGeometryView;
    private Func<View3D?>? _verticalFallbackGeometryViewProvider;
    private bool _suppressGeometryView;

    /// <summary>
    /// Active 3D geometry view (explicitly assigned for 3D section-box mode, or temporarily scoped
    /// during a single legacy vertical fallback call). Never triggers lazy creation on read.
    /// </summary>
    internal View3D? CurrentGeometryView =>
        _suppressGeometryView ? null : _explicitGeometryView;

    internal void SetCurrentGeometryView(View3D? geometryView)
    {
        _explicitGeometryView = geometryView;
        _verticalFallbackGeometryViewProvider = null;
        _stairVisibilityResolver.CurrentGeometryView = geometryView;
    }

    internal void SetGeometryViewContext(
        View3D? explicitGeometryView,
        Func<View3D?>? verticalFallbackGeometryViewProvider = null)
    {
        _explicitGeometryView = explicitGeometryView;
        _verticalFallbackGeometryViewProvider = verticalFallbackGeometryViewProvider;
        _stairVisibilityResolver.SetGeometryViewContext(explicitGeometryView, verticalFallbackGeometryViewProvider);
    }

    public UnitExtractor(
        Document document,
        ZoneCatalog zoneCatalog,
        IExportMetadataProvider metadataProvider,
        string source,
        FloorCategoryResolver floorCategoryResolver,
        RoomCategoryResolver roomCategoryResolver,
        IReadOnlyDictionary<string, string>? familyCategoryOverrides = null,
        ExportSourceDescriptor? sourceDescriptor = null,
        SchemaProfile? schemaProfile = null,
        bool simplifyEscalatorUnits = false)
    {
        _document = document ?? throw new ArgumentNullException(nameof(document));
        _sourceDescriptor = sourceDescriptor ?? ExportSourceDescriptor.CreateHost(_document);
        _modelKey = RevitModelKeyResolver.Resolve(_document, _sourceDescriptor);
        _sharedCoordinateProjector = new SharedCoordinateProjector(_sourceDescriptor.ProjectionProjectLocation);
        _zoneCatalog = zoneCatalog ?? throw new ArgumentNullException(nameof(zoneCatalog));
        _metadataProvider = metadataProvider ?? throw new ArgumentNullException(nameof(metadataProvider));
        _floorCategoryResolver =
            floorCategoryResolver ?? throw new ArgumentNullException(nameof(floorCategoryResolver));
        _roomCategoryResolver =
            roomCategoryResolver ?? throw new ArgumentNullException(nameof(roomCategoryResolver));
        _familyCategoryOverrides = familyCategoryOverrides ??
            new Dictionary<string, string>(StringComparer.Ordinal);
        _source = string.IsNullOrWhiteSpace(source) ? "unknown" : source.Trim();
        _schemaProfile = schemaProfile?.Clone() ?? SchemaProfile.CreateCoreProfile();
        // simplifyEscalatorUnits is kept for callers; escalators now always follow the
        // drawing rule (half rectangle per floor), which is what the option used to switch on.
        _stairVisibilityResolver = new StairVisibilityResolver(
            _document,
            ProjectPoint,
            point => _sourceDescriptor.TransformToHost.OfPoint(point));
    }

    /// <summary>The stair drawing rule's numbers this extractor draws with.</summary>
    internal StairDrawingSettings StairDrawingSettings
    {
        set => _stairVisibilityResolver.DrawingSettings = value ?? StairDrawingSettings.Default;
    }

    /// <summary>Stair projection profile (<see cref="StairProjectionProfile.ReferenceGdb"/> default or <see cref="StairProjectionProfile.CutPlane"/> opt-in).</summary>
    internal StairProjectionProfile StairProjectionProfile
    {
        get => _stairVisibilityResolver.ProjectionProfile;
        set => _stairVisibilityResolver.ProjectionProfile = value;
    }

    internal bool SubtractEscalatorOpenSoffit { get; set; }

    internal EscalatorProfileCatalog EscalatorProfiles { get; set; } = EscalatorProfileCatalog.Empty;

    internal Func<XYZ, Point2D> GetProjectPointDelegate() => ProjectPoint;

    internal Func<XYZ, XYZ> GetTransformToHostDelegate() => point => _sourceDescriptor.TransformToHost.OfPoint(point);

    internal EscalatorAnalysisOptions BuildEscalatorAnalysisOptions()
    {
        return new EscalatorAnalysisOptions
        {
            ProjectionProfile = StairProjectionProfile,
            SubtractOpenSoffitInCutPlane = SubtractEscalatorOpenSoffit,
        };
    }

    /// <summary>
    /// The floor's own <c>category</c> and its type's <c>gis_category</c> and <c>gis_restriction</c>,
    /// which decide its category before the type name is parsed.
    /// </summary>
    private FloorStandardParameters ReadFloorStandardParameters(Floor floor)
    {
        Element? floorType = floor.Document.GetElement(floor.GetTypeId());
        Autodesk.Revit.DB.ProjectInfo? projectInfo = floor.Document.ProjectInformation;
        bool setUpWithStandard = projectInfo != null &&
            !string.IsNullOrWhiteSpace(_metadataProvider.GetOptionalStringParameter(projectInfo, GisSharedParameters.GisStandardVersion));
        return new FloorStandardParameters(
            _metadataProvider.GetOptionalStringParameter(floor, GisSharedParameters.Category),
            floorType == null ? null : _metadataProvider.GetOptionalStringParameter(floorType, GisSharedParameters.GisCategory),
            floorType == null ? null : _metadataProvider.GetOptionalStringParameter(floorType, GisSharedParameters.GisRestriction),
            setUpWithStandard);
    }

    public bool TryCreateFloorUnits(
        Floor floor,
        string levelId,
        string? viewName,
        ICollection<string> warnings,
        out IReadOnlyList<ExportPolygon> features)
    {
        features = Array.Empty<ExportPolygon>();
        if (floor is null || RevitShowcaseElementFilter.IsShowcaseElement(floor))
        {
            return false;
        }

        long elementId = floor.Id.Value;
        string typeName = GetElementTypeName(floor);
        string rawFloorTypeName = string.IsNullOrWhiteSpace(typeName) ? $"<floor-{elementId}>" : typeName.Trim();
        string zoneName;
        List<string> nameWarnings = new();
        if (TryResolveFloorZoneName(typeName, out string parsedZoneName, out bool prefixMatched))
        {
            zoneName = parsedZoneName;
            if (!prefixMatched)
            {
                nameWarnings.Add(
                    $"Floor {elementId} type '{typeName}' is missing the expected '{ZoneNameParser.DefaultPrefix}' prefix. Parsed zone '{zoneName}' using suffix matching.");
            }
        }
        else
        {
            zoneName = rawFloorTypeName;
            nameWarnings.Add(
                $"Floor {elementId} type '{typeName}' does not match the expected floor naming convention. Using full type name '{zoneName}' for zone lookup.");
        }

        if (!TryExtractElementPolygons(floor, out List<Polygon2D> basePolygons))
        {
            warnings.Add($"Floor {elementId} geometry could not be extracted.");
            return false;
        }

        if (CurrentGeometryView == null &&
            TryGetFloorAreaSquareMeters(floor, out double expectedFloorAreaSquareMeters) &&
            expectedFloorAreaSquareMeters >= MinFloorAreaForSanityCheckSquareMeters)
        {
            double extractedAreaSquareMeters = ComputeTotalAreaSquareMeters(basePolygons);
            if (extractedAreaSquareMeters < (expectedFloorAreaSquareMeters * FloorAreaFallbackRatio) &&
                TryExtractFloorPolygonsFromSketch(floor, out List<Polygon2D> sketchPolygons))
            {
                double sketchAreaSquareMeters = ComputeTotalAreaSquareMeters(sketchPolygons);
                if (sketchAreaSquareMeters > extractedAreaSquareMeters)
                {
                    warnings.Add(
                        $"Floor {elementId} geometry extraction area ({extractedAreaSquareMeters:F2} m²) was significantly below Revit floor area ({expectedFloorAreaSquareMeters:F2} m²). Using sketch profile fallback ({sketchAreaSquareMeters:F2} m²).");
                    basePolygons = sketchPolygons;
                }
            }
        }

        basePolygons = ClipPolygonsToSectionBox(basePolygons, $"Floor {elementId}", warnings);
        if (basePolygons.Count == 0)
        {
            return false;
        }

        ResolvedFloorCategory resolvedFloorCategory = _floorCategoryResolver.Resolve(
            rawFloorTypeName,
            zoneName,
            ReadFloorStandardParameters(floor),
            warnings);
        if (resolvedFloorCategory.ResolutionSource != FloorCategoryResolutionSource.TypeParameter &&
            resolvedFloorCategory.ResolutionSource != FloorCategoryResolutionSource.InstanceParameter)
        {
            // The name only matters when the standard parameters did not decide the category.
            foreach (string nameWarning in nameWarnings)
            {
                warnings.Add(nameWarning);
            }
        }

        ResolvedMappingCategory resolvedCategory = new(
            "floor",
            resolvedFloorCategory.FloorTypeName,
            resolvedFloorCategory.ParsedZoneCandidate,
            null,
            resolvedFloorCategory.ZoneInfo,
            resolvedFloorCategory.ResolutionSource,
            resolvedFloorCategory.IsUnassigned);
        ZoneInfo zoneInfo = resolvedCategory.ZoneInfo;
        if (resolvedCategory.IsUnassigned)
        {
            warnings.Add(
                $"Floor {elementId} zone '{zoneName}' was not found in catalog. Default category/restriction applied.");
        }

        ExportElementMetadata floorMetadata = _metadataProvider.GetElementMetadata(floor, warnings);
        string baseId = floorMetadata.ExportId;
        string? name = _metadataProvider.GetOptionalStringParameter(floor, SharedParameterManager.ImdfNameParameterName);
        string? altName = _metadataProvider.GetOptionalStringParameter(floor, SharedParameterManager.ImdfAltNameParameterName);

        // Create features for each base polygon extracted from the floor.
        List<Polygon2D> allPolygons = basePolygons;
        bool slope = string.Equals(zoneInfo.Category, VerticalCirculation.SlopeCategory, StringComparison.OrdinalIgnoreCase);
        string? slopeToLevel = slope ? ResolveSlopeToLevel(floor, levelId, warnings) : null;

        if (allPolygons.Count == 1)
        {
            features = new[]
            {
                CreateFeature(
                    baseId,
                    allPolygons[0],
                    levelId,
                    zoneInfo,
                    name,
                    altName,
                    floor,
                    floor.Id.Value,
                    floorMetadata,
                    resolvedCategory,
                    rawFloorTypeName,
                    viewName),
            };
            features = slope ? features.Select(feature => WithDirection(feature, VerticalCirculation.Both, slopeToLevel)).ToList() : features;
            return true;
        }

        List<(Polygon2D Polygon, Point2D Centroid)> orderedParts = allPolygons
            .Select(p => (Polygon: p, Centroid: DisplayPointCalculator.CalculateCentroid(p)))
            .OrderBy(part => part.Centroid.Y)
            .ThenBy(part => part.Centroid.X)
            .ToList();

        List<ExportPolygon> created = new(orderedParts.Count);
        for (int i = 0; i < orderedParts.Count; i++)
        {
            string splitId = BuildSplitId(baseId, i + 1);
            created.Add(
                CreateFeature(
                    splitId,
                    orderedParts[i].Polygon,
                    levelId,
                    zoneInfo,
                    name,
                    altName,
                    floor,
                    floor.Id.Value,
                    floorMetadata,
                    resolvedCategory,
                    rawFloorTypeName,
                    viewName,
                    partIndex: i));
        }

        features = slope ? created.Select(feature => WithDirection(feature, VerticalCirculation.Both, slopeToLevel)).ToList() : created;
        return true;
    }

    /// <summary>
    /// A slope floor's other level, from its top face's ends against the levels' ProjectElevation.
    /// Null when it rises too little, when neither end sits on its own level, or when the far end
    /// sits between levels; the audit reports the last two. Never the floor's own level.
    /// </summary>
    private string? ResolveSlopeToLevel(Floor floor, string levelId, ICollection<string> warnings)
    {
        (List<Polygon2D> outline, double low, double high) = FloorTopFaces.Read(floor);
        if (outline.Count == 0)
        {
            return null;
        }

        SlopeReach<long> reach = VerticalCirculation.SlopeToLevel(
            floor.LevelId.Value,
            low,
            high,
            new FilteredElementCollector(_document)
                .OfClass(typeof(Level))
                .Cast<Level>()
                .Select(level => new KeyValuePair<long, double>(level.Id.Value, level.ProjectElevation)));
        if (reach.ToLevel is not long target)
        {
            return null;
        }

        // A linked slope's far level maps to the host level at its height, which could be the
        // view's own level when the link's levels do not line up with the host's.
        string? toLevel = GetLevelExportId(new ElementId(target), warnings);
        return string.Equals(toLevel, levelId, StringComparison.Ordinal) ? null : toLevel;
    }

    public bool TryCreateFloorUnit(
        Floor floor,
        string levelId,
        string? viewName,
        ICollection<string> warnings,
        out ExportPolygon? feature)
    {
        feature = null;
        if (!TryCreateFloorUnits(floor, levelId, viewName, warnings, out IReadOnlyList<ExportPolygon> features) ||
            features.Count == 0)
        {
            return false;
        }

        feature = features[0];
        return true;
    }


    public bool TryCreateRoomUnit(
        Room room,
        string levelId,
        string roomCategoryParameterName,
        string? viewName,
        ICollection<string> warnings,
        out ExportPolygon? feature)
    {
        feature = null;
        if (room is null || RevitShowcaseElementFilter.IsShowcaseElement(room))
        {
            return false;
        }

        string mappingValue = GetRoomCategoryValue(room, roomCategoryParameterName);
        ResolvedMappingCategory resolvedCategory = _roomCategoryResolver.Resolve(mappingValue, roomCategoryParameterName);
        if (resolvedCategory.IsUnassigned)
        {
            warnings.Add(
                $"Room {room.Id.Value} value '{mappingValue}' for parameter '{roomCategoryParameterName}' was not mapped to a known category. Default category/restriction applied.");
        }

        if (!TryExtractRoomPolygons(room, out List<Polygon2D> polygons) || polygons.Count == 0)
        {
            warnings.Add($"Room {room.Id.Value} geometry could not be extracted.");
            return false;
        }

        polygons = ClipPolygonsToSectionBox(polygons, $"Room {room.Id.Value}", warnings);
        if (polygons.Count == 0)
        {
            return false;
        }

        ExportElementMetadata roomMetadata = _metadataProvider.GetElementMetadata(room, warnings);
        string? imdfName = _metadataProvider.GetOptionalStringParameter(room, SharedParameterManager.ImdfNameParameterName);
        string? imdfAltName = _metadataProvider.GetOptionalStringParameter(room, SharedParameterManager.ImdfAltNameParameterName);
        string? name = string.IsNullOrWhiteSpace(imdfName) ? room.Name : imdfName;
        string? altName = string.IsNullOrWhiteSpace(imdfAltName) ? room.Number : imdfAltName;

        feature = CreateFeature(
            roomMetadata.ExportId,
            polygons,
            levelId,
            resolvedCategory.ZoneInfo,
            name,
            altName,
            room,
            room.Id.Value,
            roomMetadata,
            resolvedCategory,
            sourceLabel: roomCategoryParameterName,
            viewName: viewName);
        return true;
    }

    private const double SimplifiedStairDepthMeters = MultiRunStairSimplifier.DefaultFallbackEntryDepthMeters;

    internal List<Polygon2D>? TrySimplifyStairPolygons(
        Stairs stair,
        Level viewLevel,
        IReadOnlyList<Polygon2D> visiblePolygons,
        ICollection<string> warnings,
        StairFloorSide? forcedSide = null)
    {
        if (visiblePolygons == null || visiblePolygons.Count == 0)
        {
            return null;
        }

        bool needBeginning;
        bool needEnd;
        if (forcedSide.HasValue)
        {
            needBeginning = forcedSide.Value == StairFloorSide.Lower;
            needEnd = forcedSide.Value == StairFloorSide.Upper;
        }
        else
        {
            if (ReferenceEquals(stair.Document, viewLevel.Document))
            {
                ElementId? baseLevelId = GetStairsBaseLevelId(stair);
                ElementId? topLevelId = GetStairsTopLevelId(stair);

                needBeginning = baseLevelId != null && baseLevelId.Value == viewLevel.Id.Value;
                needEnd = topLevelId != null && topLevelId.Value == viewLevel.Id.Value;
            }
            else
            {
                needBeginning = false;
                needEnd = false;
            }

            if (!needBeginning && !needEnd)
            {
                // Linked or offset stairs match by host project elevation rather than host level ElementId.
                if (StairDrawingPieces.TryGetStairElevationSpanHostFeet(
                        stair,
                        point => _sourceDescriptor.TransformToHost.OfPoint(point),
                        storey: null,
                        out double bottomFeet,
                        out double topFeet))
                {
                    const double elevationToleranceFeet = 0.5d;
                    needBeginning = Math.Abs(bottomFeet - viewLevel.ProjectElevation) <= elevationToleranceFeet;
                    needEnd = Math.Abs(topFeet - viewLevel.ProjectElevation) <= elevationToleranceFeet;
                }
            }
        }

        if (!needBeginning && !needEnd)
        {
            return null;
        }

        List<StairsRun> runs = GetStairsRunsByElevation(stair);
        if (runs.Count == 0)
        {
            return visiblePolygons.ToList();
        }

        List<StairRunGeometry> runGeometries = new(runs.Count);
        foreach (StairsRun run in runs)
        {
            List<Point2D> pathPoints = TryReadRunPath(run);
            Polygon2D? runFootprint = TryReadCurveLoopFootprint(() => run.GetFootprintBoundary());
            runGeometries.Add(new StairRunGeometry(
                run.BaseElevation * FeetToMeters,
                run.TopElevation * FeetToMeters,
                pathPoints,
                runFootprint));
        }

        List<StairLandingGeometry> landingGeometries = new();
        foreach (ElementId landingId in stair.GetStairsLandings())
        {
            if (_document.GetElement(landingId) is not StairsLanding landing)
            {
                continue;
            }

            Polygon2D? landingFootprint = TryReadCurveLoopFootprint(() => landing.GetFootprintBoundary());
            if (landingFootprint != null)
            {
                landingGeometries.Add(new StairLandingGeometry(
                    landing.BaseElevation * FeetToMeters,
                    landingFootprint));
            }
        }

        double overlapMeters = _stairVisibilityResolver.DrawingSettings?.GetEffective().FloorOverlapMeters ?? 0d;
        return MultiRunStairSimplifier.Simplify(
            visiblePolygons,
            runGeometries,
            landingGeometries,
            needBeginning,
            needEnd,
            overlapMeters,
            SimplifiedStairDepthMeters);
    }

    private List<Point2D> TryReadRunPath(StairsRun run)
    {
        try
        {
            CurveLoop pathLoop = run.GetStairsPath();
            return ProjectCurveLoop(pathLoop, closeLoop: false);
        }
        catch (Exception)
        {
            return new List<Point2D>();
        }
    }

    private Polygon2D? TryReadCurveLoopFootprint(Func<CurveLoop> readLoop)
    {
        try
        {
            CurveLoop loop = readLoop();
            List<Point2D> ring = ProjectCurveLoop(loop, closeLoop: true);
            return ring.Count >= 4 ? new Polygon2D(ring) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static ElementId? GetStairsBaseLevelId(Stairs stairs)
    {
        Parameter? param = stairs.get_Parameter(BuiltInParameter.STAIRS_BASE_LEVEL_PARAM);
        return param?.AsElementId();
    }

    private static ElementId? GetStairsTopLevelId(Stairs stairs)
    {
        Parameter? param = stairs.get_Parameter(BuiltInParameter.STAIRS_TOP_LEVEL_PARAM);
        return param?.AsElementId();
    }

    private List<StairsRun> GetStairsRunsByElevation(Stairs stairs)
    {
        List<StairsRun> runs = new();
        foreach (ElementId runId in stairs.GetStairsRuns())
        {
            if (_document.GetElement(runId) is StairsRun run)
            {
                runs.Add(run);
            }
        }

        runs.Sort((a, b) => a.BaseElevation.CompareTo(b.BaseElevation));
        return runs;
    }

    private static Geometry? UnionPolygonsToNtsGeometry(IReadOnlyList<Polygon2D> polygons)
    {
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

        return geoms.Count == 1 ? geoms[0] : UnaryUnionOp.Union(geoms).Buffer(0d);
    }

    private static Geometry? IntersectSafe(Geometry source, Geometry clip)
    {
        try
        {
            return source.Intersection(clip).Buffer(0d);
        }
        catch (TopologyException)
        {
            return null;
        }
    }

    public bool TryCreateStairsUnit(
        Stairs stairs,
        ViewPlan? view,
        string levelId,
        ICollection<string> warnings,
        out ExportPolygon? feature)
    {
        feature = null;
        if (stairs is null || RevitShowcaseElementFilter.IsShowcaseElement(stairs))
        {
            return false;
        }

        if (!TryResolveStairVisibility(stairs, view, warnings, out VerticalCirculationVisibilityResult? visibility) ||
            !TryCreateStairsUnit(stairs, visibility.VisiblePolygons, levelId, view?.Name, warnings, out feature))
        {
            return false;
        }

        return true;
    }

    internal bool TryCreateStairsUnit(
        Stairs stairs,
        IReadOnlyList<Polygon2D> polygons,
        string levelId,
        string? viewName,
        ICollection<string> warnings,
        out ExportPolygon? feature,
        MultistoryStairStorey? multistoryStorey = null)
    {
        feature = null;
        if (stairs is null || RevitShowcaseElementFilter.IsShowcaseElement(stairs))
        {
            return false;
        }

        long elementId = stairs.Id.Value;
        if (polygons == null || polygons.Count == 0)
        {
            warnings.Add($"Stairs {elementId} geometry could not be extracted.");
            return false;
        }

        IReadOnlyList<Polygon2D> clippedPolygons = ClipPolygonsToSectionBox(polygons, $"Stairs {elementId}", warnings);
        if (clippedPolygons.Count == 0)
        {
            return false;
        }

        if (multistoryStorey.HasValue)
        {
            ExportElementMetadata metadata = _metadataProvider.GetElementMetadata(stairs, warnings);
            string? name = _metadataProvider.GetOptionalStringParameter(stairs, SharedParameterManager.ImdfNameParameterName);
            string? altName = _metadataProvider.GetOptionalStringParameter(stairs, SharedParameterManager.ImdfAltNameParameterName);
            string storeyExportId = MultistoryStairStoreyResolver.CreateStoreyFeatureId(
                metadata.ExportId,
                multistoryStorey.Value.BaseLevelId,
                levelId,
                _sourceDescriptor.LinkInstanceUniqueId);
            feature = CreateFeature(
                id: storeyExportId,
                polygons: clippedPolygons,
                levelId: levelId,
                zoneInfo: _zoneCatalog.StairsDefault,
                name: name,
                altName: altName,
                sourceElement: stairs,
                sourceElementId: elementId,
                metadata: metadata,
                resolvedCategory: null,
                sourceLabel: "stairs",
                viewName: viewName,
                warnings: warnings,
                partIndex: 0,
                revitKeyOverride: RevitKey.CreateForMultistory(_modelKey, stairs.UniqueId, multistoryStorey.Value.BaseLevelId));
            string? bottomLevelExportId = GetLevelExportId(new ElementId(multistoryStorey.Value.BaseLevelId), warnings);
            string? topLevelExportId = multistoryStorey.Value.TopLevelId.HasValue
                ? GetLevelExportId(new ElementId(multistoryStorey.Value.TopLevelId.Value), warnings)
                : null;
            feature = WithDirection(
                feature,
                VerticalCirculation.Both,
                VerticalCirculation.ResolveToLevel(levelId, bottomLevelExportId, topLevelExportId));
            return true;
        }

        feature = CreateFeature(
            sourceElement: stairs,
            polygons: clippedPolygons,
            levelId: levelId,
            zoneInfo: _zoneCatalog.StairsDefault,
            sourceLabel: "stairs",
            viewName: viewName,
            warnings: warnings);
        feature = WithDirection(feature, VerticalCirculation.Both, ResolveStairsToLevel(stairs, levelId, warnings));
        return true;
    }

    internal bool TryResolveStairVisibility(
        Stairs stairs,
        ViewPlan? view,
        ICollection<string> warnings,
        out VerticalCirculationVisibilityResult result)
    {
        return _stairVisibilityResolver.TryResolveVisibleStair(stairs, view, warnings, out result);
    }

    internal bool TryResolveStairVisibilityForSide(
        Stairs stairs,
        ViewPlan? view,
        StairFloorSide? forcedSide,
        ICollection<string> warnings,
        out VerticalCirculationVisibilityResult result)
    {
        return _stairVisibilityResolver.TryResolveVisibleStairForSide(stairs, view, forcedSide, warnings, out result);
    }

    internal Dictionary<StairStoreySlotKey, VerticalCirculationVisibilityResult> ResolveAllParametricStairsBatchVisibility(
        IReadOnlyList<Stairs> stairsList,
        IReadOnlyDictionary<long, IReadOnlyList<(MultistoryStairStorey Storey, StairFloorSide Side)>> activeMultistoryStoreysByStairId,
        ViewPlan? view)
    {
        return _stairVisibilityResolver.ResolveAllParametricStairsBatchByVerticals(
            stairsList,
            activeMultistoryStoreysByStairId,
            view);
    }

    internal IReadOnlyList<NonParametricStairVisibilityResult> ResolveNonParametricStairsForLevel(
        IReadOnlyList<Element> elements,
        ViewPlan? view,
        IReadOnlyList<KnownLevelElevation> knownLevels,
        ICollection<string> warnings,
        long sourceCacheKey = 0L,
        IDictionary<(long SourceKey, long ElementId), MeshStairAnalysisResult>? analysisCache = null)
    {
        return _stairVisibilityResolver.ResolveNonParametricStairsForLevel(
            elements,
            view,
            knownLevels,
            warnings,
            sourceCacheKey,
            analysisCache);
    }

    internal bool TryCreateNonParametricStairUnit(
        Element element,
        IReadOnlyList<Polygon2D> polygons,
        string levelId,
        string? viewName,
        ICollection<string> warnings,
        out ExportPolygon? feature,
        double? minZMeters = null,
        double? maxZMeters = null)
    {
        feature = null;
        if (element is null || RevitShowcaseElementFilter.IsShowcaseElement(element))
        {
            return false;
        }

        long elementId = element.Id.Value;
        if (polygons == null || polygons.Count == 0)
        {
            warnings.Add($"Non-parametric stair {elementId} geometry could not be extracted.");
            return false;
        }

        IReadOnlyList<Polygon2D> clippedPolygons = ClipPolygonsToSectionBox(polygons, $"Stairs {elementId}", warnings);
        if (clippedPolygons.Count == 0)
        {
            return false;
        }

        feature = CreateFeature(
            sourceElement: element,
            polygons: clippedPolygons,
            levelId: levelId,
            zoneInfo: _zoneCatalog.StairsDefault,
            sourceLabel: "stairs-mesh-fallback",
            viewName: viewName,
            warnings: warnings);

        string? toLevel = minZMeters.HasValue && maxZMeters.HasValue
            ? ResolveStairsToLevelFromHostSpanMeters(minZMeters.Value, maxZMeters.Value, levelId, warnings)
            : null;
        feature = WithDirection(feature, VerticalCirculation.Both, toLevel);
        return true;
    }

    internal VerticalCirculationVisibilityResult? ApplyStairOcclusionMask(
        Stairs stairs,
        VerticalCirculationVisibilityResult result,
        Geometry? stairOcclusionMask,
        ICollection<string> warnings)
    {
        return _stairVisibilityResolver.ApplyOcclusionMask(stairs, result, stairOcclusionMask, warnings);
    }

    /// <summary>
    /// True when <paramref name="element"/> is a non-parametric stair candidate (<see cref="DirectShape"/>
    /// in <c>OST_Stairs</c> or tagged as <c>"stairs"</c>, or a <see cref="FamilyInstance"/> such as
    /// <c>GenericModel</c> / <c>OST_Stairs</c> whose resolved unit category is <c>"stairs"</c>).
    /// </summary>
    internal static bool IsNonParametricStairElement(
        Element element,
        ZoneCatalog zoneCatalog,
        IReadOnlyDictionary<string, string>? familyCategoryOverrides)
    {
        if (element == null || element is Stairs || zoneCatalog == null)
        {
            return false;
        }

        if (element is DirectShape directShape)
        {
            if (directShape.Category?.Id.Value == (long)BuiltInCategory.OST_Stairs)
            {
                return true;
            }

            string? kind = ReadElementStringParameter(directShape, VerticalCirculation.GisKindParameterName)
                           ?? ReadElementStringParameter(directShape, GisSharedParameters.Category)
                           ?? ReadElementStringParameter(directShape, GisSharedParameters.GisCategory);
            return string.Equals(kind, "stairs", StringComparison.OrdinalIgnoreCase);
        }

        if (element is FamilyInstance familyInstance)
        {
            if (IsMovingCirculationFamilyInstance(familyInstance, zoneCatalog, familyCategoryOverrides) ||
                HasMovingCirculationAncestor(familyInstance, zoneCatalog, familyCategoryOverrides))
            {
                return false;
            }

            if (familyInstance.Category?.Id.Value == (long)BuiltInCategory.OST_Stairs)
            {
                return true;
            }

            string? gisKind = GetGisKind(familyInstance);
            if (string.Equals(gisKind, "stairs", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (TryGetStandardCategoryInfo(familyInstance, zoneCatalog, out ZoneInfo standardInfo))
            {
                return string.Equals(standardInfo.Category, "stairs", StringComparison.OrdinalIgnoreCase);
            }

            string familyName = GetFamilyName(familyInstance);
            if (familyCategoryOverrides != null &&
                familyCategoryOverrides.TryGetValue(familyName, out string? overrideCategory) &&
                !string.IsNullOrWhiteSpace(overrideCategory))
            {
                return string.Equals(overrideCategory.Trim(), "stairs", StringComparison.OrdinalIgnoreCase);
            }

            return zoneCatalog.TryGetFamilyInfo(familyName, out ZoneInfo catalogInfo) &&
                   string.Equals(catalogInfo.Category, "stairs", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static string? ReadElementStringParameter(Element element, string parameterName)
    {
        Parameter? parameter = GisStandardStateReader.FindSharedParameter(element, parameterName, allowNameFallback: true);
        string? value = parameter != null && parameter.StorageType == StorageType.String ? parameter.AsString() : null;
        return string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
    }

    private string? ResolveStairsToLevelFromHostSpanMeters(
        double minZMeters,
        double maxZMeters,
        string levelId,
        ICollection<string> warnings)
    {
        Document? hostDocument = _sourceDescriptor.ProjectionProjectLocation.Document;
        if (hostDocument == null)
        {
            return null;
        }

        Level? FindClosestHostLevel(double elevationMeters)
        {
            const double toleranceFeet = 0.45d / 0.3048d;
            double targetFeet = elevationMeters / 0.3048d;
            Level? best = null;
            double bestDiff = double.PositiveInfinity;
            foreach (Level candidate in new FilteredElementCollector(hostDocument).OfClass(typeof(Level)).Cast<Level>())
            {
                double diff = Math.Abs(candidate.ProjectElevation - targetFeet);
                if (diff <= toleranceFeet && diff < bestDiff)
                {
                    bestDiff = diff;
                    best = candidate;
                }
            }

            return best;
        }

        Level? bottomHost = FindClosestHostLevel(minZMeters);
        Level? topHost = FindClosestHostLevel(maxZMeters);
        string? bottomId = bottomHost != null ? _metadataProvider.GetReferencedLevelId(bottomHost, warnings)?.Trim() : null;
        string? topId = topHost != null ? _metadataProvider.GetReferencedLevelId(topHost, warnings)?.Trim() : null;
        return VerticalCirculation.ResolveToLevel(levelId, bottomId, topId);
    }

    public bool TryCreateFamilyUnit(
        FamilyInstance familyInstance,
        ViewPlan? view,
        string levelId,
        ICollection<string> warnings,
        out ExportPolygon? feature)
    {
        return TryCreateFamilyUnit(familyInstance, view, levelId, warnings, out feature, out _);
    }

    public bool TryCreateFamilyUnit(
        FamilyInstance familyInstance,
        ViewPlan? view,
        string levelId,
        ICollection<string> warnings,
        out ExportPolygon? feature,
        out string? resolvedCategory)
    {
        feature = null;
        resolvedCategory = null;
        if (familyInstance is null || RevitShowcaseElementFilter.IsShowcaseElement(familyInstance))
        {
            return false;
        }

        if (!TryResolveFamilyUnitZoneInfo(familyInstance, out string familyName, out ZoneInfo zoneInfo))
        {
            return false;
        }

        resolvedCategory = zoneInfo.Category;

        if (VerticalCirculation.IsMovingCirculation(zoneInfo.Category))
        {
            if (view?.GenLevel != null)
            {
                IReadOnlyList<KnownLevelElevation> knownLevels = RevitMeshStairCollector.CollectKnownLevels(view.Document);
                ResolvedRevitEscalatorTarget singleTarget = new(
                    familyInstance,
                    familyName,
                    zoneInfo.Category,
                    VerticalCirculation.NormalizeDirection(ReadStringParameter(familyInstance, VerticalCirculation.GisDirectionParameterName)),
                    disaggregatedFromParentId: null,
                    bankIndex: 0,
                    bankCount: 1);
                if (RevitEscalatorAdapter.TrySolveEnvelope(
                        singleTarget,
                        ProjectPoint,
                        GetTransformToHostDelegate(),
                        knownLevels,
                        EscalatorProfiles,
                        BuildEscalatorAnalysisOptions(),
                        warnings,
                        sourceCacheKey: 0L,
                        cache: null,
                        out EscalatorEnvelopeResult envelope))
                {
                    string hostLevelKey = RevitMeshStairCollector.FormatLevelId(view.GenLevel.Id.Value);
                    EscalatorFloorProjection? floorProjection = envelope.FindProjectionForLevel(
                        hostLevelKey,
                        view.GenLevel.ProjectElevation * FeetToMeters);
                    if (floorProjection == null)
                    {
                        // Express-atrium intermediate skipped floor: emit 0 units.
                        return false;
                    }

                    return TryCreateEscalatorUnitFromProjection(
                        singleTarget,
                        floorProjection,
                        levelId,
                        view.Document,
                        view.Name,
                        warnings,
                        out feature,
                        out _,
                        envelope);
                }
            }

            if (TryResolveEscalatorVisibility(
                    familyInstance,
                    view,
                    warnings,
                    out VerticalCirculationVisibilityResult visibility) &&
                TryCreateEscalatorUnit(
                    familyInstance,
                    visibility.VisiblePolygons,
                    levelId,
                    view?.Name,
                    warnings,
                    out feature,
                    view))
            {
                return true;
            }

            return false;
        }

        long elementId = familyInstance.Id.Value;
        if (!TryExtractFamilyUnitPolygons(familyInstance, view, out List<Polygon2D> polygons))
        {
            warnings.Add($"Family instance {elementId} ({familyName}) geometry could not be extracted.");
            return false;
        }

        polygons = ClipPolygonsToSectionBox(polygons, $"Family instance {elementId}", warnings);
        if (polygons.Count == 0)
        {
            return false;
        }

        feature = CreateFeature(
            sourceElement: familyInstance,
            polygons: polygons,
            levelId: levelId,
            zoneInfo: zoneInfo,
            sourceLabel: familyName,
            viewName: view?.Name,
            warnings: warnings);
        if (string.Equals(zoneInfo.Category, VerticalCirculation.ElevatorCategory, StringComparison.OrdinalIgnoreCase))
        {
            feature = WithAttribute(feature, VerticalCirculation.LevelsServedAttributeName, ResolveLevelsServed(familyInstance, warnings));
        }

        return true;
    }

    public bool TryCreateColumnUnit(
        FamilyInstance column,
        ViewPlan? view,
        string levelId,
        ICollection<string> warnings,
        out ExportPolygon? feature)
    {
        feature = null;
        if (column is null || RevitShowcaseElementFilter.IsShowcaseElement(column))
        {
            return false;
        }

        long elementId = column.Id.Value;
        if (!TryExtractFamilyUnitPolygons(column, view, out List<Polygon2D> polygons))
        {
            warnings.Add($"Column {elementId} geometry could not be extracted.");
            return false;
        }

        polygons = ClipPolygonsToSectionBox(polygons, $"Column {elementId}", warnings);
        if (polygons.Count == 0)
        {
            return false;
        }

        if (!_zoneCatalog.TryGetCategoryInfo("column", out ZoneInfo zoneInfo))
        {
            zoneInfo = new ZoneInfo("column", "BDBDBD", null);
        }

        feature = CreateFeature(
            sourceElement: column,
            polygons: polygons,
            levelId: levelId,
            zoneInfo: zoneInfo,
            sourceLabel: "column",
            viewName: view?.Name,
            warnings: warnings);
        return true;
    }

    internal bool TryResolveFamilyUnitZoneInfo(
        FamilyInstance familyInstance,
        out string familyName,
        out ZoneInfo zoneInfo)
    {
        familyName = GetFamilyName(familyInstance);
        if (VerticalCirculation.TryMapGisKind(GetGisKind(familyInstance), out string gisCategory) &&
            _zoneCatalog.TryGetCategoryInfo(gisCategory, out zoneInfo))
        {
            return true;
        }

        if (TryResolveStandardFamilyZoneInfo(familyInstance, out zoneInfo))
        {
            return true;
        }

        return TryResolveFamilyZoneInfo(familyName, out zoneInfo);
    }

    /// <summary>
    /// The family's own <c>category</c>, then its type's <c>gis_category</c>, with the type's
    /// <c>gis_restriction</c>. They come after <c>gis_kind</c> and before the per-PC override and the
    /// family name catalog, as for floors. A value that is not a known unit category is ignored.
    /// </summary>
    private bool TryResolveStandardFamilyZoneInfo(FamilyInstance familyInstance, out ZoneInfo zoneInfo)
    {
        if (!TryGetStandardCategoryInfo(familyInstance, _zoneCatalog, out ZoneInfo known))
        {
            zoneInfo = null!;
            return false;
        }

        string? restriction = ReadTypeStringParameter(familyInstance, GisSharedParameters.GisRestriction);
        zoneInfo = new ZoneInfo(known.Category, known.FillColor, restriction ?? known.Restriction).Normalized();
        return true;
    }

    /// <summary>
    /// The catalog entry of the unit category the family sets through its own <c>category</c> or its
    /// type's <c>gis_category</c>, the first that is a known unit category. Validation counts with it too.
    /// </summary>
    public static bool TryGetStandardCategoryInfo(FamilyInstance familyInstance, ZoneCatalog zoneCatalog, out ZoneInfo zoneInfo)
    {
        foreach (string? candidate in new[]
                 {
                     ReadInstanceStringParameter(familyInstance, GisSharedParameters.Category),
                     ReadTypeStringParameter(familyInstance, GisSharedParameters.GisCategory),
                 })
        {
            if (candidate != null &&
                !string.Equals(candidate, "unspecified", StringComparison.OrdinalIgnoreCase) &&
                zoneCatalog.TryGetCategoryInfo(candidate, out zoneInfo))
            {
                return true;
            }
        }

        zoneInfo = null!;
        return false;
    }

    /// <summary>
    /// Whether the family sets a unit category through the standard parameters (its own
    /// <c>category</c> or its type's <c>gis_category</c>), so the export collects it as a family unit.
    /// </summary>
    public static bool HasStandardCategory(FamilyInstance familyInstance)
    {
        return ReadInstanceStringParameter(familyInstance, GisSharedParameters.Category) != null ||
               ReadTypeStringParameter(familyInstance, GisSharedParameters.GisCategory) != null;
    }

    /// <summary>
    /// True when <paramref name="familyInstance"/> resolves to a moving-circulation category
    /// (escalator or moving walkway) via <c>gis_kind</c>, standard parameters, overrides, or catalog.
    /// </summary>
    internal static bool IsMovingCirculationFamilyInstance(
        FamilyInstance familyInstance,
        ZoneCatalog zoneCatalog,
        IReadOnlyDictionary<string, string>? familyCategoryOverrides)
    {
        if (familyInstance == null || zoneCatalog == null)
        {
            return false;
        }

        if (VerticalCirculation.TryMapGisKind(GetGisKind(familyInstance), out string gisCategory))
        {
            return VerticalCirculation.IsMovingCirculation(gisCategory);
        }

        if (TryGetStandardCategoryInfo(familyInstance, zoneCatalog, out ZoneInfo standardInfo))
        {
            return VerticalCirculation.IsMovingCirculation(standardInfo.Category);
        }

        string familyName = GetFamilyName(familyInstance);
        if (familyCategoryOverrides != null &&
            familyCategoryOverrides.TryGetValue(familyName, out string? overrideCategory) &&
            !string.IsNullOrWhiteSpace(overrideCategory))
        {
            return VerticalCirculation.IsMovingCirculation(overrideCategory);
        }

        return zoneCatalog.TryGetFamilyInfo(familyName, out ZoneInfo catalogInfo) &&
               VerticalCirculation.IsMovingCirculation(catalogInfo.Category);
    }

    private static string? ReadInstanceStringParameter(FamilyInstance familyInstance, string parameterName)
    {
        Parameter? parameter = GisStandardStateReader.FindSharedParameter(familyInstance, parameterName, allowNameFallback: true);
        string? value = parameter != null && parameter.StorageType == StorageType.String ? parameter.AsString() : null;
        return string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
    }

    private static string? ReadTypeStringParameter(FamilyInstance familyInstance, string parameterName)
    {
        Parameter? parameter = GisStandardStateReader.FindSharedParameter(familyInstance?.Symbol, parameterName, allowNameFallback: true);
        string? value = parameter != null && parameter.StorageType == StorageType.String ? parameter.AsString() : null;
        return string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
    }

    internal bool TryCreateEscalatorUnitFromProjection(
        ResolvedRevitEscalatorTarget target,
        EscalatorFloorProjection projection,
        string levelId,
        Document hostDocument,
        string? viewName,
        ICollection<string> warnings,
        out ExportPolygon? feature,
        out VerticalCirculationVisibilityResult? visibility,
        EscalatorEnvelopeResult? envelope = null)
    {
        feature = null;
        visibility = null;
        if (target == null || projection == null)
        {
            return false;
        }

        Polygon2D? footprint = RevitEscalatorAdapter.ToPolygon2D(projection.Footprint);
        if (footprint == null)
        {
            return false;
        }

        IReadOnlyList<Polygon2D> effectivePolygons = ClipPolygonsToSectionBox(
            new[] { footprint },
            $"Escalator {target.Instance.Id.Value}",
            warnings);
        if (effectivePolygons.Count == 0)
        {
            return false;
        }

        if (!TryCreateVerticalCirculationGeometry(effectivePolygons, out Geometry geometry, out double area))
        {
            return false;
        }

        ZoneInfo zoneInfo = ResolveMovingCirculationZoneInfo(target);
        string? toLevel = ResolveToLevelFromKnownHostLevelId(projection.ToLevelId, hostDocument, warnings);
        string? direction = projection.Direction ?? target.EffectiveDirection ??
            VerticalCirculation.NormalizeDirection(ReadStringParameter(target.Instance, VerticalCirculation.GisDirectionParameterName));

        feature = CreateFeatureWithParentFallback(
            sourceElement: target.Instance,
            parentElement: target.ParentInstance,
            polygons: effectivePolygons,
            levelId: levelId,
            zoneInfo: zoneInfo,
            sourceLabel: target.FamilyName,
            viewName: viewName,
            warnings: warnings);
        feature = WithDirection(feature, direction, projection.IsSingleFloorMovingWalkway ? null : toLevel);

        VerticalCirculationExportAttributes? exportAttrs = null;
        if (envelope != null)
        {
            string? groupKey = feature.Attributes.TryGetValue(RevitKey.AttributeName, out object? rawKey)
                ? rawKey?.ToString()
                : null;
            exportAttrs = VerticalCirculationExportAttributes.FromEscalatorProjection(envelope, projection, groupKey);
            Dictionary<string, object?> attrsWithVc = new(StringComparer.Ordinal);
            foreach (KeyValuePair<string, object?> kvp in feature.Attributes)
            {
                attrsWithVc[kvp.Key] = kvp.Value;
            }

            exportAttrs.ApplyTo(attrsWithVc);
            feature = new ExportPolygon(feature.Polygons, attrsWithVc);
        }

        visibility = new VerticalCirculationVisibilityResult(
            effectivePolygons,
            VerticalCirculationVisibilitySourceKind.EscalatorEnvelope,
            area,
            evidenceCount: 0,
            coveredEvidenceCount: 0,
            evidenceCoverageRatio: 0d,
            candidateCount: 1,
            maskApplied: false,
            warning: null,
            geometry,
            VerticalCirculationVisibilityEvidence.Empty,
            overCoverageArea: 0d,
            exportFeature: feature,
            stairProjection: null,
            escalatorProjection: projection,
            stairSpec: null,
            escalatorEnvelope: envelope,
            exportAttributes: exportAttrs);
        return true;
    }

    internal Geometry? TryBuildClippedSoffitGeometry(
        VerticalPolygon2D? lowHeadroomSoffit,
        long elementId,
        ICollection<string> warnings)
    {
        Polygon2D? poly = RevitEscalatorAdapter.ToPolygon2D(lowHeadroomSoffit);
        if (poly == null)
        {
            return null;
        }

        List<Polygon2D> clipped = ClipPolygonsToSectionBox(
            new[] { poly },
            $"Escalator {elementId} open-soffit",
            warnings);
        if (clipped.Count == 0)
        {
            return null;
        }

        return TryCreateVerticalCirculationGeometry(clipped, out Geometry geom, out _)
            ? geom
            : null;
    }

    internal ZoneInfo ResolveMovingCirculationZoneInfo(ResolvedRevitEscalatorTarget target)
    {
        if (TryResolveFamilyUnitZoneInfo(target.Instance, out _, out ZoneInfo direct) &&
            VerticalCirculation.IsMovingCirculation(direct.Category))
        {
            // Preserve parent restriction when subcomponent has none.
            if (string.IsNullOrWhiteSpace(direct.Restriction) &&
                target.ParentInstance != null &&
                TryResolveFamilyUnitZoneInfo(target.ParentInstance, out _, out ZoneInfo parentForRestriction) &&
                !string.IsNullOrWhiteSpace(parentForRestriction.Restriction))
            {
                return new ZoneInfo(direct.Category, direct.FillColor, parentForRestriction.Restriction);
            }

            return direct;
        }

        if (target.ParentInstance != null &&
            TryResolveFamilyUnitZoneInfo(target.ParentInstance, out _, out ZoneInfo parentZone) &&
            VerticalCirculation.IsMovingCirculation(parentZone.Category))
        {
            return string.Equals(parentZone.Category, target.Category, StringComparison.OrdinalIgnoreCase)
                ? parentZone
                : new ZoneInfo(target.Category, parentZone.FillColor, parentZone.Restriction);
        }

        ZoneInfo catalogFallback = _zoneCatalog.GetZoneInfoOrDefault(target.Category);
        return VerticalCirculation.IsMovingCirculation(catalogFallback.Category)
            ? catalogFallback
            : new ZoneInfo(target.Category, catalogFallback.FillColor, catalogFallback.Restriction);
    }

    private ExportPolygon CreateFeatureWithParentFallback(
        Element sourceElement,
        Element? parentElement,
        IReadOnlyList<Polygon2D> polygons,
        string levelId,
        ZoneInfo zoneInfo,
        string? sourceLabel,
        string? viewName,
        ICollection<string> warnings)
    {
        ExportElementMetadata metadata = _metadataProvider.GetElementMetadata(sourceElement, warnings);
        string? name = _metadataProvider.GetOptionalStringParameter(sourceElement, SharedParameterManager.ImdfNameParameterName);
        if (string.IsNullOrWhiteSpace(name) && parentElement != null)
        {
            name = _metadataProvider.GetOptionalStringParameter(parentElement, SharedParameterManager.ImdfNameParameterName);
        }

        string? altName = _metadataProvider.GetOptionalStringParameter(sourceElement, SharedParameterManager.ImdfAltNameParameterName);
        if (string.IsNullOrWhiteSpace(altName) && parentElement != null)
        {
            altName = _metadataProvider.GetOptionalStringParameter(parentElement, SharedParameterManager.ImdfAltNameParameterName);
        }

        return CreateFeature(
            metadata.ExportId,
            polygons,
            levelId,
            zoneInfo,
            name,
            altName,
            sourceElement,
            sourceElement.Id.Value,
            metadata,
            null,
            sourceLabel,
            viewName,
            warnings);
    }

    private static bool HasMovingCirculationAncestor(
        FamilyInstance instance,
        ZoneCatalog zoneCatalog,
        IReadOnlyDictionary<string, string>? familyCategoryOverrides)
    {
        Element? current = instance.SuperComponent;
        HashSet<long> visited = new() { instance.Id.Value };
        int depth = 0;
        while (current is FamilyInstance parent && depth < 8 && visited.Add(parent.Id.Value))
        {
            if (IsMovingCirculationFamilyInstance(parent, zoneCatalog, familyCategoryOverrides))
            {
                return true;
            }

            current = parent.SuperComponent;
            depth++;
        }

        return false;
    }

    private string? ResolveToLevelFromKnownHostLevelId(
        string? knownLevelId,
        Document? hostDocument,
        ICollection<string> warnings)
    {
        if (hostDocument == null ||
            !RevitEscalatorAdapter.TryParseKnownHostLevelId(knownLevelId, out long hostLevelElementId))
        {
            return null;
        }

        if (hostDocument.GetElement(new ElementId(hostLevelElementId)) is not Level hostLevel)
        {
            return null;
        }

        string? exportId = _metadataProvider.GetReferencedLevelId(hostLevel, warnings)?.Trim();
        return string.IsNullOrWhiteSpace(exportId) ? null : exportId;
    }

    internal bool TryCreateEscalatorUnit(
        FamilyInstance escalator,
        IReadOnlyList<Polygon2D> polygons,
        string levelId,
        string? viewName,
        ICollection<string> warnings,
        out ExportPolygon? feature,
        ViewPlan? view = null,
        double? linkZOffset = null,
        ZoneInfo? zoneInfoOverride = null,
        string? directionOverride = null,
        FamilyInstance? parentInstance = null)
    {
        feature = null;
        if (escalator is null || polygons == null || polygons.Count == 0)
        {
            return false;
        }

        string familyName;
        ZoneInfo zoneInfo;
        if (zoneInfoOverride != null && VerticalCirculation.IsMovingCirculation(zoneInfoOverride.Category))
        {
            familyName = GetFamilyName(escalator);
            zoneInfo = zoneInfoOverride;
        }
        else if (!TryResolveFamilyUnitZoneInfo(escalator, out familyName, out zoneInfo) ||
                 !VerticalCirculation.IsMovingCirculation(zoneInfo.Category))
        {
            return false;
        }

        bool isEscalator = string.Equals(zoneInfo.Category, VerticalCirculation.EscalatorCategory, StringComparison.OrdinalIgnoreCase);
        if (isEscalator && view?.GenLevel != null && !IsEscalatorServedByViewLevel(escalator, view.GenLevel, linkZOffset))
        {
            return false;
        }

        IReadOnlyList<Polygon2D> effectivePolygons = polygons;
        if (!isEscalator || view?.GenLevel == null)
        {
            // Moving walkways (single floor), or calls without a level context: one plain rectangle.
            Polygon2D? rect = TryCreateEscalatorBoundingRectangle(polygons);
            if (rect != null)
            {
                effectivePolygons = new List<Polygon2D> { rect };
            }
        }
        else
        {
            // Run the escalator floor-split rule FIRST regardless of CurrentGeometryView != null
            // so 3D section-box mode does not duplicate full escalator rectangles on both floors.
            // Fall back to the bounding rectangle only if half-rectangle extraction fails.
            // ProjectElevation is in model coordinates like the escalator geometry; Elevation can carry
            // the shared-coordinate offset when the level uses the Shared elevation base.
            double viewLevelElevation = view.GenLevel.ProjectElevation - (linkZOffset ?? 0d);
            Polygon2D? simplified = TryCreateEscalatorHalfRectangle(escalator, polygons, viewLevelElevation);
            if (simplified != null)
            {
                effectivePolygons = new List<Polygon2D> { simplified };
            }
            else
            {
                Polygon2D? rect = TryCreateEscalatorBoundingRectangle(polygons);
                if (rect != null)
                {
                    effectivePolygons = new List<Polygon2D> { rect };
                }
            }
        }

        effectivePolygons = ClipPolygonsToSectionBox(effectivePolygons, $"Escalator {escalator.Id.Value}", warnings);
        if (effectivePolygons.Count == 0)
        {
            return false;
        }

        feature = CreateFeatureWithParentFallback(
            sourceElement: escalator,
            parentElement: parentInstance,
            polygons: effectivePolygons,
            levelId: levelId,
            zoneInfo: zoneInfo,
            sourceLabel: familyName,
            viewName: viewName,
            warnings: warnings);
        string? effectiveDirection = VerticalCirculation.NormalizeDirection(directionOverride) ??
            VerticalCirculation.NormalizeDirection(ReadStringParameter(escalator, VerticalCirculation.GisDirectionParameterName));
        feature = WithDirection(
            feature,
            effectiveDirection,
            isEscalator ? ResolveEscalatorToLevel(escalator, levelId, warnings) : null);
        return true;
    }

    private static ExportPolygon WithAttribute(ExportPolygon feature, string name, string? value)
    {
        Dictionary<string, object?> attributes = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> entry in feature.Attributes)
        {
            attributes[entry.Key] = entry.Value;
        }

        attributes[name] = value;
        return new ExportPolygon(feature.Polygons, attributes);
    }

    /// <summary>
    /// The elevator's stops as a comma-separated list of level ids: gis_levels_served on the type of
    /// any object in its shaft, else the levels the shaft's objects stand on or span. Null, with a
    /// warning, when neither gives two.
    /// </summary>
    private string? ResolveLevelsServed(FamilyInstance elevator, ICollection<string> warnings)
    {
        IReadOnlyList<ElevatorStop> levels = _elevatorStops ??= CollectElevatorStops(warnings);
        IReadOnlyDictionary<long, IReadOnlyList<ElevatorCar>> shafts = _elevatorShafts ??= CollectElevatorShafts();
        if (!shafts.TryGetValue(elevator.Id.Value, out IReadOnlyList<ElevatorCar>? shaft))
        {
            shaft = ToElevatorCar(elevator) is { } car ? new[] { car } : Array.Empty<ElevatorCar>();
        }

        List<FamilyInstance> objects = new() { elevator };
        objects.AddRange(shaft
            .Where(car => car.Id != elevator.Id.Value)
            .OrderBy(car => car.Bottom)
            .Select(car => _document.GetElement(new ElementId(car.Id)) as FamilyInstance)
            .Where(other => other != null)!);

        // An instance value on any object of the shaft wins over a type value: one type often serves every shaft.
        string? levelsServed =
            objects.Select(other => Trimmed(other.LookupParameter(GisSharedParameters.GisLevelsServed)?.AsString())).FirstOrDefault(value => value != null) ??
            objects.Select(other => Trimmed(other.Symbol?.LookupParameter(GisSharedParameters.GisLevelsServed)?.AsString())).FirstOrDefault(value => value != null);
        List<string> unknown = new();
        List<string> ambiguous = new();
        IReadOnlyList<string> stops = VerticalCirculation.ResolveLevelsServed(levels, shaft, levelsServed, unknown, ambiguous);
        long shaftId = shaft.Count == 0 ? elevator.Id.Value : shaft.Min(car => car.Id);
        string label = $"Elevator {shaftId} ({GetFamilyName(elevator)})";
        if (unknown.Count > 0 && _reportedLevelsServed.Add(levelsServed!))
        {
            warnings.Add($"gis_levels_served '{levelsServed}' (first on {label}) names {string.Join(", ", unknown)}, which match no level name or short_name in this export.");
        }

        if (ambiguous.Count > 0 && _reportedAmbiguousLevelsServed.Add(levelsServed!))
        {
            warnings.Add($"gis_levels_served '{levelsServed}' (first on {label}) names {string.Join(", ", ambiguous)}, which ambiguously match multiple levels in this export; skipped.");
        }

        if (stops.Count == 0)
        {
            if (levelsServed == null && _reportedLoneShafts.Add(shaftId))
            {
                warnings.Add($"{label} has no elevator object in the same plan spot on another exported level, so levels_served is empty. Set gis_levels_served on it.");
            }

            return null;
        }

        return string.Join(",", stops);
    }

    /// <summary>Every elevator object in the model, grouped into shafts by plan position, read once per extractor.</summary>
    private IReadOnlyDictionary<long, IReadOnlyList<ElevatorCar>> CollectElevatorShafts()
    {
        List<ElevatorCar> cars = new();
        foreach (FamilyInstance instance in new FilteredElementCollector(_document).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>())
        {
            if (TryResolveFamilyUnitZoneInfo(instance, out _, out ZoneInfo zoneInfo) &&
                string.Equals(zoneInfo.Category, VerticalCirculation.ElevatorCategory, StringComparison.OrdinalIgnoreCase) &&
                ToElevatorCar(instance) is { } car)
            {
                cars.Add(car);
            }
        }

        Dictionary<long, IReadOnlyList<ElevatorCar>> byCar = new();
        foreach (IReadOnlyList<ElevatorCar> shaft in VerticalCirculation.GroupShafts(cars))
        {
            foreach (ElevatorCar car in shaft)
            {
                byCar[car.Id] = shaft;
            }
        }

        return byCar;
    }

    private static ElevatorCar? ToElevatorCar(FamilyInstance elevator)
    {
        BoundingBoxXYZ? box = elevator.get_BoundingBox(null);
        return box == null
            ? null
            : new ElevatorCar(
                elevator.Id.Value,
                box.Min.X * FeetToMeters,
                box.Min.Y * FeetToMeters,
                box.Max.X * FeetToMeters,
                box.Max.Y * FeetToMeters,
                box.Min.Z * FeetToMeters,
                box.Max.Z * FeetToMeters);
    }

    /// <summary>
    /// The levels this export writes, by element id. Elevators stop only at these, so a level with a
    /// level_id but no exported view (a transfer level) never appears in levels_served. Null: every
    /// level with a level_id.
    /// </summary>
    public ISet<long>? ExportedLevelIds { get; set; }

    /// <summary>The exported levels with an export id, read once per extractor: every elevator asks for them.</summary>
    private IReadOnlyList<ElevatorStop> CollectElevatorStops(ICollection<string> warnings)
    {
        List<ElevatorStop> levels = new();
        foreach (Level level in new FilteredElementCollector(_document).OfClass(typeof(Level)).Cast<Level>())
        {
            if (ExportedLevelIds != null && !ExportedLevelIds.Contains(level.Id.Value))
            {
                continue;
            }

            string? exportId = ReadLevelExportId(level, warnings, out _);
            if (exportId != null)
            {
                levels.Add(new ElevatorStop(
                    exportId,
                    level.Name,
                    level.LookupParameter(GisSharedParameters.ShortName)?.AsString(),
                    level.ProjectElevation * FeetToMeters));
            }
        }

        return levels;
    }

    private static void AddOnce(ICollection<string> warnings, string message)
    {
        if (!warnings.Contains(message))
        {
            warnings.Add(message);
        }
    }

    private static ExportPolygon WithDirection(ExportPolygon feature, string? direction, string? toLevel)
    {
        Dictionary<string, object?> attributes = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> entry in feature.Attributes)
        {
            attributes[entry.Key] = entry.Value;
        }

        attributes[VerticalCirculation.DirectionAttributeName] = direction;
        attributes[VerticalCirculation.ToLevelAttributeName] = toLevel;
        return new ExportPolygon(feature.Polygons, attributes);
    }

    /// <summary>
    /// The escalator's other floor. The bottom is the level matching its physical lower landing
    /// (accounting for vertical placement offset); the top is the next level up nearest the top
    /// of its geometry, which sits under the upper floor's slab.
    /// </summary>
    private string? ResolveEscalatorToLevel(FamilyInstance escalator, string levelId, ICollection<string> warnings)
    {
        List<(Point2D Projected, double Z)> vertices = CollectEscalator3DVertices(escalator);
        if (vertices.Count == 0)
        {
            return null;
        }

        double minZFeet = vertices.Min(vertex => vertex.Z);
        double maxZFeet = vertices.Max(vertex => vertex.Z);
        double? bottomFeet = TryResolveEscalatorLowerLandingFeet(escalator, minZFeet, maxZFeet);

        List<Level> levels = new FilteredElementCollector(_document).OfClass(typeof(Level)).Cast<Level>().ToList();
        Level? bottomLevel = bottomFeet.HasValue
            ? FindNearestLevelWithinTolerance(levels, bottomFeet.Value, VerticalSpanFilter.EscalatorLandingToleranceMeters / FeetToMeters)
            : null;
        if (bottomLevel == null)
        {
            bottomLevel = ResolveEscalatorReferenceLevel(escalator);
        }

        if (bottomLevel == null)
        {
            return null;
        }

        double effectiveBottomFeet = bottomFeet ?? bottomLevel.ProjectElevation;
        Level? topLevel = VerticalCirculation.EscalatorTopLevel(
            effectiveBottomFeet,
            maxZFeet,
            levels,
            level => level.ProjectElevation);

        return VerticalCirculation.ResolveToLevel(
            levelId,
            GetLevelExportId(bottomLevel.Id, warnings),
            GetLevelExportId(topLevel?.Id, warnings));
    }

    private bool IsEscalatorServedByViewLevel(FamilyInstance escalator, Level viewLevel, double? linkZOffset)
    {
        double viewLevelElevationFeet = viewLevel.ProjectElevation - (linkZOffset ?? 0d);
        double? bottomElevationMeters = null;
        double? topElevationMeters = null;
        double? geometryMaxMeters = null;

        List<(Point2D Projected, double Z)> vertices = CollectEscalator3DVertices(escalator);
        double? minZFeet = null;
        double? maxZFeet = null;
        if (vertices.Count > 0)
        {
            minZFeet = vertices.Min(vertex => vertex.Z);
            maxZFeet = vertices.Max(vertex => vertex.Z);
        }
        else if (TryGetElementZSpanFeet(escalator, out double boxMinFeet, out double boxMaxFeet))
        {
            minZFeet = boxMinFeet;
            maxZFeet = boxMaxFeet;
        }

        double? bottomFeet = TryResolveEscalatorLowerLandingFeet(escalator, minZFeet, maxZFeet);
        if (bottomFeet.HasValue)
        {
            bottomElevationMeters = bottomFeet.Value * FeetToMeters;
            if (maxZFeet.HasValue)
            {
                geometryMaxMeters = maxZFeet.Value * FeetToMeters;
                Level? topLevel = VerticalCirculation.EscalatorTopLevel(
                    bottomFeet.Value,
                    maxZFeet.Value,
                    new FilteredElementCollector(_document).OfClass(typeof(Level)).Cast<Level>(),
                    level => level.ProjectElevation);
                if (topLevel != null)
                {
                    topElevationMeters = topLevel.ProjectElevation * FeetToMeters;
                }
            }
        }

        return VerticalSpanFilter.IsEscalatorServedLevel(
            viewLevelElevationFeet * FeetToMeters,
            bottomElevationMeters,
            topElevationMeters,
            geometryMaxMeters);
    }

    /// <summary>
    /// Resolves an escalator's physical lower-landing elevation in source-document feet, accounting
    /// for <see cref="Element.LevelId"/>, <see cref="BuiltInParameter.FAMILY_LEVEL_PARAM"/>,
    /// <see cref="BuiltInParameter.INSTANCE_SCHEDULE_ONLY_LEVEL_PARAM"/>, vertical placement
    /// offsets, and placement origin when the reference level is stale.
    /// </summary>
    internal static double? TryResolveEscalatorLowerLandingFeet(
        FamilyInstance escalator,
        double? geometryMinZFeet = null,
        double? geometryMaxZFeet = null)
    {
        if (escalator == null)
        {
            return null;
        }

        Level? referenceLevel = ResolveEscalatorReferenceLevel(escalator);
        double? referenceLevelMeters = referenceLevel != null ? referenceLevel.ProjectElevation * FeetToMeters : (double?)null;
        double? offsetFeet = TryReadPlacementOffsetFeet(escalator);
        double? offsetMeters = offsetFeet.HasValue ? offsetFeet.Value * FeetToMeters : (double?)null;
        double? originFeet = TryReadPlacementOriginZFeet(escalator);
        double? originMeters = originFeet.HasValue ? originFeet.Value * FeetToMeters : (double?)null;
        double? minMeters = geometryMinZFeet.HasValue ? geometryMinZFeet.Value * FeetToMeters : (double?)null;
        double? maxMeters = geometryMaxZFeet.HasValue ? geometryMaxZFeet.Value * FeetToMeters : (double?)null;

        double? resolvedMeters = VerticalSpanFilter.ResolveEscalatorLowerLandingElevation(
            referenceLevelMeters,
            offsetMeters,
            originMeters,
            minMeters,
            maxMeters);
        return resolvedMeters.HasValue ? resolvedMeters.Value / FeetToMeters : (double?)null;
    }

    private static Level? ResolveEscalatorReferenceLevel(FamilyInstance escalator)
    {
        try
        {
            Document doc = escalator.Document;
            if (escalator.LevelId != ElementId.InvalidElementId &&
                doc.GetElement(escalator.LevelId) is Level directLevel)
            {
                return directLevel;
            }

            ElementId? familyLevelId = escalator.get_Parameter(BuiltInParameter.FAMILY_LEVEL_PARAM)?.AsElementId();
            if (familyLevelId != null &&
                familyLevelId != ElementId.InvalidElementId &&
                doc.GetElement(familyLevelId) is Level familyLevel)
            {
                return familyLevel;
            }

            ElementId? scheduleLevelId = escalator.get_Parameter(BuiltInParameter.INSTANCE_SCHEDULE_ONLY_LEVEL_PARAM)?.AsElementId();
            if (scheduleLevelId != null &&
                scheduleLevelId != ElementId.InvalidElementId &&
                doc.GetElement(scheduleLevelId) is Level scheduleLevel)
            {
                return scheduleLevel;
            }
        }
        catch (Exception)
        {
        }

        return null;
    }

    private static double? TryReadPlacementOffsetFeet(FamilyInstance escalator)
    {
        // Prefer relative level-offset parameters first; INSTANCE_ELEVATION_PARAM can carry absolute
        // elevation above datum on some hosted families and double-count Level.ProjectElevation.
        BuiltInParameter[] offsetParams =
        {
            BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM,
            BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM,
            BuiltInParameter.INSTANCE_ELEVATION_PARAM,
        };

        for (int i = 0; i < offsetParams.Length; i++)
        {
            try
            {
                Parameter? parameter = escalator.get_Parameter(offsetParams[i]);
                if (parameter != null && parameter.HasValue && parameter.StorageType == StorageType.Double)
                {
                    return parameter.AsDouble();
                }
            }
            catch (Exception)
            {
            }
        }

        return null;
    }

    private static double? TryReadPlacementOriginZFeet(FamilyInstance escalator)
    {
        try
        {
            if (escalator.Location is LocationPoint locationPoint && locationPoint.Point != null)
            {
                return locationPoint.Point.Z;
            }
        }
        catch (Exception)
        {
        }

        try
        {
            Transform? transform = escalator.GetTransform();
            if (transform?.Origin != null)
            {
                return transform.Origin.Z;
            }
        }
        catch (Exception)
        {
        }

        return null;
    }

    private static Level? FindNearestLevelWithinTolerance(
        IReadOnlyList<Level> levels,
        double targetElevationFeet,
        double toleranceFeet)
    {
        Level? best = null;
        double bestDelta = double.MaxValue;
        for (int i = 0; i < levels.Count; i++)
        {
            Level level = levels[i];
            double delta = Math.Abs(level.ProjectElevation - targetElevationFeet);
            if (delta <= toleranceFeet && delta < bestDelta)
            {
                bestDelta = delta;
                best = level;
            }
        }

        return best;
    }

    private static bool TryGetElementZSpanFeet(Element element, out double minZFeet, out double maxZFeet)
    {
        minZFeet = 0d;
        maxZFeet = 0d;
        try
        {
            BoundingBoxXYZ? box = element.get_BoundingBox(null);
            if (box == null)
            {
                return false;
            }

            Transform t = box.Transform ?? Transform.Identity;
            double minZ = double.MaxValue;
            double maxZ = double.MinValue;
            for (int i = 0; i < 8; i++)
            {
                XYZ corner = t.OfPoint(new XYZ(
                    (i & 1) != 0 ? box.Max.X : box.Min.X,
                    (i & 2) != 0 ? box.Max.Y : box.Min.Y,
                    (i & 4) != 0 ? box.Max.Z : box.Min.Z));
                if (corner.Z < minZ) minZ = corner.Z;
                if (corner.Z > maxZ) maxZ = corner.Z;
            }

            if (maxZ < minZ)
            {
                return false;
            }

            minZFeet = minZ;
            maxZFeet = maxZ;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private string? ResolveStairsToLevel(Stairs stairs, string levelId, ICollection<string> warnings)
    {
        return VerticalCirculation.ResolveToLevel(
            levelId,
            GetLevelExportId(GetStairsBaseLevelId(stairs), warnings),
            GetLevelExportId(GetStairsTopLevelId(stairs), warnings));
    }

    private string? GetLevelExportId(ElementId? levelId, ICollection<string> warnings)
    {
        if (levelId == null || levelId == ElementId.InvalidElementId || _document.GetElement(levelId) is not Level level)
        {
            return null;
        }

        string? exportId = ReadLevelExportId(level, warnings, out Level? exportedLevel);
        if (exportId == null && exportedLevel != null)
        {
            AddOnce(warnings, $"Level '{exportedLevel.Name}' is not in this export, so stairs and escalators that end on it have an empty to_level.");
        }

        return exportId;
    }

    /// <summary>The export id of <paramref name="level"/>, or of the host level at its elevation for a link; null when that level is not in this export.</summary>
    private string? ReadLevelExportId(Level level, ICollection<string> warnings, out Level? exportedLevel)
    {
        // Features from a link carry the host view's level id, so a linked stair's or escalator's
        // ends must name the host levels at the same elevation. This also keeps the export from
        // trying to give the linked document's levels ids of their own.
        exportedLevel = _sourceDescriptor.IsLinkedSource ? FindHostLevelAtElevationOf(level) : level;
        if (exportedLevel == null)
        {
            return null;
        }

        // Read only. A level gets its id in the export's id transaction, which covers the levels
        // of the exported views; this runs after it, with no transaction open, so asking for the
        // id to be created here made Revit refuse the write and failed the whole export. A level
        // without an id is not in this export, so the far end has no level to name.
        string? exportId = _metadataProvider.GetReferencedLevelId(exportedLevel, warnings);
        return string.IsNullOrWhiteSpace(exportId) ? null : exportId!.Trim();
    }

    private const double HostLevelToleranceFeet = 0.1d;

    private Level? FindHostLevelAtElevationOf(Level linkedLevel)
    {
        Document? hostDocument = _sourceDescriptor.ProjectionProjectLocation.Document;
        if (hostDocument == null)
        {
            return null;
        }

        double hostElevation = _sourceDescriptor.TransformToHost.OfPoint(new XYZ(0d, 0d, linkedLevel.ProjectElevation)).Z;
        return new FilteredElementCollector(hostDocument)
            .OfClass(typeof(Level))
            .Cast<Level>()
            .Where(level => Math.Abs(level.ProjectElevation - hostElevation) <= HostLevelToleranceFeet)
            .OrderBy(level => Math.Abs(level.ProjectElevation - hostElevation))
            .FirstOrDefault();
    }

    private Polygon2D? TryCreateEscalatorBoundingRectangle(IReadOnlyList<Polygon2D> polygons)
    {
        if (!TryComputeMinAreaRectangle(
                polygons,
                out double centerProj,
                out double centerPerp,
                out double halfLength,
                out double halfWidth,
                out double cosA,
                out double sinA))
        {
            return null;
        }

        double longAxisCos, longAxisSin, crossCos, crossSin;
        double halfLong, halfShort;
        if ((halfLength * 2d) >= (halfWidth * 2d))
        {
            longAxisCos = cosA;
            longAxisSin = sinA;
            crossCos = -sinA;
            crossSin = cosA;
            halfLong = halfLength;
            halfShort = halfWidth;
        }
        else
        {
            longAxisCos = -sinA;
            longAxisSin = cosA;
            crossCos = cosA;
            crossSin = sinA;
            halfLong = halfWidth;
            halfShort = halfLength;
        }

        Point2D center = TransformPoint(centerProj, centerPerp, cosA, sinA);
        return BuildRectanglePolygon(
            center, halfLong, halfShort,
            longAxisCos, longAxisSin, crossCos, crossSin);
    }

    private bool TryComputeMinAreaRectangle(
        IReadOnlyList<Polygon2D> polygons,
        out double centerProj,
        out double centerPerp,
        out double halfLength,
        out double halfWidth,
        out double bestCos,
        out double bestSin)
    {
        centerProj = centerPerp = halfLength = halfWidth = 0d;
        bestCos = 1d;
        bestSin = 0d;

        if (polygons == null || polygons.Count == 0)
        {
            return false;
        }

        List<Point2D> allPoints = new();
        foreach (Polygon2D polygon in polygons)
        {
            foreach (Point2D point in polygon.ExteriorRing)
            {
                allPoints.Add(point);
            }
        }

        if (allPoints.Count < 3)
        {
            return false;
        }

        Coordinate[] coords = allPoints
            .Select(p => new Coordinate(p.X, p.Y))
            .ToArray();
        MultiPoint multiPoint = GeometryFactory.CreateMultiPointFromCoords(coords);
        Geometry hull = multiPoint.ConvexHull();

        if (hull is not Polygon hullPoly || hullPoly.NumPoints < 4)
        {
            return false;
        }

        LineString shell = hullPoly.ExteriorRing;
        int n = shell.NumPoints - 1;
        if (n < 3)
        {
            return false;
        }

        double minArea = double.MaxValue;
        double bestProjMin = 0d, bestProjMax = 0d;
        double bestPerpMin = 0d, bestPerpMax = 0d;

        for (int i = 0; i < n; i++)
        {
            Coordinate a = shell.GetCoordinateN(i);
            Coordinate b = shell.GetCoordinateN((i + 1) % n);

            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            double len = Math.Sqrt((dx * dx) + (dy * dy));
            if (len < 1e-12)
            {
                continue;
            }

            double cosA = dx / len;
            double sinA = dy / len;

            double projMin = double.MaxValue;
            double projMax = double.MinValue;
            double perpMin = double.MaxValue;
            double perpMax = double.MinValue;

            for (int j = 0; j < n; j++)
            {
                Coordinate p = shell.GetCoordinateN(j);
                double proj = (p.X * cosA) + (p.Y * sinA);
                double perp = (-p.X * sinA) + (p.Y * cosA);
                if (proj < projMin) projMin = proj;
                if (proj > projMax) projMax = proj;
                if (perp < perpMin) perpMin = perp;
                if (perp > perpMax) perpMax = perp;
            }

            double area = (projMax - projMin) * (perpMax - perpMin);
            if (area < minArea)
            {
                minArea = area;
                bestProjMin = projMin;
                bestProjMax = projMax;
                bestPerpMin = perpMin;
                bestPerpMax = perpMax;
                bestCos = cosA;
                bestSin = sinA;
            }
        }

        if (minArea >= double.MaxValue)
        {
            return false;
        }

        centerProj = (bestProjMin + bestProjMax) * 0.5d;
        centerPerp = (bestPerpMin + bestPerpMax) * 0.5d;
        halfLength = (bestProjMax - bestProjMin) * 0.5d;
        halfWidth = (bestPerpMax - bestPerpMin) * 0.5d;
        return true;
    }

    private Polygon2D? TryCreateEscalatorHalfRectangle(
        FamilyInstance escalator,
        IReadOnlyList<Polygon2D> polygons,
        double viewLevelElevation)
    {
        if (polygons == null || polygons.Count == 0)
        {
            return null;
        }

        List<Point2D> allPoints = new();
        foreach (Polygon2D polygon in polygons)
        {
            foreach (Point2D point in polygon.ExteriorRing)
            {
                allPoints.Add(point);
            }
        }

        // The view can hand over only the part of the escalator below its cut plane. Add the
        // whole element's footprint so both floors halve the same rectangle.
        foreach ((Point2D projected, _) in CollectEscalator3DVertices(escalator))
        {
            allPoints.Add(projected);
        }

        if (allPoints.Count < 3)
        {
            return null;
        }

        Coordinate[] coords = allPoints
            .Select(p => new Coordinate(p.X, p.Y))
            .ToArray();
        MultiPoint multiPoint = GeometryFactory.CreateMultiPointFromCoords(coords);
        Geometry hull = multiPoint.ConvexHull();

        if (hull is not Polygon hullPoly || hullPoly.NumPoints < 4)
        {
            return null;
        }

        LineString shell = hullPoly.ExteriorRing;
        int n = shell.NumPoints - 1;

        if (n < 3)
        {
            return null;
        }

        double minArea = double.MaxValue;
        double bestProjMin = 0d, bestProjMax = 0d;
        double bestPerpMin = 0d, bestPerpMax = 0d;
        double bestCos = 1d, bestSin = 0d;

        for (int i = 0; i < n; i++)
        {
            Coordinate a = shell.GetCoordinateN(i);
            Coordinate b = shell.GetCoordinateN((i + 1) % n);

            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            double len = Math.Sqrt((dx * dx) + (dy * dy));
            if (len < 1e-12)
            {
                continue;
            }

            double cosA = dx / len;
            double sinA = dy / len;

            double projMin = double.MaxValue;
            double projMax = double.MinValue;
            double perpMin = double.MaxValue;
            double perpMax = double.MinValue;

            for (int j = 0; j < n; j++)
            {
                Coordinate p = shell.GetCoordinateN(j);
                double proj = (p.X * cosA) + (p.Y * sinA);
                double perp = (-p.X * sinA) + (p.Y * cosA);

                if (proj < projMin) projMin = proj;
                if (proj > projMax) projMax = proj;
                if (perp < perpMin) perpMin = perp;
                if (perp > perpMax) perpMax = perp;
            }

            double area = (projMax - projMin) * (perpMax - perpMin);
            if (area < minArea)
            {
                minArea = area;
                bestProjMin = projMin;
                bestProjMax = projMax;
                bestPerpMin = perpMin;
                bestPerpMax = perpMax;
                bestCos = cosA;
                bestSin = sinA;
            }
        }

        if (minArea >= double.MaxValue)
        {
            return null;
        }

        double projRange = bestProjMax - bestProjMin;
        double perpRange = bestPerpMax - bestPerpMin;

        double longAxisCos, longAxisSin, crossCos, crossSin;
        double halfLength, halfWidth;

        if (projRange >= perpRange)
        {
            longAxisCos = bestCos;
            longAxisSin = bestSin;
            crossCos = -bestSin;
            crossSin = bestCos;
            halfLength = projRange * 0.5d;
            halfWidth = perpRange * 0.5d;
        }
        else
        {
            longAxisCos = -bestSin;
            longAxisSin = bestCos;
            crossCos = bestCos;
            crossSin = bestSin;
            halfLength = perpRange * 0.5d;
            halfWidth = projRange * 0.5d;
        }

        double centerProj = (bestProjMin + bestProjMax) * 0.5d;
        double centerPerp = (bestPerpMin + bestPerpMax) * 0.5d;
        Point2D center = TransformPoint(centerProj, centerPerp, bestCos, bestSin);

        double lowerSideSign = ResolveLowerEndSign(
            escalator, center, longAxisCos, longAxisSin);

        if (Math.Abs(lowerSideSign) < 0.5d)
        {
            return BuildRectanglePolygon(
                center, halfLength, halfWidth,
                longAxisCos, longAxisSin, crossCos, crossSin);
        }

        bool showUpperHalf = ResolveShowUpperHalf(escalator, viewLevelElevation);
        double shiftDirection = showUpperHalf ? -lowerSideSign : lowerSideSign;
        double shift = halfLength * 0.5d * shiftDirection;
        Point2D newCenter = new(
            center.X + (shift * longAxisCos),
            center.Y + (shift * longAxisSin));
        double newHalfLength = halfLength * 0.5d;

        return BuildRectanglePolygon(
            newCenter, newHalfLength, halfWidth,
            longAxisCos, longAxisSin, crossCos, crossSin);
    }

    private bool ResolveShowUpperHalf(FamilyInstance escalator, double viewLevelElevation)
    {
        List<(Point2D Projected, double Z)> vertices = CollectEscalator3DVertices(escalator);
        if (vertices.Count == 0)
        {
            return false;
        }

        double minZ = vertices.Min(v => v.Z);
        double maxZ = vertices.Max(v => v.Z);
        double midZ = (minZ + maxZ) * 0.5d;
        return viewLevelElevation > midZ;
    }

    private double ResolveLowerEndSign(
        FamilyInstance escalator,
        Point2D center,
        double axisCos,
        double axisSin)
    {
        List<(Point2D Projected, double Z)> vertices = CollectEscalator3DVertices(escalator);
        if (vertices.Count == 0)
        {
            return 0d;
        }

        double negZSum = 0d;
        double negCount = 0d;
        double posZSum = 0d;
        double posCount = 0d;

        foreach ((Point2D projected, double z) in vertices)
        {
            double dot = (axisCos * (projected.X - center.X)) +
                         (axisSin * (projected.Y - center.Y));
            if (dot < 0)
            {
                negZSum += z;
                negCount++;
            }
            else
            {
                posZSum += z;
                posCount++;
            }
        }

        if (negCount < 1 || posCount < 1)
        {
            return 0d;
        }

        double negAvg = negZSum / negCount;
        double posAvg = posZSum / posCount;

        if (negAvg < posAvg)
        {
            return -1d;
        }

        if (posAvg < negAvg)
        {
            return 1d;
        }

        return 0d;
    }

    private List<(Point2D Projected, double Z)> CollectEscalator3DVertices(
        FamilyInstance escalator)
    {
        var result = new List<(Point2D Projected, double Z)>();

        // Never read hidden construction, truss, or clearance boxes (IncludeNonVisibleObjects = false).
        Options options = new()
        {
            ComputeReferences = false,
            IncludeNonVisibleObjects = false,
            DetailLevel = ViewDetailLevel.Medium,
        };

        GeometryElement? geometry = escalator.get_Geometry(options);
        List<Solid> solids = geometry != null ? CollectSolids(geometry) : new List<Solid>();
        if (solids.Count == 0)
        {
            Options fineOptions = new()
            {
                ComputeReferences = false,
                IncludeNonVisibleObjects = false,
                DetailLevel = ViewDetailLevel.Fine,
            };
            geometry = escalator.get_Geometry(fineOptions);
            solids = geometry != null ? CollectSolids(geometry) : new List<Solid>();
        }

        if (solids.Count == 0)
        {
            return result;
        }

        HashSet<string> seen = new();

        foreach (Solid solid in solids)
        {
            if (solid.Volume <= 0)
            {
                continue;
            }

            foreach (Face face in solid.Faces)
            {
                if (face is not PlanarFace planarFace)
                {
                    continue;
                }

                // Retain upward walkable tread/comb faces (normal.Z > +0.50), filtering out downward/vertical truss faces.
                XYZ normal = planarFace.FaceNormal;
                if (normal.Z <= EscalatorAnalysisOptions.DefaultMinWalkableNormalZ)
                {
                    continue;
                }

                foreach (EdgeArray edgeArray in planarFace.EdgeLoops)
                {
                    foreach (Edge edge in edgeArray)
                    {
                        IList<XYZ> tessellated = edge.AsCurve().Tessellate();
                        foreach (XYZ point in tessellated)
                        {
                            string key = $"{Math.Round(point.X, 8):R}|{Math.Round(point.Y, 8):R}|{Math.Round(point.Z, 8):R}";
                            if (seen.Add(key))
                            {
                                Point2D projected = ProjectPoint(point);
                                result.Add((projected, point.Z));
                            }
                        }
                    }
                }
            }
        }

        return result;
    }

    private static Polygon2D BuildRectanglePolygon(
        Point2D center,
        double halfLength,
        double halfWidth,
        double axisCos,
        double axisSin,
        double crossCos,
        double crossSin)
    {
        double hl = halfLength;
        double hw = halfWidth;
        double ac = axisCos;
        double ax = axisSin;
        double cc = crossCos;
        double cx = crossSin;

        List<Point2D> corners = new(5)
        {
            new Point2D(center.X - (hl * ac) - (hw * cc), center.Y - (hl * ax) - (hw * cx)),
            new Point2D(center.X + (hl * ac) - (hw * cc), center.Y + (hl * ax) - (hw * cx)),
            new Point2D(center.X + (hl * ac) + (hw * cc), center.Y + (hl * ax) + (hw * cx)),
            new Point2D(center.X - (hl * ac) + (hw * cc), center.Y - (hl * ax) + (hw * cx)),
        };

        return new Polygon2D(corners);
    }

    private static Point2D TransformPoint(double proj, double perp, double cosA, double sinA)
    {
        double x = (proj * cosA) - (perp * sinA);
        double y = (proj * sinA) + (perp * cosA);
        return new Point2D(x, y);
    }

    internal bool TryResolveEscalatorVisibility(
        FamilyInstance escalator,
        ViewPlan? view,
        ICollection<string> warnings,
        out VerticalCirculationVisibilityResult result)
    {
        result = null!;
        if (escalator is null)
        {
            return false;
        }

        // Legacy fallback when Tier 1 (K_Footprint), Tier 2 (escalator-profiles.json), and Tier 3
        // (direct element mesh envelope) did not resolve this escalator: lazily request a 3D view
        // scoped ONLY to this call so CurrentGeometryView is never mutated for subsequent floor/family extractions.
        View3D? fallbackGeometryView = _suppressGeometryView
            ? null
            : (_explicitGeometryView ?? _verticalFallbackGeometryViewProvider?.Invoke());
        View3D? previousGeometryView = _explicitGeometryView;
        if (fallbackGeometryView != null)
        {
            _explicitGeometryView = fallbackGeometryView;
        }

        List<Polygon2D> viewPolygons;
        VerticalCirculationVisibilitySourceKind sourceKind;
        try
        {
            if (view != null &&
                DocumentComparer.IsSameDocument(view.Document, _document) &&
                TryExtractElementPolygonsInView(escalator, view, out viewPolygons) &&
                viewPolygons.Count > 0)
            {
                sourceKind = VerticalCirculationVisibilitySourceKind.ViewGeometry;
            }
            else if (TryExtractElementPolygonsModelSpace(escalator, out viewPolygons) && viewPolygons.Count > 0)
            {
                warnings.Add($"Escalator {escalator.Id.Value} visible geometry could not be extracted from view '{(view?.Name ?? "<none>")}'. Using element geometry fallback.");
                sourceKind = VerticalCirculationVisibilitySourceKind.RawGeometry;
            }
            else
            {
                warnings.Add($"Escalator {escalator.Id.Value} geometry could not be extracted.");
                return false;
            }
        }
        finally
        {
            _explicitGeometryView = previousGeometryView;
        }

        if (!TryCreateVerticalCirculationGeometry(viewPolygons, out Geometry geometry, out double area))
        {
            warnings.Add($"Escalator {escalator.Id.Value} geometry could not be converted to a valid polygon.");
            return false;
        }

        result = new VerticalCirculationVisibilityResult(
            viewPolygons,
            sourceKind,
            area,
            evidenceCount: 0,
            coveredEvidenceCount: 0,
            evidenceCoverageRatio: 0d,
            candidateCount: 1,
            maskApplied: false,
            warning: null,
            geometry,
            VerticalCirculationVisibilityEvidence.Empty,
            overCoverageArea: 0d);
        return true;
    }

    private bool TryExtractFamilyUnitPolygons(
        FamilyInstance familyInstance,
        ViewPlan? view,
        out List<Polygon2D> polygons)
    {
        polygons = null!;
        if (familyInstance == null)
        {
            return false;
        }

        if (view != null &&
            DocumentComparer.IsSameDocument(view.Document, _document) &&
            TryExtractElementPolygonsInView(familyInstance, view, out List<Polygon2D> viewPolygons) &&
            viewPolygons.Count > 0)
        {
            polygons = viewPolygons;
            return true;
        }

        return TryExtractElementPolygons(familyInstance, out polygons);
    }

    private ExportPolygon CreateFeature(
        Element sourceElement,
        Polygon2D polygon,
        string levelId,
        ZoneInfo zoneInfo,
        string? sourceLabel,
        string? viewName,
        ICollection<string> warnings)
    {
        ExportElementMetadata metadata = _metadataProvider.GetElementMetadata(sourceElement, warnings);
        string? name = _metadataProvider.GetOptionalStringParameter(sourceElement, SharedParameterManager.ImdfNameParameterName);
        string? altName = _metadataProvider.GetOptionalStringParameter(sourceElement, SharedParameterManager.ImdfAltNameParameterName);
        return CreateFeature(metadata.ExportId, polygon, levelId, zoneInfo, name, altName, sourceElement, sourceElement.Id.Value, metadata, null, sourceLabel, viewName, warnings);
    }

    private ExportPolygon CreateFeature(
        Element sourceElement,
        IReadOnlyList<Polygon2D> polygons,
        string levelId,
        ZoneInfo zoneInfo,
        string? sourceLabel,
        string? viewName,
        ICollection<string> warnings)
    {
        ExportElementMetadata metadata = _metadataProvider.GetElementMetadata(sourceElement, warnings);
        string? name = _metadataProvider.GetOptionalStringParameter(sourceElement, SharedParameterManager.ImdfNameParameterName);
        string? altName = _metadataProvider.GetOptionalStringParameter(sourceElement, SharedParameterManager.ImdfAltNameParameterName);
        return CreateFeature(metadata.ExportId, polygons, levelId, zoneInfo, name, altName, sourceElement, sourceElement.Id.Value, metadata, null, sourceLabel, viewName, warnings);
    }

    private ExportPolygon CreateFeature(
        string id,
        Polygon2D polygon,
        string levelId,
        ZoneInfo zoneInfo,
        string? name,
        string? altName,
        Element? sourceElement,
        long? sourceElementId,
        ExportElementMetadata? metadata,
        ResolvedMappingCategory? resolvedCategory = null,
        string? sourceLabel = null,
        string? viewName = null,
        ICollection<string>? warnings = null,
        int partIndex = 0)
    {
        Point2D centroid = DisplayPointCalculator.CalculateCentroid(polygon);
        string displayPoint = DisplayPointCalculator.ToWktPoint(centroid);

        Dictionary<string, object?> attributes = new()
        {
            ["id"] = id,
            [RevitKey.AttributeName] = RevitKey.Create(_modelKey, sourceElement?.UniqueId, partIndex),
            ["category"] = zoneInfo.Category,
            ["restrict"] = ImdfRestrictionNormalizer.NormalizeUnitRestriction(zoneInfo.Restriction),
            [ImdfRestrictionNormalizer.FloorTypeAttributeName] = ImdfRestrictionNormalizer.FloorTypeRestriction(zoneInfo.Restriction),
            ["name"] = name,
            ["alt_name"] = altName,
            ["level_id"] = levelId,
            ["source"] = _source,
            ["display_point"] = displayPoint,
            ["source_element_id"] = sourceElementId,
            ["preview_fill_color"] = $"#{_paletteResolver.ResolveFillColor(zoneInfo.Category, zoneInfo.FillColor)}",
            ["source_label"] = sourceLabel,
        };
        AddSourceMetadata(attributes, metadata);
        AddResolvedCategoryAttributes(attributes, resolvedCategory);
        SchemaAttributeMapper.ApplyMappings(
            _schemaProfile,
            SchemaLayerType.Unit,
            attributes,
            sourceElement,
            viewName,
            warnings ?? new List<string>());

        return new ExportPolygon(polygon, attributes);
    }

    private ExportPolygon CreateFeature(
        string id,
        IReadOnlyList<Polygon2D> polygons,
        string levelId,
        ZoneInfo zoneInfo,
        string? name,
        string? altName,
        Element? sourceElement,
        long? sourceElementId,
        ExportElementMetadata? metadata,
        ResolvedMappingCategory? resolvedCategory = null,
        string? sourceLabel = null,
        string? viewName = null,
        ICollection<string>? warnings = null,
        int partIndex = 0,
        string? revitKeyOverride = null)
    {
        if (polygons == null || polygons.Count == 0)
        {
            throw new ArgumentException("At least one polygon is required.", nameof(polygons));
        }

        Polygon2D displayPolygon = polygons
            .OrderByDescending(x => Math.Abs(GetSignedArea(x.ExteriorRing)))
            .First();
        Point2D centroid = DisplayPointCalculator.CalculateCentroid(displayPolygon);
        string displayPoint = DisplayPointCalculator.ToWktPoint(centroid);

        Dictionary<string, object?> attributes = new()
        {
            ["id"] = id,
            [RevitKey.AttributeName] = revitKeyOverride ?? RevitKey.Create(_modelKey, sourceElement?.UniqueId, partIndex),
            ["category"] = zoneInfo.Category,
            ["restrict"] = ImdfRestrictionNormalizer.NormalizeUnitRestriction(zoneInfo.Restriction),
            [ImdfRestrictionNormalizer.FloorTypeAttributeName] = ImdfRestrictionNormalizer.FloorTypeRestriction(zoneInfo.Restriction),
            ["name"] = name,
            ["alt_name"] = altName,
            ["level_id"] = levelId,
            ["source"] = _source,
            ["display_point"] = displayPoint,
            ["source_element_id"] = sourceElementId,
            ["preview_fill_color"] = $"#{_paletteResolver.ResolveFillColor(zoneInfo.Category, zoneInfo.FillColor)}",
            ["source_label"] = sourceLabel,
        };
        AddSourceMetadata(attributes, metadata);
        AddResolvedCategoryAttributes(attributes, resolvedCategory);
        SchemaAttributeMapper.ApplyMappings(
            _schemaProfile,
            SchemaLayerType.Unit,
            attributes,
            sourceElement,
            viewName,
            warnings ?? new List<string>());

        return new ExportPolygon(polygons, attributes);
    }

    private void AddSourceMetadata(IDictionary<string, object?> attributes, ExportElementMetadata? metadata)
    {
        if (attributes is null)
        {
            throw new ArgumentNullException(nameof(attributes));
        }

        if (metadata == null)
        {
            attributes["is_linked_source"] = _sourceDescriptor.IsLinkedSource;
            attributes["source_link_instance_id"] = _sourceDescriptor.LinkInstanceId;
            attributes["source_link_instance_name"] = _sourceDescriptor.LinkInstanceName;
            return;
        }

        attributes["source_document_key"] = metadata.SourceDocumentKey;
        attributes["source_document_name"] = metadata.SourceDocumentName;
        attributes["has_persisted_export_id"] = metadata.HasPersistedId;
        attributes["is_linked_source"] = _sourceDescriptor.IsLinkedSource;
        attributes["source_link_instance_id"] = _sourceDescriptor.LinkInstanceId;
        attributes["source_link_instance_name"] = _sourceDescriptor.LinkInstanceName;
    }

    private static void AddResolvedCategoryAttributes(
        IDictionary<string, object?> attributes,
        ResolvedMappingCategory? resolvedCategory)
    {
        if (attributes is null)
        {
            throw new ArgumentNullException(nameof(attributes));
        }

        if (resolvedCategory == null)
        {
            return;
        }

        bool isFloor = string.Equals(resolvedCategory.SourceKind, "floor", StringComparison.OrdinalIgnoreCase);
        bool isRoom = string.Equals(resolvedCategory.SourceKind, "room", StringComparison.OrdinalIgnoreCase);
        attributes["is_floor_derived"] = isFloor;
        attributes["is_room_derived"] = isRoom;
        attributes["assignment_source_kind"] = resolvedCategory.SourceKind;
        attributes["assignment_mapping_key"] = resolvedCategory.MappingKey;
        attributes["assignment_parsed_candidate"] = resolvedCategory.ParsedCandidate;
        attributes["assignment_parameter_name"] = resolvedCategory.ParameterName;
        attributes["source_floor_type_name"] = isFloor ? resolvedCategory.MappingKey : null;
        attributes["parsed_zone_candidate"] = resolvedCategory.ParsedCandidate;
        attributes["is_unassigned"] = resolvedCategory.IsUnassigned;
        attributes["category_resolution_source"] = resolvedCategory.ResolutionSource.ToString();
    }


    private Geometry? TryProjectWallCenterline(Wall wall, ICollection<string> warnings)
    {
        if (wall.Location is not LocationCurve locationCurve)
        {
            return null;
        }

        Curve? curve = locationCurve.Curve;
        if (curve == null)
        {
            return null;
        }

        List<Point2D> pts = ProjectCurve(curve);
        if (pts.Count < 2)
        {
            return null;
        }

        Coordinate[] coords = pts.Select(p => new Coordinate(p.X, p.Y)).ToArray();
        LineString line = GeometryFactory.CreateLineString(coords);
        return line.IsEmpty ? null : line;
    }

    private bool TryExtractStairsPolygons(
        Stairs stairs,
        ViewPlan? view,
        ICollection<string> warnings,
        out IReadOnlyList<Polygon2D> polygons)
    {
        return _stairVisibilityResolver.TryExtractVisibleStairPolygons(stairs, view, warnings, out polygons);
    }




    private bool TryExtractRoomPolygons(Room room, out List<Polygon2D> polygons)
    {
        polygons = null!;
        SpatialElementBoundaryOptions options = new()
        {
            SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish,
            StoreFreeBoundaryFaces = false,
        };

        IList<IList<BoundarySegment>>? loops = room.GetBoundarySegments(options);
        if (loops == null || loops.Count == 0)
        {
            return false;
        }

        List<List<XYZ>> boundaryLoops = new();
        foreach (IList<BoundarySegment> loop in loops)
        {
            List<XYZ> points = new();
            foreach (BoundarySegment segment in loop)
            {
                Curve? curve = segment.GetCurve();
                if (curve == null)
                {
                    continue;
                }

                IList<XYZ> tessellated = curve.Tessellate();
                if (tessellated == null || tessellated.Count == 0)
                {
                    continue;
                }

                if (points.Count > 0)
                {
                    tessellated = tessellated.Skip(1).ToList();
                }

                points.AddRange(tessellated);
            }

            if (points.Count >= 3)
            {
                if (!points[0].IsAlmostEqualTo(points[points.Count - 1]))
                {
                    points.Add(points[0]);
                }

                boundaryLoops.Add(points);
            }
        }

        if (boundaryLoops.Count == 0)
        {
            return false;
        }

        return BuildPolygonsFromLoops(boundaryLoops, out polygons);
    }

    private static string GetRoomCategoryValue(Room room, string roomCategoryParameterName)
    {
        string normalizedParameterName = string.IsNullOrWhiteSpace(roomCategoryParameterName)
            ? "Name"
            : roomCategoryParameterName.Trim();

        if (string.Equals(normalizedParameterName, "Name", StringComparison.OrdinalIgnoreCase))
        {
            return room.Name?.Trim() ?? string.Empty;
        }

        if (string.Equals(normalizedParameterName, "Number", StringComparison.OrdinalIgnoreCase))
        {
            return room.Number?.Trim() ?? string.Empty;
        }

        Parameter? parameter = room.LookupParameter(normalizedParameterName);
        if (parameter == null)
        {
            return room.Name?.Trim() ?? string.Empty;
        }

        string? value = parameter.AsString();
        if (string.IsNullOrWhiteSpace(value))
        {
            value = parameter.AsValueString();
        }

        return string.IsNullOrWhiteSpace(value) ? room.Name?.Trim() ?? string.Empty : value.Trim();
    }

    private bool TryCreatePolygonFromCurveLoop(CurveLoop loop, out Polygon2D polygon)
    {
        polygon = null!;
        if (loop == null)
        {
            return false;
        }

        List<Point2D> points = ProjectCurveLoop(loop, closeLoop: true);
        if (points.Count < 4)
        {
            return false;
        }

        polygon = new Polygon2D(points);
        return true;
    }

    private bool TryExtractElementPolygonsInView(Element element, View view, out List<Polygon2D> polygons)
    {
        polygons = null!;
        if (element == null || view == null)
        {
            return false;
        }

        if (CurrentGeometryView != null &&
            TryExtractProjectedSolidFootprint(element, includeNonVisibleObjects: false, view, out polygons))
        {
            return true;
        }

        if (CurrentGeometryView != null &&
            TryExtractProjectedSolidFootprint(element, includeNonVisibleObjects: true, view, out polygons))
        {
            return true;
        }

        List<List<XYZ>> loops = ExtractLoopsFromSolidGeometry(
            element,
            includeNonVisibleObjects: false,
            view: view);

        if (loops.Count == 0)
        {
            loops = ExtractLoopsFromSolidGeometry(
                element,
                includeNonVisibleObjects: true,
                view: view);
        }

        if (loops.Count == 0)
        {
            return false;
        }

        return BuildPolygonsFromLoops(loops, out polygons);
    }

    private bool TryExtractElementPolygons(Element element, out List<Polygon2D> polygons)
    {
        polygons = null!;

        if (element is Floor floor)
        {
            if (CurrentGeometryView != null)
            {
                if (TryExtractProjectedSolidFootprint(element, includeNonVisibleObjects: false, view: null, out polygons))
                {
                    return true;
                }

                if (TryExtractProjectedSolidFootprint(element, includeNonVisibleObjects: true, view: null, out polygons))
                {
                    return true;
                }

                List<List<XYZ>> clippedLoops = ExtractLoopsFromSolidGeometry(element, includeNonVisibleObjects: false);
                if (clippedLoops.Count == 0)
                {
                    clippedLoops = ExtractLoopsFromSolidGeometry(element, includeNonVisibleObjects: true);
                }

                return clippedLoops.Count > 0 && BuildPolygonsFromLoops(clippedLoops, out polygons);
            }

            // 1. Sketch profile — authoritative user-drawn footprint and most
            // robust for complex floors with large interior voids.
            if (TryExtractFloorPolygonsFromSketch(floor, out polygons))
            {
                return true;
            }

            // 2. Bottom faces.
            List<List<XYZ>> loops = ExtractLoopsFromFloorBottomFaces(floor);

            // 3. Top faces — same projected footprint; helps thin/reversed floors.
            if (loops.Count == 0)
            {
                loops = ExtractLoopsFromFloorTopFaces(floor);
            }

            // 4. Solid geometry (visible objects only).
            if (loops.Count == 0)
            {
                loops = ExtractLoopsFromSolidGeometry(element, includeNonVisibleObjects: false);
            }

            // 5. Solid geometry (include non-visible objects).
            if (loops.Count == 0)
            {
                loops = ExtractLoopsFromSolidGeometry(element, includeNonVisibleObjects: true);
            }

            // 6. Last fallback to sketch (in case sketch became available after API retries).
            if (loops.Count == 0)
            {
                return TryExtractFloorPolygonsFromSketch(floor, out polygons);
            }

            return BuildPolygonsFromLoops(loops, out polygons);
        }
        else
        {
            if (CurrentGeometryView != null &&
                TryExtractProjectedSolidFootprint(element, includeNonVisibleObjects: false, view: null, out polygons))
            {
                return true;
            }

            if (CurrentGeometryView != null &&
                TryExtractProjectedSolidFootprint(element, includeNonVisibleObjects: true, view: null, out polygons))
            {
                return true;
            }

            List<List<XYZ>> loops = ExtractLoopsFromSolidGeometry(element, includeNonVisibleObjects: false);
            if (loops.Count == 0)
            {
                loops = ExtractLoopsFromSolidGeometry(element, includeNonVisibleObjects: true);
            }

            if (loops.Count == 0)
            {
                return false;
            }

            return BuildPolygonsFromLoops(loops, out polygons);
        }
    }

    /// <summary>
    /// Extracts a 2D projected footprint directly from model-space solid geometry without
    /// <see cref="CurrentGeometryView"/> section-box Z clipping, used as the RawGeometry fallback
    /// for arriving escalators whose geometry stops slightly below the section-box bottom.
    /// </summary>
    private bool TryExtractElementPolygonsModelSpace(Element element, out List<Polygon2D> polygons)
    {
        polygons = null!;
        if (element == null)
        {
            return false;
        }

        if (TryExtractProjectedModelSpaceSolidFootprint(element, includeNonVisibleObjects: false, out polygons))
        {
            return true;
        }

        bool savedSuppress = _suppressGeometryView;
        try
        {
            _suppressGeometryView = true;
            List<List<XYZ>> loops = ExtractLoopsFromSolidGeometry(element, includeNonVisibleObjects: false);
            return loops.Count > 0 && BuildPolygonsFromLoops(loops, out polygons);
        }
        finally
        {
            _suppressGeometryView = savedSuppress;
        }
    }

    private bool TryExtractProjectedModelSpaceSolidFootprint(
        Element element,
        bool includeNonVisibleObjects,
        out List<Polygon2D> polygons)
    {
        polygons = null!;
        Options options = new()
        {
            ComputeReferences = false,
            IncludeNonVisibleObjects = includeNonVisibleObjects,
            DetailLevel = ViewDetailLevel.Fine,
        };

        GeometryElement? geometry;
        try
        {
            geometry = element.get_Geometry(options);
        }
        catch (Exception)
        {
            return false;
        }

        if (geometry == null)
        {
            return false;
        }

        List<Solid> solids = CollectSolids(geometry);
        if (solids.Count == 0)
        {
            return false;
        }

        List<Geometry> triangles = new();
        foreach (Solid solid in solids)
        {
            if (solid.Volume <= 0d)
            {
                continue;
            }

            foreach (Face face in solid.Faces)
            {
                Mesh mesh;
                try
                {
                    mesh = face.Triangulate();
                }
                catch (Exception)
                {
                    continue;
                }

                for (int i = 0; i < mesh.NumTriangles; i++)
                {
                    MeshTriangle triangle = mesh.get_Triangle(i);
                    XYZ v0 = triangle.get_Vertex(0);
                    XYZ v1 = triangle.get_Vertex(1);
                    XYZ v2 = triangle.get_Vertex(2);
                    if (TryCreateProjectedTriangleGeometry(v0, v1, v2, out Geometry? triangleGeometry) &&
                        triangleGeometry != null)
                    {
                        triangles.Add(triangleGeometry);
                    }
                }
            }
        }

        Geometry? unioned = UnionProjectedTriangles(triangles);
        if (unioned == null || unioned.IsEmpty)
        {
            return false;
        }

        polygons = ExtractPolygons(unioned);
        return polygons.Count > 0;
    }

    private bool BuildPolygonsFromLoops(List<List<XYZ>> loops, out List<Polygon2D> polygons)
    {
        polygons = null!;

        List<List<Point2D>> projectedLoops = new();
        foreach (List<XYZ> loop in loops)
        {
            List<Point2D> ring = ProjectLoop(loop);
            if (ring.Count >= 4)
            {
                projectedLoops.Add(ring);
            }
        }

        if (projectedLoops.Count == 0)
        {
            return false;
        }

        polygons = ClassifyLoopsIntoPolygons(projectedLoops);
        return polygons.Count > 0;
    }

    private bool TryExtractProjectedSolidFootprint(
        Element element,
        bool includeNonVisibleObjects,
        View? view,
        out List<Polygon2D> polygons)
    {
        polygons = null!;
        View? effectiveView = (View?)CurrentGeometryView ?? view;
        if (element == null || effectiveView == null)
        {
            return false;
        }

        Options options = new()
        {
            ComputeReferences = false,
            IncludeNonVisibleObjects = includeNonVisibleObjects,
            View = effectiveView,
        };

        GeometryElement? geometry;
        try
        {
            geometry = element.get_Geometry(options);
        }
        catch (Exception)
        {
            return false;
        }

        if (geometry == null)
        {
            return false;
        }

        List<Solid> solids = CollectSolids(geometry);
        if (solids.Count == 0)
        {
            return false;
        }

        SectionBoxClipping.ZRange? zRange = SectionBoxClipping.TryGetZRange(effectiveView);

        List<Geometry> triangles = new();
        foreach (Solid solid in solids)
        {
            if (solid.Volume <= 0d)
            {
                continue;
            }

            foreach (Face face in solid.Faces)
            {
                Mesh mesh;
                try
                {
                    mesh = face.Triangulate();
                }
                catch (Exception)
                {
                    continue;
                }

                for (int i = 0; i < mesh.NumTriangles; i++)
                {
                    MeshTriangle triangle = mesh.get_Triangle(i);
                    XYZ v0 = triangle.get_Vertex(0);
                    XYZ v1 = triangle.get_Vertex(1);
                    XYZ v2 = triangle.get_Vertex(2);

                    if (zRange.HasValue)
                    {
                        List<XYZ[]> clippedTriangles = SectionBoxClipping.ClipTriangleToZRange(v0, v1, v2, zRange.Value);
                        foreach (XYZ[] clipped in clippedTriangles)
                        {
                            if (TryCreateProjectedTriangleGeometry(clipped[0], clipped[1], clipped[2], out Geometry? cg) && cg != null)
                            {
                                triangles.Add(cg);
                            }
                        }
                    }
                    else if (TryCreateProjectedTriangleGeometry(v0, v1, v2, out Geometry? triangleGeometry) &&
                             triangleGeometry != null)
                    {
                        triangles.Add(triangleGeometry);
                    }
                }
            }
        }

        Geometry? unioned = UnionProjectedTriangles(triangles);
        if (unioned == null || unioned.IsEmpty)
        {
            return false;
        }

        polygons = ExtractPolygons(unioned);
        return polygons.Count > 0;
    }

    private bool TryCreateProjectedTriangleGeometry(
        XYZ first,
        XYZ second,
        XYZ third,
        out Geometry? geometry)
    {
        geometry = null;
        Point2D a = ProjectPoint(first);
        Point2D b = ProjectPoint(second);
        Point2D c = ProjectPoint(third);
        if (ComputeTriangleArea(a, b, c) < ProjectedTriangleMinAreaSquareMeters)
        {
            return false;
        }

        Coordinate[] coordinates =
        {
            new(a.X, a.Y),
            new(b.X, b.Y),
            new(c.X, c.Y),
            new(a.X, a.Y),
        };

        try
        {
            Polygon triangle = GeometryFactory.CreatePolygon(coordinates);
            geometry = triangle.IsValid ? triangle : triangle.Buffer(0d);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (TopologyException)
        {
            return false;
        }

        return geometry != null &&
            !geometry.IsEmpty &&
            geometry.Area >= ProjectedTriangleMinAreaSquareMeters;
    }

    private static double ComputeTriangleArea(Point2D a, Point2D b, Point2D c)
    {
        return Math.Abs(((b.X - a.X) * (c.Y - a.Y)) - ((c.X - a.X) * (b.Y - a.Y))) * 0.5d;
    }

    private static Geometry? UnionProjectedTriangles(IReadOnlyList<Geometry> triangles)
    {
        if (triangles == null || triangles.Count == 0)
        {
            return null;
        }

        try
        {
            return triangles.Count == 1
                ? triangles[0].Buffer(0d)
                : UnaryUnionOp.Union(triangles).Buffer(0d);
        }
        catch (Exception ex) when (ex is TopologyException || ex is ArgumentException)
        {
            try
            {
                GeometryPrecisionReducer reducer = new(new PrecisionModel(100_000d));
                List<Geometry> reduced = triangles.Select(reducer.Reduce).ToList();
                return reduced.Count == 1
                    ? reduced[0].Buffer(0d)
                    : UnaryUnionOp.Union(reduced).Buffer(0d);
            }
            catch (Exception reducedEx) when (reducedEx is TopologyException || reducedEx is ArgumentException)
            {
                return null;
            }
        }
    }

    private Geometry? TryGetSectionBoxFootprintPolygon()
    {
        View3D? view3D = CurrentGeometryView;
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
            .Select(c => ProjectPoint(c))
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

        Coordinate[] coords = hull
            .Select(p => new Coordinate(p.X, p.Y))
            .ToArray();

        if (coords.Length < 3)
        {
            return null;
        }

        Coordinate[] ringCoords = new Coordinate[coords.Length + 1];
        Array.Copy(coords, ringCoords, coords.Length);
        ringCoords[coords.Length] = coords[0];

        try
        {
            LinearRing ring = GeometryFactory.CreateLinearRing(ringCoords);
            Polygon polygon = GeometryFactory.CreatePolygon(ring);
            return polygon.IsValid ? polygon : polygon.Buffer(0d);
        }
        catch (Exception)
        {
            return null;
        }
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

    private List<Polygon2D> ClipPolygonsToSectionBox(
        IReadOnlyList<Polygon2D> polygons,
        string contextLabel,
        ICollection<string> warnings)
    {
        if (CurrentGeometryView == null || polygons.Count == 0)
        {
            return polygons.ToList();
        }

        Geometry? footprint = TryGetSectionBoxFootprintPolygon();
        if (footprint == null || footprint.IsEmpty)
        {
            return polygons.ToList();
        }

        Geometry? sourceGeometry = UnionPolygonsToNtsGeometry(polygons);
        if (sourceGeometry == null || sourceGeometry.IsEmpty)
        {
            return polygons.ToList();
        }

        try
        {
            Geometry? clipped = IntersectSafe(sourceGeometry, footprint);
            if (clipped == null || clipped.IsEmpty)
            {
                warnings.Add($"{contextLabel} was fully outside the section box footprint.");
                return new List<Polygon2D>();
            }

            List<Polygon2D> clippedPolygons = ExtractPolygons(clipped);
            if (clippedPolygons.Count == 0)
            {
                warnings.Add($"{contextLabel} was fully outside the section box footprint.");
                return new List<Polygon2D>();
            }

            return clippedPolygons;
        }
        catch (Exception ex)
        {
            warnings.Add($"{contextLabel} section-box XY clip failed: {ex.Message}. Using unclipped geometry.");
            return polygons.ToList();
        }
    }

    private bool TryExtractFloorPolygonsFromSketch(Floor floor, out List<Polygon2D> polygons)
    {
        polygons = null!;
        if (floor.SketchId == ElementId.InvalidElementId)
        {
            return false;
        }

        if (_document.GetElement(floor.SketchId) is not Sketch sketch)
        {
            return false;
        }

        List<List<Point2D>> projectedLoops = new();
        foreach (CurveArray curveArray in sketch.Profile)
        {
            CurveLoop loop = CurveLoop.Create(curveArray.Cast<Curve>().ToList());
            List<Point2D> points = ProjectCurveLoop(loop, closeLoop: true);
            if (points.Count >= 4)
            {
                projectedLoops.Add(points);
            }
        }

        if (projectedLoops.Count == 0)
        {
            return false;
        }

        polygons = ClassifyLoopsIntoPolygons(projectedLoops);
        return polygons.Count > 0;
    }

    private static List<List<XYZ>> ExtractLoopsFromFloorBottomFaces(Floor floor)
    {
        List<List<XYZ>> loops = new();
        IList<Reference>? references = HostObjectUtils.GetBottomFaces(floor);
        if (references == null)
        {
            return loops;
        }

        foreach (Reference reference in references)
        {
            if (floor.GetGeometryObjectFromReference(reference) is Face face)
            {
                loops.AddRange(ExtractLoopsFromFace(face));
            }
        }

        return loops;
    }

    private static List<List<XYZ>> ExtractLoopsFromFloorTopFaces(Floor floor)
    {
        List<List<XYZ>> loops = new();
        IList<Reference>? references = HostObjectUtils.GetTopFaces(floor);
        if (references == null)
        {
            return loops;
        }

        foreach (Reference reference in references)
        {
            if (floor.GetGeometryObjectFromReference(reference) is Face face)
            {
                loops.AddRange(ExtractLoopsFromFace(face));
            }
        }

        return loops;
    }

    private List<List<XYZ>> ExtractLoopsFromSolidGeometry(
        Element element,
        bool includeNonVisibleObjects,
        View? view = null)
    {
        View? effectiveView = (View?)CurrentGeometryView ?? view;
        Options options = new()
        {
            ComputeReferences = false,
            IncludeNonVisibleObjects = includeNonVisibleObjects,
        };
        if (effectiveView != null)
        {
            options.View = effectiveView;
        }
        else
        {
            options.DetailLevel = ViewDetailLevel.Fine;
        }

        GeometryElement? geometry = element.get_Geometry(options);
        if (geometry == null)
        {
            return new List<List<XYZ>>();
        }

        List<Solid> solids = CollectSolids(geometry);
        if (solids.Count == 0)
        {
            return new List<List<XYZ>>();
        }

        List<List<XYZ>> allLoops = new();
        foreach (Solid solid in solids)
        {
            if (solid.Volume <= 0)
            {
                continue;
            }

            foreach (Face face in solid.Faces)
            {
                if (face is not PlanarFace planarFace)
                {
                    continue;
                }

                XYZ normal = planarFace.FaceNormal;
                if (normal.Z >= -0.9d)
                {
                    continue;
                }

                allLoops.AddRange(ExtractLoopsFromFace(planarFace));
            }
        }

        return allLoops;
    }

    private static List<Solid> CollectSolids(GeometryElement geometry)
    {
        List<Solid> solids = new();
        foreach (GeometryObject geometryObject in geometry)
        {
            switch (geometryObject)
            {
                case Solid solid when solid.Volume > 0:
                    solids.Add(solid);
                    break;
                case GeometryInstance instance:
                    solids.AddRange(CollectSolids(instance.GetInstanceGeometry()));
                    break;
            }
        }

        return solids;
    }

    private static List<List<XYZ>> ExtractLoopsFromFace(Face face)
    {
        List<List<XYZ>> loops = new();
        foreach (EdgeArray edgeArray in face.EdgeLoops)
        {
            List<XYZ> loop = new();
            foreach (Edge edge in edgeArray)
            {
                IList<XYZ> tessellated = edge.AsCurve().Tessellate();
                foreach (XYZ point in tessellated)
                {
                    if (loop.Count == 0 || !IsSamePoint(loop[loop.Count - 1], point))
                    {
                        loop.Add(point);
                    }
                }
            }

            if (loop.Count < 3)
            {
                continue;
            }

            if (!IsSamePoint(loop[0], loop[loop.Count - 1]))
            {
                loop.Add(loop[0]);
            }

            loops.Add(loop);
        }

        return loops;
    }

    private List<Point2D> ProjectLoop(IReadOnlyList<XYZ> loop)
    {
        List<Point2D> result = new(loop.Count);
        foreach (XYZ point in loop)
        {
            Point2D projected = ProjectPoint(point);
            if (result.Count == 0 || !IsSamePoint(result[result.Count - 1], projected))
            {
                result.Add(projected);
            }
        }

        if (result.Count >= 3 && !IsSamePoint(result[0], result[result.Count - 1]))
        {
            result.Add(result[0]);
        }

        return result;
    }

    private List<Point2D> ProjectCurveLoop(CurveLoop loop, bool closeLoop)
    {
        List<Point2D> points = new();
        foreach (Curve curve in loop)
        {
            List<Point2D> curvePoints = ProjectCurve(curve);
            for (int i = 0; i < curvePoints.Count; i++)
            {
                Point2D point = curvePoints[i];
                if (points.Count == 0 || !IsSamePoint(points[points.Count - 1], point))
                {
                    points.Add(point);
                }
            }
        }

        if (closeLoop && points.Count >= 3 && !IsSamePoint(points[0], points[points.Count - 1]))
        {
            points.Add(points[0]);
        }

        return points;
    }

    private List<Point2D> ProjectCurve(Curve curve)
    {
        IList<XYZ> sampled = curve.Tessellate();
        if (sampled.Count == 0)
        {
            sampled = new List<XYZ>
            {
                curve.GetEndPoint(0),
                curve.GetEndPoint(1),
            };
        }

        List<Point2D> points = new(sampled.Count);
        for (int i = 0; i < sampled.Count; i++)
        {
            Point2D projected = ProjectPoint(sampled[i]);
            if (points.Count == 0 || !IsSamePoint(points[points.Count - 1], projected))
            {
                points.Add(projected);
            }
        }

        return points;
    }

    private Point2D ProjectPoint(XYZ point)
    {
        XYZ hostPoint = _sourceDescriptor.TransformToHost.OfPoint(point);
        return _sharedCoordinateProjector.ProjectPoint(hostPoint);
    }

    private static string BuildSplitId(string baseId, int splitOrdinal)
    {
        string seed = string.Concat(baseId, ":", splitOrdinal.ToString(CultureInfo.InvariantCulture));
        using MD5 md5 = MD5.Create();
        byte[] hash = md5.ComputeHash(Encoding.UTF8.GetBytes(seed));
        byte[] guidBytes = new byte[16];
        Array.Copy(hash, guidBytes, 16);

        guidBytes[7] = (byte)((guidBytes[7] & 0x0F) | 0x30);
        guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80);
        return new Guid(guidBytes).ToString();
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
        if (!created.IsValid)
        {
            Geometry healed = created.Buffer(0d);
            return healed;
        }

        return created;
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

    private static List<Polygon2D> ExtractPolygons(Geometry geometry)
    {
        List<Polygon2D> polygons = new();
        switch (geometry)
        {
            case Polygon polygon:
                AddPolygonIfValid(polygons, polygon);
                break;
            case MultiPolygon multiPolygon:
                for (int i = 0; i < multiPolygon.NumGeometries; i++)
                {
                    if (multiPolygon.GetGeometryN(i) is Polygon child)
                    {
                        AddPolygonIfValid(polygons, child);
                    }
                }

                break;
            case GeometryCollection collection:
                for (int i = 0; i < collection.NumGeometries; i++)
                {
                    polygons.AddRange(ExtractPolygons(collection.GetGeometryN(i)));
                }

                break;
        }

        return polygons;
    }

    private static void AddPolygonIfValid(ICollection<Polygon2D> target, Polygon polygon)
    {
        if (polygon.IsEmpty || polygon.Area < MinSplitAreaSquareMeters)
        {
            return;
        }

        Polygon2D? converted = ToPolygon2D(polygon);
        if (converted != null)
        {
            target.Add(converted);
        }
    }

    private static Polygon2D? ToPolygon2D(Polygon polygon)
    {
        IReadOnlyList<Point2D>? exterior = ToPointList(polygon.ExteriorRing.Coordinates);
        if (exterior == null)
        {
            return null;
        }

        List<IReadOnlyList<Point2D>> interior = new();
        for (int i = 0; i < polygon.NumInteriorRings; i++)
        {
            IReadOnlyList<Point2D>? ring = ToPointList(polygon.GetInteriorRingN(i).Coordinates);
            if (ring != null)
            {
                interior.Add(ring);
            }
        }

        return new Polygon2D(exterior, interior);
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

    private static List<Polygon2D> ClassifyLoopsIntoPolygons(List<List<Point2D>> projectedLoops)
    {
        // Build shell-only NTS polygons for each loop to leverage spatial containment checks.
        var loopPolygons = new List<(List<Point2D> Points, Polygon NtsPolygon, double Area)>();
        foreach (List<Point2D> loop in projectedLoops)
        {
            if (!TryCreateLinearRing(loop, out LinearRing? ring) || ring == null)
            {
                continue;
            }

            Polygon ntsPoly = GeometryFactory.CreatePolygon(ring);
            if (ntsPoly.IsEmpty)
            {
                continue;
            }

            loopPolygons.Add((loop, ntsPoly, ntsPoly.Area));
        }

        if (loopPolygons.Count == 0)
        {
            return new List<Polygon2D>();
        }

        // Classify each loop: if no larger loop contains its interior point, it's an exterior.
        int count = loopPolygons.Count;
        var isExterior = new bool[count];
        var parentIndex = new int[count]; // index of the smallest containing exterior, or -1

        for (int i = 0; i < count; i++)
        {
            parentIndex[i] = -1;
        }

        for (int i = 0; i < count; i++)
        {
            NetTopologySuite.Geometries.Point interiorPoint = loopPolygons[i].NtsPolygon.InteriorPoint;
            bool contained = false;
            for (int j = 0; j < count; j++)
            {
                if (j == i)
                {
                    continue;
                }

                if (loopPolygons[j].Area > loopPolygons[i].Area &&
                    loopPolygons[j].NtsPolygon.Contains(interiorPoint))
                {
                    contained = true;
                    // Track the smallest containing loop as potential parent.
                    if (parentIndex[i] == -1 || loopPolygons[j].Area < loopPolygons[parentIndex[i]].Area)
                    {
                        parentIndex[i] = j;
                    }
                }
            }

            if (!contained)
            {
                isExterior[i] = true;
            }
        }

        // Safety fallback: if nothing classified as exterior, use largest-area heuristic.
        if (!isExterior.Any(e => e))
        {
            int largestIndex = 0;
            for (int i = 1; i < count; i++)
            {
                if (loopPolygons[i].Area > loopPolygons[largestIndex].Area)
                {
                    largestIndex = i;
                }
            }

            isExterior[largestIndex] = true;
        }

        // Assemble polygons: each exterior collects its direct hole children.
        var result = new List<Polygon2D>();
        for (int i = 0; i < count; i++)
        {
            if (!isExterior[i])
            {
                continue;
            }

            var holes = new List<IReadOnlyList<Point2D>>();
            for (int j = 0; j < count; j++)
            {
                if (j == i || isExterior[j])
                {
                    continue;
                }

                if (parentIndex[j] == i)
                {
                    holes.Add(loopPolygons[j].Points);
                }
            }

            result.Add(new Polygon2D(loopPolygons[i].Points, holes));
        }

        return result;
    }

    private static int GetExteriorLoopIndex(IReadOnlyList<IReadOnlyList<Point2D>> loops)
    {
        int index = 0;
        double maxArea = double.MinValue;
        for (int i = 0; i < loops.Count; i++)
        {
            double area = Math.Abs(GetSignedArea(loops[i]));
            if (area > maxArea)
            {
                maxArea = area;
                index = i;
            }
        }

        return index;
    }

    private static bool IsSamePoint(XYZ left, XYZ right)
    {
        return left.DistanceTo(right) <= 1e-8d;
    }

    private static bool IsSamePoint(Point2D left, Point2D right)
    {
        return Math.Abs(left.X - right.X) <= 1e-8d &&
               Math.Abs(left.Y - right.Y) <= 1e-8d;
    }

    private static bool TryInterpolateOnPolyline(
        IReadOnlyList<Point2D> points,
        double fraction,
        out Point2D point,
        out Point2D tangent)
    {
        point = default;
        tangent = default;
        if (points == null || points.Count < 2)
        {
            return false;
        }

        double totalLength = GetPolylineLength(points);
        if (totalLength <= 1e-9d)
        {
            return false;
        }

        double clamped = Math.Max(0d, Math.Min(1d, fraction));
        double target = totalLength * clamped;
        double traversed = 0d;

        for (int i = 0; i < points.Count - 1; i++)
        {
            Point2D a = points[i];
            Point2D b = points[i + 1];
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            double segmentLength = Math.Sqrt((dx * dx) + (dy * dy));
            if (segmentLength <= 1e-9d)
            {
                continue;
            }

            double next = traversed + segmentLength;
            if (target <= next || i == points.Count - 2)
            {
                double local = Math.Max(0d, Math.Min(1d, (target - traversed) / segmentLength));
                point = new Point2D(a.X + (dx * local), a.Y + (dy * local));
                tangent = new Point2D(dx / segmentLength, dy / segmentLength);
                return true;
            }

            traversed = next;
        }

        return false;
    }

    private static double GetPolylineLength(IReadOnlyList<Point2D> points)
    {
        if (points == null || points.Count < 2)
        {
            return 0d;
        }

        double length = 0d;
        for (int i = 0; i < points.Count - 1; i++)
        {
            double dx = points[i + 1].X - points[i].X;
            double dy = points[i + 1].Y - points[i].Y;
            length += Math.Sqrt((dx * dx) + (dy * dy));
        }

        return length;
    }

    private static double GetSignedArea(IReadOnlyList<Point2D> ring)
    {
        double sum = 0d;
        for (int i = 0; i < ring.Count - 1; i++)
        {
            Point2D current = ring[i];
            Point2D next = ring[i + 1];
            sum += (current.X * next.Y) - (next.X * current.Y);
        }

        return sum * 0.5d;
    }

    private string GetElementTypeName(Element element)
    {
        Element? typeElement = _document.GetElement(element.GetTypeId());
        string? name = (typeElement as ElementType)?.Name;
        if (!string.IsNullOrWhiteSpace(name))
        {
            return name!.Trim();
        }

        return element.Name;
    }

    public static string GetFamilyName(FamilyInstance familyInstance)
    {
        string? familyName = familyInstance.Symbol?.FamilyName;
        if (string.IsNullOrWhiteSpace(familyName))
        {
            familyName = familyInstance.Symbol?.Family?.Name;
        }

        return string.IsNullOrWhiteSpace(familyName) ? "<unknown-family>" : familyName!.Trim();
    }

    /// <summary>
    /// The family's <c>gis_kind</c> (instance first, then type), which the Revit standard sets on
    /// escalators, moving walkways, elevators and ticket gates, or null.
    /// </summary>
    public static string? GetGisKind(FamilyInstance familyInstance)
    {
        return ReadStringParameter(familyInstance, VerticalCirculation.GisKindParameterName);
    }

    public static bool HasMappedGisKind(FamilyInstance familyInstance)
    {
        return VerticalCirculation.TryMapGisKind(GetGisKind(familyInstance), out _);
    }

    private static string? Trimmed(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
    }

    private static string? ReadStringParameter(FamilyInstance familyInstance, string parameterName)
    {
        Parameter? instanceParam = GisStandardStateReader.FindSharedParameter(familyInstance, parameterName, allowNameFallback: true);
        string? value = instanceParam != null && instanceParam.StorageType == StorageType.String ? instanceParam.AsString() : null;
        if (string.IsNullOrWhiteSpace(value))
        {
            Parameter? typeParam = GisStandardStateReader.FindSharedParameter(familyInstance?.Symbol, parameterName, allowNameFallback: true);
            value = typeParam != null && typeParam.StorageType == StorageType.String ? typeParam.AsString() : null;
        }

        return string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
    }

    private bool TryResolveFamilyZoneInfo(string familyName, out ZoneInfo zoneInfo)
    {
        if (_familyCategoryOverrides.TryGetValue(familyName, out string overrideCategory) &&
            _zoneCatalog.TryGetCategoryInfo(overrideCategory, out zoneInfo))
        {
            return true;
        }

        return _zoneCatalog.TryGetFamilyInfo(familyName, out zoneInfo);
    }

    private bool TryCreateVerticalCirculationGeometry(
        IReadOnlyList<Polygon2D> polygons,
        out Geometry geometry,
        out double area)
    {
        geometry = null!;
        area = 0d;
        if (polygons == null || polygons.Count == 0)
        {
            return false;
        }

        List<Geometry> polygonGeometries = new();
        for (int i = 0; i < polygons.Count; i++)
        {
            Geometry? polygonGeometry = ToNtsGeometry(polygons[i]);
            if (polygonGeometry != null && !polygonGeometry.IsEmpty)
            {
                AddPolygonGeometryParts(polygonGeometries, polygonGeometry);
            }
        }

        if (polygonGeometries.Count == 0)
        {
            return false;
        }

        Geometry unioned;
        try
        {
            unioned = polygonGeometries.Count == 1
                ? polygonGeometries[0]
                : UnaryUnionOp.Union(polygonGeometries).Buffer(0d);
        }
        catch (TopologyException)
        {
            try
            {
                GeometryPrecisionReducer reducer = new(new PrecisionModel(100_000d));
                List<Geometry> reduced = polygonGeometries.Select(reducer.Reduce).ToList();
                unioned = reduced.Count == 1
                    ? reduced[0]
                    : UnaryUnionOp.Union(reduced).Buffer(0d);
            }
            catch (TopologyException)
            {
                return false;
            }
        }
        if (unioned.IsEmpty)
        {
            return false;
        }

        geometry = unioned;
        area = unioned.Area;
        return true;
    }

    internal static bool TryResolveFloorZoneName(
        string typeName,
        out string zoneName,
        out bool prefixMatched)
    {
        zoneName = string.Empty;
        prefixMatched = false;
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return false;
        }

        string trimmed = typeName.Trim();
        if (!TryStripFloorSuffix(trimmed, out string withoutSuffix))
        {
            return false;
        }

        if (TryStripFloorPrefix(withoutSuffix, out string withoutPrefix))
        {
            prefixMatched = true;
            zoneName = withoutPrefix.Trim();
            return zoneName.Length > 0;
        }

        zoneName = withoutSuffix.Trim();
        return zoneName.Length > 0;
    }

    private static bool TryStripFloorPrefix(string value, out string stripped)
    {
        for (int i = 0; i < FloorNamePrefixes.Length; i++)
        {
            string prefix = FloorNamePrefixes[i];
            if (value.StartsWith(prefix, StringComparison.Ordinal))
            {
                stripped = value.Substring(prefix.Length);
                return true;
            }
        }

        stripped = value;
        return false;
    }

    private static bool TryStripFloorSuffix(string value, out string stripped)
    {
        for (int i = 0; i < FloorNameSuffixes.Length; i++)
        {
            string suffix = FloorNameSuffixes[i];
            if (value.EndsWith(suffix, StringComparison.Ordinal))
            {
                stripped = value.Substring(0, value.Length - suffix.Length);
                return true;
            }
        }

        stripped = value;
        return false;
    }

    private static bool TryGetFloorAreaSquareMeters(Floor floor, out double areaSquareMeters)
    {
        areaSquareMeters = 0d;
        Parameter? areaParameter = floor.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED);
        if (areaParameter == null || areaParameter.StorageType != StorageType.Double)
        {
            return false;
        }

        double squareFeet = areaParameter.AsDouble();
        if (squareFeet <= 0d)
        {
            return false;
        }

        areaSquareMeters = squareFeet * SquareFeetToSquareMeters;
        return true;
    }

    private static double ComputeTotalAreaSquareMeters(IReadOnlyList<Polygon2D> polygons)
    {
        double total = 0d;
        for (int i = 0; i < polygons.Count; i++)
        {
            total += ComputePolygonAreaSquareMeters(polygons[i]);
        }

        return total;
    }

    private static double ComputePolygonAreaSquareMeters(Polygon2D polygon)
    {
        double area = Math.Abs(GetSignedArea(polygon.ExteriorRing));
        for (int i = 0; i < polygon.InteriorRings.Count; i++)
        {
            area -= Math.Abs(GetSignedArea(polygon.InteriorRings[i]));
        }

        return Math.Max(0d, area);
    }

}
