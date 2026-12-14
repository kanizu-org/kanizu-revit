using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Structure;
using NetTopologySuite.Geometries;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.Safety;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.FloorPlanExport.Core.UnitFloors;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;
using RevitGeoSuite.PlateauImport;
using RevitGeoSuite.RevitInterop;
using RevitGeoSuite.RevitInterop.GeoPlacement;
using RevitGeoSuite.RevitInterop.Storage;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;
using RevitGeoSuite.Shell.Bootstrap;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;
using NtsPolygon = NetTopologySuite.Geometries.Polygon;
using RevitTransaction = Autodesk.Revit.DB.Transaction;

namespace RevitGeoSuite.Shell.Handlers;

/// <summary>Inspects a Kanizu <c>vertical_circulation.json</c> file against the active Revit model's levels, stair types, and circulation families.</summary>
public sealed class VerticalImportInspectHandler : IRpcHandler
{
    public string Method => "verticalImport.inspect";

    public async Task<object?> HandleAsync(object? payload)
    {
        VerticalImportInspectRequest request = VerticalImportWork.Parse<VerticalImportInspectRequest>(payload);
        VerticalCirculationDocument sourceDoc = VerticalCirculationParser.Load(request.Path);
        return await RevitContext.Instance.InvokeWithDocumentAsync(doc =>
            (object?)VerticalImportWork.Inspect(doc, request, sourceDoc)).ConfigureAwait(false);
    }
}

/// <summary>Plans native stairs, escalators, moving walkways, elevators, and stairwell void cutouts without modifying the Revit model.</summary>
public sealed class VerticalImportPreviewHandler : IRpcHandler
{
    public string Method => "verticalImport.preview";

    public async Task<object?> HandleAsync(object? payload)
    {
        VerticalImportPlanRequest request = VerticalImportWork.Parse<VerticalImportPlanRequest>(payload);
        VerticalCirculationDocument sourceDoc = VerticalCirculationParser.Load(request.Path);
        return await RevitContext.Instance.InvokeWithDocumentAsync(doc =>
        {
            VerticalImportWork.Prepared prepared = VerticalImportWork.Prepare(doc, request, sourceDoc);
            return (object?)VerticalImportWork.Summarise(prepared);
        }).ConfigureAwait(false);
    }
}

/// <summary>Executes the planned vertical circulation import into the active Revit model within a single Undo group and writes an atomic link sidecar.</summary>
public sealed class VerticalImportApplyHandler : IRpcHandler
{
    public string Method => "verticalImport.apply";

    public async Task<object?> HandleAsync(object? payload)
    {
        VerticalImportPlanRequest request = VerticalImportWork.Parse<VerticalImportPlanRequest>(payload);
        VerticalCirculationDocument sourceDoc = VerticalCirculationParser.Load(request.Path);
        return await RevitContext.Instance.InvokeWithDocumentAsync(doc =>
        {
            VerticalImportWork.Prepared prepared = VerticalImportWork.Prepare(doc, request, sourceDoc);
            return (object?)VerticalImportWork.Apply(doc, prepared, request);
        }).ConfigureAwait(false);
    }
}

internal static class VerticalImportWork
{
    private const string DirectShapeApplicationId = KanizuBootstrapLegacySidecarMigrator.VerticalDirectShapeApplicationId;
    private const string VoidAdditionalHostSeparator = VerticalImportLinkFile.VoidAdditionalHostSeparator;
    private const double MinRunWidthFeet = 0.50d;
    private const double MinVoidOverlapSqFeet = 0.01d;
    private const double MillimetersToFeet = VerticalImportReferenceFrame.MetersToFeet / 1000.0d;
    private const double DefaultFallbackSlabThicknessFeet = 0.20d * VerticalImportReferenceFrame.MetersToFeet;

    private static readonly GeometryFactory NtsFactory = new();

    internal sealed class Prepared
    {
        public Prepared(
            VerticalCirculationDocument sourceDoc,
            VerticalImportPlan plan,
            VerticalImportPlanOptions options,
            VerticalImportLinkFile? existingLinkFile,
            string linkFilePath,
            StairsType? selectedStairType,
            List<VerticalImportWarning> extraWarnings)
        {
            SourceDoc = sourceDoc;
            Plan = plan;
            Options = options;
            ExistingLinkFile = existingLinkFile;
            LinkFilePath = linkFilePath;
            SelectedStairType = selectedStairType;
            ExtraWarnings = extraWarnings;
        }

        public VerticalCirculationDocument SourceDoc { get; }

        public VerticalImportPlan Plan { get; }

        public VerticalImportPlanOptions Options { get; }

        public VerticalImportLinkFile? ExistingLinkFile { get; }

        public string LinkFilePath { get; }

        public StairsType? SelectedStairType { get; }

        public List<VerticalImportWarning> ExtraWarnings { get; }
    }

    public static T Parse<T>(object? payload)
        where T : new()
    {
        return payload is JObject jObject ? jObject.ToObject<T>() ?? new T() : new T();
    }

    public static VerticalImportInspectResponse Inspect(
        Document doc,
        VerticalImportInspectRequest request,
        VerticalCirculationDocument sourceDoc)
    {
        List<VerticalImportWarning> warnings = new();
        List<VerticalImportTargetLevel> targetLevels = ReadTargetLevels(doc, out GisLevelOption[] modelLevels);
        IReadOnlyList<VerticalImportLevelMatch> levelMatches = VerticalImportLevelMatcher.MatchLevels(
            sourceDoc.Levels,
            targetLevels);

        List<StairsType> stairTypes = CollectStairTypes(doc);
        StairsType? defaultStairType = SelectDefaultStairType(stairTypes);
        VerticalImportTypeOption[] stairTypeOptions = stairTypes
            .Select(st => new VerticalImportTypeOption
            {
                Id = st.Id.Value,
                Name = st.Name ?? string.Empty,
                FamilyName = st.FamilyName ?? string.Empty,
                IsStarterKit = IsStarterKitStairType(st),
            })
            .ToArray();

        VerticalImportTypeOption[] circulationFamilies = CollectCirculationFamilies(doc);

        string linkPath = VerticalImportLinkFile.PathFor(request.Path);
        bool hasLinkFile = File.Exists(linkPath);

        if (ResolveReference(doc) is null)
        {
            warnings.Add(new VerticalImportWarning(
                "VI-CRS-002",
                "verticalImport.warn.notGeoreferenced",
                string.Empty,
                VerticalImportWarningSeverity.Warning,
                "Project is not georeferenced yet; local model coordinates will be used until Georeference Setup is completed."));
        }

        if (stairTypes.Count == 0)
        {
            warnings.Add(new VerticalImportWarning(
                "VI-ST-000",
                "verticalImport.warn.noStairTypes",
                string.Empty,
                VerticalImportWarningSeverity.Warning,
                "No Revit StairsType is loaded in this model; stairs will fall back to stepped DirectShape geometry."));
        }

        CheckMissingCirculationFamilies(sourceDoc, circulationFamilies, warnings);

        int stairCount = sourceDoc.Flights.Count(f => f.Recipe == VerticalFlightRecipe.Stairs);
        int escalatorCount = sourceDoc.Flights.Count(f => f.Recipe == VerticalFlightRecipe.Escalator);
        int movingWalkwayCount = sourceDoc.Flights.Count(f => f.Recipe == VerticalFlightRecipe.MovingWalkway);

        return new VerticalImportInspectResponse
        {
            StationName = sourceDoc.StationName,
            SchemaVersion = sourceDoc.SchemaVersion,
            OriginLon = sourceDoc.OriginWgs84.Lon,
            OriginLat = sourceDoc.OriginWgs84.Lat,
            OriginTpMeters = sourceDoc.OriginTpMeters,
            Levels = levelMatches.Select(ToLevelMappingDto).ToArray(),
            ModelLevels = modelLevels,
            StairTypes = stairTypeOptions,
            CirculationFamilies = circulationFamilies,
            DefaultStairTypeId = defaultStairType?.Id.Value,
            FlightCount = sourceDoc.Flights.Count,
            StairCount = stairCount,
            EscalatorCount = escalatorCount,
            MovingWalkwayCount = movingWalkwayCount,
            ElevatorCount = sourceDoc.Shafts.Count,
            VoidCount = sourceDoc.VoidedOpenings.Count,
            HasExistingLinkFile = hasLinkFile,
            ExistingLinkFilePath = hasLinkFile ? linkPath : null,
            Warnings = warnings.Select(ToWarningDto).ToArray(),
        };
    }

    public static Prepared Prepare(
        Document doc,
        VerticalImportPlanRequest request,
        VerticalCirculationDocument sourceDoc,
        VerticalImportLinkFile? existingLinkOverride = null,
        bool loadSidecarLinkFile = true)
    {
        List<VerticalImportWarning> extraWarnings = new();
        List<VerticalImportTargetLevel> targetLevels = ReadTargetLevels(doc, out _);

        PlateauImportReferenceContext? reference = ResolveReference(doc);
        VerticalImportReferenceFrame frame;
        if (reference is not null && reference.ProjectCrs.EpsgCode > 0)
        {
            frame = new VerticalImportReferenceFrame
            {
                ProjectEpsg = reference.ProjectCrs.EpsgCode,
                AnchorEastingMeters = reference.AnchorProjectedCoordinate.Easting,
                AnchorNorthingMeters = reference.AnchorProjectedCoordinate.Northing,
                AnchorElevationMeters = reference.AnchorElevationMeters,
                AnchorXFeet = reference.AnchorXFeet,
                AnchorYFeet = reference.AnchorYFeet,
                AnchorZFeet = reference.AnchorZFeet,
                SharedEastToLocalX = reference.SharedEastToLocalX,
                SharedEastToLocalY = reference.SharedEastToLocalY,
                SharedNorthToLocalX = reference.SharedNorthToLocalX,
                SharedNorthToLocalY = reference.SharedNorthToLocalY,
            };
        }
        else
        {
            frame = VerticalImportReferenceFrame.LocalIdentity();
            extraWarnings.Add(new VerticalImportWarning(
                "VI-CRS-002",
                "verticalImport.warn.notGeoreferenced",
                string.Empty,
                VerticalImportWarningSeverity.Warning,
                "Project is not georeferenced yet; using local ENU identity coordinates."));
        }

        List<StairsType> stairTypes = CollectStairTypes(doc);
        StairsType? selectedStairType = ResolveSelectedStairType(doc, request.StairTypeId, stairTypes);

        string linkPath = VerticalImportLinkFile.PathFor(request.Path);
        VerticalImportLinkFile? existingLink = existingLinkOverride
            ?? (loadSidecarLinkFile ? TryLoadExistingLinkFile(doc, linkPath, extraWarnings) : null);

        Dictionary<string, VerticalImportLinkElement> existingByUniqueId = IndexVerticalEntriesByUniqueId(existingLink);

        VerticalImportPlanOptions options = new()
        {
            IncludeStairs = request.IncludeStairs,
            IncludeEscalators = request.IncludeEscalators,
            IncludeMovingWalkways = request.IncludeMovingWalkways,
            IncludeElevators = request.IncludeElevators,
            IncludeVoidCutouts = request.IncludeVoidCutouts,
            UpdateExistingOnChange = request.UpdateExistingOnChange,
            DefaultStairTypeName = !string.IsNullOrWhiteSpace(selectedStairType?.Name)
                ? selectedStairType!.Name
                : VerticalImportPlanOptions.DefaultStairTypeNameValue,
            EscalatorFamilyName = !string.IsNullOrWhiteSpace(request.EscalatorFamilyName)
                ? request.EscalatorFamilyName.Trim()
                : VerticalImportPlanOptions.DefaultEscalatorFamilyName,
            MovingWalkwayFamilyName = !string.IsNullOrWhiteSpace(request.MovingWalkwayFamilyName)
                ? request.MovingWalkwayFamilyName.Trim()
                : VerticalImportPlanOptions.DefaultMovingWalkwayFamilyName,
            ElevatorFamilyName = !string.IsNullOrWhiteSpace(request.ElevatorFamilyName)
                ? request.ElevatorFamilyName.Trim()
                : VerticalImportPlanOptions.DefaultElevatorFamilyName,
            ElementExistsByUniqueId = uid => IsOwnedVerticalElementLive(doc, uid, existingByUniqueId),
        };

        if (request.MaxRiserHeightMeters.HasValue && request.MaxRiserHeightMeters.Value > 0.05d)
        {
            options.MaxRiserHeightMeters = request.MaxRiserHeightMeters.Value;
        }
        else if (selectedStairType is not null && selectedStairType.MaxRiserHeight > 0.05d)
        {
            options.MaxRiserHeightMeters = selectedStairType.MaxRiserHeight * VerticalImportReferenceFrame.FeetToMeters;
        }

        if (request.MinTreadDepthMeters.HasValue && request.MinTreadDepthMeters.Value > 0.05d)
        {
            options.MinTreadDepthMeters = request.MinTreadDepthMeters.Value;
        }
        else if (selectedStairType is not null && selectedStairType.MinTreadDepth > 0.05d)
        {
            options.MinTreadDepthMeters = selectedStairType.MinTreadDepth * VerticalImportReferenceFrame.FeetToMeters;
        }

        if (request.LevelOverrides is { Length: > 0 })
        {
            Dictionary<string, long> overrides = new(StringComparer.Ordinal);
            foreach (VerticalImportLevelOverride ov in request.LevelOverrides)
            {
                if (!string.IsNullOrWhiteSpace(ov.KanizuLevelId) && ov.RevitLevelId > 0)
                {
                    overrides[ov.KanizuLevelId.Trim()] = ov.RevitLevelId;
                }
            }

            if (overrides.Count > 0)
            {
                options.LevelOverridesByKanizuId = overrides;
            }
        }

        VerticalImportPlan plan = VerticalImportPlanner.Plan(
            sourceDoc,
            targetLevels,
            frame,
            options,
            existingLink);

        return new Prepared(sourceDoc, plan, options, existingLink, linkPath, selectedStairType, extraWarnings);
    }

