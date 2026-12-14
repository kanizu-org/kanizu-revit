using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using NetTopologySuite.Geometries;
using RevitGeoSuite.FloorPlanExport.Core;
using RevitGeoSuite.FloorPlanExport.Core.Geometry;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.FloorPlanExport.Core.Schema;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.FloorPlanExport.Core.Utilities;
using RevitGeoSuite.FloorPlanExport.Export;
using RevitGeoSuite.RevitInterop.Storage;
using RevitGeoSuite.Verticals.Adapters;
using RevitGeoSuite.Verticals.Attributes;
using RevitGeoSuite.Verticals.Escalators;
using RevitGeoSuite.Verticals.Geometry;
using RevitGeoSuite.Verticals.Projection;
using RevitGeoSuite.Verticals.Topology;

namespace RevitGeoSuite.FloorPlanExport.Extractors;

public sealed class OpeningExtractor
{
    private const double StairLevelElevationToleranceFeet = 0.75d;
    private const double FeetToMeters = 0.3048d;
    private const double StairMouthVisibilityProximityMeters = 0.35d;
    private static readonly GeometryFactory GeometryFactory = new();
    private static readonly string[] OpeningWidthParameterNames = { "Width", "幅" };

    private readonly Document _document;
    private readonly SharedCoordinateProjector _sharedCoordinateProjector;
    private readonly IExportMetadataProvider _metadataProvider;
    private readonly ZoneCatalog _zoneCatalog;
    private readonly GeometryRepairOptions _geometryRepairOptions;
    private readonly ExportSourceDescriptor _sourceDescriptor;
    private readonly SchemaProfile _schemaProfile;
    private readonly string _modelKey;
    private readonly int? _standardVersion;

    public OpeningExtractor(
        Document document,
        IExportMetadataProvider metadataProvider,
        ZoneCatalog zoneCatalog,
        GeometryRepairOptions? geometryRepairOptions = null,
        ExportSourceDescriptor? sourceDescriptor = null,
        SchemaProfile? schemaProfile = null)
        : this(
            document,
            metadataProvider,
            zoneCatalog,
            geometryRepairOptions,
            sourceDescriptor,
            schemaProfile,
            GisStandardStateReader.ReadStandardVersion(document))
    {
    }

    public OpeningExtractor(
        Document document,
        IExportMetadataProvider metadataProvider,
        ZoneCatalog zoneCatalog,
        GeometryRepairOptions? geometryRepairOptions,
        ExportSourceDescriptor? sourceDescriptor,
        SchemaProfile? schemaProfile,
        int? standardVersion)
    {
        _document = document ?? throw new ArgumentNullException(nameof(document));
        _metadataProvider = metadataProvider ?? throw new ArgumentNullException(nameof(metadataProvider));
        _zoneCatalog = zoneCatalog ?? throw new ArgumentNullException(nameof(zoneCatalog));
        _sourceDescriptor = sourceDescriptor ?? ExportSourceDescriptor.CreateHost(_document);
        _modelKey = RevitModelKeyResolver.Resolve(_document, _sourceDescriptor);
        _sharedCoordinateProjector = new SharedCoordinateProjector(_sourceDescriptor.ProjectionProjectLocation);
        _geometryRepairOptions = (geometryRepairOptions ?? new GeometryRepairOptions()).GetEffectiveOptions();
        _schemaProfile = schemaProfile?.Clone() ?? SchemaProfile.CreateCoreProfile();
        _standardVersion = standardVersion;
    }

    public IReadOnlyList<ExportLineString> ExtractForLevel(
        Level level,
        string levelId,
        IReadOnlyList<FamilyInstance> openingInstances,
        IReadOnlyList<ExportPolygon> unitFeatures,
        GeometryRepairResult geometryRepair,
        ICollection<string> warnings,
        string? viewName = null,
        bool skipLevelFilter = false)
    {
        return ExtractForLevel(
            level,
            levelId,
            openingInstances,
            unitFeatures,
            geometryRepair,
            warnings,
            viewName,
            skipLevelFilter,
            stairs: null,
            stairVisibilityResults: null,
            nonParametricStairResults: null,
            emitStairMouthOpenings: false,
            escalatorVisibilityResults: null);
    }