    public static VerticalImportPreviewResponse Summarise(Prepared prepared)
    {
        VerticalImportPlan plan = prepared.Plan;
        List<VerticalImportPreviewItem> items = new(plan.TotalItems);

        foreach (StairPlan stair in plan.Stairs)
        {
            items.Add(new VerticalImportPreviewItem
            {
                Id = stair.Id,
                Name = stair.Name,
                Kind = "stairs",
                Shape = FormatShape(stair.Shape),
                BuildMode = stair.BuildMode.ToString(),
                Action = stair.Action.ToString(),
                BaseLevelName = stair.BaseLevelMatch?.TargetLevel?.Name ?? stair.BaseLevelMatch?.KanizuLevel.Name ?? string.Empty,
                TopLevelName = stair.TopLevelMatch?.TargetLevel?.Name ?? stair.TopLevelMatch?.KanizuLevel.Name ?? string.Empty,
                RiseMeters = Math.Round(stair.TotalRiseMeters, 3),
                WidthMeters = Math.Round(stair.WidthMeters, 3),
                LengthMeters = Math.Round(stair.LengthMeters, 3),
                RunCount = stair.Runs.Count,
                LandingCount = stair.Landings.Count,
                DesiredRisers = stair.TotalDesiredRisers,
                Direction = stair.Direction,
                FamilyOrTypeName = stair.StairTypeName,
                GisId = stair.Metadata.GisId,
                WarningKeys = stair.WarningKeys.ToArray(),
                Warnings = stair.Warnings.ToArray(),
            });
        }

        foreach (EscalatorPlacementPlan esc in plan.Escalators)
        {
            items.Add(ToEscalatorPreviewDto(esc, "escalator"));
        }

        foreach (EscalatorPlacementPlan mw in plan.MovingWalkways)
        {
            items.Add(ToEscalatorPreviewDto(mw, "movingwalkway"));
        }

        foreach (ElevatorShaftPlan elev in plan.Elevators)
        {
            items.Add(new VerticalImportPreviewItem
            {
                Id = elev.Id,
                Name = elev.Name,
                Kind = "elevator",
                Shape = "shaft",
                BuildMode = elev.Action == VerticalImportElementAction.Create || elev.Action == VerticalImportElementAction.Update
                    ? "FamilyInstance"
                    : "Skipped",
                Action = elev.Action.ToString(),
                BaseLevelName = elev.BaseLevelMatch?.TargetLevel?.Name ?? elev.BaseLevelMatch?.KanizuLevel.Name ?? string.Empty,
                TopLevelName = elev.TopLevelMatch?.TargetLevel?.Name ?? elev.TopLevelMatch?.KanizuLevel.Name ?? string.Empty,
                RiseMeters = Math.Round(elev.HeightMeters, 3),
                WidthMeters = Math.Round(elev.WidthMeters, 3),
                LengthMeters = Math.Round(elev.DepthMeters, 3),
                RunCount = elev.Stops.Count,
                LandingCount = 0,
                DesiredRisers = 0,
                Direction = string.Empty,
                FamilyOrTypeName = elev.FamilyName,
                GisId = elev.Metadata.GisId,
                WarningKeys = elev.WarningKeys.ToArray(),
                Warnings = elev.Warnings.ToArray(),
            });
        }

        VerticalImportVoidPreviewItem[] voids = plan.Voids
            .Select(v => new VerticalImportVoidPreviewItem
            {
                Id = v.Id,
                Reason = v.Reason,
                LevelName = v.TargetLevelMatch?.TargetLevel?.Name ?? v.TargetLevelMatch?.KanizuLevel.Name ?? string.Empty,
                AreaSquareMeters = Math.Round(v.AreaSquareMeters, 2),
                Action = v.Action.ToString(),
                SourceFlightId = v.SourceFlightId,
                SourceShaftId = v.SourceShaftId,
                WarningKeys = v.WarningKeys.ToArray(),
                Warnings = v.Warnings.ToArray(),
            })
            .ToArray();

        List<VerticalImportWarningItem> warnings = prepared.ExtraWarnings
            .Concat(plan.Warnings)
            .Select(ToWarningDto)
            .ToList();

        return new VerticalImportPreviewResponse
        {
            StationName = plan.StationName,
            TotalItems = plan.TotalItems,
            CreateCount = plan.CreateCount,
            UpdateCount = plan.UpdateCount,
            SkipCount = plan.SkipCount,
            NativeStairCount = plan.NativeStairCount,
            FallbackStairCount = plan.FallbackStairCount,
            EscalatorCount = plan.Escalators.Count(e => IsActionable(e.Action)),
            MovingWalkwayCount = plan.MovingWalkways.Count(m => IsActionable(m.Action)),
            ElevatorCount = plan.Elevators.Count(e => IsActionable(e.Action)),
            VoidCount = plan.Voids.Count(v => IsActionable(v.Action)),
            UnmatchedLevelCount = plan.UnmatchedLevelCount,
            LevelMappings = plan.LevelMatches.Select(ToLevelMappingDto).ToArray(),
            Items = items.ToArray(),
            Voids = voids,
            Warnings = warnings.ToArray(),
        };
    }

    public static VerticalImportApplyResponse Apply(
        Document doc,
        Prepared prepared,
        VerticalImportPlanRequest request)
    {
        return Apply(doc, prepared, request, useOuterTransactionGroup: false, persistSidecarFile: true, out _);
    }

    public static VerticalImportApplyResponse Apply(
        Document doc,
        Prepared prepared,
        VerticalImportPlanRequest request,
        bool useOuterTransactionGroup,
        bool persistSidecarFile,
        out VerticalImportLinkFile? updatedLinkFile)
    {
        VerticalImportPlan plan = prepared.Plan;
        List<VerticalImportApplyResultItem> results = new();
        List<VerticalImportWarning> warnings = new(prepared.ExtraWarnings);
        warnings.AddRange(plan.Warnings);

        Dictionary<string, VerticalImportLinkElement> previousById = prepared.ExistingLinkFile is not null
            ? prepared.ExistingLinkFile.IndexByCanonicalId()
            : new Dictionary<string, VerticalImportLinkElement>(StringComparer.Ordinal);
        List<VerticalImportLinkElement> previousElements = prepared.ExistingLinkFile?.Elements ?? new List<VerticalImportLinkElement>();

        VerticalImportLinkFile nextLink = new()
        {
            CreatedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            Source = new VerticalImportLinkSource
            {
                Path = request.Path,
                Schema = plan.SourceSchema,
                SchemaVersion = plan.SourceSchemaVersion,
                StationName = plan.StationName,
                ProjectEpsg = plan.ProjectEpsg,
            },
            Model = new VerticalImportLinkModel
            {
                ModelId = ResolveDocumentModelId(doc),
                Title = doc.Title ?? string.Empty,
                Path = doc.PathName ?? string.Empty,
            },
        };

        int created = 0;
        int updated = 0;
        int skipped = 0;
        int failed = 0;
        int stairsCreated = 0;
        int escalatorsCreated = 0;
        int movingWalkwaysCreated = 0;
        int elevatorsCreated = 0;
        int voidsCreated = 0;
        HashSet<string> preDeletedCanonicalIds = new(StringComparer.Ordinal);
        HashSet<string> replacedCanonicalIds = new(StringComparer.Ordinal);
        List<string> failedItemIds = new();

        WarningCollector swallower = new();

        TransactionGroup? ownedGroup = useOuterTransactionGroup ? null : new TransactionGroup(doc, "Import vertical circulation");
        try
        {
            if (ownedGroup is not null && ownedGroup.Start() != TransactionStatus.Started)
            {
                throw new InvalidOperationException("Revit failed to start the vertical circulation import transaction group.");
            }

            // 1. Delete previously linked elements marked for Update (and any upgraded FallbackDirectShape families).
            HashSet<string> updateCanonicalIds = CollectIdsToDeleteBeforeCreate(doc, plan, previousById);
            if (updateCanonicalIds.Count > 0)
            {
                RunTransaction(doc, "Remove updated vertical circulation elements", swallower, () =>
                {
                    foreach (VerticalImportLinkElement prev in previousElements)
                    {
                        if (ShouldDeletePreviousEntry(prev.CanonicalId, updateCanonicalIds)
                            && DeleteLinkedElement(doc, prev))
                        {
                            string baseId = VerticalImportLinkFile.GetBaseCanonicalId(prev.CanonicalId);
                            if (baseId.Length > 0)
                            {
                                preDeletedCanonicalIds.Add(baseId);
                            }
                        }
                    }
                });
            }

            // 2. Stairs (native StairsEditScope MUST run outside any active Transaction, inside TransactionGroup).
            foreach (StairPlan stair in plan.Stairs)
            {
                if (!IsActionable(stair.Action))
                {
                    skipped++;
                    CarryOverOrRecordSkip(nextLink, previousById, stair.Id, "stairs", stair.Action);
                    results.Add(SkippedResult(stair.Id, "stairs", stair.Action, stair.BuildMode.ToString(), previousById));
                    continue;
                }

                StairExecutionOutcome outcome = ExecuteStair(doc, stair, prepared.SelectedStairType, swallower, warnings);
                if (outcome.Element is null)
                {
                    failed++;
                    failedItemIds.Add(stair.Id);
                    nextLink.Skipped.Add(new VerticalImportLinkSkipped
                    {
                        CanonicalId = stair.Id,
                        Kind = "stairs",
                        Reason = "Failed",
                    });
                    results.Add(new VerticalImportApplyResultItem
                    {
                        Id = stair.Id,
                        Kind = "stairs",
                        Action = stair.Action.ToString(),
                        Status = "Failed",
                        BuildMode = outcome.ActualBuildMode,
                        Message = outcome.Message,
                    });
                    continue;
                }

                if (preDeletedCanonicalIds.Contains(stair.Id))
                {
                    replacedCanonicalIds.Add(stair.Id);
                }

                bool isUpdate = stair.Action == VerticalImportElementAction.Update;
                if (isUpdate)
                {
                    updated++;
                }
                else
                {
                    created++;
                }

                stairsCreated++;
                nextLink.Elements.Add(new VerticalImportLinkElement
                {
                    CanonicalId = stair.Id,
                    Kind = "stairs",
                    GisId = stair.Metadata.GisId,
                    GisRevitKey = stair.Metadata.GisRevitKey,
                    SourceUnitIds = stair.Metadata.SourceUnitIds.ToList(),
                    ElementUniqueId = outcome.Element.UniqueId,
                    ElementId = outcome.Element.Id.Value,
                    BuildMode = outcome.ActualBuildMode,
                    FamilyOrTypeName = prepared.SelectedStairType?.Name ?? stair.StairTypeName,
                    BaseLevelId = stair.BaseLevelMatch?.KanizuLevel.LevelId ?? string.Empty,
                    TopLevelId = stair.TopLevelMatch?.KanizuLevel.LevelId,
                    ContentHash = stair.Metadata.ContentHash,
                });
                results.Add(new VerticalImportApplyResultItem
                {
                    Id = stair.Id,
                    Kind = "stairs",
                    Action = stair.Action.ToString(),
                    Status = isUpdate ? "Updated" : "Created",
                    ElementId = outcome.Element.Id.Value,
                    UniqueId = outcome.Element.UniqueId,
                    BuildMode = outcome.ActualBuildMode,
                    Message = outcome.Message,
                });
            }

            // 3. Escalators, moving walkways, elevators, and stairwell void cutouts in a single Transaction.
            bool hasNonStairWork =
                plan.Escalators.Any(e => IsActionable(e.Action) || ShouldUpgradeFallbackFamily(doc, e.Action, e.Id, e.FamilyName, previousById)) ||
                plan.MovingWalkways.Any(m => IsActionable(m.Action) || ShouldUpgradeFallbackFamily(doc, m.Action, m.Id, m.FamilyName, previousById)) ||
                plan.Elevators.Any(e => IsActionable(e.Action) || ShouldUpgradeFallbackFamily(doc, e.Action, e.Id, e.FamilyName, previousById)) ||
                plan.Voids.Any(v => IsActionable(v.Action));

            if (hasNonStairWork)
            {
                RunTransaction(doc, "Place vertical circulation families and slab openings", swallower, () =>
                {
                    // Escalators
                    foreach (EscalatorPlacementPlan esc in plan.Escalators)
                    {
                        bool upgradeFallback = ShouldUpgradeFallbackFamily(doc, esc.Action, esc.Id, esc.FamilyName, previousById);
                        VerticalImportElementAction effectiveAction = upgradeFallback ? VerticalImportElementAction.Update : esc.Action;
                        if (!IsActionable(effectiveAction))
                        {
                            skipped++;
                            CarryOverOrRecordSkip(nextLink, previousById, esc.Id, "escalator", effectiveAction);
                            results.Add(SkippedResult(esc.Id, "escalator", effectiveAction, "FamilyInstance", previousById));
                            continue;
                        }

                        ElementExecutionOutcome outcome = ExecuteEscalatorOrWalkway(doc, esc, swallower, warnings);
                        RecordExecutionOutcome(
                            outcome,
                            esc.Id,
                            "escalator",
                            effectiveAction,
                            esc.Metadata,
                            esc.FamilyName,
                            esc.BaseLevelMatch?.KanizuLevel.LevelId ?? string.Empty,
                            esc.TopLevelMatch?.KanizuLevel.LevelId,
                            nextLink,
                            results,
                            preDeletedCanonicalIds,
                            replacedCanonicalIds,
                            failedItemIds,
                            ref created,
                            ref updated,
                            ref failed,
                            ref escalatorsCreated);
                    }

                    // Moving walkways
                    foreach (EscalatorPlacementPlan mw in plan.MovingWalkways)
                    {
                        bool upgradeFallback = ShouldUpgradeFallbackFamily(doc, mw.Action, mw.Id, mw.FamilyName, previousById);
                        VerticalImportElementAction effectiveAction = upgradeFallback ? VerticalImportElementAction.Update : mw.Action;
                        if (!IsActionable(effectiveAction))
                        {
                            skipped++;
                            CarryOverOrRecordSkip(nextLink, previousById, mw.Id, "movingwalkway", effectiveAction);
                            results.Add(SkippedResult(mw.Id, "movingwalkway", effectiveAction, "FamilyInstance", previousById));
                            continue;
                        }

                        ElementExecutionOutcome outcome = ExecuteEscalatorOrWalkway(doc, mw, swallower, warnings);
                        RecordExecutionOutcome(
                            outcome,
                            mw.Id,
                            "movingwalkway",
                            effectiveAction,
                            mw.Metadata,
                            mw.FamilyName,
                            mw.BaseLevelMatch?.KanizuLevel.LevelId ?? string.Empty,
                            mw.TopLevelMatch?.KanizuLevel.LevelId,
                            nextLink,
                            results,
                            preDeletedCanonicalIds,
                            replacedCanonicalIds,
                            failedItemIds,
                            ref created,
                            ref updated,
                            ref failed,
                            ref movingWalkwaysCreated);
                    }

                    // Elevators
                    foreach (ElevatorShaftPlan elev in plan.Elevators)
                    {
                        bool upgradeFallback = ShouldUpgradeFallbackFamily(doc, elev.Action, elev.Id, elev.FamilyName, previousById);
                        VerticalImportElementAction effectiveAction = upgradeFallback ? VerticalImportElementAction.Update : elev.Action;
                        if (!IsActionable(effectiveAction))
                        {
                            skipped++;
                            CarryOverOrRecordSkip(nextLink, previousById, elev.Id, "elevator", effectiveAction);
                            results.Add(SkippedResult(elev.Id, "elevator", effectiveAction, "FamilyInstance", previousById));
                            continue;
                        }

                        ElementExecutionOutcome outcome = ExecuteElevator(doc, elev, swallower, warnings);
                        RecordExecutionOutcome(
                            outcome,
                            elev.Id,
                            "elevator",
                            effectiveAction,
                            elev.Metadata,
                            elev.FamilyName,
                            elev.BaseLevelMatch?.KanizuLevel.LevelId ?? string.Empty,
                            elev.TopLevelMatch?.KanizuLevel.LevelId,
                            nextLink,
                            results,
                            preDeletedCanonicalIds,
                            replacedCanonicalIds,
                            failedItemIds,
                            ref created,
                            ref updated,
                            ref failed,
                            ref elevatorsCreated);
                    }

                    // Stairwell & shaft floor void cutouts
                    Dictionary<long, List<(Floor Floor, NtsGeometry Outline)>> floorsByLevelCache = new();
                    foreach (StairwellVoidPlan voidPlan in plan.Voids)
                    {
                        if (!IsActionable(voidPlan.Action))
                        {
                            bool carried = CarryOverVoidOrRecordSkip(doc, nextLink, previousElements, voidPlan.Id, voidPlan.Action);
                            if (voidPlan.Action == VerticalImportElementAction.SkipExisting && !carried)
                            {
                                failed++;
                                failedItemIds.Add(voidPlan.Id);
                                results.Add(new VerticalImportApplyResultItem
                                {
                                    Id = voidPlan.Id,
                                    Kind = "void",
                                    Action = voidPlan.Action.ToString(),
                                    Status = "Failed",
                                    BuildMode = "Opening",
                                    Message = $"Void '{voidPlan.Id}' could not verify live Revit existence for all linked host openings.",
                                });
                            }
                            else
                            {
                                skipped++;
                                results.Add(SkippedResult(voidPlan.Id, "void", voidPlan.Action, "Opening", previousById));
                            }

                            continue;
                        }

                        VoidExecutionOutcome voidOutcome = ExecuteVoidCutout(doc, voidPlan, floorsByLevelCache, warnings);
                        if (voidOutcome.Openings.Count == 0)
                        {
                            if (voidOutcome.NoHostFloorFound)
                            {
                                skipped++;
                                nextLink.Skipped.Add(new VerticalImportLinkSkipped
                                {
                                    CanonicalId = voidPlan.Id,
                                    Kind = "void",
                                    Reason = "NoHostFloor",
                                });
                                results.Add(new VerticalImportApplyResultItem
                                {
                                    Id = voidPlan.Id,
                                    Kind = "void",
                                    Action = voidPlan.Action.ToString(),
                                    Status = "Skipped",
                                    BuildMode = "Opening",
                                    Message = voidOutcome.Message,
                                });
                            }
                            else
                            {
                                failed++;
                                failedItemIds.Add(voidPlan.Id);
                                nextLink.Skipped.Add(new VerticalImportLinkSkipped
                                {
                                    CanonicalId = voidPlan.Id,
                                    Kind = "void",
                                    Reason = "Failed",
                                });
                                results.Add(new VerticalImportApplyResultItem
                                {
                                    Id = voidPlan.Id,
                                    Kind = "void",
                                    Action = voidPlan.Action.ToString(),
                                    Status = "Failed",
                                    BuildMode = "Opening",
                                    Message = voidOutcome.Message,
                                });
                            }

                            continue;
                        }

                        if (preDeletedCanonicalIds.Contains(voidPlan.Id))
                        {
                            replacedCanonicalIds.Add(voidPlan.Id);
                        }

                        bool isUpdate = voidPlan.Action == VerticalImportElementAction.Update;
                        if (isUpdate)
                        {
                            updated++;
                        }
                        else
                        {
                            created++;
                        }

                        voidsCreated++;
                        for (int i = 0; i < voidOutcome.Openings.Count; i++)
                        {
                            (Opening opening, long hostFloorId) = voidOutcome.Openings[i];
                            nextLink.Elements.Add(new VerticalImportLinkElement
                            {
                                CanonicalId = i == 0
                                    ? voidPlan.Id
                                    : $"{voidPlan.Id}{VoidAdditionalHostSeparator}{hostFloorId}",
                                Kind = "void",
                                GisId = voidPlan.SourceUnitId,
                                ElementUniqueId = opening.UniqueId,
                                ElementId = opening.Id.Value,
                                BuildMode = "Opening",
                                FamilyOrTypeName = voidPlan.Reason,
                                BaseLevelId = voidPlan.TargetLevelMatch?.KanizuLevel.LevelId ?? string.Empty,
                                ContentHash = voidPlan.ContentHash,
                            });
                        }

                        Opening primary = voidOutcome.Openings[0].Opening;
                        results.Add(new VerticalImportApplyResultItem
                        {
                            Id = voidPlan.Id,
                            Kind = "void",
                            Action = voidPlan.Action.ToString(),
                            Status = isUpdate ? "Updated" : "Created",
                            ElementId = primary.Id.Value,
                            UniqueId = primary.UniqueId,
                            BuildMode = "Opening",
                            Message = voidOutcome.Message,
                        });
                    }
                });
            }
            else
            {
                // Still record skipped items for non-stair categories so preview/apply totals stay consistent.
                foreach (EscalatorPlacementPlan esc in plan.Escalators)
                {
                    skipped++;
                    CarryOverOrRecordSkip(nextLink, previousById, esc.Id, "escalator", esc.Action);
                    results.Add(SkippedResult(esc.Id, "escalator", esc.Action, "FamilyInstance", previousById));
                }

                foreach (EscalatorPlacementPlan mw in plan.MovingWalkways)
                {
                    skipped++;
                    CarryOverOrRecordSkip(nextLink, previousById, mw.Id, "movingwalkway", mw.Action);
                    results.Add(SkippedResult(mw.Id, "movingwalkway", mw.Action, "FamilyInstance", previousById));
                }

                foreach (ElevatorShaftPlan elev in plan.Elevators)
                {
                    skipped++;
                    CarryOverOrRecordSkip(nextLink, previousById, elev.Id, "elevator", elev.Action);
                    results.Add(SkippedResult(elev.Id, "elevator", elev.Action, "FamilyInstance", previousById));
                }

                foreach (StairwellVoidPlan voidPlan in plan.Voids)
                {
                    bool carried = CarryOverVoidOrRecordSkip(doc, nextLink, previousElements, voidPlan.Id, voidPlan.Action);
                    if (voidPlan.Action == VerticalImportElementAction.SkipExisting && !carried)
                    {
                        failed++;
                        failedItemIds.Add(voidPlan.Id);
                        results.Add(new VerticalImportApplyResultItem
                        {
                            Id = voidPlan.Id,
                            Kind = "void",
                            Action = voidPlan.Action.ToString(),
                            Status = "Failed",
                            BuildMode = "Opening",
                            Message = $"Void '{voidPlan.Id}' could not verify live Revit existence for all linked host openings.",
                        });
                    }
                    else
                    {
                        skipped++;
                        results.Add(SkippedResult(voidPlan.Id, "void", voidPlan.Action, "Opening", previousById));
                    }
                }
            }

            // P0-2: Never assimilate partial destruction when any replacement failed or went missing after pre-delete.
            StandaloneImportSafety.EnsureReplacementsSucceededAfterPreDelete(
                "vertical-circulation",
                new StandaloneReplacementOutcome(preDeletedCanonicalIds, replacedCanonicalIds, failedItemIds));

            if (ownedGroup is not null)
            {
                TransactionStatus assimilateStatus = ownedGroup.Assimilate();
                if (assimilateStatus != TransactionStatus.Committed)
                {
                    throw new InvalidOperationException(
                        $"Revit did not assimilate the vertical circulation import transaction group (status: {assimilateStatus}).");
                }
            }
        }
        catch (Exception ex)
        {
            if (ownedGroup is not null && ownedGroup.GetStatus() == TransactionStatus.Started)
            {
                TransactionStatus rollbackStatus = ownedGroup.RollBack();
                if (rollbackStatus != TransactionStatus.RolledBack)
                {
                    throw new InvalidOperationException(
                        $"{ex.Message} Additionally, rolling back the vertical circulation import transaction group returned status '{rollbackStatus}'.",
                        ex);
                }
            }

            throw;
        }
        finally
        {
            ownedGroup?.Dispose();
        }

        updatedLinkFile = nextLink;
        string? savedLinkPath = null;
        if (persistSidecarFile)
        {
            try
            {
                nextLink.Save(prepared.LinkFilePath);
                savedLinkPath = prepared.LinkFilePath;
            }
            catch (Exception ex)
            {
                warnings.Add(new VerticalImportWarning(
                    "VI-LINK-002",
                    "verticalImport.warn.linkSaveFailed",
                    string.Empty,
                    VerticalImportWarningSeverity.Warning,
                    $"Vertical circulation was imported, but the link file could not be written: {ex.Message}"));
            }
        }

        if (swallower.WarningCount > 0)
        {
            warnings.Add(new VerticalImportWarning(
                "VI-REVIT-001",
                "verticalImport.warn.revitWarningsSuppressed",
                string.Empty,
                VerticalImportWarningSeverity.Info,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Revit raised {0} warning(s) while building vertical circulation.",
                    swallower.WarningCount)));
        }