    internal IReadOnlyList<ExportLineString> ExtractForLevel(
        Level level,
        string levelId,
        IReadOnlyList<FamilyInstance> openingInstances,
        IReadOnlyList<ExportPolygon> unitFeatures,
        GeometryRepairResult geometryRepair,
        ICollection<string> warnings,
        string? viewName,
        bool skipLevelFilter,
        IReadOnlyList<Stairs>? stairs,
        IReadOnlyDictionary<long, IReadOnlyList<StairStoreyVisibilityResult>>? stairVisibilityResults,
        IReadOnlyList<NonParametricStairVisibilityResult>? nonParametricStairResults,
        bool emitStairMouthOpenings,
        IReadOnlyList<EscalatorVisibilityResult>? escalatorVisibilityResults = null,
        IReadOnlyList<Opening>? wallCuts = null)
    {
        if (level is null)
        {
            throw new ArgumentNullException(nameof(level));
        }

        if (string.IsNullOrWhiteSpace(levelId))
        {
            throw new ArgumentException("Level id is required.", nameof(levelId));
        }

        if (openingInstances is null)
        {
            throw new ArgumentNullException(nameof(openingInstances));
        }

        if (unitFeatures is null)
        {
            throw new ArgumentNullException(nameof(unitFeatures));
        }

        if (warnings is null)
        {
            throw new ArgumentNullException(nameof(warnings));
        }

        if (geometryRepair is null)
        {
            throw new ArgumentNullException(nameof(geometryRepair));
        }

        List<ExportLineString> features = new();
        HashSet<string> seenGeometryKeys = new(StringComparer.Ordinal);
        List<BoundarySegment> snapSegments = BuildSnapSegments(unitFeatures);

        // Collect keys per source and level, after clipping, validation and geometry deduplication.
        HashSet<(string Owner, string Key)> emittedDoors = new();
        foreach (FamilyInstance opening in openingInstances)
        {
            if (opening == null || RevitShowcaseElementFilter.IsShowcaseElement(opening))
            {
                continue;
            }

            if (!skipLevelFilter && !IsOnLevel(opening, level))
            {
                continue;
            }

            if (!TryExtractOpeningLine(opening, out LineString2D lineString))
            {
                warnings.Add($"Opening {opening.Id.Value} geometry could not be extracted.");
                continue;
            }

            bool isElevatorDoor = OpeningFamilyClassifier.IsAcceptedElevatorDoorFamily(opening, _standardVersion);
            double maxSnapDistance = GetSnapDistance(lineString, snapSegments, isElevatorDoor);
            SnapResult snapResult = SnapToClosestOutline(lineString, snapSegments, maxSnapDistance);
            lineString = snapResult.Line;
            if (GetLineLength(lineString) < _geometryRepairOptions.MinimumOpeningLengthMeters)
            {
                geometryRepair.DroppedOpenings++;
                warnings.Add($"Opening {opening.Id.Value} was dropped because its final length was below the configured minimum.");
                continue;
            }

            ExportElementMetadata metadata = _metadataProvider.GetElementMetadata(opening, warnings);
            bool emitted = AddFeature(
                features,
                seenGeometryKeys,
                opening,
                lineString,
                snapResult.WasSnapped,
                isElevatorDoor,
                metadata,
                GetOpeningCategory(opening),
                levelId,
                OpeningFamilyClassifier.GetFamilyName(opening),
                viewName,
                warnings);
            if (emitted && wallCuts is { Count: > 0 } && ReadOwnershipKey(opening) is { } key)
            {
                emittedDoors.Add(key);
            }
        }

        foreach (Opening cut in ProjectedHandoverV2WallCutExport.Select(
                     wallCuts ?? Array.Empty<Opening>(), cut => cut.Id.Value, ReadOwnershipKey, emittedDoors))
        {
            if (!TryExtractWallCutLine(cut, out LineString2D lineString))
            {
                warnings.Add($"Opening {cut.Id.Value} (a Kanizu wall cut) geometry could not be extracted.");
                continue;
            }

            SnapResult snapResult = SnapToClosestOutline(lineString, snapSegments, GetSnapDistance(lineString, snapSegments, isElevatorDoor: false));
            lineString = snapResult.Line;
            if (GetLineLength(lineString) < _geometryRepairOptions.MinimumOpeningLengthMeters)
            {
                geometryRepair.DroppedOpenings++;
                warnings.Add($"Opening {cut.Id.Value} was dropped because its final length was below the configured minimum.");
                continue;
            }

            AddFeature(
                features,
                seenGeometryKeys,
                cut,
                lineString,
                snapResult.WasSnapped,
                isElevatorDoor: false,
                _metadataProvider.GetElementMetadata(cut, warnings),
                OpeningFamilyRules.ResolveOpeningCategory(null, null, null, _standardVersion),
                levelId,
                ProjectedHandoverV2WallCutExport.SourceLabel,
                viewName,
                warnings);
        }

        if (emitStairMouthOpenings)
        {
            ExtractStairMouthOpenings(
                features,
                seenGeometryKeys,
                snapSegments,
                level,
                levelId,
                stairs,
                stairVisibilityResults,
                nonParametricStairResults,
                escalatorVisibilityResults,
                viewName,
                warnings);
        }

        return features;
    }