        return new VerticalImportApplyResponse
        {
            Created = created,
            Updated = updated,
            Skipped = skipped,
            Failed = failed,
            StairsCreated = stairsCreated,
            EscalatorsCreated = escalatorsCreated,
            MovingWalkwaysCreated = movingWalkwaysCreated,
            ElevatorsCreated = elevatorsCreated,
            VoidsCreated = voidsCreated,
            LinkFilePath = savedLinkPath,
            Results = results.ToArray(),
            Warnings = warnings.Select(ToWarningDto).ToArray(),
        };
    }

    private sealed class StairExecutionOutcome
    {
        public Element? Element { get; set; }

        public string ActualBuildMode { get; set; } = string.Empty;

        public string Message { get; set; } = string.Empty;
    }

    private sealed class ElementExecutionOutcome
    {
        public Element? Element { get; set; }

        public string ActualBuildMode { get; set; } = string.Empty;

        public string Message { get; set; } = string.Empty;
    }

    private sealed class VoidExecutionOutcome
    {
        public List<(Opening Opening, long HostFloorId)> Openings { get; } = new();

        public bool NoHostFloorFound { get; set; }

        public string Message { get; set; } = string.Empty;
    }

    private static StairExecutionOutcome ExecuteStair(
        Document doc,
        StairPlan stair,
        StairsType? selectedStairType,
        WarningCollector swallower,
        List<VerticalImportWarning> warnings)
    {
        Level? baseLevel = stair.BaseLevelMatch?.TargetLevel is not null
            ? doc.GetElement(new ElementId(stair.BaseLevelMatch.TargetLevel.ElementId)) as Level
            : null;
        Level? topLevel = stair.TopLevelMatch?.TargetLevel is not null
            ? doc.GetElement(new ElementId(stair.TopLevelMatch.TargetLevel.ElementId)) as Level
            : null;

        // Try native straight runs when planned as NativeStraightRuns and both levels & a StairsType exist.
        if (stair.BuildMode == StairBuildMode.NativeStraightRuns &&
            baseLevel is not null &&
            topLevel is not null &&
            selectedStairType is not null &&
            stair.Runs.Count > 0)
        {
            if (TryBuildNativeStraightStairs(doc, stair, baseLevel, topLevel, selectedStairType, swallower, out Stairs? nativeStairs, out string? nativeError))
            {
                RunTransaction(doc, "Stamp stair metadata", swallower, () =>
                    StampSharedParameters(nativeStairs!, stair.Id, stair.Metadata, stair.BaseLevelMatch?.KanizuLevel.LevelId));
                return new StairExecutionOutcome
                {
                    Element = nativeStairs,
                    ActualBuildMode = StairBuildMode.NativeStraightRuns.ToString(),
                };
            }

            warnings.Add(new VerticalImportWarning(
                "VI-ST-010",
                "verticalImport.warn.stairNativeFailedFallback",
                stair.Id,
                VerticalImportWarningSeverity.Warning,
                $"Native stair creation for '{stair.Id}' failed ({nativeError}); attempting fallback."));
        }

        // Try sketched run fallback when planned as FallbackSketchedRun (or native failed on single straight run).
        if ((stair.BuildMode == StairBuildMode.FallbackSketchedRun || stair.BuildMode == StairBuildMode.NativeStraightRuns) &&
            baseLevel is not null &&
            topLevel is not null &&
            selectedStairType is not null &&
            stair.Runs.Count == 1)
        {
            if (TryBuildSketchedRunStairs(doc, stair, baseLevel, topLevel, selectedStairType, swallower, out Stairs? sketchedStairs, out _))
            {
                RunTransaction(doc, "Stamp sketched stair metadata", swallower, () =>
                    StampSharedParameters(sketchedStairs!, stair.Id, stair.Metadata, stair.BaseLevelMatch?.KanizuLevel.LevelId));
                return new StairExecutionOutcome
                {
                    Element = sketchedStairs,
                    ActualBuildMode = StairBuildMode.FallbackSketchedRun.ToString(),
                    Message = "Built with sketched stair run fallback.",
                };
            }
        }

        // Graceful stepped DirectShape fallback (never crash the import on tight/irregular/stub stairs!).
        DirectShape? directShape = null;
        string? dsError = null;
        RunTransaction(doc, "Create stepped DirectShape stair fallback", swallower, () =>
        {
            directShape = TryCreateSteppedStairDirectShape(doc, stair, out dsError);
            if (directShape is not null)
            {
                StampSharedParameters(directShape, stair.Id, stair.Metadata, stair.BaseLevelMatch?.KanizuLevel.LevelId ?? stair.TopLevelMatch?.KanizuLevel.LevelId);
            }
        });

        if (directShape is not null)
        {
            if (stair.BuildMode == StairBuildMode.NativeStraightRuns)
            {
                warnings.Add(new VerticalImportWarning(
                    "VI-ST-011",
                    "verticalImport.warn.stairDirectShapeFallbackUsed",
                    stair.Id,
                    VerticalImportWarningSeverity.Warning,
                    $"Stair '{stair.Id}' fell back to stepped DirectShape geometry."));
            }

            return new StairExecutionOutcome
            {
                Element = directShape,
                ActualBuildMode = StairBuildMode.FallbackSteppedDirectShape.ToString(),
                Message = "Built as stepped DirectShape fallback.",
            };
        }

        warnings.Add(new VerticalImportWarning(
            "VI-ST-012",
            "verticalImport.warn.stairBuildFailed",
            stair.Id,
            VerticalImportWarningSeverity.Error,
            $"Stair '{stair.Id}' could not be built: {dsError ?? "unknown error"}."));

        return new StairExecutionOutcome
        {
            Element = null,
            ActualBuildMode = StairBuildMode.Skipped.ToString(),
            Message = dsError ?? "Failed to create stair.",
        };
    }

    private static bool TryBuildNativeStraightStairs(
        Document doc,
        StairPlan stair,
        Level baseLevel,
        Level topLevel,
        StairsType stairsType,
        WarningCollector swallower,
        out Stairs? createdStairs,
        out string? error)
    {
        createdStairs = null;
        error = null;
        double shortCurveTol = doc.Application.ShortCurveTolerance;

        StairsEditScope? scope = null;
        try
        {
            scope = new StairsEditScope(doc, $"Create native stairs {stair.Id}");
            ElementId stairsId = scope.Start(baseLevel.Id, topLevel.Id);

            bool txCommitted;
            using (RevitTransaction tx = new(doc, "Build native stair runs and landings"))
            {
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(swallower);
                tx.SetFailureHandlingOptions(fho);
                tx.Start();

                Stairs? stairs = doc.GetElement(stairsId) as Stairs;
                if (stairs is null)
                {
                    tx.RollBack();
                    scope.Cancel();
                    error = "Stairs element could not be resolved inside StairsEditScope.";
                    return false;
                }

                if (stairs.GetTypeId() != stairsType.Id)
                {
                    stairs.ChangeTypeId(stairsType.Id);
                }

                if (stair.TotalDesiredRisers > 1)
                {
                    Parameter? desiredRisersParam = stairs.get_Parameter(BuiltInParameter.STAIRS_DESIRED_NUM_RISERS);
                    if (desiredRisersParam is not null && !desiredRisersParam.IsReadOnly)
                    {
                        desiredRisersParam.Set(stair.TotalDesiredRisers);
                    }
                }

                double plannedTreadFeet = stair.Runs
                    .Where(r => r.ActualTreadDepthFeet > 1e-4d)
                    .Select(r => r.ActualTreadDepthFeet)
                    .DefaultIfEmpty(0.0d)
                    .Min();
                if (plannedTreadFeet > 1e-4d)
                {
                    double targetTreadFeet = Math.Max(stairsType.MinTreadDepth, plannedTreadFeet);
                    try
                    {
                        Parameter? treadParam = stairs.get_Parameter(BuiltInParameter.STAIRS_ACTUAL_TREAD_DEPTH);
                        if (treadParam is not null && !treadParam.IsReadOnly)
                        {
                            treadParam.Set(targetTreadFeet);
                        }
                        else
                        {
                            stairs.ActualTreadDepth = targetTreadFeet;
                        }
                    }
                    catch
                    {
                        // Some stair types lock or clamp actual tread depth; proceed safely with type default.
                    }
                }

                foreach (StairRunPlan runPlan in stair.Runs)
                {
                    double runZ = baseLevel.ProjectElevation + runPlan.BaseOffsetFromStairFeet;
                    XYZ start = new(runPlan.Start.XFeet, runPlan.Start.YFeet, runZ);
                    XYZ end = new(runPlan.End.XFeet, runPlan.End.YFeet, runZ);
                    if (start.DistanceTo(end) <= shortCurveTol * 2.0d)
                    {
                        throw new InvalidOperationException("Stair run centerline is shorter than Revit tolerance.");
                    }

                    Line locationPath = Line.CreateBound(start, end);
                    StairsRun run = StairsRun.CreateStraightRun(
                        doc,
                        stairsId,
                        locationPath,
                        StairsRunJustification.Center);
                    run.ActualRunWidth = Math.Max(MinRunWidthFeet, runPlan.WidthFeet);
                    if (runPlan.BaseOffsetFromStairFeet > 1e-4d)
                    {
                        run.BaseElevation = runPlan.BaseOffsetFromStairFeet;
                    }
                }

                foreach (StairLandingPlan landingPlan in stair.Landings)
                {
                    double landingZ = baseLevel.ProjectElevation + landingPlan.OffsetFromStairFeet;
                    CurveLoop? loop = BuildCurveLoop(landingPlan.BoundaryRing, landingZ, shortCurveTol);
                    if (loop is not null)
                    {
                        StairsLanding.CreateSketchedLanding(
                            doc,
                            stairsId,
                            loop,
                            landingPlan.OffsetFromStairFeet);
                    }
                }

                txCommitted = tx.Commit() == TransactionStatus.Committed;
            }

            if (!txCommitted)
            {
                scope.Cancel();
                error = "Inner stair run transaction did not commit.";
                return false;
            }

            StairsFailuresPreprocessor scopePreprocessor = new(swallower);
            scope.Commit(scopePreprocessor);
            if (scopePreprocessor.HasError)
            {
                error = scopePreprocessor.LastError ?? "StairsEditScope commit failed.";
                return false;
            }

            createdStairs = doc.GetElement(stairsId) as Stairs;
            if (createdStairs is null)
            {
                error = "Committed stair element could not be retrieved.";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            if (scope is not null && scope.IsActive)
            {
                try { scope.Cancel(); } catch { }
            }

            error = ex.Message;
            return false;
        }
        finally
        {
            scope?.Dispose();
        }
    }

    private static bool TryBuildSketchedRunStairs(
        Document doc,
        StairPlan stair,
        Level baseLevel,
        Level topLevel,
        StairsType stairsType,
        WarningCollector swallower,
        out Stairs? createdStairs,
        out string? error)
    {
        createdStairs = null;
        error = null;
        if (stair.Runs.Count != 1)
        {
            error = "Sketched run fallback requires a single straight run.";
            return false;
        }

        StairRunPlan runPlan = stair.Runs[0];
        double shortCurveTol = doc.Application.ShortCurveTolerance;
        double runZ = baseLevel.ProjectElevation + runPlan.BaseOffsetFromStairFeet;
        XYZ start = new(runPlan.Start.XFeet, runPlan.Start.YFeet, runZ);
        XYZ end = new(runPlan.End.XFeet, runPlan.End.YFeet, runZ);
        double length = start.DistanceTo(end);
        double halfWidth = Math.Max(MinRunWidthFeet, runPlan.WidthFeet) * 0.5d;
        int risers = Math.Max(2, runPlan.DesiredRisers);

        if (length <= shortCurveTol * 4.0d || halfWidth <= shortCurveTol * 2.0d)
        {
            error = "Stair dimensions are too small for sketched run.";
            return false;
        }

        XYZ u = (end - start).Normalize();
        XYZ v = new(-u.Y, u.X, 0.0d);

        XYZ sLeft = start + (v * halfWidth);
        XYZ eLeft = end + (v * halfWidth);
        XYZ sRight = start - (v * halfWidth);
        XYZ eRight = end - (v * halfWidth);

        IList<Curve> boundaries = new List<Curve>
        {
            Line.CreateBound(sLeft, eLeft),
            Line.CreateBound(sRight, eRight),
        };

        IList<Curve> riserCurves = new List<Curve>(risers);
        for (int i = 0; i < risers; i++)
        {
            double frac = risers > 1 ? (double)i / (risers - 1) : 0.0d;
            XYZ pLeft = sLeft + (u * (length * frac));
            XYZ pRight = sRight + (u * (length * frac));
            if (pLeft.DistanceTo(pRight) > shortCurveTol * 2.0d)
            {
                riserCurves.Add(Line.CreateBound(pLeft, pRight));
            }
        }

        IList<Curve> pathCurves = new List<Curve> { Line.CreateBound(start, end) };

        StairsEditScope? scope = null;
        try
        {
            scope = new StairsEditScope(doc, $"Create sketched stairs {stair.Id}");
            ElementId stairsId = scope.Start(baseLevel.Id, topLevel.Id);

            bool txCommitted;
            using (RevitTransaction tx = new(doc, "Build sketched stair run"))
            {
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(swallower);
                tx.SetFailureHandlingOptions(fho);
                tx.Start();

                Stairs? stairs = doc.GetElement(stairsId) as Stairs;
                if (stairs is null)
                {
                    tx.RollBack();
                    scope.Cancel();
                    error = "Stairs element could not be resolved.";
                    return false;
                }

                if (stairs.GetTypeId() != stairsType.Id)
                {
                    stairs.ChangeTypeId(stairsType.Id);
                }

                StairsRun.CreateSketchedRun(
                    doc,
                    stairsId,
                    runPlan.BaseOffsetFromStairFeet,
                    boundaries,
                    riserCurves,
                    pathCurves);

                txCommitted = tx.Commit() == TransactionStatus.Committed;
            }

            if (!txCommitted)
            {
                scope.Cancel();
                error = "Sketched run transaction did not commit.";
                return false;
            }

            StairsFailuresPreprocessor scopePreprocessor = new(swallower);
            scope.Commit(scopePreprocessor);
            if (scopePreprocessor.HasError)
            {
                error = scopePreprocessor.LastError ?? "StairsEditScope commit failed.";
                return false;
            }

            createdStairs = doc.GetElement(stairsId) as Stairs;
            return createdStairs is not null;
        }
        catch (Exception ex)
        {
            if (scope is not null && scope.IsActive)
            {
                try { scope.Cancel(); } catch { }
            }

            error = ex.Message;
            return false;
        }
        finally
        {
            scope?.Dispose();
        }
    }

    private static DirectShape? TryCreateSteppedStairDirectShape(Document doc, StairPlan stair, out string? error)
    {
        error = null;
        try
        {
            double shortCurveTol = doc.Application.ShortCurveTolerance;
            List<GeometryObject> solids = new();

            // Build clean stepped riser solids for each run + landing slabs when runs are available.
            if (stair.Runs.Count > 0)
            {
                foreach (StairRunPlan run in stair.Runs)
                {
                    int steps = Math.Max(2, Math.Min(48, run.DesiredRisers));
                    XYZ start = new(run.Start.XFeet, run.Start.YFeet, 0.0d);
                    XYZ end = new(run.End.XFeet, run.End.YFeet, 0.0d);
                    double len = start.DistanceTo(end);
                    double halfW = Math.Max(MinRunWidthFeet, run.WidthFeet) * 0.5d;
                    double runRise = Math.Max(0.25d, run.TopElevationFeet - run.BaseElevationFeet);
                    if (len <= shortCurveTol * 4.0d)
                    {
                        continue;
                    }

                    XYZ u = (end - start).Normalize();
                    XYZ v = new(-u.Y, u.X, 0.0d);
                    double stepLen = len / steps;
                    double stepRise = runRise / steps;

                    for (int s = 0; s < steps; s++)
                    {
                        double zBottom = run.BaseElevationFeet + (s * stepRise);
                        double zHeight = Math.Max(stepRise, DefaultFallbackSlabThicknessFeet);
                        // Keep step base at run base for first step, or slightly overlapping previous step for solid continuity.
                        double extrudeZ = Math.Max(run.BaseElevationFeet, zBottom - (DefaultFallbackSlabThicknessFeet * 0.5d));
                        double extrudeH = (run.BaseElevationFeet + ((s + 1) * stepRise)) - extrudeZ;
                        if (extrudeH <= shortCurveTol * 2.0d)
                        {
                            continue;
                        }

                        XYZ p0 = start + (u * (s * stepLen)) - (v * halfW);
                        XYZ p1 = start + (u * ((s + 1) * stepLen)) - (v * halfW);
                        XYZ p2 = start + (u * ((s + 1) * stepLen)) + (v * halfW);
                        XYZ p3 = start + (u * (s * stepLen)) + (v * halfW);
                        Solid? stepSolid = TryExtrudeQuad(p0, p1, p2, p3, extrudeZ, extrudeH, shortCurveTol);
                        if (stepSolid is not null)
                        {
                            solids.Add(stepSolid);
                        }
                    }
                }

                foreach (StairLandingPlan landing in stair.Landings)
                {
                    double zBottom = landing.ElevationFeet - DefaultFallbackSlabThicknessFeet;
                    Solid? landingSolid = TryExtrudeRing(
                        landing.BoundaryRing,
                        zBottom,
                        DefaultFallbackSlabThicknessFeet,
                        shortCurveTol);
                    if (landingSolid is not null)
                    {
                        solids.Add(landingSolid);
                    }
                }
            }

            // Fallback to extruded outline prism if no run solids were produced (irregular / top-down stub).
            if (solids.Count == 0 && stair.OutlineRing is not null && stair.OutlineRing.IsValid)
            {
                double height = Math.Max(DefaultFallbackSlabThicknessFeet, stair.TopElevationFeet - stair.BaseElevationFeet);
                Solid? prism = TryExtrudeRing(stair.OutlineRing, stair.BaseElevationFeet, height, shortCurveTol);
                if (prism is not null)
                {
                    solids.Add(prism);
                }
            }

            if (solids.Count == 0)
            {
                error = "No valid fallback geometry could be extruded for stair.";
                return null;
            }

            ElementId categoryId = ResolveDirectShapeCategory(doc, BuiltInCategory.OST_Stairs);
            DirectShape ds = DirectShape.CreateElement(doc, categoryId);
            ds.ApplicationId = DirectShapeApplicationId;
            ds.ApplicationDataId = stair.Id;
            ds.Name = string.IsNullOrWhiteSpace(stair.Name) ? stair.Id : stair.Name;
            ds.SetShape(solids);
            return ds;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    private static ElementExecutionOutcome ExecuteEscalatorOrWalkway(
        Document doc,
        EscalatorPlacementPlan plan,
        WarningCollector swallower,
        List<VerticalImportWarning> warnings)
    {
        Level? baseLevel = plan.BaseLevelMatch?.TargetLevel is not null
            ? doc.GetElement(new ElementId(plan.BaseLevelMatch.TargetLevel.ElementId)) as Level
            : null;
        Level? topLevel = plan.TopLevelMatch?.TargetLevel is not null
            ? doc.GetElement(new ElementId(plan.TopLevelMatch.TargetLevel.ElementId)) as Level
            : null;
        Level? hostLevel = baseLevel ?? (plan.TopDownStub ? topLevel : null);
        if (hostLevel is null)
        {
            return new ElementExecutionOutcome
            {
                Element = null,
                ActualBuildMode = "Skipped",
                Message = "Host level not found in document.",
            };
        }

        string? stampedLevelId = plan.BaseLevelMatch?.KanizuLevel.LevelId ?? plan.TopLevelMatch?.KanizuLevel.LevelId;
        bool isTopDownHosted = plan.TopDownStub && baseLevel is null;
        double placementZFeet = isTopDownHosted ? plan.BaseElevationFeet : hostLevel.ProjectElevation;

        FamilySymbol? symbol = FindFamilySymbol(doc, plan.FamilyName, plan.TypeName);
        if (symbol is not null)
        {
            try
            {
                if (!symbol.IsActive)
                {
                    symbol.Activate();
                    doc.Regenerate();
                }

                XYZ origin = new(plan.PlacementOrigin.XFeet, plan.PlacementOrigin.YFeet, placementZFeet);
                FamilyInstance instance = doc.Create.NewFamilyInstance(
                    origin,
                    symbol,
                    hostLevel,
                    StructuralType.NonStructural);

                if (isTopDownHosted)
                {
                    double offsetFeet = plan.BaseElevationFeet - hostLevel.ProjectElevation;
                    if (Math.Abs(offsetFeet) > 1e-4d)
                    {
                        Parameter? offsetParam = instance.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM)
                            ?? instance.get_Parameter(BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM);
                        if (offsetParam is not null && !offsetParam.IsReadOnly && offsetParam.StorageType == StorageType.Double)
                        {
                            try
                            {
                                offsetParam.Set(offsetFeet);
                            }
                            catch
                            {
                                // Keep placement if family elevation offset is read-only.
                            }
                        }
                    }
                }

                if (Math.Abs(plan.FamilyRotationRadians) > 1e-9d)
                {
                    Line axis = Line.CreateBound(origin, origin + XYZ.BasisZ);
                    ElementTransformUtils.RotateElement(doc, instance.Id, axis, plan.FamilyRotationRadians);
                }

                ApplyDimensionParameters(instance, plan.DimensionParametersMm);
                StampSharedParameters(instance, plan.Id, plan.Metadata, stampedLevelId);

                return new ElementExecutionOutcome
                {
                    Element = instance,
                    ActualBuildMode = "FamilyInstance",
                };
            }
            catch (Exception ex)
            {
                warnings.Add(new VerticalImportWarning(
                    "VI-FAM-002",
                    "verticalImport.warn.familyPlaceFailedFallback",
                    plan.Id,
                    VerticalImportWarningSeverity.Warning,
                    $"Could not place family '{plan.FamilyName}' for '{plan.Id}' ({ex.Message}); using DirectShape fallback."));
            }
        }
        else
        {
            warnings.Add(new VerticalImportWarning(
                "VI-FAM-001",
                "verticalImport.warn.familyNotLoadedFallback",
                plan.Id,
                VerticalImportWarningSeverity.Warning,
                $"Family '{plan.FamilyName}' is not loaded in this model; created fallback DirectShape for '{plan.Id}'."));
        }

        // Graceful DirectShape fallback when Starter Kit family isn't loaded yet.
        DirectShape? ds = TryCreateOutlineDirectShape(
            doc,
            plan.Id,
            plan.Name,
            plan.OutlineRing,
            plan.BaseElevationFeet,
            Math.Max(plan.HeightMeters * VerticalImportReferenceFrame.MetersToFeet, plan.TopElevationFeet - plan.BaseElevationFeet),
            BuiltInCategory.OST_SpecialityEquipment,
            out string? dsError);
        if (ds is not null)
        {
            StampSharedParameters(ds, plan.Id, plan.Metadata, stampedLevelId);
            return new ElementExecutionOutcome
            {
                Element = ds,
                ActualBuildMode = "FallbackDirectShape",
                Message = $"Family '{plan.FamilyName}' not loaded; created fallback DirectShape.",
            };
        }

        return new ElementExecutionOutcome
        {
            Element = null,
            ActualBuildMode = "Skipped",
            Message = dsError ?? $"Family '{plan.FamilyName}' is not loaded and fallback DirectShape could not be built.",
        };
    }

    private static ElementExecutionOutcome ExecuteElevator(
        Document doc,
        ElevatorShaftPlan plan,
        WarningCollector swallower,
        List<VerticalImportWarning> warnings)
    {
        Level? baseLevel = plan.BaseLevelMatch?.TargetLevel is not null
            ? doc.GetElement(new ElementId(plan.BaseLevelMatch.TargetLevel.ElementId)) as Level
            : null;
        if (baseLevel is null)
        {
            return new ElementExecutionOutcome
            {
                Element = null,
                ActualBuildMode = "Skipped",
                Message = "Base level not found in document.",
            };
        }

        FamilySymbol? symbol = FindFamilySymbol(doc, plan.FamilyName, plan.TypeName);
        if (symbol is not null)
        {
            try
            {
                if (!symbol.IsActive)
                {
                    symbol.Activate();
                    doc.Regenerate();
                }

                XYZ origin = new(plan.PlacementOrigin.XFeet, plan.PlacementOrigin.YFeet, baseLevel.ProjectElevation);
                FamilyInstance instance = doc.Create.NewFamilyInstance(
                    origin,
                    symbol,
                    baseLevel,
                    StructuralType.NonStructural);

                if (Math.Abs(plan.FamilyRotationRadians) > 1e-9d)
                {
                    Line axis = Line.CreateBound(origin, origin + XYZ.BasisZ);
                    ElementTransformUtils.RotateElement(doc, instance.Id, axis, plan.FamilyRotationRadians);
                }

                ApplyDimensionParameters(instance, plan.DimensionParametersMm);
                StampSharedParameters(instance, plan.Id, plan.Metadata, plan.BaseLevelMatch?.KanizuLevel.LevelId);

                return new ElementExecutionOutcome
                {
                    Element = instance,
                    ActualBuildMode = "FamilyInstance",
                };
            }
            catch (Exception ex)
            {
                warnings.Add(new VerticalImportWarning(
                    "VI-FAM-002",
                    "verticalImport.warn.familyPlaceFailedFallback",
                    plan.Id,
                    VerticalImportWarningSeverity.Warning,
                    $"Could not place family '{plan.FamilyName}' for '{plan.Id}' ({ex.Message}); using DirectShape fallback."));
            }
        }
        else
        {
            warnings.Add(new VerticalImportWarning(
                "VI-FAM-001",
                "verticalImport.warn.familyNotLoadedFallback",
                plan.Id,
                VerticalImportWarningSeverity.Warning,
                $"Family '{plan.FamilyName}' is not loaded in this model; created fallback DirectShape for '{plan.Id}'."));
        }

        DirectShape? ds = TryCreateOutlineDirectShape(
            doc,
            plan.Id,
            plan.Name,
            plan.OutlineRing,
            plan.BaseElevationFeet,
            Math.Max(plan.HeightMeters * VerticalImportReferenceFrame.MetersToFeet, plan.TopElevationFeet - plan.BaseElevationFeet),
            BuiltInCategory.OST_SpecialityEquipment,
            out string? dsError);
        if (ds is not null)
        {
            StampSharedParameters(ds, plan.Id, plan.Metadata, plan.BaseLevelMatch?.KanizuLevel.LevelId);
            return new ElementExecutionOutcome
            {
                Element = ds,
                ActualBuildMode = "FallbackDirectShape",
                Message = $"Family '{plan.FamilyName}' not loaded; created fallback DirectShape.",
            };
        }

        return new ElementExecutionOutcome
        {
            Element = null,
            ActualBuildMode = "Skipped",
            Message = dsError ?? $"Family '{plan.FamilyName}' is not loaded and fallback DirectShape could not be built.",
        };
    }

    private static VoidExecutionOutcome ExecuteVoidCutout(
        Document doc,
        StairwellVoidPlan voidPlan,
        Dictionary<long, List<(Floor Floor, NtsGeometry Outline)>> floorsByLevelCache,
        List<VerticalImportWarning> warnings)
    {
        VoidExecutionOutcome outcome = new();
        if (voidPlan.TargetLevelMatch?.TargetLevel is null || voidPlan.BoundaryRing is null || !voidPlan.BoundaryRing.IsValid)
        {
            outcome.Message = "Void has no matched level or valid boundary.";
            return outcome;
        }

        long levelIdLong = voidPlan.TargetLevelMatch.TargetLevel.ElementId;
        Level? level = doc.GetElement(new ElementId(levelIdLong)) as Level;
        if (level is null)
        {
            outcome.Message = "Target Revit level not found.";
            return outcome;
        }

        NtsPolygon? voidPoly = BuildLocalFeetNtsPolygon(voidPlan.BoundaryRing);
        if (voidPoly is null || voidPoly.IsEmpty)
        {
            outcome.Message = "Void boundary polygon is degenerate.";
            return outcome;
        }

        if (!floorsByLevelCache.TryGetValue(levelIdLong, out List<(Floor Floor, NtsGeometry Outline)>? levelFloors))
        {
            levelFloors = ReadFloorOutlinesInLocalFeet(doc, level.Id);
            floorsByLevelCache[levelIdLong] = levelFloors;
        }

        // F11B: an overlap test that throws fails the whole import (and rolls it back); it never drops that floor.
        List<Floor> hostFloors = VoidHostDiscovery.SelectHosts(levelFloors, floor => floor.Id.Value, voidPoly, MinVoidOverlapSqFeet);

        if (hostFloors.Count == 0)
        {
            outcome.NoHostFloorFound = true;
            outcome.Message = $"No host floor on level '{level.Name}' intersects void '{voidPlan.Id}'.";
            warnings.Add(new VerticalImportWarning(
                "VI-VOID-010",
                "verticalImport.warn.voidNoHostFloor",
                voidPlan.Id,
                VerticalImportWarningSeverity.Info,
                outcome.Message));
            return outcome;
        }

        double shortCurveTol = doc.Application.ShortCurveTolerance;
        CurveArray? curveArray = BuildCurveArray(voidPlan.BoundaryRing, level.ProjectElevation, shortCurveTol);
        if (curveArray is null || curveArray.Size < 3)
        {
            outcome.Message = "Void boundary has too few valid edges for Revit.";
            return outcome;
        }

        // F11: all-or-nothing. Every host opening is cut inside ONE sub-transaction, stamped with its exact link key,
        // and verified to exist; if any host fails, every opening for this void is rolled back and the void is Failed.
        Dictionary<long, Floor> hostsById = hostFloors.ToDictionary(f => f.Id.Value);
        List<long> hostIds = hostFloors.Select(f => f.Id.Value).ToList();
        using SubTransaction sub = new(doc);
        if (sub.Start() != TransactionStatus.Started)
        {
            outcome.Message = $"Revit failed to start the sub-transaction for void '{voidPlan.Id}'.";
            return outcome;
        }

        VoidHostCutResult<Opening> cutResult = VoidHostCutPolicy.CutAllOrNothing(
            hostIds,
            hostId =>
            {
                Opening opening = doc.Create.NewOpening(hostsById[hostId], curveArray, true);
                string linkKey = hostId == hostIds[0]
                    ? voidPlan.Id
                    : $"{voidPlan.Id}{VoidAdditionalHostSeparator}{hostId}";
                KanizuElementOwnershipStorage.Stamp(opening, DirectShapeApplicationId, linkKey);
                return opening;
            },
            opening => opening.IsValidObject && doc.GetElement(opening.UniqueId) is Opening,
            () =>
            {
                TransactionStatus status = sub.Commit();
                return status == TransactionStatus.Committed
                    ? null
                    : $"Revit did not commit the openings for void '{voidPlan.Id}' (status: {status}).";
            },
            () =>
            {
                if (sub.GetStatus() == TransactionStatus.Started)
                {
                    sub.RollBack();
                }
            });

        if (!cutResult.Succeeded)
        {
            outcome.Message = string.Join("; ", cutResult.Errors);
            warnings.Add(new VerticalImportWarning(
                "VI-VOID-011",
                "verticalImport.warn.voidCutFailed",
                voidPlan.Id,
                VerticalImportWarningSeverity.Warning,
                $"Could not cut stairwell opening '{voidPlan.Id}' through every host floor: {outcome.Message}"));
            return outcome;
        }

        foreach ((Opening opening, long hostId) in cutResult.Openings)
        {
            outcome.Openings.Add((opening, hostId));
        }

        return outcome;
    }

    private static void RecordExecutionOutcome(
        ElementExecutionOutcome outcome,
        string canonicalId,
        string kind,
        VerticalImportElementAction effectiveAction,
        VerticalImportMetadata metadata,
        string familyName,
        string baseLevelId,
        string? topLevelId,
        VerticalImportLinkFile nextLink,
        List<VerticalImportApplyResultItem> results,
        HashSet<string> preDeletedCanonicalIds,
        HashSet<string> replacedCanonicalIds,
        List<string> failedItemIds,
        ref int created,
        ref int updated,
        ref int failed,
        ref int kindCreated)
    {
        if (outcome.Element is null)
        {
            failed++;
            failedItemIds.Add(canonicalId);
            nextLink.Skipped.Add(new VerticalImportLinkSkipped
            {
                CanonicalId = canonicalId,
                Kind = kind,
                Reason = "Failed",
            });
            results.Add(new VerticalImportApplyResultItem
            {
                Id = canonicalId,
                Kind = kind,
                Action = effectiveAction.ToString(),
                Status = "Failed",
                BuildMode = outcome.ActualBuildMode,
                Message = outcome.Message,
            });
            return;
        }

        if (preDeletedCanonicalIds.Contains(canonicalId))
        {
            replacedCanonicalIds.Add(canonicalId);
        }

        bool isUpdate = effectiveAction == VerticalImportElementAction.Update;
        if (isUpdate)
        {
            updated++;
        }
        else
        {
            created++;
        }

        kindCreated++;
        nextLink.Elements.Add(new VerticalImportLinkElement
        {
            CanonicalId = canonicalId,
            Kind = kind,
            GisId = metadata.GisId,
            GisRevitKey = metadata.GisRevitKey,
            SourceUnitIds = metadata.SourceUnitIds.ToList(),
            ElementUniqueId = outcome.Element.UniqueId,
            ElementId = outcome.Element.Id.Value,
            BuildMode = outcome.ActualBuildMode,
            FamilyOrTypeName = familyName,
            BaseLevelId = baseLevelId,
            TopLevelId = topLevelId,
            ContentHash = metadata.ContentHash,
        });
        results.Add(new VerticalImportApplyResultItem
        {
            Id = canonicalId,
            Kind = kind,
            Action = effectiveAction.ToString(),
            Status = isUpdate ? "Updated" : "Created",
            ElementId = outcome.Element.Id.Value,
            UniqueId = outcome.Element.UniqueId,
            BuildMode = outcome.ActualBuildMode,
            Message = outcome.Message,
        });
    }

    private static VerticalImportApplyResultItem SkippedResult(
        string id,
        string kind,
        VerticalImportElementAction action,
        string buildMode,
        Dictionary<string, VerticalImportLinkElement>? previousById = null)
    {
        VerticalImportLinkElement? existing = null;
        if (action == VerticalImportElementAction.SkipExisting && previousById is not null)
        {
            previousById.TryGetValue(id, out existing);
        }

        return new VerticalImportApplyResultItem
        {
            Id = id,
            Kind = kind,
            Action = action.ToString(),
            Status = "Skipped",
            ElementId = existing?.ElementId,
            UniqueId = existing?.ElementUniqueId ?? string.Empty,
            BuildMode = buildMode,
            Message = action == VerticalImportElementAction.SkipExisting ? "Unchanged" : action.ToString(),
        };
    }

    private static void CarryOverOrRecordSkip(
        VerticalImportLinkFile nextLink,
        Dictionary<string, VerticalImportLinkElement> previousById,
        string canonicalId,
        string kind,
        VerticalImportElementAction action)
    {
        if (action == VerticalImportElementAction.SkipExisting &&
            previousById.TryGetValue(canonicalId, out VerticalImportLinkElement? existing))
        {
            nextLink.Elements.Add(existing);
            return;
        }

        nextLink.Skipped.Add(new VerticalImportLinkSkipped
        {
            CanonicalId = canonicalId,
            Kind = kind,
            Reason = action.ToString(),
        });
    }

    private static bool CarryOverVoidOrRecordSkip(
        Document doc,
        VerticalImportLinkFile nextLink,
        List<VerticalImportLinkElement> previousElements,
        string canonicalId,
        VerticalImportElementAction action)
    {
        if (action == VerticalImportElementAction.SkipExisting)
        {
            // F11: Verify live Revit existence for ALL linked openings (primary AND every secondary ::host: opening)
            // before carrying over a SkipExisting void so a deleted secondary opening can never survive as a stale mapping.
            List<VerticalImportLinkElement> matching = new();
            bool hasPrimary = false;
            bool allLive = true;

            foreach (VerticalImportLinkElement prev in previousElements)
            {
                bool isPrimary = string.Equals(prev.CanonicalId, canonicalId, StringComparison.Ordinal);
                bool isSecondary = !isPrimary
                    && prev.CanonicalId.StartsWith(canonicalId + VoidAdditionalHostSeparator, StringComparison.Ordinal);
                if (!isPrimary && !isSecondary)
                {
                    continue;
                }

                if (isPrimary)
                {
                    hasPrimary = true;
                }

                Opening? liveElem = KanizuLinkedElementGuard.ResolveOwnedVerticalElement(
                    prev,
                    uid => doc.GetElement(uid) is { IsValidObject: true } element ? element : null,
                    KanizuBootstrapSyncCoordinator.DescribeLiveElement) as Opening;
                if (liveElem is null)
                {
                    allLive = false;
                    break;
                }

                matching.Add(prev);
            }

            if (hasPrimary && allLive && matching.Count > 0)
            {
                nextLink.Elements.AddRange(matching);
                return true;
            }

            nextLink.Skipped.Add(new VerticalImportLinkSkipped
            {
                CanonicalId = canonicalId,
                Kind = "void",
                Reason = "MissingLinkedOpening",
            });
            return false;
        }

        nextLink.Skipped.Add(new VerticalImportLinkSkipped
        {
            CanonicalId = canonicalId,
            Kind = "void",
            Reason = action.ToString(),
        });
        return true;
    }

    private static HashSet<string> CollectIdsToDeleteBeforeCreate(
        Document doc,
        VerticalImportPlan plan,
        Dictionary<string, VerticalImportLinkElement> previousById)
    {
        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (StairPlan s in plan.Stairs)
        {
            if (s.Action == VerticalImportElementAction.Update)
            {
                ids.Add(s.Id);
            }
        }

        foreach (EscalatorPlacementPlan e in plan.Escalators)
        {
            if (e.Action == VerticalImportElementAction.Update || ShouldUpgradeFallbackFamily(doc, e.Action, e.Id, e.FamilyName, previousById))
            {
                ids.Add(e.Id);
            }
        }

        foreach (EscalatorPlacementPlan m in plan.MovingWalkways)
        {
            if (m.Action == VerticalImportElementAction.Update || ShouldUpgradeFallbackFamily(doc, m.Action, m.Id, m.FamilyName, previousById))
            {
                ids.Add(m.Id);
            }
        }

        foreach (ElevatorShaftPlan ev in plan.Elevators)
        {
            if (ev.Action == VerticalImportElementAction.Update || ShouldUpgradeFallbackFamily(doc, ev.Action, ev.Id, ev.FamilyName, previousById))
            {
                ids.Add(ev.Id);
            }
        }

        foreach (StairwellVoidPlan v in plan.Voids)
        {
            if (v.Action == VerticalImportElementAction.Update || v.Action == VerticalImportElementAction.Create)
            {
                ids.Add(v.Id);
            }
        }

        return ids;
    }

    private static bool ShouldUpgradeFallbackFamily(
        Document doc,
        VerticalImportElementAction action,
        string canonicalId,
        string familyName,
        Dictionary<string, VerticalImportLinkElement> previousById)
    {
        return action == VerticalImportElementAction.SkipExisting &&
               previousById.TryGetValue(canonicalId, out VerticalImportLinkElement? prev) &&
               string.Equals(prev.BuildMode, "FallbackDirectShape", StringComparison.Ordinal) &&
               FindFamilySymbol(doc, familyName, null) is not null;
    }

    private static bool ShouldDeletePreviousEntry(string entryCanonicalId, HashSet<string> updateCanonicalIds)
    {
        if (updateCanonicalIds.Contains(entryCanonicalId))
        {
            return true;
        }

        int sepIdx = entryCanonicalId.IndexOf(VoidAdditionalHostSeparator, StringComparison.Ordinal);
        if (sepIdx > 0)
        {
            return updateCanonicalIds.Contains(entryCanonicalId.Substring(0, sepIdx));
        }

        return false;
    }

    /// <summary>
    /// F11/F12: Deletes a previously linked element and proves it is gone. Lookup is by ElementUniqueId only, the
    /// element must be Kanizu-owned for this exact link key, and any refusal or failed delete throws so the import
    /// rolls back instead of leaving an old opening or element behind as an orphan.
    /// </summary>
    private static bool DeleteLinkedElement(Document doc, VerticalImportLinkElement entry)
    {
        return KanizuLinkedElementGuard.DeleteOwnedVerticalElement(
            entry,
            uid => doc.GetElement(uid) is { IsValidObject: true } element ? element : null,
            KanizuBootstrapSyncCoordinator.DescribeLiveElement,
            element => doc.Delete(element.Id));
    }

    private static void ApplyDimensionParameters(FamilyInstance instance, IReadOnlyDictionary<string, double> dimensionParametersMm)
    {
        foreach (KeyValuePair<string, double> kvp in dimensionParametersMm)
        {
            if (kvp.Value <= 0.0d || double.IsNaN(kvp.Value) || double.IsInfinity(kvp.Value))
            {
                continue;
            }

            Parameter? param = instance.LookupParameter(kvp.Key);
            if (param is null || param.IsReadOnly || param.StorageType != StorageType.Double)
            {
                continue;
            }

            try
            {
                param.Set(kvp.Value * MillimetersToFeet);
            }
            catch
            {
                // Ignore read-only or formula-driven family parameters without failing placement.
            }
        }
    }

    private static void StampSharedParameters(Element element, string linkKey, VerticalImportMetadata metadata, string? levelId)
    {
        KanizuElementOwnershipStorage.Stamp(element, DirectShapeApplicationId, linkKey);
        TrySetSharedText(element, GisSharedParameters.Id, metadata.GisId, fallbackName: "gis_id");
        TrySetSharedText(element, GisSharedParameters.GisKey, metadata.GisRevitKey, fallbackName: "gis_revit_key");
        TrySetSharedText(element, GisSharedParameters.Name, metadata.Name);
        TrySetSharedText(element, GisSharedParameters.GisDirection, metadata.GisDirection);
        TrySetSharedText(element, GisSharedParameters.GisLevelsServed, metadata.GisLevelsServed);
        if (!string.IsNullOrWhiteSpace(levelId))
        {
            TrySetSharedText(element, GisSharedParameters.LevelId, levelId!, fallbackName: "gis_level_id");
        }

        if (element is DirectShape && !string.IsNullOrWhiteSpace(metadata.GisCategory))
        {
            TrySetSharedText(element, GisSharedParameters.Category, metadata.GisCategory);
        }
    }

    private static void TrySetSharedText(Element element, string standardName, string value, string? fallbackName = null)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        Parameter? param = null;
        if (GisSharedParameters.TryGet(standardName, out GisParameterDefinition definition))
        {
            param = element.get_Parameter(definition.Guid);
        }

        param ??= element.LookupParameter(standardName);
        if (param is null && !string.IsNullOrWhiteSpace(fallbackName))
        {
            param = element.LookupParameter(fallbackName!);
        }

        if (param is null || param.IsReadOnly || param.StorageType != StorageType.String)
        {
            return;
        }

        try
        {
            param.Set(value);
        }
        catch
        {
            // Never crash import if a parameter refuses writes (e.g. grouped or formula-driven).
        }
    }

    private static List<VerticalImportTargetLevel> ReadTargetLevels(Document doc, out GisLevelOption[] modelLevels)
    {
        List<Level> levels = new FilteredElementCollector(doc)
            .OfClass(typeof(Level))
            .Cast<Level>()
            .OrderBy(level => level.ProjectElevation)
            .ThenBy(level => level.Name, StringComparer.Ordinal)
            .ToList();

        modelLevels = levels
            .Select(level => new GisLevelOption
            {
                Id = level.Id.Value,
                Name = level.Name ?? string.Empty,
                ElevationFeet = level.ProjectElevation,
            })
            .ToArray();

        List<VerticalImportTargetLevel> targets = new(levels.Count);
        foreach (Level level in levels)
        {
            string? gisLevelId = ReadSharedString(level, GisSharedParameters.LevelId);
            string? shortName = ReadSharedString(level, GisSharedParameters.ShortName);
            int? ordinal = ReadSharedInt(level, GisSharedParameters.Ordinal);
            targets.Add(new VerticalImportTargetLevel(
                level.Id.Value,
                level.UniqueId,
                level.Name ?? string.Empty,
                level.ProjectElevation * VerticalImportReferenceFrame.FeetToMeters,
                gisLevelId,
                shortName,
                ordinal,
                level.ProjectElevation));
        }

        return targets;
    }

    private static string? ReadSharedString(Element element, string parameterName)
    {
        Parameter? param = GisSharedParameters.TryGet(parameterName, out GisParameterDefinition def)
            ? element.get_Parameter(def.Guid)
            : null;
        param ??= element.LookupParameter(parameterName);
        if (param is null || param.StorageType != StorageType.String)
        {
            return null;
        }

        string? value = param.AsString();
        return string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
    }

    private static int? ReadSharedInt(Element element, string parameterName)
    {
        Parameter? param = GisSharedParameters.TryGet(parameterName, out GisParameterDefinition def)
            ? element.get_Parameter(def.Guid)
            : null;
        param ??= element.LookupParameter(parameterName);
        if (param is null || !param.HasValue || param.StorageType != StorageType.Integer)
        {
            return null;
        }

        return param.AsInteger();
    }

    private static List<StairsType> CollectStairTypes(Document doc)
    {
        return new FilteredElementCollector(doc)
            .OfClass(typeof(StairsType))
            .Cast<StairsType>()
            .OrderByDescending(IsStarterKitStairType)
            .ThenByDescending(st => st.ConstructionMethod == StairsConstructionMethod.CastInPlace)
            .ThenBy(st => st.Name, StringComparer.Ordinal)
            .ToList();
    }

    private static StairsType? SelectDefaultStairType(List<StairsType> stairTypes)
    {
        return stairTypes.FirstOrDefault(st => string.Equals(st.Name, VerticalImportPlanOptions.DefaultStairTypeNameValue, StringComparison.OrdinalIgnoreCase))
            ?? stairTypes.FirstOrDefault(IsStarterKitStairType)
            ?? stairTypes.FirstOrDefault(st => st.ConstructionMethod == StairsConstructionMethod.CastInPlace)
            ?? stairTypes.FirstOrDefault();
    }

    private static StairsType? ResolveSelectedStairType(Document doc, long? requestedId, List<StairsType> stairTypes)
    {
        if (requestedId.HasValue && requestedId.Value > 0 && doc.GetElement(new ElementId(requestedId.Value)) is StairsType explicitType)
        {
            return explicitType;
        }

        return SelectDefaultStairType(stairTypes);
    }

    private static bool IsStarterKitStairType(StairsType st)
    {
        string name = st.Name ?? string.Empty;
        return name.StartsWith("KNZ_Stair", StringComparison.OrdinalIgnoreCase);
    }

    private static VerticalImportTypeOption[] CollectCirculationFamilies(Document doc)
    {
        Dictionary<string, VerticalImportTypeOption> byFamily = new(StringComparer.OrdinalIgnoreCase);
        IEnumerable<FamilySymbol> symbols = new FilteredElementCollector(doc)
            .OfClass(typeof(FamilySymbol))
            .Cast<FamilySymbol>();

        foreach (FamilySymbol sym in symbols)
        {
            string familyName = sym.FamilyName ?? string.Empty;
            if (string.IsNullOrWhiteSpace(familyName))
            {
                continue;
            }

            bool isStarterKit =
                string.Equals(familyName, VerticalImportPlanOptions.DefaultEscalatorFamilyName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(familyName, VerticalImportPlanOptions.DefaultMovingWalkwayFamilyName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(familyName, VerticalImportPlanOptions.DefaultElevatorFamilyName, StringComparison.OrdinalIgnoreCase);

            bool looksLikeCirculation = isStarterKit ||
                familyName.IndexOf("escalator", StringComparison.OrdinalIgnoreCase) >= 0 ||
                familyName.IndexOf("walkway", StringComparison.OrdinalIgnoreCase) >= 0 ||
                familyName.IndexOf("elevator", StringComparison.OrdinalIgnoreCase) >= 0 ||
                familyName.IndexOf("KNZ_CIRC_", StringComparison.OrdinalIgnoreCase) >= 0;

            if (!looksLikeCirculation || byFamily.ContainsKey(familyName))
            {
                continue;
            }

            byFamily[familyName] = new VerticalImportTypeOption
            {
                Id = sym.Id.Value,
                Name = sym.Name ?? familyName,
                FamilyName = familyName,
                IsStarterKit = isStarterKit,
            };
        }

        return byFamily.Values
            .OrderByDescending(f => f.IsStarterKit)
            .ThenBy(f => f.FamilyName, StringComparer.Ordinal)
            .ToArray();
    }

    private static void CheckMissingCirculationFamilies(
        VerticalCirculationDocument sourceDoc,
        VerticalImportTypeOption[] loadedFamilies,
        List<VerticalImportWarning> warnings)
    {
        HashSet<string> names = new(loadedFamilies.Select(f => f.FamilyName), StringComparer.OrdinalIgnoreCase);

        if (sourceDoc.Flights.Any(f => f.Recipe == VerticalFlightRecipe.Escalator) &&
            !names.Contains(VerticalImportPlanOptions.DefaultEscalatorFamilyName))
        {
            warnings.Add(new VerticalImportWarning(
                "VI-FAM-001",
                "verticalImport.warn.familyNotLoadedFallback",
                VerticalImportPlanOptions.DefaultEscalatorFamilyName,
                VerticalImportWarningSeverity.Warning,
                $"Starter Kit family '{VerticalImportPlanOptions.DefaultEscalatorFamilyName}' is not loaded; escalators will fall back to DirectShape until loaded."));
        }

        if (sourceDoc.Flights.Any(f => f.Recipe == VerticalFlightRecipe.MovingWalkway) &&
            !names.Contains(VerticalImportPlanOptions.DefaultMovingWalkwayFamilyName))
        {
            warnings.Add(new VerticalImportWarning(
                "VI-FAM-001",
                "verticalImport.warn.familyNotLoadedFallback",
                VerticalImportPlanOptions.DefaultMovingWalkwayFamilyName,
                VerticalImportWarningSeverity.Warning,
                $"Starter Kit family '{VerticalImportPlanOptions.DefaultMovingWalkwayFamilyName}' is not loaded; moving walkways will fall back to DirectShape until loaded."));
        }

        if (sourceDoc.Shafts.Count > 0 &&
            !names.Contains(VerticalImportPlanOptions.DefaultElevatorFamilyName))
        {
            warnings.Add(new VerticalImportWarning(
                "VI-FAM-001",
                "verticalImport.warn.familyNotLoadedFallback",
                VerticalImportPlanOptions.DefaultElevatorFamilyName,
                VerticalImportWarningSeverity.Warning,
                $"Starter Kit family '{VerticalImportPlanOptions.DefaultElevatorFamilyName}' is not loaded; elevators will fall back to DirectShape until loaded."));
        }
    }

    private static FamilySymbol? FindFamilySymbol(Document doc, string familyName, string? preferredTypeName)
    {
        if (string.IsNullOrWhiteSpace(familyName))
        {
            return null;
        }

        List<FamilySymbol> matches = new FilteredElementCollector(doc)
            .OfClass(typeof(FamilySymbol))
            .Cast<FamilySymbol>()
            .Where(s => string.Equals(s.FamilyName, familyName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(preferredTypeName))
        {
            FamilySymbol? exact = matches.FirstOrDefault(s => string.Equals(s.Name, preferredTypeName, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }
        }

        return matches[0];
    }

    private static DirectShape? TryCreateOutlineDirectShape(
        Document doc,
        string id,
        string name,
        VerticalImportRing? ring,
        double baseZFeet,
        double heightFeet,
        BuiltInCategory preferredCategory,
        out string? error)
    {
        error = null;
        if (ring is null || !ring.IsValid)
        {
            error = "No valid outline ring available for fallback DirectShape.";
            return null;
        }

        try
        {
            double effectiveHeight = Math.Max(DefaultFallbackSlabThicknessFeet, heightFeet);
            Solid? solid = TryExtrudeRing(ring, baseZFeet, effectiveHeight, doc.Application.ShortCurveTolerance);
            if (solid is null)
            {
                error = "Could not extrude outline ring.";
                return null;
            }

            ElementId categoryId = ResolveDirectShapeCategory(doc, preferredCategory);
            DirectShape ds = DirectShape.CreateElement(doc, categoryId);
            ds.ApplicationId = DirectShapeApplicationId;
            ds.ApplicationDataId = id;
            ds.Name = string.IsNullOrWhiteSpace(name) ? id : name;
            ds.SetShape(new GeometryObject[] { solid });
            return ds;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    private static ElementId ResolveDirectShapeCategory(Document doc, BuiltInCategory preferred)
    {
        ElementId candidate = new(preferred);
        if (DirectShape.IsValidCategoryId(candidate, doc))
        {
            return candidate;
        }

        return new ElementId(BuiltInCategory.OST_GenericModel);
    }

    private static Solid? TryExtrudeQuad(XYZ p0, XYZ p1, XYZ p2, XYZ p3, double zFeet, double heightFeet, double shortCurveTol)
    {
        XYZ[] pts =
        {
            new(p0.X, p0.Y, zFeet),
            new(p1.X, p1.Y, zFeet),
            new(p2.X, p2.Y, zFeet),
            new(p3.X, p3.Y, zFeet),
        };
        for (int i = 0; i < 4; i++)
        {
            if (pts[i].DistanceTo(pts[(i + 1) % 4]) <= shortCurveTol * 2.0d)
            {
                return null;
            }
        }

        try
        {
            CurveLoop loop = new();
            for (int i = 0; i < 4; i++)
            {
                loop.Append(Line.CreateBound(pts[i], pts[(i + 1) % 4]));
            }

            return GeometryCreationUtilities.CreateExtrusionGeometry(new[] { loop }, XYZ.BasisZ, heightFeet);
        }
        catch
        {
            return null;
        }
    }

    private static Solid? TryExtrudeRing(VerticalImportRing ring, double zFeet, double heightFeet, double shortCurveTol)
    {
        CurveLoop? loop = BuildCurveLoop(ring, zFeet, shortCurveTol);
        if (loop is null || heightFeet <= shortCurveTol * 2.0d)
        {
            return null;
        }

        try
        {
            return GeometryCreationUtilities.CreateExtrusionGeometry(new[] { loop }, XYZ.BasisZ, heightFeet);
        }
        catch
        {
            return null;
        }
    }

    private static CurveLoop? BuildCurveLoop(VerticalImportRing ring, double zFeet, double shortCurveTol)
    {
        List<XYZ> pts = CleanRingVertices(ring, zFeet, shortCurveTol);
        if (pts.Count < 3)
        {
            return null;
        }

        CurveLoop loop = new();
        for (int i = 0; i < pts.Count; i++)
        {
            loop.Append(Line.CreateBound(pts[i], pts[(i + 1) % pts.Count]));
        }

        return loop;
    }

    private static CurveArray? BuildCurveArray(VerticalImportRing ring, double zFeet, double shortCurveTol)
    {
        List<XYZ> pts = CleanRingVertices(ring, zFeet, shortCurveTol);
        if (pts.Count < 3)
        {
            return null;
        }

        CurveArray array = new();
        for (int i = 0; i < pts.Count; i++)
        {
            array.Append(Line.CreateBound(pts[i], pts[(i + 1) % pts.Count]));
        }

        return array;
    }

    private static List<XYZ> CleanRingVertices(VerticalImportRing ring, double zFeet, double shortCurveTol)
    {
        double minSeg = Math.Max(shortCurveTol * 2.0d, 1e-3d);
        List<XYZ> pts = new(ring.Vertices.Count);
        foreach (VerticalImportPoint2D v in ring.Vertices)
        {
            XYZ candidate = new(v.XFeet, v.YFeet, zFeet);
            if (pts.Count == 0 || pts[pts.Count - 1].DistanceTo(candidate) > minSeg)
            {
                pts.Add(candidate);
            }
        }

        while (pts.Count >= 3 && pts[pts.Count - 1].DistanceTo(pts[0]) <= minSeg)
        {
            pts.RemoveAt(pts.Count - 1);
        }

        return pts;
    }

    private static NtsPolygon? BuildLocalFeetNtsPolygon(VerticalImportRing ring)
    {
        if (ring.Vertices.Count < 3)
        {
            return null;
        }

        Coordinate[] coords = new Coordinate[ring.Vertices.Count + 1];
        for (int i = 0; i < ring.Vertices.Count; i++)
        {
            coords[i] = new Coordinate(ring.Vertices[i].XFeet, ring.Vertices[i].YFeet);
        }

        coords[ring.Vertices.Count] = coords[0].Copy();
        try
        {
            NtsPolygon poly = NtsFactory.CreatePolygon(coords);
            return poly.IsValid ? poly : poly.Buffer(0.0d) as NtsPolygon;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Reads every floor outline on <paramref name="levelId"/>. A floor whose top faces cannot be read fails the whole
    /// import instead of being skipped, so a void is never cut through only some of its hosts (F11B).
    /// </summary>
    private static List<(Floor Floor, NtsGeometry Outline)> ReadFloorOutlinesInLocalFeet(Document doc, ElementId levelId)
    {
        IEnumerable<Floor> floors = new FilteredElementCollector(doc)
            .OfClass(typeof(Floor))
            .Cast<Floor>()
            .Where(floor => floor.LevelId == levelId);

        return VoidHostDiscovery.ReadOutlines(floors, floor => floor.Id.Value, ReadTopFacePolygonsInLocalFeet);
    }

    private static IReadOnlyList<NtsGeometry> ReadTopFacePolygonsInLocalFeet(Floor floor)
    {
        List<NtsGeometry> parts = new();
        foreach (Reference faceRef in HostObjectUtils.GetTopFaces(floor))
        {
            if (floor.GetGeometryObjectFromReference(faceRef) is not Face face)
            {
                continue;
            }

            List<LinearRing> rings = new();
            foreach (CurveLoop loop in face.GetEdgesAsCurveLoops())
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

                if (coords.Count >= 3)
                {
                    coords.Add(coords[0].Copy());
                    LinearRing ring = NtsFactory.CreateLinearRing(coords.ToArray());
                    if (!ring.IsEmpty)
                    {
                        rings.Add(ring);
                    }
                }
            }

            foreach (NtsPolygon facePoly in UnitFloorPlanner.PolygonsFromRings(rings, NtsFactory))
            {
                NtsGeometry valid = facePoly.IsValid ? facePoly : facePoly.Buffer(0.0d);
                if (!valid.IsEmpty && valid.Area > 1e-4d)
                {
                    parts.Add(valid);
                }
            }
        }

        return parts;
    }

    private static VerticalImportLinkFile? TryLoadExistingLinkFile(Document doc, string linkPath, List<VerticalImportWarning> warnings)
    {
        if (!File.Exists(linkPath))
        {
            return null;
        }

        VerticalImportLinkFile loaded;
        try
        {
            loaded = VerticalImportLinkFile.Load(linkPath);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            warnings.Add(new VerticalImportWarning(
                "VI-LINK-001",
                "verticalImport.warn.linkLoadFailed",
                string.Empty,
                VerticalImportWarningSeverity.Warning,
                $"Existing link file '{Path.GetFileName(linkPath)}' could not be read ({ex.Message}); treating all items as new."));
            return null;
        }

        // P0-1: Refuse sidecars belonging to a different Revit model or containing non-owned/numeric-only targets.
        StandaloneImportSafety.ValidateSidecarModel(
            "vertical-circulation",
            linkPath,
            new StandaloneSidecarModelIdentity(loaded.Model?.ModelId, loaded.Model?.Title, loaded.Model?.Path),
            ReadActiveModelIdentity(doc),
            loaded.Elements.Count);

        StandaloneImportSafety.ValidateVerticalSidecarLinks(
            loaded,
            linkPath,
            uid => doc.GetElement(uid) is { IsValidObject: true } element
                ? KanizuBootstrapSyncCoordinator.DescribeLiveElement(element)
                : null);

        return loaded;
    }

    private static StandaloneSidecarModelIdentity ReadActiveModelIdentity(Document doc) =>
        new(ResolveDocumentModelId(doc), doc.Title, doc.PathName);

    private static string? ResolveDocumentModelId(Document doc)
    {
        try
        {
            string? modelId = new GeoProjectInfoStorage().Load(new RevitDocumentHandle(doc))?.ModelId;
            return string.IsNullOrWhiteSpace(modelId) ? null : modelId!.Trim();
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<string, VerticalImportLinkElement> IndexVerticalEntriesByUniqueId(VerticalImportLinkFile? linkFile)
    {
        Dictionary<string, VerticalImportLinkElement> map = new(StringComparer.Ordinal);
        if (linkFile?.Elements is null)
        {
            return map;
        }

        foreach (VerticalImportLinkElement entry in linkFile.Elements)
        {
            if (entry is not null && !string.IsNullOrWhiteSpace(entry.ElementUniqueId))
            {
                string uid = entry.ElementUniqueId.Trim();
                if (!map.ContainsKey(uid))
                {
                    map[uid] = entry;
                }
            }
        }

        return map;
    }

    private static bool IsOwnedVerticalElementLive(
        Document doc,
        string? uniqueId,
        Dictionary<string, VerticalImportLinkElement> existingByUniqueId)
    {
        if (string.IsNullOrWhiteSpace(uniqueId))
        {
            return false;
        }

        string uid = uniqueId!.Trim();
        if (existingByUniqueId.TryGetValue(uid, out VerticalImportLinkElement? entry))
        {
            return KanizuLinkedElementGuard.ResolveOwnedVerticalElement(
                entry,
                id => doc.GetElement(id) is { IsValidObject: true } element ? element : null,
                KanizuBootstrapSyncCoordinator.DescribeLiveElement) is not null;
        }

        return false;
    }

    private static PlateauImportReferenceContext? ResolveReference(Document doc)
    {
        GeoProjectInfoStorage geoStore = new();
        ModuleStateStorage moduleStateStore = new();
        ProjectLocationReader reader = new(geoStore, moduleStateStore: moduleStateStore);
        CurrentProjectStateSummary currentState = reader.Read(doc);
        var info = geoStore.Load(new RevitDocumentHandle(doc));
        CoordinateTransformer transformer = new(new CrsRegistry());
        PlateauImportReferenceResolver resolver = new(transformer, new RevitPlateauImportLocalBasisProvider(doc));
        return resolver.Resolve(currentState, info, PlateauImportReferenceSource.WorkingProjectBasePoint);
    }

    private static void RunTransaction(Document doc, string name, WarningCollector swallower, Action body)
    {
        using RevitTransaction tx = new(doc, name);
        FailureHandlingOptions options = tx.GetFailureHandlingOptions();
        options.SetFailuresPreprocessor(swallower);
        tx.SetFailureHandlingOptions(options);
        if (tx.Start() != TransactionStatus.Started)
        {
            throw new InvalidOperationException($"Revit failed to start transaction '{name}'.");
        }

        try
        {
            body();
            TransactionStatus status = tx.Commit();
            if (status != TransactionStatus.Committed)
            {
                throw new InvalidOperationException($"Revit did not commit transaction '{name}' (status: {status}).");
            }
        }
        catch
        {
            if (tx.GetStatus() == TransactionStatus.Started)
            {
                tx.RollBack();
            }

            throw;
        }
    }

    private static bool IsActionable(VerticalImportElementAction action) =>
        action == VerticalImportElementAction.Create || action == VerticalImportElementAction.Update;

    private static string FormatShape(VerticalFlightShape shape) =>
        shape switch
        {
            VerticalFlightShape.Straight => "straight",
            VerticalFlightShape.LShaped => "l_shaped",
            VerticalFlightShape.UTurn => "u_turn",
            _ => "irregular",
        };

    private static VerticalImportLevelMappingItem ToLevelMappingDto(VerticalImportLevelMatch match) =>
        new()
        {
            KanizuLevelId = match.KanizuLevel.LevelId,
            KanizuLevelName = match.KanizuLevel.Name,
            BuildingKey = match.KanizuLevel.BuildingKey,
            Ordinal = match.KanizuLevel.Ordinal,
            KanizuElevationMeters = Math.Round(match.KanizuLevel.ZMeters, 3),
            MatchedLevelId = match.TargetLevel?.ElementId,
            MatchedLevelName = match.TargetLevel?.Name ?? string.Empty,
            MatchedElevationMeters = match.TargetLevel is not null ? Math.Round(match.TargetLevel.ElevationMeters, 3) : null,
            MatchKind = match.MatchKind.ToString(),
            ElevationDeltaMeters = Math.Round(match.ElevationDeltaMeters, 3),
        };

    private static VerticalImportPreviewItem ToEscalatorPreviewDto(EscalatorPlacementPlan plan, string kind) =>
        new()
        {
            Id = plan.Id,
            Name = plan.Name,
            Kind = kind,
            Shape = "straight",
            BuildMode = IsActionable(plan.Action) ? "FamilyInstance" : "Skipped",
            Action = plan.Action.ToString(),
            BaseLevelName = plan.BaseLevelMatch?.TargetLevel?.Name ?? plan.BaseLevelMatch?.KanizuLevel.Name ?? string.Empty,
            TopLevelName = plan.TopLevelMatch?.TargetLevel?.Name ?? plan.TopLevelMatch?.KanizuLevel.Name ?? string.Empty,
            RiseMeters = Math.Round(plan.RiseMeters, 3),
            WidthMeters = Math.Round(plan.WidthMeters, 3),
            LengthMeters = Math.Round(plan.LengthMeters, 3),
            RunCount = 1,
            LandingCount = 0,
            DesiredRisers = 0,
            Direction = plan.Direction,
            FamilyOrTypeName = plan.FamilyName,
            GisId = plan.Metadata.GisId,
            WarningKeys = plan.WarningKeys.ToArray(),
            Warnings = plan.Warnings.ToArray(),
        };

    private static VerticalImportWarningItem ToWarningDto(VerticalImportWarning warning) =>
        new()
        {
            Code = warning.Code,
            LocalizationKey = warning.LocalizationKey,
            ItemId = warning.ItemId,
            Severity = warning.Severity.ToString(),
            Message = warning.Message,
        };

    private sealed class WarningCollector : IFailuresPreprocessor
    {
        public int WarningCount { get; private set; }

        public void RecordWarning() => WarningCount++;

        public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
        {
            foreach (FailureMessageAccessor failure in failuresAccessor.GetFailureMessages())
            {
                if (failure.GetSeverity() == FailureSeverity.Warning)
                {
                    failuresAccessor.DeleteWarning(failure);
                    WarningCount++;
                }
            }

            return FailureProcessingResult.Continue;
        }
    }

    private sealed class StairsFailuresPreprocessor : IFailuresPreprocessor
    {
        private readonly WarningCollector _warnings;

        public StairsFailuresPreprocessor(WarningCollector warnings)
        {
            _warnings = warnings;
        }

        public bool HasError { get; private set; }

        public string? LastError { get; private set; }

        public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
        {
            bool hasError = false;
            foreach (FailureMessageAccessor failure in failuresAccessor.GetFailureMessages())
            {
                if (failure.GetSeverity() == FailureSeverity.Warning)
                {
                    failuresAccessor.DeleteWarning(failure);
                    _warnings.RecordWarning();
                }
                else
                {
                    LastError = failure.GetDescriptionText();
                    hasError = true;
                }
            }

            if (hasError)
            {
                HasError = true;
            }

            return hasError ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }
    }
}