    private void ExtractStairMouthOpenings(
        List<ExportLineString> features,
        HashSet<string> seenGeometryKeys,
        IReadOnlyList<BoundarySegment> snapSegments,
        Level level,
        string levelId,
        IReadOnlyList<Stairs>? stairs,
        IReadOnlyDictionary<long, IReadOnlyList<StairStoreyVisibilityResult>>? stairVisibilityResults,
        IReadOnlyList<NonParametricStairVisibilityResult>? nonParametricStairResults,
        IReadOnlyList<EscalatorVisibilityResult>? escalatorVisibilityResults,
        string? viewName,
        ICollection<string> warnings)
    {
        List<VerticalSegment2D> existingSegments = new(features.Count);
        for (int i = 0; i < features.Count; i++)
        {
            VerticalSegment2D? seg = RevitStairsAdapter.TryToVerticalSegment2D(features[i].LineString);
            if (seg.HasValue)
            {
                existingSegments.Add(seg.Value);
            }
        }

        List<VerticalSegment2D> boundarySegments = new(snapSegments.Count);
        for (int i = 0; i < snapSegments.Count; i++)
        {
            BoundarySegment b = snapSegments[i];
            VerticalSegment2D seg = new(new VerticalPoint2D(b.Start.X, b.Start.Y), new VerticalPoint2D(b.End.X, b.End.Y));
            if (seg.Length >= 0.01d)
            {
                boundarySegments.Add(seg);
            }
        }

        double levelElevationMeters = level.ProjectElevation * FeetToMeters;
        double minOpeningLength = _geometryRepairOptions.MinimumOpeningLengthMeters;

        if (stairs != null)
        {
            foreach (Stairs stair in stairs)
            {
                if (stair == null || RevitShowcaseElementFilter.IsShowcaseElement(stair))
                {
                    continue;
                }

                if (stairVisibilityResults != null)
                {
                    if (!stairVisibilityResults.TryGetValue(stair.Id.Value, out IReadOnlyList<StairStoreyVisibilityResult>? entries) ||
                        entries == null ||
                        entries.Count == 0)
                    {
                        continue;
                    }

                    for (int e = 0; e < entries.Count; e++)
                    {
                        StairStoreyVisibilityResult entry = entries[e];
                        IReadOnlyList<PlannedStairMouthOpening> planned =
                            entry.Visibility.StairProjection is StairFloorProjection projection
                                ? StairExportFeaturePlanner.PlanMouthOpenings(
                                    projection,
                                    existingSegments,
                                    minimumLengthMeters: minOpeningLength)
                                : BuildFallbackRunEndpointMouths(
                                    stair,
                                    entry.MultistoryStorey,
                                    levelElevationMeters,
                                    existingSegments,
                                    minOpeningLength,
                                    warnings);

                        EmitPlannedStairMouths(
                            features,
                            seenGeometryKeys,
                            existingSegments,
                            boundarySegments,
                            stair,
                            entry.MultistoryStorey,
                            entry.Visibility.Geometry,
                            planned,
                            levelId,
                            viewName,
                            warnings,
                            parentVerticalAttributes: entry.Visibility.ExportAttributes);
                    }
                }
                else
                {
                    IReadOnlyList<PlannedStairMouthOpening> fallback = BuildFallbackRunEndpointMouths(
                        stair,
                        multistoryStorey: null,
                        levelElevationMeters,
                        existingSegments,
                        minOpeningLength,
                        warnings);
                    EmitPlannedStairMouths(
                        features,
                        seenGeometryKeys,
                        existingSegments,
                        boundarySegments,
                        stair,
                        multistoryStorey: null,
                        visibleFootprintGeometry: null,
                        fallback,
                        levelId,
                        viewName,
                        warnings);
                }
            }
        }

        if (nonParametricStairResults != null)
        {
            for (int i = 0; i < nonParametricStairResults.Count; i++)
            {
                NonParametricStairVisibilityResult meshStair = nonParametricStairResults[i];
                if (meshStair.Visibility.StairProjection is not StairFloorProjection meshProjection)
                {
                    continue;
                }

                IReadOnlyList<PlannedStairMouthOpening> planned = StairExportFeaturePlanner.PlanMouthOpenings(
                    meshProjection,
                    existingSegments,
                    minimumLengthMeters: minOpeningLength);
                EmitPlannedStairMouths(
                    features,
                    seenGeometryKeys,
                    existingSegments,
                    boundarySegments,
                    meshStair.SourceElement,
                    multistoryStorey: null,
                    meshStair.Visibility.Geometry,
                    planned,
                    levelId,
                    viewName,
                    warnings,
                    parentVerticalAttributes: meshStair.Visibility.ExportAttributes);
            }
        }

        if (escalatorVisibilityResults != null)
        {
            for (int i = 0; i < escalatorVisibilityResults.Count; i++)
            {
                EscalatorVisibilityResult esc = escalatorVisibilityResults[i];
                IReadOnlyList<PlannedStairMouthOpening> planned = StairExportFeaturePlanner.PlanEscalatorMouthOpenings(
                    esc.FloorProjection,
                    existingSegments,
                    minimumLengthMeters: minOpeningLength);
                if (planned.Count == 0)
                {
                    continue;
                }

                string labelPrefix = esc.Envelope.Kind == MovingCirculationKind.MovingWalkway
                    ? "movingwalkway-mouth"
                    : "escalator-mouth";
                EmitPlannedStairMouths(
                    features,
                    seenGeometryKeys,
                    existingSegments,
                    boundarySegments,
                    esc.SourceElement,
                    multistoryStorey: null,
                    esc.Visibility.Geometry,
                    planned,
                    levelId,
                    viewName,
                    warnings,
                    idPrefix: "opening.escalator.mouth",
                    sourceLabelPrefix: labelPrefix,
                    parentVerticalAttributes: esc.Visibility.ExportAttributes);
            }
        }
    }

    private IReadOnlyList<PlannedStairMouthOpening> BuildFallbackRunEndpointMouths(
        Stairs stair,
        MultistoryStairStorey? multistoryStorey,
        double levelElevationMeters,
        IReadOnlyList<VerticalSegment2D> existingSegments,
        double minimumLengthMeters,
        ICollection<string> warnings)
    {
        ICollection<ElementId> runIds;
        try
        {
            runIds = stair.GetStairsRuns();
        }
        catch (Exception)
        {
            return Array.Empty<PlannedStairMouthOpening>();
        }

        double linkZOffsetFeet = _sourceDescriptor.TransformToHost.OfPoint(XYZ.Zero).Z;
        List<StairRunEndpointRecord> records = new();

        double storeyShiftFeet = 0d;
        if (multistoryStorey.HasValue &&
            StairDrawingPieces.TryGetStairElevationSpanHostFeet(
                stair,
                point => _sourceDescriptor.TransformToHost.OfPoint(point),
                storey: null,
                out double protoBottomFeet,
                out _))
        {
            storeyShiftFeet = (multistoryStorey.Value.BottomElevationFeet + linkZOffsetFeet) - protoBottomFeet;
        }

        foreach (ElementId runId in runIds)
        {
            if (_document.GetElement(runId) is not StairsRun run)
            {
                continue;
            }

            if (!TryGetRunEndpoints(run, out Point2D start, out Point2D end, out Point2D startDirection, out Point2D endDirection, warnings))
            {
                continue;
            }

            double widthMeters = run.ActualRunWidth * FeetToMeters;
            if (widthMeters < minimumLengthMeters)
            {
                continue;
            }

            double baseMeters = (run.BaseElevation + linkZOffsetFeet + storeyShiftFeet) * FeetToMeters;
            double topMeters = (run.TopElevation + linkZOffsetFeet + storeyShiftFeet) * FeetToMeters;
            string runKey = string.IsNullOrWhiteSpace(run.UniqueId)
                ? $"run-{run.Id.Value.ToString(CultureInfo.InvariantCulture)}"
                : run.UniqueId;

            records.Add(new StairRunEndpointRecord(
                runKey,
                new VerticalPoint2D(start.X, start.Y),
                new VerticalPoint2D(end.X, end.Y),
                new VerticalPoint2D(startDirection.X, startDirection.Y),
                widthMeters,
                baseMeters,
                topMeters,
                new VerticalPoint2D(endDirection.X, endDirection.Y)));
        }

        if (records.Count == 0)
        {
            return Array.Empty<PlannedStairMouthOpening>();
        }

        return StairExportFeaturePlanner.PlanFallbackRunEndpointMouths(
            records,
            levelElevationMeters,
            existingSegments,
            levelToleranceMeters: StairLevelElevationToleranceFeet * FeetToMeters,
            minimumLengthMeters: minimumLengthMeters);
    }

    private void EmitPlannedStairMouths(
        List<ExportLineString> target,
        HashSet<string> seenGeometryKeys,
        List<VerticalSegment2D> existingSegments,
        IReadOnlyList<VerticalSegment2D> boundarySegments,
        Element sourceElement,
        MultistoryStairStorey? multistoryStorey,
        Geometry? visibleFootprintGeometry,
        IReadOnlyList<PlannedStairMouthOpening> plannedMouths,
        string levelId,
        string? viewName,
        ICollection<string> warnings,
        string idPrefix = "opening.stair.mouth",
        string? sourceLabelPrefix = null,
        VerticalCirculationExportAttributes? parentVerticalAttributes = null)
    {
        if (plannedMouths.Count == 0)
        {
            return;
        }

        ExportElementMetadata metadata = _metadataProvider.GetElementMetadata(sourceElement, warnings);
        int emittedPartIndex = 0;
        for (int i = 0; i < plannedMouths.Count; i++)
        {
            PlannedStairMouthOpening mouth = plannedMouths[i];
            if (!TryClipMouthToVisibleFootprint(mouth.Segment, visibleFootprintGeometry, _geometryRepairOptions.MinimumOpeningLengthMeters, out VerticalSegment2D visibleSegment))
            {
                continue;
            }

            (VerticalSegment2D snappedSeg, bool wasSnapped) = StairExportFeaturePlanner.SnapMouthToOutline(
                visibleSegment,
                boundarySegments,
                _geometryRepairOptions.OpeningSnapDistanceMeters);
            LineString2D lineString = RevitStairsAdapter.ToLineString2D(snappedSeg);
            if (GetLineLength(lineString) < _geometryRepairOptions.MinimumOpeningLengthMeters)
            {
                continue;
            }

            string geometryKey = BuildGeometryKey(lineString);
            if (!seenGeometryKeys.Add(geometryKey))
            {
                continue;
            }

            existingSegments.Add(snappedSeg);
            string roleToken = mouth.Role == MouthRole.Exit ? "exit" : "entry";
            string sourceLabel = string.IsNullOrWhiteSpace(sourceLabelPrefix)
                ? mouth.SourceLabel
                : $"{sourceLabelPrefix}-{roleToken}";
            string openingId = multistoryStorey.HasValue
                ? DeterministicIdGenerator.CreateGuid(
                    $"{idPrefix}.ms",
                    metadata.SourceDocumentKey,
                    _sourceDescriptor.LinkInstanceId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    sourceElement.Id.Value.ToString(CultureInfo.InvariantCulture),
                    multistoryStorey.Value.BaseLevelId.ToString(CultureInfo.InvariantCulture),
                    roleToken,
                    mouth.RunId,
                    levelId)
                : DeterministicIdGenerator.CreateGuid(
                    idPrefix,
                    metadata.SourceDocumentKey,
                    _sourceDescriptor.LinkInstanceId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    sourceElement.Id.Value.ToString(CultureInfo.InvariantCulture),
                    roleToken,
                    mouth.RunId,
                    levelId);

            string? revitKey = multistoryStorey.HasValue
                ? RevitKey.CreateForMultistory(_modelKey, sourceElement.UniqueId, multistoryStorey.Value.BaseLevelId, emittedPartIndex)
                : RevitKey.Create(_modelKey, sourceElement.UniqueId, emittedPartIndex);
            emittedPartIndex++;

            Dictionary<string, object?> attributes = new()
            {
                ["id"] = openingId,
                [RevitKey.AttributeName] = revitKey,
                ["category"] = OpeningFamilyRules.DefaultOpeningCategory,
                ["level_id"] = levelId,
                ["element_id"] = sourceElement.Id.Value,
                ["is_snapped_to_outline"] = wasSnapped,
                ["is_elevator_door"] = false,
                ["source_label"] = sourceLabel,
                ["source_document_key"] = metadata.SourceDocumentKey,
                ["source_document_name"] = metadata.SourceDocumentName,
                ["has_persisted_export_id"] = false,
                ["is_linked_source"] = _sourceDescriptor.IsLinkedSource,
                ["source_link_instance_id"] = _sourceDescriptor.LinkInstanceId,
                ["source_link_instance_name"] = _sourceDescriptor.LinkInstanceName,
            };
            if (parentVerticalAttributes != null)
            {
                VerticalCirculationExportAttributes
                    .ForMouthOpening(parentVerticalAttributes, mouth.Role, snappedSeg.Length)
                    .ApplyTo(attributes);
            }
            SchemaAttributeMapper.ApplyMappings(
                _schemaProfile,
                SchemaLayerType.Opening,
                attributes,
                sourceElement,
                viewName,
                warnings);
            target.Add(new ExportLineString(lineString, attributes));
        }
    }

    private static bool TryClipMouthToVisibleFootprint(
        VerticalSegment2D segment,
        Geometry? visibleFootprintGeometry,
        double minimumLengthMeters,
        out VerticalSegment2D clippedSegment)
    {
        clippedSegment = segment;
        if (visibleFootprintGeometry == null || visibleFootprintGeometry.IsEmpty)
        {
            return segment.Length >= minimumLengthMeters;
        }

        LineString line = GeometryFactory.CreateLineString(new[]
        {
            new Coordinate(segment.Start.X, segment.Start.Y),
            new Coordinate(segment.End.X, segment.End.Y),
        });

        // Fast AABB reject followed by exact segment-to-footprint distance (NOT unclipped midpoint distance)
        // so partially section-box-clipped stair mouths are preserved.
        if (visibleFootprintGeometry.EnvelopeInternal.Distance(line.EnvelopeInternal) > StairMouthVisibilityProximityMeters ||
            visibleFootprintGeometry.Distance(line) > StairMouthVisibilityProximityMeters)
        {
            return false;
        }

        Geometry clipped;
        try
        {
            clipped = visibleFootprintGeometry.Buffer(0.05d).Intersection(line);
        }
        catch (TopologyException)
        {
            return true;
        }

        if (clipped.IsEmpty)
        {
            return false;
        }

        LineString? longest = null;
        for (int i = 0; i < clipped.NumGeometries; i++)
        {
            if (clipped.GetGeometryN(i) is LineString ls &&
                (longest == null || ls.Length > longest.Length))
            {
                longest = ls;
            }
        }

        if (longest == null || longest.Length < minimumLengthMeters)
        {
            return false;
        }

        Coordinate first = longest.GetCoordinateN(0);
        Coordinate last = longest.GetCoordinateN(longest.NumPoints - 1);
        clippedSegment = StairExportFeaturePlanner.CanonicalizeSegment(new VerticalSegment2D(
            new VerticalPoint2D(first.X, first.Y),
            new VerticalPoint2D(last.X, last.Y)));
        return clippedSegment.Length >= minimumLengthMeters;
    }





    private static List<BoundarySegment> BuildSnapSegments(IReadOnlyList<ExportPolygon> unitFeatures)
    {
        List<BoundarySegment> segments = new();
        foreach (ExportPolygon feature in unitFeatures)
        {
            string category = TryGetCategory(feature, out string resolvedCategory)
                ? resolvedCategory
                : string.Empty;
            foreach (Polygon2D polygon in feature.Polygons)
            {
                AddRingSegments(segments, polygon.ExteriorRing, category);
                for (int i = 0; i < polygon.InteriorRings.Count; i++)
                {
                    AddRingSegments(segments, polygon.InteriorRings[i], category);
                }
            }
        }

        return segments;
    }

    private static void AddRingSegments(
        ICollection<BoundarySegment> segments,
        IReadOnlyList<Point2D> ring,
        string category)
    {
        if (ring == null || ring.Count < 2)
        {
            return;
        }

        for (int i = 0; i < ring.Count - 1; i++)
        {
            Point2D a = ring[i];
            Point2D b = ring[i + 1];
            if (Distance(a, b) < 0.01d)
            {
                continue;
            }

            segments.Add(new BoundarySegment(a, b, category));
        }
    }

    private double GetSnapDistance(
        LineString2D line,
        IReadOnlyList<BoundarySegment> segments,
        bool isElevatorDoor)
    {
        bool isNearElevatorBoundary = HasNearbyCategory(
            line,
            segments,
            "elevator",
            _geometryRepairOptions.ElevatorOpeningSnapDistanceMeters);
        return OpeningSnapPolicy.ResolveMaxSnapDistance(
            isElevatorDoor,
            isNearElevatorBoundary,
            _geometryRepairOptions.OpeningSnapDistanceMeters,
            _geometryRepairOptions.ElevatorOpeningSnapDistanceMeters);
    }

    private static bool HasNearbyCategory(
        LineString2D line,
        IReadOnlyList<BoundarySegment> segments,
        string category,
        double maxDistance)
    {
        if (segments == null || segments.Count == 0 || line.Points.Count < 2)
        {
            return false;
        }

        Point2D start = line.Points[0];
        Point2D end = line.Points[line.Points.Count - 1];
        Point2D center = new((start.X + end.X) * 0.5d, (start.Y + end.Y) * 0.5d);

        for (int i = 0; i < segments.Count; i++)
        {
            BoundarySegment segment = segments[i];
            if (!string.Equals(segment.Category, category, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Point2D projected = ProjectPointOntoSegment(center, segment.Start, segment.End, out _);
            if (Distance(center, projected) <= maxDistance)
            {
                return true;
            }
        }

        return false;
    }

    private static SnapResult SnapToClosestOutline(LineString2D line, IReadOnlyList<BoundarySegment> segments)
    {
        return SnapToClosestOutline(line, segments, 5.0d);
    }

    private static SnapResult SnapToClosestOutline(
        LineString2D line, IReadOnlyList<BoundarySegment> segments, double maxDistance)
    {
        if (segments == null || segments.Count == 0 || line.Points.Count < 2)
        {
            return new SnapResult(line, false);
        }

        Point2D start = line.Points[0];
        Point2D end = line.Points[line.Points.Count - 1];
        Point2D center = new((start.X + end.X) * 0.5d, (start.Y + end.Y) * 0.5d);
        double length = Distance(start, end);
        if (length < 0.01d)
        {
            return new SnapResult(line, false);
        }

        BoundarySegment? nearest = null;
        double bestDistance = double.MaxValue;
        Point2D projected = default;
        double projectedT = 0d;
        for (int i = 0; i < segments.Count; i++)
        {
            BoundarySegment candidate = segments[i];
            Point2D candidatePoint = ProjectPointOntoSegment(center, candidate.Start, candidate.End, out double t);
            double distance = Distance(center, candidatePoint);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                nearest = candidate;
                projected = candidatePoint;
                projectedT = t;
            }
        }

        if (nearest == null || bestDistance > maxDistance)
        {
            return new SnapResult(line, false);
        }

        BoundarySegment segment = nearest.Value;
        if (!TryNormalize(segment.End.X - segment.Start.X, segment.End.Y - segment.Start.Y, out Point2D dir))
        {
            return new SnapResult(line, false);
        }

        double segmentLength = Distance(segment.Start, segment.End);
        double halfLength = Math.Min(length * 0.5d, (segmentLength * 0.5d) - 0.01d);
        double distanceToStart = projectedT;
        double distanceToEnd = segmentLength - projectedT;
        halfLength = Math.Min(halfLength, Math.Min(distanceToStart, distanceToEnd));
        if (halfLength < 0.005d)
        {
            return new SnapResult(line, false);
        }

        Point2D snappedStart = new(projected.X - (dir.X * halfLength), projected.Y - (dir.Y * halfLength));
        Point2D snappedEnd = new(projected.X + (dir.X * halfLength), projected.Y + (dir.Y * halfLength));
        return new SnapResult(new LineString2D(new[] { snappedStart, snappedEnd }), true);
    }

    private bool TryGetRunEndpoints(
        StairsRun run,
        out Point2D start,
        out Point2D end,
        out Point2D startDirection,
        out Point2D endDirection,
        ICollection<string> warnings)
    {
        start = default;
        end = default;
        startDirection = default;
        endDirection = default;

        CurveLoop path;
        try
        {
            path = run.GetStairsPath();
        }
        catch (Exception)
        {
            warnings.Add($"Stairs run {run.Id.Value} path could not be read for opening generation.");
            return false;
        }

        List<Point2D> points = ProjectCurveLoop(path, closeLoop: false);
        if (points.Count < 2)
        {
            return false;
        }

        start = points[0];
        end = points[points.Count - 1];

        // Compute local endpoint tangents (points[1] - points[0] at start, points[^1] - points[^2] at end)
        // so curved, winder, and spiral runs orient entry and exit mouths perpendicular to their actual edges.
        bool hasStartDir = false;
        for (int i = 1; i < points.Count; i++)
        {
            if (TryNormalize(points[i].X - start.X, points[i].Y - start.Y, out startDirection))
            {
                hasStartDir = true;
                break;
            }
        }

        bool hasEndDir = false;
        for (int i = points.Count - 2; i >= 0; i--)
        {
            if (TryNormalize(end.X - points[i].X, end.Y - points[i].Y, out endDirection))
            {
                hasEndDir = true;
                break;
            }
        }

        if (!hasStartDir && !hasEndDir)
        {
            return false;
        }

        if (!hasStartDir) startDirection = endDirection;
        if (!hasEndDir) endDirection = startDirection;
        return true;
    }

    private static (string Owner, string Key)? ReadOwnershipKey(Element element)
    {
        if (KanizuElementOwnershipStorage.TryRead(element, out string? owner, out string? key) &&
            ProjectedHandoverV2WallCutExport.IsKanizuWallCut(owner, key))
        {
            return (owner!, key!.Trim());
        }

        return null;
    }

    private bool AddFeature(
        ICollection<ExportLineString> target,
        ISet<string> seenGeometryKeys,
        Element sourceElement,
        LineString2D lineString,
        bool wasSnappedToOutline,
        bool isElevatorDoor,
        ExportElementMetadata metadata,
        string category,
        string levelId,
        string familyName,
        string? viewName,
        ICollection<string> warnings)
    {
        string geometryKey = BuildGeometryKey(lineString);
        if (!seenGeometryKeys.Add(geometryKey))
        {
            return false;
        }

        Dictionary<string, object?> attributes = new()
        {
            ["id"] = metadata.ExportId,
            [RevitKey.AttributeName] = RevitKey.Create(_modelKey, sourceElement.UniqueId),
            ["category"] = category,
            ["level_id"] = levelId,
            ["element_id"] = sourceElement.Id.Value,
            ["is_snapped_to_outline"] = wasSnappedToOutline,
            ["is_elevator_door"] = isElevatorDoor,
            ["source_label"] = familyName,
            ["source_document_key"] = metadata.SourceDocumentKey,
            ["source_document_name"] = metadata.SourceDocumentName,
            ["has_persisted_export_id"] = metadata.HasPersistedId,
            ["is_linked_source"] = _sourceDescriptor.IsLinkedSource,
            ["source_link_instance_id"] = _sourceDescriptor.LinkInstanceId,
            ["source_link_instance_name"] = _sourceDescriptor.LinkInstanceName,
        };
        SchemaAttributeMapper.ApplyMappings(
            _schemaProfile,
            SchemaLayerType.Opening,
            attributes,
            sourceElement,
            viewName,
            warnings);
        target.Add(new ExportLineString(lineString, attributes));
        return true;
    }

    private bool TryExtractOpeningLine(FamilyInstance opening, out LineString2D lineString)
    {
        lineString = null!;

        if (opening.Location is LocationCurve locationCurve && locationCurve.Curve != null)
        {
            return TryExtractFromCurve(locationCurve.Curve, out lineString);
        }

        if (opening.Location is LocationPoint locationPoint)
        {
            XYZ center = locationPoint.Point;
            double widthFeet = GetOpeningWidthFeet(opening);
            XYZ axis = GetOpeningAxis(opening);
            (Point2D start2d, Point2D end2d) = OpeningGeometryHelper.ComputeCenterlineEndpoints(
                new Point2D(center.X, center.Y),
                widthFeet,
                new Point2D(axis.X, axis.Y),
                canonicalizeOrder: false);
            Point2D projectedStart = ProjectPoint(new XYZ(start2d.X, start2d.Y, center.Z));
            Point2D projectedEnd = ProjectPoint(new XYZ(end2d.X, end2d.Y, center.Z));
            if (IsSamePoint(projectedStart, projectedEnd))
            {
                return false;
            }

            (Point2D canonicalStart, Point2D canonicalEnd) = OpeningGeometryHelper.CanonicalizeSegmentOrder(
                projectedStart,
                projectedEnd);
            lineString = new LineString2D(new[] { canonicalStart, canonicalEnd });
            return true;
        }

        BoundingBoxXYZ? box = opening.get_BoundingBox(null);
        if (box == null)
        {
            return false;
        }

        double centerZ = (box.Min.Z + box.Max.Z) * 0.5d;
        double spanX = Math.Abs(box.Max.X - box.Min.X);
        double spanY = Math.Abs(box.Max.Y - box.Min.Y);
        XYZ startPoint;
        XYZ endPoint;
        if (spanX >= spanY)
        {
            double centerY = (box.Min.Y + box.Max.Y) * 0.5d;
            startPoint = new XYZ(box.Min.X, centerY, centerZ);
            endPoint = new XYZ(box.Max.X, centerY, centerZ);
        }
        else
        {
            double centerX = (box.Min.X + box.Max.X) * 0.5d;
            startPoint = new XYZ(centerX, box.Min.Y, centerZ);
            endPoint = new XYZ(centerX, box.Max.Y, centerZ);
        }

        return TryCreateLineString(new[] { startPoint, endPoint }, out lineString);
    }

    /// <summary>The cut's width along its wall, at its bottom, from the rectangle Revit cut.</summary>
    private bool TryExtractWallCutLine(Opening cut, out LineString2D lineString)
    {
        lineString = null!;
        if (!cut.IsRectBoundary || cut.BoundaryRect is not { Count: 2 } corners ||
            ProjectedHandoverV2WallCutExport.Centerline(
                new LocalPoint3DFeet(corners[0].X, corners[0].Y, corners[0].Z),
                new LocalPoint3DFeet(corners[1].X, corners[1].Y, corners[1].Z)) is not WallCutCenterline line)
        {
            return false;
        }

        return TryCreateLineString(
            new[]
            {
                new XYZ(line.Start.XFeet, line.Start.YFeet, line.Start.ZFeet),
                new XYZ(line.End.XFeet, line.End.YFeet, line.End.ZFeet),
            },
            out lineString);
    }

    private bool TryExtractFromCurve(Curve curve, out LineString2D lineString)
    {
        IList<XYZ> tessellated = curve.Tessellate();
        if (tessellated.Count < 2)
        {
            tessellated = new[]
            {
                curve.GetEndPoint(0),
                curve.GetEndPoint(1),
            };
        }

        return TryCreateLineString(tessellated, out lineString);
    }

    private bool TryCreateLineString(IList<XYZ> points3d, out LineString2D lineString)
    {
        lineString = null!;
        List<Point2D> points = new(points3d.Count);
        for (int i = 0; i < points3d.Count; i++)
        {
            Point2D point = ProjectPoint(points3d[i]);

            if (points.Count == 0 || !IsSamePoint(points[points.Count - 1], point))
            {
                points.Add(point);
            }
        }

        if (points.Count < 2)
        {
            return false;
        }

        lineString = new LineString2D(points);
        return true;
    }

    private List<Point2D> ProjectCurveLoop(CurveLoop loop, bool closeLoop)
    {
        List<Point2D> points = new();
        foreach (Curve curve in loop)
        {
            List<Point2D> projected = ProjectCurve(curve);
            for (int i = 0; i < projected.Count; i++)
            {
                Point2D point = projected[i];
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
        IList<XYZ> tessellated = curve.Tessellate();
        if (tessellated.Count < 2)
        {
            tessellated = new[]
            {
                curve.GetEndPoint(0),
                curve.GetEndPoint(1),
            };
        }

        List<Point2D> points = new(tessellated.Count);
        for (int i = 0; i < tessellated.Count; i++)
        {
            Point2D point = ProjectPoint(tessellated[i]);
            if (points.Count == 0 || !IsSamePoint(points[points.Count - 1], point))
            {
                points.Add(point);
            }
        }

        return points;
    }

    private Point2D ProjectPoint(XYZ point)
    {
        XYZ hostPoint = _sourceDescriptor.TransformToHost.OfPoint(point);
        return _sharedCoordinateProjector.ProjectPoint(hostPoint);
    }

    private static string BuildGeometryKey(LineString2D line)
    {
        Point2D start = line.Points[0];
        Point2D end = line.Points[line.Points.Count - 1];
        string a = $"{Math.Round(start.X, 4)}:{Math.Round(start.Y, 4)}";
        string b = $"{Math.Round(end.X, 4)}:{Math.Round(end.Y, 4)}";
        return string.CompareOrdinal(a, b) <= 0 ? $"{a}|{b}" : $"{b}|{a}";
    }

    private static double GetOpeningWidthFeet(FamilyInstance opening)
    {
        double? width = TryGetWidthFeetFromParameter(opening);
        if (width.HasValue && width.Value > 1e-6d)
        {
            return width.Value;
        }

        BoundingBoxXYZ? box = opening.get_BoundingBox(null);
        if (box != null)
        {
            double spanX = Math.Abs(box.Max.X - box.Min.X);
            double spanY = Math.Abs(box.Max.Y - box.Min.Y);
            double fallback = Math.Max(spanX, spanY);
            if (fallback > 1e-6d)
            {
                return fallback;
            }
        }

        return 3.0d;
    }

    private static double? TryGetWidthFeetFromParameter(FamilyInstance opening)
    {
        double width = TryReadWidthFromElement(opening);
        if (width > 1e-6d)
        {
            return width;
        }

        if (opening.Symbol == null)
        {
            return null;
        }

        width = TryReadWidthFromElement(opening.Symbol);
        return width > 1e-6d ? width : null;
    }

    private static double TryReadWidth(Parameter? parameter)
    {
        if (parameter == null || parameter.StorageType != StorageType.Double)
        {
            return 0d;
        }

        double value = parameter.AsDouble();
        return !double.IsNaN(value) && !double.IsInfinity(value) ? value : 0d;
    }

    private static double TryReadWidthFromElement(Element element)
    {
        double builtInWidth = TryReadWidth(element.get_Parameter(BuiltInParameter.DOOR_WIDTH));
        if (builtInWidth > 1e-6d)
        {
            return builtInWidth;
        }

        builtInWidth = TryReadWidth(element.get_Parameter(BuiltInParameter.FAMILY_WIDTH_PARAM));
        if (builtInWidth > 1e-6d)
        {
            return builtInWidth;
        }

        for (int i = 0; i < OpeningWidthParameterNames.Length; i++)
        {
            double width = TryReadWidth(element.LookupParameter(OpeningWidthParameterNames[i]));
            if (width > 1e-6d)
            {
                return width;
            }
        }

        return 0d;
    }

    private static XYZ GetOpeningAxis(FamilyInstance opening)
    {
        XYZ hand = opening.HandOrientation;
        XYZ facing = opening.FacingOrientation;
        Point2D axis = OpeningGeometryHelper.ResolveOpeningAxis2D(hand.X, hand.Y, facing.X, facing.Y);
        return new XYZ(axis.X, axis.Y, 0d);
    }

    private string GetOpeningCategory(FamilyInstance opening)
    {
        string familyName = OpeningFamilyClassifier.GetFamilyName(opening);
        if (!OpeningFamilyRules.IsStandardV3OrNewer(_standardVersion))
        {
            return OpeningFamilyRules.ResolveOpeningCategory(familyName, null, null, _standardVersion);
        }

        string? gisOpeningCategory = GisStandardStateReader.ReadSharedTypeParameterRaw(
            opening,
            GisSharedParameters.GisOpeningCategory);
        string? gisAccessCon = GisStandardStateReader.ReadSharedTypeParameterRaw(
            opening,
            GisSharedParameters.GisAccessCon);
        return OpeningFamilyRules.ResolveOpeningCategory(
            familyName,
            gisOpeningCategory,
            gisAccessCon,
            _standardVersion);
    }

    private static bool IsOnLevel(FamilyInstance opening, Level level)
    {
        if (opening.LevelId == level.Id)
        {
            return true;
        }

        Parameter? levelParam = opening.get_Parameter(BuiltInParameter.FAMILY_LEVEL_PARAM);
        if (levelParam != null &&
            levelParam.StorageType == StorageType.ElementId &&
            levelParam.AsElementId() == level.Id)
        {
            return true;
        }

        BoundingBoxXYZ? box = opening.get_BoundingBox(null);
        if (box == null)
        {
            return false;
        }

        const double toleranceFeet = 1.0d;
        return level.ProjectElevation >= box.Min.Z - toleranceFeet &&
               level.ProjectElevation <= box.Max.Z + toleranceFeet;
    }

    private static bool TryNormalize(double x, double y, out Point2D normalized)
    {
        normalized = default;
        double length = Math.Sqrt((x * x) + (y * y));
        if (length <= 1e-9d)
        {
            return false;
        }

        normalized = new Point2D(x / length, y / length);
        return true;
    }

    private static bool IsSamePoint(Point2D left, Point2D right)
    {
        return Math.Abs(left.X - right.X) <= 1e-8d &&
               Math.Abs(left.Y - right.Y) <= 1e-8d;
    }

    private static double Distance(Point2D a, Point2D b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    private static double GetLineLength(LineString2D line)
    {
        double total = 0d;
        for (int i = 0; i < line.Points.Count - 1; i++)
        {
            total += Distance(line.Points[i], line.Points[i + 1]);
        }

        return total;
    }

    private static Point2D ProjectPointOntoSegment(
        Point2D point,
        Point2D start,
        Point2D end,
        out double distanceFromStart)
    {
        distanceFromStart = 0d;
        double dx = end.X - start.X;
        double dy = end.Y - start.Y;
        double lenSquared = (dx * dx) + (dy * dy);
        if (lenSquared <= 1e-9d)
        {
            return start;
        }

        double t = (((point.X - start.X) * dx) + ((point.Y - start.Y) * dy)) / lenSquared;
        t = Math.Max(0d, Math.Min(1d, t));
        distanceFromStart = Math.Sqrt(lenSquared) * t;
        return new Point2D(start.X + (dx * t), start.Y + (dy * t));
    }

    private static bool TryGetCategory(ExportPolygon feature, out string category)
    {
        category = string.Empty;
        if (feature?.Attributes == null)
        {
            return false;
        }

        if (!feature.Attributes.TryGetValue("category", out object? value))
        {
            return false;
        }

        category = value?.ToString()?.Trim() ?? string.Empty;
        return category.Length > 0;
    }

    private readonly struct BoundarySegment
    {
        public BoundarySegment(Point2D start, Point2D end, string category)
        {
            Start = start;
            End = end;
            Category = category ?? string.Empty;
        }

        public Point2D Start { get; }

        public Point2D End { get; }

        public string Category { get; }
    }

    private readonly struct SnapResult
    {
        public SnapResult(LineString2D line, bool wasSnapped)
        {
            Line = line;
            WasSnapped = wasSnapped;
        }

        public LineString2D Line { get; }

        public bool WasSnapped { get; }
    }
}

