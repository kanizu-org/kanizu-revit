using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.Safety;
using RevitGeoSuite.FloorPlanExport.Core.ShellImport;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;
using RevitGeoSuite.PlateauImport;
using RevitGeoSuite.RevitInterop;
using RevitGeoSuite.RevitInterop.GeoPlacement;
using RevitGeoSuite.RevitInterop.Storage;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;
using RevitGeoSuite.Shell.Bootstrap;
using RevitTransaction = Autodesk.Revit.DB.Transaction;

namespace RevitGeoSuite.Shell.Handlers;

/// <summary>Inspects a Kanizu <c>station_shell.json</c> file against the active Revit model's levels, Basic wall types, door families, and ticket-gate families.</summary>
public sealed class ShellImportInspectHandler : IRpcHandler
{
    public string Method => "shellImport.inspect";

    public async Task<object?> HandleAsync(object? payload)
    {
        ShellImportInspectRequest request = ShellImportWork.Parse<ShellImportInspectRequest>(payload);
        StationShellDocument sourceDoc = StationShellParser.Load(request.Path);
        return await RevitContext.Instance.InvokeWithDocumentAsync(doc =>
            (object?)ShellImportWork.Inspect(doc, request, sourceDoc)).ConfigureAwait(false);
    }
}

/// <summary>Plans native Revit walls, wall-hosted doors/openings, and ticket-gate banks without modifying the active Revit model.</summary>
public sealed class ShellImportPreviewHandler : IRpcHandler
{
    public string Method => "shellImport.preview";

    public async Task<object?> HandleAsync(object? payload)
    {
        ShellImportPlanRequest request = ShellImportWork.Parse<ShellImportPlanRequest>(payload);
        StationShellDocument sourceDoc = StationShellParser.Load(request.Path);
        return await RevitContext.Instance.InvokeWithDocumentAsync(doc =>
        {
            ShellImportWork.Prepared prepared = ShellImportWork.Prepare(doc, request, sourceDoc);
            return (object?)ShellImportWork.Summarise(prepared);
        }).ConfigureAwait(false);
    }
}

/// <summary>Executes the planned station shell import into the active Revit model within a single Undo group and writes an atomic link sidecar.</summary>
public sealed class ShellImportApplyHandler : IRpcHandler
{
    public string Method => "shellImport.apply";

    public async Task<object?> HandleAsync(object? payload)
    {
        ShellImportPlanRequest request = ShellImportWork.Parse<ShellImportPlanRequest>(payload);
        StationShellDocument sourceDoc = StationShellParser.Load(request.Path);
        return await RevitContext.Instance.InvokeWithDocumentAsync(doc =>
        {
            ShellImportWork.Prepared prepared = ShellImportWork.Prepare(doc, request, sourceDoc);
            return (object?)ShellImportWork.Apply(doc, prepared, request);
        }).ConfigureAwait(false);
    }
}

internal static class ShellImportWork
{
    private const string DirectShapeApplicationId = "Kanizu.ShellImport";
    private const double MillimetersToFeet = VerticalImportReferenceFrame.MetersToFeet / 1000.0d;
    private const double MinDirectShapeHeightFeet = 0.20d * VerticalImportReferenceFrame.MetersToFeet;
    private const double MaxHostWallProjectionDistanceFeet = 0.50d;

    private static readonly string[] WidthParameterNames = { "Width", "幅" };
    private static readonly string[] HeightParameterNames = { "Height", "高さ" };
    private static readonly string[] SillHeightParameterNames = { "Sill Height", "下端高さ" };

    internal sealed class Prepared
    {
        public Prepared(
            StationShellDocument sourceDoc,
            ShellImportPlan plan,
            ShellImportPlanOptions options,
            ShellImportLinkFile? existingLinkFile,
            string linkFilePath,
            List<WallType> basicWallTypes,
            WallType? defaultFallbackWallType,
            List<ShellImportWarning> extraWarnings)
        {
            SourceDoc = sourceDoc;
            Plan = plan;
            Options = options;
            ExistingLinkFile = existingLinkFile;
            LinkFilePath = linkFilePath;
            BasicWallTypes = basicWallTypes;
            DefaultFallbackWallType = defaultFallbackWallType;
            ExtraWarnings = extraWarnings;
        }

        public StationShellDocument SourceDoc { get; }

        public ShellImportPlan Plan { get; }

        public ShellImportPlanOptions Options { get; }

        public ShellImportLinkFile? ExistingLinkFile { get; }

        public string LinkFilePath { get; }

        public List<WallType> BasicWallTypes { get; }

        public WallType? DefaultFallbackWallType { get; }

        public List<ShellImportWarning> ExtraWarnings { get; }
    }

    public static T Parse<T>(object? payload)
        where T : new()
    {
        return payload is JObject jObject ? jObject.ToObject<T>() ?? new T() : new T();
    }

    public static ShellImportInspectResponse Inspect(
        Document doc,
        ShellImportInspectRequest request,
        StationShellDocument sourceDoc)
    {
        List<ShellImportWarning> warnings = new();
        List<VerticalImportTargetLevel> targetLevels = ReadTargetLevels(doc, out GisLevelOption[] modelLevels);
        IReadOnlyList<VerticalImportLevelMatch> levelMatches = VerticalImportLevelMatcher.MatchLevels(
            sourceDoc.Levels,
            targetLevels);

        List<WallType> basicWallTypes = CollectBasicWallTypes(doc);
        WallType? defaultPerimeter = SelectDefaultWallType(basicWallTypes, ShellImportPlanOptions.DefaultPerimeterWallTypeName, StationWallClass.Perimeter);
        WallType? defaultPartition = SelectDefaultWallType(basicWallTypes, ShellImportPlanOptions.DefaultPartitionWallTypeName, StationWallClass.Partition);
        WallType? defaultGuard = SelectDefaultWallType(basicWallTypes, ShellImportPlanOptions.DefaultGuardWallTypeName, StationWallClass.Guard);

        ShellImportTypeOption[] wallTypeOptions = basicWallTypes
            .Select(wt => new ShellImportTypeOption
            {
                Id = wt.Id.Value,
                Name = wt.Name ?? string.Empty,
                FamilyName = wt.FamilyName ?? string.Empty,
                ThicknessMeters = Math.Round(wt.Width * VerticalImportReferenceFrame.FeetToMeters, 3),
                IsStarterKit = IsStarterKitWallType(wt),
            })
            .ToArray();

        ShellImportTypeOption[] openingFamilies = CollectOpeningFamilies(doc);
        ShellImportTypeOption[] ticketGateFamilies = CollectTicketGateFamilies(doc);

        string linkPath = ShellImportLinkFile.PathFor(request.Path);
        bool hasLinkFile = File.Exists(linkPath);

        if (ResolveReference(doc) is null)
        {
            warnings.Add(new ShellImportWarning(
                "SH-CRS-002",
                "shellImport.warn.notGeoreferenced",
                string.Empty,
                VerticalImportWarningSeverity.Warning,
                "Project is not georeferenced yet; local model coordinates will be used until Georeference Setup is completed."));
        }

        if (basicWallTypes.Count == 0)
        {
            warnings.Add(new ShellImportWarning(
                "SH-WL-000",
                "shellImport.warn.noBasicWallTypes",
                string.Empty,
                VerticalImportWarningSeverity.Warning,
                "No Basic WallType is loaded in this model; native walls cannot be created until a Basic WallType exists."));
        }

        CheckMissingShellFamilies(sourceDoc, openingFamilies, ticketGateFamilies, warnings);

        int perimeterCount = sourceDoc.Walls.Count(w => w.WallClass == StationWallClass.Perimeter);
        int partitionCount = sourceDoc.Walls.Count(w => w.WallClass == StationWallClass.Partition);
        int guardCount = sourceDoc.Walls.Count(w => w.WallClass == StationWallClass.Guard);
        int hostedOpeningCount = sourceDoc.Openings.Count(o => !string.IsNullOrWhiteSpace(o.HostWallId));
        int unhostedOpeningCount = sourceDoc.Openings.Count - hostedOpeningCount;

        return new ShellImportInspectResponse
        {
            StationName = sourceDoc.StationName,
            SchemaVersion = sourceDoc.SchemaVersion,
            OriginLon = sourceDoc.OriginWgs84.Lon,
            OriginLat = sourceDoc.OriginWgs84.Lat,
            OriginTpMeters = sourceDoc.OriginTpMeters,
            Levels = levelMatches.Select(ToLevelMappingDto).ToArray(),
            ModelLevels = modelLevels,
            WallTypes = wallTypeOptions,
            OpeningFamilies = openingFamilies,
            TicketGateFamilies = ticketGateFamilies,
            DefaultPerimeterWallTypeId = defaultPerimeter?.Id.Value,
            DefaultPartitionWallTypeId = defaultPartition?.Id.Value,
            DefaultGuardWallTypeId = defaultGuard?.Id.Value,
            WallCount = sourceDoc.Walls.Count,
            PerimeterWallCount = perimeterCount,
            PartitionWallCount = partitionCount,
            GuardWallCount = guardCount,
            OpeningCount = sourceDoc.Openings.Count,
            HostedOpeningCount = hostedOpeningCount,
            UnhostedOpeningCount = unhostedOpeningCount,
            TicketGateCount = sourceDoc.TicketGates.Count,
            HasExistingLinkFile = hasLinkFile,
            ExistingLinkFilePath = hasLinkFile ? linkPath : null,
            Warnings = warnings.Select(ToWarningDto).ToArray(),
        };
    }

    public static Prepared Prepare(
        Document doc,
        ShellImportPlanRequest request,
        StationShellDocument sourceDoc,
        ShellImportLinkFile? existingLinkOverride = null,
        bool loadSidecarLinkFile = true)
    {
        List<ShellImportWarning> extraWarnings = new();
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
            extraWarnings.Add(new ShellImportWarning(
                "SH-CRS-002",
                "shellImport.warn.notGeoreferenced",
                string.Empty,
                VerticalImportWarningSeverity.Warning,
                "Project is not georeferenced yet; using local ENU identity coordinates."));
        }

        List<WallType> basicWallTypes = CollectBasicWallTypes(doc);
        WallType? fallbackWallType = SelectDefaultFallbackWallType(basicWallTypes);

        WallType? selectedPerimeter = ResolveSelectedWallType(
            doc,
            request.PerimeterWallTypeId,
            basicWallTypes,
            ShellImportPlanOptions.DefaultPerimeterWallTypeName,
            StationWallClass.Perimeter);
        WallType? selectedPartition = ResolveSelectedWallType(
            doc,
            request.PartitionWallTypeId,
            basicWallTypes,
            ShellImportPlanOptions.DefaultPartitionWallTypeName,
            StationWallClass.Partition);
        WallType? selectedGuard = ResolveSelectedWallType(
            doc,
            request.GuardWallTypeId,
            basicWallTypes,
            ShellImportPlanOptions.DefaultGuardWallTypeName,
            StationWallClass.Guard);

        if (basicWallTypes.Count == 0)
        {
            extraWarnings.Add(new ShellImportWarning(
                "SH-WL-000",
                "shellImport.warn.noBasicWallTypes",
                string.Empty,
                VerticalImportWarningSeverity.Warning,
                "No Basic WallType is loaded in this model; native walls cannot be created until a Basic WallType exists."));
        }

        string ticketGateFamilyName = !string.IsNullOrWhiteSpace(request.TicketGateFamilyName)
            ? request.TicketGateFamilyName.Trim()
            : ShellImportPlanOptions.DefaultTicketGateFamilyName;
        bool ticketGateFamilyAvailable = FindFamilySymbol(doc, ticketGateFamilyName, null) is not null;

        string linkPath = ShellImportLinkFile.PathFor(request.Path);
        ShellImportLinkFile? existingLink = existingLinkOverride
            ?? (loadSidecarLinkFile ? TryLoadExistingLinkFile(doc, linkPath, extraWarnings) : null);

        Dictionary<string, ShellImportLinkElement> existingByUniqueId = IndexShellEntriesByUniqueId(existingLink);

        ShellImportPlanOptions options = new()
        {
            PerimeterWallTypeName = !string.IsNullOrWhiteSpace(selectedPerimeter?.Name)
                ? selectedPerimeter!.Name
                : ShellImportPlanOptions.DefaultPerimeterWallTypeName,
            PerimeterWallTypeId = selectedPerimeter?.Id.Value,
            PartitionWallTypeName = !string.IsNullOrWhiteSpace(selectedPartition?.Name)
                ? selectedPartition!.Name
                : ShellImportPlanOptions.DefaultPartitionWallTypeName,
            PartitionWallTypeId = selectedPartition?.Id.Value,
            GuardWallTypeName = !string.IsNullOrWhiteSpace(selectedGuard?.Name)
                ? selectedGuard!.Name
                : ShellImportPlanOptions.DefaultGuardWallTypeName,
            GuardWallTypeId = selectedGuard?.Id.Value,
            FallbackBasicWallTypeName = fallbackWallType?.Name ?? string.Empty,
            FallbackBasicWallTypeId = fallbackWallType?.Id.Value,
            DoorSwingFamilyName = NonEmptyOrDefault(request.DoorSwingFamilyName, ShellImportPlanOptions.DefaultDoorSwingFamilyName),
            DoorSlideFamilyName = NonEmptyOrDefault(request.DoorSlideFamilyName, ShellImportPlanOptions.DefaultDoorSlideFamilyName),
            DoorAutoFamilyName = NonEmptyOrDefault(request.DoorAutoFamilyName, ShellImportPlanOptions.DefaultDoorAutoFamilyName),
            ShutterFamilyName = NonEmptyOrDefault(request.ShutterFamilyName, ShellImportPlanOptions.DefaultShutterFamilyName),
            OpeningFamilyName = NonEmptyOrDefault(request.OpeningFamilyName, ShellImportPlanOptions.DefaultOpeningFamilyName),
            TicketGateFamilyName = ticketGateFamilyName,
            TicketGateFamilyAvailable = ticketGateFamilyAvailable,
            IncludePerimeterWalls = request.IncludePerimeterWalls,
            IncludePartitionWalls = request.IncludePartitionWalls,
            IncludeGuardWalls = request.IncludeGuardWalls,
            IncludeOpenings = request.IncludeOpenings,
            IncludeTicketGates = request.IncludeTicketGates,
            UpdateExistingOnChange = request.UpdateExistingOnChange,
            ElementExistsByUniqueId = uid => IsOwnedShellElementLive(doc, uid, existingByUniqueId),
        };

        if (request.MinWallLengthMeters.HasValue && request.MinWallLengthMeters.Value >= 0.05d)
        {
            options.MinWallLengthMeters = request.MinWallLengthMeters.Value;
        }

        if (request.LevelOverrides is { Length: > 0 })
        {
            Dictionary<string, long> overrides = new(StringComparer.Ordinal);
            foreach (ShellImportLevelOverride ov in request.LevelOverrides)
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

        ShellImportPlan plan = ShellImportPlanner.Plan(
            sourceDoc,
            targetLevels,
            frame,
            options,
            existingLink);

        return new Prepared(
            sourceDoc,
            plan,
            options,
            existingLink,
            linkPath,
            basicWallTypes,
            fallbackWallType,
            extraWarnings);
    }

    public static ShellImportPreviewResponse Summarise(Prepared prepared)
    {
        ShellImportPlan plan = prepared.Plan;

        ShellImportWallPreviewItem[] walls = plan.Walls
            .Select(w => new ShellImportWallPreviewItem
            {
                Id = w.Id,
                WallClass = ShellImportPlanner.FormatWallClass(w.WallClass),
                BuildMode = w.BuildMode.ToString(),
                Action = w.Action.ToString(),
                LevelName = w.TargetLevel?.Name ?? w.KanizuLevelId,
                LengthMeters = Math.Round(w.LengthMeters, 3),
                ThicknessMeters = Math.Round(w.ThicknessMeters, 3),
                HeightMeters = Math.Round(w.HeightMeters, 3),
                WallTypeName = !string.IsNullOrWhiteSpace(w.PreferredWallTypeName)
                    ? w.PreferredWallTypeName
                    : w.FallbackWallTypeName,
                HostedOpeningCount = plan.GetHostedOpeningCount(w.Id),
                GisId = w.Metadata.GisId,
                WarningKeys = w.WarningKeys.ToArray(),
                Warnings = w.Warnings.ToArray(),
            })
            .ToArray();

        ShellImportOpeningPreviewItem[] openings = plan.Openings
            .Select(o => new ShellImportOpeningPreviewItem
            {
                Id = o.Id,
                Name = o.Name,
                DoorKind = ShellImportPlanner.FormatDoorKind(o.DoorKind),
                Category = o.Category,
                BuildMode = o.BuildMode.ToString(),
                Action = o.Action.ToString(),
                LevelName = o.TargetLevel?.Name ?? o.KanizuLevelId,
                HostWallId = o.HostWallId,
                WidthMeters = Math.Round(o.WidthMeters, 3),
                HeightMeters = Math.Round(o.HeightMeters, 3),
                SillHeightMeters = Math.Round(o.SillHeightMeters, 3),
                WasWidthClamped = o.WasWidthClamped,
                FamilyName = o.FamilyName,
                GisId = o.Metadata.GisId,
                GisDoor = o.Metadata.GisDoor,
                GisOpeningCategory = o.Metadata.GisOpeningCategory,
                WarningKeys = o.WarningKeys.ToArray(),
                Warnings = o.Warnings.ToArray(),
            })
            .ToArray();

        ShellImportTicketGatePreviewItem[] ticketGates = plan.TicketGates
            .Select(g => new ShellImportTicketGatePreviewItem
            {
                Id = g.Id,
                Name = g.Name,
                BuildMode = g.BuildMode.ToString(),
                Action = g.Action.ToString(),
                LevelName = g.TargetLevel?.Name ?? g.KanizuLevelId,
                WidthMeters = Math.Round(g.WidthMeters, 3),
                DepthMeters = Math.Round(g.DepthMeters, 3),
                HeightMeters = Math.Round(g.HeightMeters, 3),
                LaneCount = g.LaneCount,
                FamilyName = g.FamilyName,
                FamilyTypeName = g.PreferredFamilyTypeName,
                GisId = g.Metadata.GisId,
                WarningKeys = g.WarningKeys.ToArray(),
                Warnings = g.Warnings.ToArray(),
            })
            .ToArray();

        ShellImportWarningItem[] warnings = prepared.ExtraWarnings
            .Concat(plan.Warnings)
            .Select(ToWarningDto)
            .ToArray();

        int activeWallCount = plan.Walls.Count(w => w.BuildMode == WallBuildMode.NativeBasicWall);
        int perimeterWallCount = plan.Walls.Count(w => w.BuildMode == WallBuildMode.NativeBasicWall && w.WallClass == StationWallClass.Perimeter);
        int partitionWallCount = plan.Walls.Count(w => w.BuildMode == WallBuildMode.NativeBasicWall && w.WallClass == StationWallClass.Partition);
        int guardWallCount = plan.Walls.Count(w => w.BuildMode == WallBuildMode.NativeBasicWall && w.WallClass == StationWallClass.Guard);
        int activeTicketGateCount = plan.TicketGates.Count(g => g.BuildMode != TicketGateBuildMode.Skipped);

        return new ShellImportPreviewResponse
        {
            StationName = plan.StationName,
            TotalItems = plan.TotalItems,
            CreateCount = plan.CreateCount,
            UpdateCount = plan.UpdateCount,
            SkipCount = plan.SkipCount,
            WallCount = activeWallCount,
            PerimeterWallCount = perimeterWallCount,
            PartitionWallCount = partitionWallCount,
            GuardWallCount = guardWallCount,
            HostedOpeningCount = plan.HostedOpeningCount,
            UnhostedOpeningCount = plan.UnhostedOpeningCount,
            TicketGateCount = activeTicketGateCount,
            DirectShapeFallbackGateCount = plan.DirectShapeFallbackGateCount,
            UnmatchedLevelCount = plan.UnmatchedLevelCount,
            LevelMappings = plan.LevelMatches.Select(ToLevelMappingDto).ToArray(),
            Walls = walls,
            Openings = openings,
            TicketGates = ticketGates,
            Warnings = warnings,
        };
    }

    public static ShellImportApplyResponse Apply(
        Document doc,
        Prepared prepared,
        ShellImportPlanRequest request)
    {
        return Apply(doc, prepared, request, useOuterTransactionGroup: false, persistSidecarFile: true, out _);
    }

    public static ShellImportApplyResponse Apply(
        Document doc,
        Prepared prepared,
        ShellImportPlanRequest request,
        bool useOuterTransactionGroup,
        bool persistSidecarFile,
        out ShellImportLinkFile? updatedLinkFile)
    {
        ShellImportPlan plan = prepared.Plan;
        List<ShellImportApplyResultItem> results = new();
        List<ShellImportWarning> warnings = new(prepared.ExtraWarnings);
        warnings.AddRange(plan.Warnings);

        Dictionary<string, ShellImportLinkElement> previousById = prepared.ExistingLinkFile is not null
            ? prepared.ExistingLinkFile.IndexByCanonicalId()
            : new Dictionary<string, ShellImportLinkElement>(StringComparer.Ordinal);
        List<ShellImportLinkElement> previousElements = prepared.ExistingLinkFile?.Elements ?? new List<ShellImportLinkElement>();

        ShellImportLinkFile nextLink = new()
        {
            CreatedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            Source = new ShellImportLinkSource
            {
                Path = request.Path,
                Schema = prepared.SourceDoc.Schema,
                SchemaVersion = prepared.SourceDoc.SchemaVersion,
                StationName = plan.StationName,
                ProjectEpsg = plan.ProjectEpsg,
            },
            Model = new ShellImportLinkModel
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
        int wallsCreated = 0;
        int openingsCreated = 0;
        int ticketGatesCreated = 0;
        HashSet<string> preDeletedCanonicalIds = new(StringComparer.Ordinal);
        HashSet<string> replacedCanonicalIds = new(StringComparer.Ordinal);
        List<string> failedItemIds = new();

        WarningCollector swallower = new();

        TransactionGroup? ownedGroup = useOuterTransactionGroup ? null : new TransactionGroup(doc, "Import station shell");
        try
        {
            if (ownedGroup is not null && ownedGroup.Start() != TransactionStatus.Started)
            {
                throw new InvalidOperationException("Revit failed to start the station shell import transaction group.");
            }

            // 1. Delete previously linked elements marked for Update (and any upgraded FallbackDirectShape ticket gates).
            // Delete openings and ticket gates before walls so cascading Revit wall->door deletes never cause double-delete errors.
            HashSet<string> updateCanonicalIds = CollectIdsToDeleteBeforeCreate(doc, plan, previousById);
            if (updateCanonicalIds.Count > 0)
            {
                RunTransaction(doc, "Remove updated station shell elements", swallower, () =>
                {
                    IEnumerable<ShellImportLinkElement> orderedDeletes = previousElements
                        .Where(prev => updateCanonicalIds.Contains(prev.CanonicalId))
                        .OrderBy(prev => DeleteSortOrder(prev.Kind));

                    foreach (ShellImportLinkElement prev in orderedDeletes)
                    {
                        if (DeleteLinkedElement(doc, prev))
                        {
                            preDeletedCanonicalIds.Add(prev.CanonicalId);
                        }
                    }
                });
            }

            bool hasWork =
                plan.Walls.Any(w => IsActionable(w.Action)) ||
                plan.Openings.Any(o => IsActionable(o.Action)) ||
                plan.TicketGates.Any(g => IsActionable(g.Action) || ShouldUpgradeFallbackTicketGate(doc, g.Action, g.Id, g.FamilyName, previousById));

            if (hasWork)
            {
                RunTransaction(doc, "Build station shell walls, openings, and ticket gates", swallower, () =>
                {
                    // Pass 1: Native Revit walls. Track all active walls (created, updated, and existing SkipExisting) by WallPlan.Id
                    // so hosted openings in Pass 2 can immediately host into newly created OR unchanged existing walls.
                    Dictionary<string, Wall> resolvedHostWallsById = new(StringComparer.Ordinal);
                    bool anyWallsBuilt = false;

                    foreach (WallPlan wall in plan.Walls)
                    {
                        if (!IsActionable(wall.Action))
                        {
                            skipped++;
                            CarryOverOrRecordSkip(nextLink, previousById, wall.Id, "wall", wall.Action);
                            if (wall.Action == ShellImportElementAction.SkipExisting)
                            {
                                Wall? existingWall = ResolveExistingWall(doc, wall, previousById);
                                if (existingWall is not null)
                                {
                                    resolvedHostWallsById[wall.Id] = existingWall;
                                }
                            }

                            results.Add(SkippedResult(wall.Id, "wall", wall.Action, wall.BuildMode.ToString(), previousById));
                            continue;
                        }

                        WallExecutionOutcome outcome = ExecuteWall(doc, wall, prepared.BasicWallTypes, prepared.DefaultFallbackWallType, warnings);
                        if (outcome.Wall is null)
                        {
                            failed++;
                            failedItemIds.Add(wall.Id);
                            nextLink.Skipped.Add(new ShellImportLinkSkipped
                            {
                                CanonicalId = wall.Id,
                                Kind = "wall",
                                Reason = "Failed",
                            });
                            results.Add(new ShellImportApplyResultItem
                            {
                                Id = wall.Id,
                                Kind = "wall",
                                Action = wall.Action.ToString(),
                                Status = "Failed",
                                BuildMode = WallBuildMode.Skipped.ToString(),
                                Message = outcome.Message,
                            });
                            continue;
                        }

                        anyWallsBuilt = true;
                        resolvedHostWallsById[wall.Id] = outcome.Wall;
                        if (preDeletedCanonicalIds.Contains(wall.Id))
                        {
                            replacedCanonicalIds.Add(wall.Id);
                        }

                        bool isUpdate = wall.Action == ShellImportElementAction.Update;
                        if (isUpdate)
                        {
                            updated++;
                        }
                        else
                        {
                            created++;
                        }

                        wallsCreated++;
                        nextLink.Elements.Add(new ShellImportLinkElement
                        {
                            CanonicalId = wall.Id,
                            Kind = "wall",
                            GisId = wall.Metadata.GisId,
                            GisRevitKey = wall.Metadata.GisRevitKey,
                            SourceIds = wall.Metadata.SourceIds.ToList(),
                            ElementUniqueId = outcome.Wall.UniqueId,
                            ElementId = outcome.Wall.Id.Value,
                            BuildMode = WallBuildMode.NativeBasicWall.ToString(),
                            FamilyOrTypeName = outcome.WallTypeName,
                            LevelId = wall.KanizuLevelId,
                            ContentHash = wall.Metadata.ContentHash,
                        });
                        results.Add(new ShellImportApplyResultItem
                        {
                            Id = wall.Id,
                            Kind = "wall",
                            Action = wall.Action.ToString(),
                            Status = isUpdate ? "Updated" : "Created",
                            ElementId = outcome.Wall.Id.Value,
                            UniqueId = outcome.Wall.UniqueId,
                            BuildMode = WallBuildMode.NativeBasicWall.ToString(),
                            Message = outcome.Message,
                        });
                    }

                    // Ensure newly created wall geometry is regenerated before placing wall-hosted doors/openings.
                    if (anyWallsBuilt && plan.Openings.Any(o => IsActionable(o.Action)))
                    {
                        doc.Regenerate();
                    }

                    // Pass 2: Wall-hosted OST_Doors openings.
                    List<FamilySymbol> doorSymbols = CollectDoorFamilySymbols(doc);
                    Dictionary<string, ElementId> openingVariantCache = new(StringComparer.OrdinalIgnoreCase);

                    foreach (OpeningPlan opening in plan.Openings)
                    {
                        if (!IsActionable(opening.Action))
                        {
                            skipped++;
                            CarryOverOrRecordSkip(nextLink, previousById, opening.Id, "opening", opening.Action);
                            results.Add(SkippedResult(opening.Id, "opening", opening.Action, opening.BuildMode.ToString(), previousById));
                            continue;
                        }

                        OpeningExecutionOutcome outcome = ExecuteOpening(
                            doc,
                            opening,
                            resolvedHostWallsById,
                            doorSymbols,
                            openingVariantCache,
                            warnings);

                        if (outcome.Instance is null)
                        {
                            failed++;
                            failedItemIds.Add(opening.Id);
                            nextLink.Skipped.Add(new ShellImportLinkSkipped
                            {
                                CanonicalId = opening.Id,
                                Kind = "opening",
                                Reason = "Failed",
                            });
                            results.Add(new ShellImportApplyResultItem
                            {
                                Id = opening.Id,
                                Kind = "opening",
                                Action = opening.Action.ToString(),
                                Status = "Failed",
                                BuildMode = OpeningBuildMode.Skipped.ToString(),
                                Message = outcome.Message,
                            });
                            continue;
                        }

                        if (preDeletedCanonicalIds.Contains(opening.Id))
                        {
                            replacedCanonicalIds.Add(opening.Id);
                        }

                        bool isUpdate = opening.Action == ShellImportElementAction.Update;
                        if (isUpdate)
                        {
                            updated++;
                        }
                        else
                        {
                            created++;
                        }

                        openingsCreated++;
                        nextLink.Elements.Add(new ShellImportLinkElement
                        {
                            CanonicalId = opening.Id,
                            Kind = "opening",
                            GisId = opening.Metadata.GisId,
                            GisRevitKey = opening.Metadata.GisRevitKey,
                            SourceIds = opening.Metadata.SourceIds.ToList(),
                            ElementUniqueId = outcome.Instance.UniqueId,
                            ElementId = outcome.Instance.Id.Value,
                            BuildMode = OpeningBuildMode.HostedDoorFamily.ToString(),
                            FamilyOrTypeName = outcome.FamilyName,
                            LevelId = opening.KanizuLevelId,
                            HostWallCanonicalId = opening.HostWallId,
                            ContentHash = opening.Metadata.ContentHash,
                        });
                        results.Add(new ShellImportApplyResultItem
                        {
                            Id = opening.Id,
                            Kind = "opening",
                            Action = opening.Action.ToString(),
                            Status = isUpdate ? "Updated" : "Created",
                            ElementId = outcome.Instance.Id.Value,
                            UniqueId = outcome.Instance.UniqueId,
                            BuildMode = OpeningBuildMode.HostedDoorFamily.ToString(),
                            Message = outcome.Message,
                        });
                    }

                    // Pass 3: Ticket-gate banks (KNZ_FIX_TicketGateBank with DirectShape fallback + PR #111 auto-upgrade guard).
                    foreach (TicketGatePlan gate in plan.TicketGates)
                    {
                        bool upgradeFallback = ShouldUpgradeFallbackTicketGate(doc, gate.Action, gate.Id, gate.FamilyName, previousById);
                        ShellImportElementAction effectiveAction = upgradeFallback ? ShellImportElementAction.Update : gate.Action;

                        if (!IsActionable(effectiveAction))
                        {
                            skipped++;
                            CarryOverOrRecordSkip(nextLink, previousById, gate.Id, "ticket_gate", effectiveAction);
                            results.Add(SkippedResult(gate.Id, "ticket_gate", effectiveAction, gate.BuildMode.ToString(), previousById));
                            continue;
                        }

                        ElementExecutionOutcome outcome = ExecuteTicketGate(doc, gate, warnings);
                        if (outcome.Element is null)
                        {
                            failed++;
                            failedItemIds.Add(gate.Id);
                            nextLink.Skipped.Add(new ShellImportLinkSkipped
                            {
                                CanonicalId = gate.Id,
                                Kind = "ticket_gate",
                                Reason = "Failed",
                            });
                            results.Add(new ShellImportApplyResultItem
                            {
                                Id = gate.Id,
                                Kind = "ticket_gate",
                                Action = effectiveAction.ToString(),
                                Status = "Failed",
                                BuildMode = TicketGateBuildMode.Skipped.ToString(),
                                Message = outcome.Message,
                            });
                            continue;
                        }

                        if (preDeletedCanonicalIds.Contains(gate.Id))
                        {
                            replacedCanonicalIds.Add(gate.Id);
                        }

                        bool isUpdate = effectiveAction == ShellImportElementAction.Update;
                        if (isUpdate)
                        {
                            updated++;
                        }
                        else
                        {
                            created++;
                        }

                        ticketGatesCreated++;
                        nextLink.Elements.Add(new ShellImportLinkElement
                        {
                            CanonicalId = gate.Id,
                            Kind = "ticket_gate",
                            GisId = gate.Metadata.GisId,
                            GisRevitKey = gate.Metadata.GisRevitKey,
                            SourceIds = gate.Metadata.SourceIds.ToList(),
                            ElementUniqueId = outcome.Element.UniqueId,
                            ElementId = outcome.Element.Id.Value,
                            BuildMode = outcome.ActualBuildMode,
                            FamilyOrTypeName = outcome.FamilyOrTypeName,
                            LevelId = gate.KanizuLevelId,
                            ContentHash = gate.Metadata.ContentHash,
                        });
                        results.Add(new ShellImportApplyResultItem
                        {
                            Id = gate.Id,
                            Kind = "ticket_gate",
                            Action = effectiveAction.ToString(),
                            Status = isUpdate ? "Updated" : "Created",
                            ElementId = outcome.Element.Id.Value,
                            UniqueId = outcome.Element.UniqueId,
                            BuildMode = outcome.ActualBuildMode,
                            Message = outcome.Message,
                        });
                    }
                });
            }
            else
            {
                // Still carry over existing link entries and record skipped items so totals match preview.
                foreach (WallPlan wall in plan.Walls)
                {
                    skipped++;
                    CarryOverOrRecordSkip(nextLink, previousById, wall.Id, "wall", wall.Action);
                    results.Add(SkippedResult(wall.Id, "wall", wall.Action, wall.BuildMode.ToString(), previousById));
                }

                foreach (OpeningPlan opening in plan.Openings)
                {
                    skipped++;
                    CarryOverOrRecordSkip(nextLink, previousById, opening.Id, "opening", opening.Action);
                    results.Add(SkippedResult(opening.Id, "opening", opening.Action, opening.BuildMode.ToString(), previousById));
                }

                foreach (TicketGatePlan gate in plan.TicketGates)
                {
                    skipped++;
                    CarryOverOrRecordSkip(nextLink, previousById, gate.Id, "ticket_gate", gate.Action);
                    results.Add(SkippedResult(gate.Id, "ticket_gate", gate.Action, gate.BuildMode.ToString(), previousById));
                }
            }

            // P0-2: Never assimilate partial destruction when any replacement failed or went missing after pre-delete.
            StandaloneImportSafety.EnsureReplacementsSucceededAfterPreDelete(
                "station-shell",
                new StandaloneReplacementOutcome(preDeletedCanonicalIds, replacedCanonicalIds, failedItemIds));

            if (ownedGroup is not null)
            {
                TransactionStatus assimilateStatus = ownedGroup.Assimilate();
                if (assimilateStatus != TransactionStatus.Committed)
                {
                    throw new InvalidOperationException(
                        $"Revit did not assimilate the station shell import transaction group (status: {assimilateStatus}).");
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
                        $"{ex.Message} Additionally, rolling back the station shell import transaction group returned status '{rollbackStatus}'.",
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
                warnings.Add(new ShellImportWarning(
                    "SH-LINK-002",
                    "shellImport.warn.linkSaveFailed",
                    string.Empty,
                    VerticalImportWarningSeverity.Warning,
                    $"Station shell was imported, but the link file could not be written: {ex.Message}"));
            }
        }

        if (swallower.WarningCount > 0)
        {
            warnings.Add(new ShellImportWarning(
                "SH-REVIT-001",
                "shellImport.warn.revitWarningsSuppressed",
                string.Empty,
                VerticalImportWarningSeverity.Info,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Revit raised {0} warning(s) while building station shell elements.",
                    swallower.WarningCount)));
        }

        return new ShellImportApplyResponse
        {
            Created = created,
            Updated = updated,
            Skipped = skipped,
            Failed = failed,
            WallsCreated = wallsCreated,
            OpeningsCreated = openingsCreated,
            TicketGatesCreated = ticketGatesCreated,
            LinkFilePath = savedLinkPath,
            Results = results.ToArray(),
            Warnings = warnings.Select(ToWarningDto).ToArray(),
        };
    }

    private sealed class WallExecutionOutcome
    {
        public Wall? Wall { get; set; }

        public string WallTypeName { get; set; } = string.Empty;

        public string Message { get; set; } = string.Empty;
    }

    private sealed class OpeningExecutionOutcome
    {
        public FamilyInstance? Instance { get; set; }

        public string FamilyName { get; set; } = string.Empty;

        public string Message { get; set; } = string.Empty;
    }

    private sealed class ElementExecutionOutcome
    {
        public Element? Element { get; set; }

        public string ActualBuildMode { get; set; } = string.Empty;

        public string FamilyOrTypeName { get; set; } = string.Empty;

        public string Message { get; set; } = string.Empty;
    }

    private static WallExecutionOutcome ExecuteWall(
        Document doc,
        WallPlan wall,
        List<WallType> basicWallTypes,
        WallType? defaultFallbackWallType,
        List<ShellImportWarning> warnings)
    {
        Level? baseLevel = wall.TargetLevel is not null
            ? doc.GetElement(new ElementId(wall.TargetLevel.ElementId)) as Level
            : null;
        if (baseLevel is null)
        {
            string msg = $"Target Revit level for wall '{wall.Id}' was not found in the active document.";
            warnings.Add(new ShellImportWarning(
                "SH-WL-010",
                "shellImport.warn.wallBuildFailed",
                wall.Id,
                VerticalImportWarningSeverity.Error,
                msg));
            return new WallExecutionOutcome { Message = msg };
        }

        WallType? wallType = ResolveWallTypeForPlan(doc, wall, basicWallTypes, defaultFallbackWallType);
        if (wallType is null)
        {
            string msg = $"No Basic WallType is available in the document for wall '{wall.Id}'.";
            warnings.Add(new ShellImportWarning(
                "SH-WL-010",
                "shellImport.warn.wallBuildFailed",
                wall.Id,
                VerticalImportWarningSeverity.Error,
                msg));
            return new WallExecutionOutcome { Message = msg };
        }

        double shortCurveTol = doc.Application.ShortCurveTolerance;
        XYZ startPt = new(wall.Start.XFeet, wall.Start.YFeet, baseLevel.ProjectElevation);
        XYZ endPt = new(wall.End.XFeet, wall.End.YFeet, baseLevel.ProjectElevation);
        if (startPt.DistanceTo(endPt) <= shortCurveTol * 2.0d)
        {
            string msg = $"Wall '{wall.Id}' centerline is shorter than Revit's minimum curve tolerance.";
            warnings.Add(new ShellImportWarning(
                "SH-WL-010",
                "shellImport.warn.wallBuildFailed",
                wall.Id,
                VerticalImportWarningSeverity.Warning,
                msg));
            return new WallExecutionOutcome { Message = msg };
        }

        using SubTransaction sub = new(doc);
        sub.Start();
        try
        {
            Line curve = Line.CreateBound(startPt, endPt);
            Wall createdWall = Wall.Create(
                doc,
                curve,
                wallType.Id,
                baseLevel.Id,
                wall.HeightFeet,
                0.0d,
                false,
                false);

            Parameter? locationLineParam = createdWall.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM);
            if (locationLineParam is not null && !locationLineParam.IsReadOnly && locationLineParam.StorageType == StorageType.Integer)
            {
                try
                {
                    locationLineParam.Set((int)WallLocationLine.WallCenterline);
                }
                catch
                {
                    // Keep default wall location line if locked.
                }
            }

            Parameter? topConstraintParam = createdWall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE);
            if (topConstraintParam is not null && !topConstraintParam.IsReadOnly && topConstraintParam.StorageType == StorageType.ElementId)
            {
                try
                {
                    topConstraintParam.Set(ElementId.InvalidElementId);
                }
                catch
                {
                    // Keep existing constraint if locked.
                }
            }

            Parameter? heightParam = createdWall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM);
            if (heightParam is not null && !heightParam.IsReadOnly && heightParam.StorageType == StorageType.Double)
            {
                try
                {
                    heightParam.Set(wall.HeightFeet);
                }
                catch
                {
                    // Wall.Create already applied unconnected height.
                }
            }

            StampWallSharedParameters(createdWall, wall);
            sub.Commit();

            return new WallExecutionOutcome
            {
                Wall = createdWall,
                WallTypeName = wallType.Name ?? wall.PreferredWallTypeName,
            };
        }
        catch (Exception ex)
        {
            sub.RollBack();
            string msg = $"Wall '{wall.Id}' could not be created: {ex.Message}";
            warnings.Add(new ShellImportWarning(
                "SH-WL-010",
                "shellImport.warn.wallBuildFailed",
                wall.Id,
                VerticalImportWarningSeverity.Error,
                msg));
            return new WallExecutionOutcome { Message = msg };
        }
    }

    private static OpeningExecutionOutcome ExecuteOpening(
        Document doc,
        OpeningPlan opening,
        Dictionary<string, Wall> resolvedHostWallsById,
        List<FamilySymbol> doorSymbols,
        Dictionary<string, ElementId> openingVariantCache,
        List<ShellImportWarning> warnings)
    {
        if (string.IsNullOrWhiteSpace(opening.HostWallId) ||
            !resolvedHostWallsById.TryGetValue(opening.HostWallId!, out Wall? hostWall) ||
            hostWall is null ||
            !hostWall.IsValidObject)
        {
            string msg = $"Host wall '{opening.HostWallId ?? "(none)"}' for opening '{opening.Id}' was not found in the active document.";
            warnings.Add(new ShellImportWarning(
                "SH-OP-010",
                "shellImport.warn.openingHostWallNotFoundInDoc",
                opening.Id,
                VerticalImportWarningSeverity.Warning,
                msg));
            return new OpeningExecutionOutcome { Message = msg };
        }

        Level? baseLevel = opening.TargetLevel is not null
            ? doc.GetElement(new ElementId(opening.TargetLevel.ElementId)) as Level
            : null;
        if (baseLevel is null)
        {
            baseLevel = doc.GetElement(hostWall.LevelId) as Level;
        }

        if (baseLevel is null)
        {
            string msg = $"Target Revit level for opening '{opening.Id}' was not found in the active document.";
            warnings.Add(new ShellImportWarning(
                "SH-OP-013",
                "shellImport.warn.openingPlaceFailed",
                opening.Id,
                VerticalImportWarningSeverity.Warning,
                msg));
            return new OpeningExecutionOutcome { Message = msg };
        }

        FamilySymbol? baseSymbol = ResolveDoorSymbol(doorSymbols, opening.FamilyName, out bool usedFallback);
        if (baseSymbol is null)
        {
            string msg = $"No OST_Doors family is loaded in this model; opening '{opening.Id}' ({opening.FamilyName}) could not be placed.";
            warnings.Add(new ShellImportWarning(
                "SH-OP-012",
                "shellImport.warn.openingNoDoorFamilyLoaded",
                opening.Id,
                VerticalImportWarningSeverity.Warning,
                msg));
            return new OpeningExecutionOutcome { Message = msg };
        }

        if (usedFallback)
        {
            warnings.Add(new ShellImportWarning(
                "SH-OP-011",
                "shellImport.warn.openingFamilyFallback",
                opening.Id,
                VerticalImportWarningSeverity.Warning,
                $"Opening family '{opening.FamilyName}' is not loaded; placed opening '{opening.Id}' using fallback door family '{baseSymbol.FamilyName}'."));
        }

        using SubTransaction sub = new(doc);
        sub.Start();
        try
        {
            FamilySymbol effectiveSymbol = ResolveOrCreateOpeningSymbolVariant(
                doc,
                baseSymbol,
                opening,
                openingVariantCache,
                out string? newVariantCacheKey);

            if (!effectiveSymbol.IsActive)
            {
                effectiveSymbol.Activate();
                doc.Regenerate();
            }

            XYZ placementPoint = ResolveOpeningPlacementPointOnWall(opening, hostWall, baseLevel);
            FamilyInstance instance = doc.Create.NewFamilyInstance(
                placementPoint,
                effectiveSymbol,
                hostWall,
                baseLevel,
                StructuralType.NonStructural);

            ApplyOpeningDimensionParameters(instance, opening);
            StampOpeningSharedParameters(instance, opening);
            sub.Commit();

            if (!string.IsNullOrWhiteSpace(newVariantCacheKey))
            {
                openingVariantCache[newVariantCacheKey!] = effectiveSymbol.Id;
                if (!doorSymbols.Any(s => s.Id == effectiveSymbol.Id))
                {
                    doorSymbols.Add(effectiveSymbol);
                }
            }

            return new OpeningExecutionOutcome
            {
                Instance = instance,
                FamilyName = effectiveSymbol.FamilyName ?? opening.FamilyName,
                Message = usedFallback ? $"Placed with fallback family '{effectiveSymbol.FamilyName}'." : string.Empty,
            };
        }
        catch (Exception ex)
        {
            sub.RollBack();
            string msg = $"Could not place hosted opening '{opening.Id}' on wall '{opening.HostWallId}': {ex.Message}";
            warnings.Add(new ShellImportWarning(
                "SH-OP-013",
                "shellImport.warn.openingPlaceFailed",
                opening.Id,
                VerticalImportWarningSeverity.Warning,
                msg));
            return new OpeningExecutionOutcome { Message = msg };
        }
    }

    private static ElementExecutionOutcome ExecuteTicketGate(
        Document doc,
        TicketGatePlan gate,
        List<ShellImportWarning> warnings)
    {
        Level? baseLevel = gate.TargetLevel is not null
            ? doc.GetElement(new ElementId(gate.TargetLevel.ElementId)) as Level
            : null;
        if (baseLevel is null)
        {
            string msg = $"Target Revit level for ticket gate '{gate.Id}' was not found in the active document.";
            warnings.Add(new ShellImportWarning(
                "SH-TG-011",
                "shellImport.warn.ticketGateBuildFailed",
                gate.Id,
                VerticalImportWarningSeverity.Error,
                msg));
            return new ElementExecutionOutcome
            {
                ActualBuildMode = TicketGateBuildMode.Skipped.ToString(),
                Message = msg,
            };
        }

        FamilySymbol? symbol = FindFamilySymbol(doc, gate.FamilyName, gate.PreferredFamilyTypeName);
        if (symbol is not null)
        {
            using SubTransaction sub = new(doc);
            sub.Start();
            try
            {
                if (!symbol.IsActive)
                {
                    symbol.Activate();
                    doc.Regenerate();
                }

                XYZ origin = new(gate.PlacementOrigin.XFeet, gate.PlacementOrigin.YFeet, baseLevel.ProjectElevation);
                FamilyInstance instance = doc.Create.NewFamilyInstance(
                    origin,
                    symbol,
                    baseLevel,
                    StructuralType.NonStructural);

                if (Math.Abs(gate.FamilyRotationRadians) > 1e-9d)
                {
                    Line axis = Line.CreateBound(origin, origin + XYZ.BasisZ);
                    ElementTransformUtils.RotateElement(doc, instance.Id, axis, gate.FamilyRotationRadians);
                }

                ApplyDimensionParameters(instance, gate.DimensionsMm);
                StampTicketGateSharedParameters(instance, gate);
                sub.Commit();

                return new ElementExecutionOutcome
                {
                    Element = instance,
                    ActualBuildMode = TicketGateBuildMode.FamilyInstance.ToString(),
                    FamilyOrTypeName = !string.IsNullOrWhiteSpace(symbol.Name)
                        ? $"{symbol.FamilyName}: {symbol.Name}"
                        : gate.FamilyName,
                };
            }
            catch (Exception ex)
            {
                sub.RollBack();
                warnings.Add(new ShellImportWarning(
                    "SH-TG-010",
                    "shellImport.warn.ticketGateFamilyPlaceFailedFallback",
                    gate.Id,
                    VerticalImportWarningSeverity.Warning,
                    $"Could not place ticket gate family '{gate.FamilyName}' for '{gate.Id}' ({ex.Message}); falling back to DirectShape."));
            }
        }
        else if (gate.BuildMode != TicketGateBuildMode.FallbackDirectShape)
        {
            warnings.Add(new ShellImportWarning(
                "SH-TG-004",
                "shellImport.warn.ticketGateFamilyFallback",
                gate.Id,
                VerticalImportWarningSeverity.Info,
                $"Starter Kit family '{gate.FamilyName}' is not loaded; placing ticket gate bank '{gate.Id}' as a DirectShape fallback."));
        }

        // Graceful DirectShape prism fallback using FootprintRing + HeightFeet.
        using (SubTransaction sub = new(doc))
        {
            sub.Start();
            try
            {
                DirectShape? ds = TryCreateTicketGateDirectShape(doc, gate, baseLevel.ProjectElevation, out string? dsError);
                if (ds is not null)
                {
                    StampTicketGateSharedParameters(ds, gate);
                    sub.Commit();
                    return new ElementExecutionOutcome
                    {
                        Element = ds,
                        ActualBuildMode = TicketGateBuildMode.FallbackDirectShape.ToString(),
                        FamilyOrTypeName = gate.FamilyName,
                        Message = $"Family '{gate.FamilyName}' not loaded; created fallback DirectShape.",
                    };
                }

                sub.RollBack();
                string msg = dsError ?? $"Ticket gate bank '{gate.Id}' could not be created.";
                warnings.Add(new ShellImportWarning(
                    "SH-TG-011",
                    "shellImport.warn.ticketGateBuildFailed",
                    gate.Id,
                    VerticalImportWarningSeverity.Error,
                    msg));
                return new ElementExecutionOutcome
                {
                    ActualBuildMode = TicketGateBuildMode.Skipped.ToString(),
                    Message = msg,
                };
            }
            catch (Exception ex)
            {
                sub.RollBack();
                string msg = $"Ticket gate bank '{gate.Id}' fallback DirectShape failed: {ex.Message}";
                warnings.Add(new ShellImportWarning(
                    "SH-TG-011",
                    "shellImport.warn.ticketGateBuildFailed",
                    gate.Id,
                    VerticalImportWarningSeverity.Error,
                    msg));
                return new ElementExecutionOutcome
                {
                    ActualBuildMode = TicketGateBuildMode.Skipped.ToString(),
                    Message = msg,
                };
            }
        }
    }

    private static XYZ ResolveOpeningPlacementPointOnWall(OpeningPlan opening, Wall hostWall, Level baseLevel)
    {
        XYZ planned = new(opening.Center.XFeet, opening.Center.YFeet, baseLevel.ProjectElevation);
        if (hostWall.Location is LocationCurve locationCurve && locationCurve.Curve is not null)
        {
            try
            {
                IntersectionResult? projected = locationCurve.Curve.Project(planned);
                if (projected is not null && projected.XYZPoint is not null && projected.Distance <= MaxHostWallProjectionDistanceFeet)
                {
                    return new XYZ(projected.XYZPoint.X, projected.XYZPoint.Y, baseLevel.ProjectElevation);
                }
            }
            catch
            {
                // Fall back to planner's centerline point.
            }
        }

        return planned;
    }

    private static FamilySymbol ResolveOrCreateOpeningSymbolVariant(
        Document doc,
        FamilySymbol baseSymbol,
        OpeningPlan opening,
        Dictionary<string, ElementId> variantCache,
        out string? newCacheKey)
    {
        newCacheKey = null;

        bool baseTypeHasWidth = HasWritableDoubleParameter(baseSymbol, BuiltInParameter.DOOR_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM, WidthParameterNames);
        bool baseTypeHasHeight = HasWritableDoubleParameter(baseSymbol, BuiltInParameter.DOOR_HEIGHT, BuiltInParameter.FAMILY_HEIGHT_PARAM, HeightParameterNames);

        bool typeMatchesDimensions =
            (!baseTypeHasWidth || ParameterApproxEquals(baseSymbol, BuiltInParameter.DOOR_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM, WidthParameterNames, opening.WidthFeet)) &&
            (!baseTypeHasHeight || ParameterApproxEquals(baseSymbol, BuiltInParameter.DOOR_HEIGHT, BuiltInParameter.FAMILY_HEIGHT_PARAM, HeightParameterNames, opening.HeightFeet));

        bool typeMatchesMetadata =
            TypeSharedParamMatchesOrAbsent(baseSymbol, GisSharedParameters.GisDoor, opening.Metadata.GisDoor) &&
            TypeSharedParamMatchesOrAbsent(baseSymbol, GisSharedParameters.GisOpeningCategory, opening.Metadata.GisOpeningCategory) &&
            TypeSharedParamMatchesOrAbsent(baseSymbol, GisSharedParameters.GisAccessCon, opening.Metadata.GisAccessCon);

        if (typeMatchesDimensions && typeMatchesMetadata)
        {
            // Fill any blank type parameters on the base symbol without disturbing non-empty values.
            StampTypeSharedTextIfBlank(baseSymbol, GisSharedParameters.GisDoor, opening.Metadata.GisDoor);
            StampTypeSharedTextIfBlank(baseSymbol, GisSharedParameters.GisOpeningCategory, opening.Metadata.GisOpeningCategory);
            StampTypeSharedTextIfBlank(baseSymbol, GisSharedParameters.GisAccessCon, opening.Metadata.GisAccessCon);
            return baseSymbol;
        }

        int widthMm = (int)Math.Round(opening.WidthMeters * 1000.0d);
        int heightMm = (int)Math.Round(opening.HeightMeters * 1000.0d);
        string variantName = BuildOpeningVariantTypeName(
            widthMm,
            heightMm,
            opening.Metadata.GisDoor,
            opening.Metadata.GisOpeningCategory,
            opening.Metadata.GisAccessCon);
        string cacheKey = $"{baseSymbol.FamilyName}||{variantName}";

        if (variantCache.TryGetValue(cacheKey, out ElementId? cachedId) &&
            cachedId is not null &&
            doc.GetElement(cachedId) is FamilySymbol cachedSymbol &&
            cachedSymbol.IsValidObject)
        {
            return cachedSymbol;
        }

        // Reuse an existing type of the same family if a previous run already created it.
        FamilySymbol? existing = FindFamilySymbol(doc, baseSymbol.FamilyName, variantName);
        if (existing is not null && string.Equals(existing.Name, variantName, StringComparison.OrdinalIgnoreCase))
        {
            ConfigureOpeningSymbolVariant(existing, opening);
            newCacheKey = cacheKey;
            return existing;
        }

        try
        {
            if (baseSymbol.Duplicate(variantName) is FamilySymbol duplicated)
            {
                ConfigureOpeningSymbolVariant(duplicated, opening);
                newCacheKey = cacheKey;
                return duplicated;
            }
        }
        catch
        {
            // If the family forbids type duplication, proceed with the base symbol cleanly.
        }

        return baseSymbol;
    }

    private static string BuildOpeningVariantTypeName(
        int widthMm,
        int heightMm,
        string gisDoor,
        string gisOpeningCategory,
        string gisAccessCon)
    {
        string suffix = string.Equals(gisOpeningCategory, "pedestrian", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(gisAccessCon, "none", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : $"_{SanitizeTypeToken(gisOpeningCategory)}_{SanitizeTypeToken(gisAccessCon)}";
        string doorPart = string.IsNullOrWhiteSpace(gisDoor) ? string.Empty : $"_{SanitizeTypeToken(gisDoor)}";
        return $"KNZ_{widthMm}x{heightMm}{doorPart}{suffix}";
    }

    private static string SanitizeTypeToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return "default";
        }

        char[] chars = token.Trim().ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            char c = chars[i];
            if (!char.IsLetterOrDigit(c) && c != '_' && c != '-')
            {
                chars[i] = '_';
            }
        }

        return new string(chars);
    }

    private static void ConfigureOpeningSymbolVariant(FamilySymbol symbol, OpeningPlan opening)
    {
        TrySetDoubleParameter(symbol, opening.WidthFeet, BuiltInParameter.DOOR_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM, WidthParameterNames);
        TrySetDoubleParameter(symbol, opening.HeightFeet, BuiltInParameter.DOOR_HEIGHT, BuiltInParameter.FAMILY_HEIGHT_PARAM, HeightParameterNames);
        TrySetSharedText(symbol, GisSharedParameters.GisDoor, opening.Metadata.GisDoor);
        TrySetSharedText(symbol, GisSharedParameters.GisOpeningCategory, opening.Metadata.GisOpeningCategory);
        TrySetSharedText(symbol, GisSharedParameters.GisAccessCon, opening.Metadata.GisAccessCon);
    }

    private static void ApplyOpeningDimensionParameters(FamilyInstance instance, OpeningPlan opening)
    {
        if (opening.WidthFeet > 1e-4d)
        {
            TrySetDoubleParameter(instance, opening.WidthFeet, BuiltInParameter.DOOR_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM, WidthParameterNames);
        }

        if (opening.HeightFeet > 1e-4d)
        {
            TrySetDoubleParameter(instance, opening.HeightFeet, BuiltInParameter.DOOR_HEIGHT, BuiltInParameter.FAMILY_HEIGHT_PARAM, HeightParameterNames);
        }

        if (opening.SillHeightFeet >= 0.0d)
        {
            TrySetDoubleParameter(instance, opening.SillHeightFeet, BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM, null, SillHeightParameterNames);
        }
    }

    private static void TrySetDoubleParameter(
        Element element,
        double valueFeet,
        BuiltInParameter primaryBuiltIn,
        BuiltInParameter? secondaryBuiltIn,
        string[] fallbackNames)
    {
        if (double.IsNaN(valueFeet) || double.IsInfinity(valueFeet))
        {
            return;
        }

        Parameter? param = element.get_Parameter(primaryBuiltIn);
        if ((param is null || param.IsReadOnly) && secondaryBuiltIn.HasValue)
        {
            param = element.get_Parameter(secondaryBuiltIn.Value);
        }

        if (param is null || param.IsReadOnly)
        {
            foreach (string name in fallbackNames)
            {
                Parameter? candidate = element.LookupParameter(name);
                if (candidate is not null && !candidate.IsReadOnly && candidate.StorageType == StorageType.Double)
                {
                    param = candidate;
                    break;
                }
            }
        }

        if (param is null || param.IsReadOnly || param.StorageType != StorageType.Double)
        {
            return;
        }

        try
        {
            param.Set(valueFeet);
        }
        catch
        {
            // Ignore read-only or formula-driven parameters cleanly.
        }
    }

    private static bool HasWritableDoubleParameter(
        Element element,
        BuiltInParameter primaryBuiltIn,
        BuiltInParameter secondaryBuiltIn,
        string[] fallbackNames)
    {
        Parameter? p = element.get_Parameter(primaryBuiltIn);
        if (p is not null && !p.IsReadOnly && p.StorageType == StorageType.Double)
        {
            return true;
        }

        p = element.get_Parameter(secondaryBuiltIn);
        if (p is not null && !p.IsReadOnly && p.StorageType == StorageType.Double)
        {
            return true;
        }

        foreach (string name in fallbackNames)
        {
            Parameter? candidate = element.LookupParameter(name);
            if (candidate is not null && !candidate.IsReadOnly && candidate.StorageType == StorageType.Double)
            {
                return true;
            }
        }

        return false;
    }

    private static bool ParameterApproxEquals(
        Element element,
        BuiltInParameter primaryBuiltIn,
        BuiltInParameter secondaryBuiltIn,
        string[] fallbackNames,
        double expectedFeet)
    {
        Parameter? p = element.get_Parameter(primaryBuiltIn);
        if (p is null || p.StorageType != StorageType.Double)
        {
            p = element.get_Parameter(secondaryBuiltIn);
        }

        if (p is null || p.StorageType != StorageType.Double)
        {
            foreach (string name in fallbackNames)
            {
                Parameter? candidate = element.LookupParameter(name);
                if (candidate is not null && candidate.StorageType == StorageType.Double)
                {
                    p = candidate;
                    break;
                }
            }
        }

        if (p is null || p.StorageType != StorageType.Double)
        {
            return true;
        }

        return Math.Abs(p.AsDouble() - expectedFeet) <= 0.005d;
    }

    private static bool TypeSharedParamMatchesOrAbsent(Element typeElement, string standardName, string expectedValue)
    {
        if (string.IsNullOrWhiteSpace(expectedValue))
        {
            return true;
        }

        string? current = ReadSharedString(typeElement, standardName);
        return string.IsNullOrWhiteSpace(current) ||
               string.Equals(current, expectedValue, StringComparison.OrdinalIgnoreCase);
    }

    private static void StampTypeSharedTextIfBlank(Element typeElement, string standardName, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        string? current = ReadSharedString(typeElement, standardName);
        if (string.IsNullOrWhiteSpace(current))
        {
            TrySetSharedText(typeElement, standardName, value);
        }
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
                // Ignore read-only or formula-driven parameters cleanly.
            }
        }
    }

    private static void StampWallSharedParameters(Wall wall, WallPlan plan)
    {
        KanizuElementOwnershipStorage.Stamp(wall, DirectShapeApplicationId, plan.Id);
        TrySetSharedText(wall, GisSharedParameters.Id, plan.Metadata.GisId, fallbackName: "gis_id");
        TrySetSharedText(wall, GisSharedParameters.GisKey, plan.Metadata.GisRevitKey, fallbackName: "gis_revit_key");
        TrySetSharedText(wall, GisSharedParameters.LevelId, plan.Metadata.LevelId, fallbackName: "gis_level_id");
        TrySetSharedText(wall, GisSharedParameters.Name, plan.Metadata.Name);
        string wallCategory = !string.IsNullOrWhiteSpace(plan.Metadata.GisCategory)
            ? plan.Metadata.GisCategory
            : ShellImportPlanner.FormatWallClass(plan.WallClass);
        TrySetSharedText(wall, GisSharedParameters.Category, wallCategory);
    }

    private static void StampOpeningSharedParameters(FamilyInstance instance, OpeningPlan plan)
    {
        KanizuElementOwnershipStorage.Stamp(instance, DirectShapeApplicationId, plan.Id);
        TrySetSharedText(instance, GisSharedParameters.Id, plan.Metadata.GisId, fallbackName: "gis_id");
        TrySetSharedText(instance, GisSharedParameters.GisKey, plan.Metadata.GisRevitKey, fallbackName: "gis_revit_key");
        TrySetSharedText(instance, GisSharedParameters.LevelId, plan.Metadata.LevelId, fallbackName: "gis_level_id");
        TrySetSharedText(instance, GisSharedParameters.Name, plan.Metadata.Name);
        TrySetSharedText(instance, GisSharedParameters.GisDoor, plan.Metadata.GisDoor);
        TrySetSharedText(instance, GisSharedParameters.GisOpeningCategory, plan.Metadata.GisOpeningCategory);
        TrySetSharedText(instance, GisSharedParameters.GisAccessCon, plan.Metadata.GisAccessCon);
    }

    private static void StampTicketGateSharedParameters(Element element, TicketGatePlan plan)
    {
        KanizuElementOwnershipStorage.Stamp(element, DirectShapeApplicationId, plan.Id);
        TrySetSharedText(element, GisSharedParameters.Id, plan.Metadata.GisId, fallbackName: "gis_id");
        TrySetSharedText(element, GisSharedParameters.GisKey, plan.Metadata.GisRevitKey, fallbackName: "gis_revit_key");
        TrySetSharedText(element, GisSharedParameters.LevelId, plan.Metadata.LevelId, fallbackName: "gis_level_id");
        TrySetSharedText(element, GisSharedParameters.Name, plan.Metadata.Name);
        TrySetSharedText(element, GisSharedParameters.GisKind, plan.Metadata.GisKind);
        TrySetSharedText(element, GisSharedParameters.GisCategory, plan.Metadata.GisCategory);
        TrySetSharedText(element, GisSharedParameters.GisFixtureType, plan.Metadata.GisFixtureType);

        if (element is DirectShape)
        {
            TrySetSharedText(element, GisSharedParameters.Category, plan.Metadata.GisCategory);
        }
        else if (element is FamilyInstance fi && fi.Symbol is not null)
        {
            StampTypeSharedTextIfBlank(fi.Symbol, GisSharedParameters.GisKind, plan.Metadata.GisKind);
            StampTypeSharedTextIfBlank(fi.Symbol, GisSharedParameters.GisCategory, plan.Metadata.GisCategory);
            StampTypeSharedTextIfBlank(fi.Symbol, GisSharedParameters.GisFixtureType, plan.Metadata.GisFixtureType);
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
            // Never crash import if a parameter refuses writes.
        }
    }

    private static DirectShape? TryCreateTicketGateDirectShape(
        Document doc,
        TicketGatePlan gate,
        double baseZFeet,
        out string? error)
    {
        error = null;
        if (gate.FootprintRing is null || !gate.FootprintRing.IsValid)
        {
            error = $"No valid footprint ring available for ticket gate '{gate.Id}'.";
            return null;
        }

        double shortCurveTol = doc.Application.ShortCurveTolerance;
        CurveLoop? loop = BuildCurveLoop(gate.FootprintRing, baseZFeet, shortCurveTol);
        double heightFeet = Math.Max(MinDirectShapeHeightFeet, gate.HeightFeet);
        if (loop is null || heightFeet <= shortCurveTol * 2.0d)
        {
            error = $"Could not build extrusion loop for ticket gate '{gate.Id}'.";
            return null;
        }

        Solid solid = GeometryCreationUtilities.CreateExtrusionGeometry(new[] { loop }, XYZ.BasisZ, heightFeet);
        ElementId categoryId = ResolveDirectShapeCategory(doc, BuiltInCategory.OST_SpecialityEquipment);
        DirectShape ds = DirectShape.CreateElement(doc, categoryId);
        ds.ApplicationId = DirectShapeApplicationId;
        ds.ApplicationDataId = gate.Id;
        ds.Name = string.IsNullOrWhiteSpace(gate.Name) ? gate.Id : gate.Name;
        ds.SetShape(new GeometryObject[] { solid });
        return ds;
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

    private static CurveLoop? BuildCurveLoop(VerticalImportRing ring, double zFeet, double shortCurveTol)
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

    /// <summary>
    /// F12: Resolves the linked wall by its link's ElementUniqueId only, and only when it is a Kanizu-owned wall for
    /// this link. A numeric ElementId is never used, so a UniqueId that resolves to the wrong class or owner yields null.
    /// </summary>
    private static Wall? ResolveExistingWall(
        Document doc,
        WallPlan wall,
        Dictionary<string, ShellImportLinkElement> previousById)
    {
        if (!previousById.TryGetValue(wall.Id, out ShellImportLinkElement? prev))
        {
            return null;
        }

        return KanizuLinkedElementGuard.ResolveOwnedShellElement(
            prev,
            uid => doc.GetElement(uid) is { IsValidObject: true } element ? element : null,
            KanizuBootstrapSyncCoordinator.DescribeLiveElement) as Wall;
    }

    private static HashSet<string> CollectIdsToDeleteBeforeCreate(
        Document doc,
        ShellImportPlan plan,
        Dictionary<string, ShellImportLinkElement> previousById)
    {
        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (WallPlan wall in plan.Walls)
        {
            if (wall.Action == ShellImportElementAction.Update)
            {
                ids.Add(wall.Id);
            }
        }

        foreach (OpeningPlan opening in plan.Openings)
        {
            if (opening.Action == ShellImportElementAction.Update)
            {
                ids.Add(opening.Id);
            }
        }

        foreach (TicketGatePlan gate in plan.TicketGates)
        {
            if (gate.Action == ShellImportElementAction.Update ||
                ShouldUpgradeFallbackTicketGate(doc, gate.Action, gate.Id, gate.FamilyName, previousById))
            {
                ids.Add(gate.Id);
            }
        }

        return ids;
    }

    private static bool ShouldUpgradeFallbackTicketGate(
        Document doc,
        ShellImportElementAction action,
        string canonicalId,
        string familyName,
        Dictionary<string, ShellImportLinkElement> previousById)
    {
        return action == ShellImportElementAction.SkipExisting &&
               previousById.TryGetValue(canonicalId, out ShellImportLinkElement? prev) &&
               string.Equals(prev.BuildMode, TicketGateBuildMode.FallbackDirectShape.ToString(), StringComparison.Ordinal) &&
               FindFamilySymbol(doc, familyName, null) is not null;
    }

    private static int DeleteSortOrder(string kind) =>
        kind switch
        {
            "opening" => 0,
            "ticket_gate" => 1,
            "wall" => 2,
            _ => 3,
        };

    /// <summary>
    /// F11/F12: Deletes a previously linked element and proves it is gone. Lookup is by ElementUniqueId only, the
    /// element must be Kanizu-owned for this link, and any refusal or failed delete throws so the import rolls back
    /// instead of leaving an old element behind as an orphan. An element already removed (for example by a cascading
    /// host-wall delete) counts as deleted.
    /// </summary>
    private static bool DeleteLinkedElement(Document doc, ShellImportLinkElement entry)
    {
        return KanizuLinkedElementGuard.DeleteOwnedShellElement(
            entry,
            uid => doc.GetElement(uid) is { IsValidObject: true } element ? element : null,
            KanizuBootstrapSyncCoordinator.DescribeLiveElement,
            element => doc.Delete(element.Id));
    }

    private static void CarryOverOrRecordSkip(
        ShellImportLinkFile nextLink,
        Dictionary<string, ShellImportLinkElement> previousById,
        string canonicalId,
        string kind,
        ShellImportElementAction action)
    {
        if (action == ShellImportElementAction.SkipExisting &&
            previousById.TryGetValue(canonicalId, out ShellImportLinkElement? existing))
        {
            nextLink.Elements.Add(existing);
            return;
        }

        nextLink.Skipped.Add(new ShellImportLinkSkipped
        {
            CanonicalId = canonicalId,
            Kind = kind,
            Reason = action.ToString(),
        });
    }

    private static ShellImportApplyResultItem SkippedResult(
        string id,
        string kind,
        ShellImportElementAction action,
        string buildMode,
        Dictionary<string, ShellImportLinkElement>? previousById = null)
    {
        ShellImportLinkElement? existing = null;
        if (action == ShellImportElementAction.SkipExisting && previousById is not null)
        {
            previousById.TryGetValue(id, out existing);
        }

        return new ShellImportApplyResultItem
        {
            Id = id,
            Kind = kind,
            Action = action.ToString(),
            Status = "Skipped",
            ElementId = existing?.ElementId,
            UniqueId = existing?.ElementUniqueId ?? string.Empty,
            BuildMode = buildMode,
            Message = action == ShellImportElementAction.SkipExisting ? "Unchanged" : action.ToString(),
        };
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

    private static List<WallType> CollectBasicWallTypes(Document doc)
    {
        return new FilteredElementCollector(doc)
            .OfClass(typeof(WallType))
            .Cast<WallType>()
            .Where(wt => wt.Kind == WallKind.Basic)
            .OrderByDescending(IsStarterKitWallType)
            .ThenBy(wt => wt.Name, StringComparer.Ordinal)
            .ToList();
    }

    private static bool IsStarterKitWallType(WallType wt)
    {
        string name = wt.Name ?? string.Empty;
        return name.StartsWith("KNZ_Wall", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsGuardWallType(WallType wt)
    {
        string name = wt.Name ?? string.Empty;
        return name.IndexOf("KNZ_Wall_GlassGuard", StringComparison.OrdinalIgnoreCase) >= 0 ||
               name.IndexOf("GlassGuard", StringComparison.OrdinalIgnoreCase) >= 0 ||
               name.IndexOf("Guard", StringComparison.OrdinalIgnoreCase) >= 0 ||
               name.IndexOf("手すり", StringComparison.Ordinal) >= 0;
    }

    private static WallType? SelectDefaultFallbackWallType(List<WallType> basicWallTypes)
    {
        if (basicWallTypes.Count == 0)
        {
            return null;
        }

        List<WallType> nonGuard = basicWallTypes.Where(wt => !IsGuardWallType(wt)).ToList();
        if (nonGuard.Count == 0)
        {
            return basicWallTypes[0];
        }

        return nonGuard.FirstOrDefault(IsStarterKitWallType)
            ?? SelectClosestThicknessWallType(nonGuard, targetThicknessMeters: 0.20d)
            ?? nonGuard[0];
    }

    private static WallType? SelectClosestThicknessWallType(List<WallType> candidates, double targetThicknessMeters)
    {
        WallType? best = null;
        double bestDelta = double.MaxValue;
        foreach (WallType wt in candidates)
        {
            double thicknessMeters = wt.Width * VerticalImportReferenceFrame.FeetToMeters;
            if (thicknessMeters <= 0.005d || double.IsNaN(thicknessMeters) || double.IsInfinity(thicknessMeters))
            {
                continue;
            }

            double delta = Math.Abs(thicknessMeters - targetThicknessMeters);
            if (delta < bestDelta)
            {
                bestDelta = delta;
                best = wt;
            }
        }

        return best;
    }

    private static WallType? SelectDefaultWallType(
        List<WallType> basicWallTypes,
        string exactName,
        StationWallClass wallClass)
    {
        if (basicWallTypes.Count == 0)
        {
            return null;
        }

        WallType? exact = basicWallTypes.FirstOrDefault(wt =>
            string.Equals(wt.Name, exactName, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact;
        }

        if (wallClass == StationWallClass.Guard)
        {
            WallType? guardMatch = basicWallTypes.FirstOrDefault(IsGuardWallType)
                ?? basicWallTypes.FirstOrDefault(wt => (wt.Name ?? string.Empty).IndexOf("Glass", StringComparison.OrdinalIgnoreCase) >= 0);
            if (guardMatch is not null)
            {
                return guardMatch;
            }

            return SelectClosestThicknessWallType(basicWallTypes, targetThicknessMeters: 0.06d)
                ?? basicWallTypes[0];
        }

        // Never default Perimeter or Partition walls to a glazed guard/balustrade wall (e.g. KNZ_Wall_GlassGuard_1100)
        // when any non-guard Basic WallType exists in the model.
        List<WallType> nonGuard = basicWallTypes.Where(wt => !IsGuardWallType(wt)).ToList();
        if (nonGuard.Count == 0)
        {
            return basicWallTypes[0];
        }

        if (wallClass == StationWallClass.Perimeter)
        {
            WallType? perimeterMatch = nonGuard.FirstOrDefault(wt =>
                (wt.Name ?? string.Empty).IndexOf("Perimeter", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (wt.Name ?? string.Empty).IndexOf("Exterior", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (wt.Name ?? string.Empty).IndexOf("外壁", StringComparison.Ordinal) >= 0 ||
                (wt.Name ?? string.Empty).IndexOf("外周", StringComparison.Ordinal) >= 0);
            if (perimeterMatch is not null)
            {
                return perimeterMatch;
            }

            return nonGuard.FirstOrDefault(IsStarterKitWallType)
                ?? SelectClosestThicknessWallType(nonGuard, targetThicknessMeters: 0.25d)
                ?? nonGuard[0];
        }

        if (wallClass == StationWallClass.Partition)
        {
            WallType? partitionMatch = nonGuard.FirstOrDefault(wt =>
                (wt.Name ?? string.Empty).IndexOf("Partition", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (wt.Name ?? string.Empty).IndexOf("Interior", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (wt.Name ?? string.Empty).IndexOf("間仕切", StringComparison.Ordinal) >= 0 ||
                (wt.Name ?? string.Empty).IndexOf("内壁", StringComparison.Ordinal) >= 0);
            if (partitionMatch is not null)
            {
                return partitionMatch;
            }

            return nonGuard.FirstOrDefault(IsStarterKitWallType)
                ?? SelectClosestThicknessWallType(nonGuard, targetThicknessMeters: 0.15d)
                ?? nonGuard[0];
        }

        return nonGuard.FirstOrDefault(IsStarterKitWallType) ?? nonGuard[0];
    }

    private static WallType? ResolveSelectedWallType(
        Document doc,
        long? requestedId,
        List<WallType> basicWallTypes,
        string exactName,
        StationWallClass wallClass)
    {
        if (requestedId.HasValue && requestedId.Value > 0 &&
            doc.GetElement(new ElementId(requestedId.Value)) is WallType explicitType &&
            explicitType.Kind == WallKind.Basic)
        {
            return explicitType;
        }

        return SelectDefaultWallType(basicWallTypes, exactName, wallClass);
    }

    private static WallType? ResolveWallTypeForPlan(
        Document doc,
        WallPlan wall,
        List<WallType> basicWallTypes,
        WallType? defaultFallback)
    {
        if (wall.PreferredWallTypeId.HasValue && wall.PreferredWallTypeId.Value > 0 &&
            doc.GetElement(new ElementId(wall.PreferredWallTypeId.Value)) is WallType byPreferredId &&
            byPreferredId.Kind == WallKind.Basic)
        {
            return byPreferredId;
        }

        if (!string.IsNullOrWhiteSpace(wall.PreferredWallTypeName))
        {
            WallType? byPreferredName = basicWallTypes.FirstOrDefault(wt =>
                string.Equals(wt.Name, wall.PreferredWallTypeName, StringComparison.OrdinalIgnoreCase));
            if (byPreferredName is not null)
            {
                return byPreferredName;
            }
        }

        if (wall.FallbackWallTypeId.HasValue && wall.FallbackWallTypeId.Value > 0 &&
            doc.GetElement(new ElementId(wall.FallbackWallTypeId.Value)) is WallType byFallbackId &&
            byFallbackId.Kind == WallKind.Basic)
        {
            return byFallbackId;
        }

        return defaultFallback ?? SelectDefaultFallbackWallType(basicWallTypes);
    }

    private static List<FamilySymbol> CollectDoorFamilySymbols(Document doc)
    {
        return new FilteredElementCollector(doc)
            .OfCategory(BuiltInCategory.OST_Doors)
            .OfClass(typeof(FamilySymbol))
            .Cast<FamilySymbol>()
            .OrderByDescending(s => IsStarterKitOpeningFamily(s.FamilyName))
            .ThenBy(s => s.FamilyName, StringComparer.Ordinal)
            .ThenBy(s => s.Name, StringComparer.Ordinal)
            .ToList();
    }

    private static FamilySymbol? ResolveDoorSymbol(
        List<FamilySymbol> doorSymbols,
        string preferredFamilyName,
        out bool usedFallback)
    {
        usedFallback = false;
        if (doorSymbols.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(preferredFamilyName))
        {
            FamilySymbol? exact = doorSymbols.FirstOrDefault(s =>
                string.Equals(s.FamilyName, preferredFamilyName, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }
        }

        usedFallback = true;
        return doorSymbols.FirstOrDefault(s =>
                string.Equals(s.FamilyName, ShellImportPlanOptions.DefaultOpeningFamilyName, StringComparison.OrdinalIgnoreCase))
            ?? doorSymbols.FirstOrDefault(s => IsStarterKitOpeningFamily(s.FamilyName))
            ?? doorSymbols[0];
    }

    private static bool IsStarterKitOpeningFamily(string? familyName)
    {
        if (string.IsNullOrWhiteSpace(familyName))
        {
            return false;
        }

        return string.Equals(familyName, ShellImportPlanOptions.DefaultDoorSwingFamilyName, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(familyName, ShellImportPlanOptions.DefaultDoorSlideFamilyName, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(familyName, ShellImportPlanOptions.DefaultDoorAutoFamilyName, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(familyName, ShellImportPlanOptions.DefaultShutterFamilyName, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(familyName, ShellImportPlanOptions.DefaultOpeningFamilyName, StringComparison.OrdinalIgnoreCase) ||
               familyName!.StartsWith("KNZ_OPEN_", StringComparison.OrdinalIgnoreCase);
    }

    private static ShellImportTypeOption[] CollectOpeningFamilies(Document doc)
    {
        Dictionary<string, ShellImportTypeOption> byFamily = new(StringComparer.OrdinalIgnoreCase);
        foreach (FamilySymbol sym in CollectDoorFamilySymbols(doc))
        {
            string familyName = sym.FamilyName ?? string.Empty;
            if (string.IsNullOrWhiteSpace(familyName) || byFamily.ContainsKey(familyName))
            {
                continue;
            }

            byFamily[familyName] = new ShellImportTypeOption
            {
                Id = sym.Id.Value,
                Name = sym.Name ?? familyName,
                FamilyName = familyName,
                IsStarterKit = IsStarterKitOpeningFamily(familyName),
            };
        }

        return byFamily.Values
            .OrderByDescending(f => f.IsStarterKit)
            .ThenBy(f => f.FamilyName, StringComparer.Ordinal)
            .ToArray();
    }

    private static ShellImportTypeOption[] CollectTicketGateFamilies(Document doc)
    {
        Dictionary<string, ShellImportTypeOption> byFamily = new(StringComparer.OrdinalIgnoreCase);
        IEnumerable<FamilySymbol> symbols = new FilteredElementCollector(doc)
            .OfClass(typeof(FamilySymbol))
            .Cast<FamilySymbol>();

        foreach (FamilySymbol sym in symbols)
        {
            string familyName = sym.FamilyName ?? string.Empty;
            if (string.IsNullOrWhiteSpace(familyName) || byFamily.ContainsKey(familyName))
            {
                continue;
            }

            bool isStarterKit = string.Equals(
                familyName,
                ShellImportPlanOptions.DefaultTicketGateFamilyName,
                StringComparison.OrdinalIgnoreCase);

            bool looksLikeTicketGate = isStarterKit ||
                familyName.IndexOf("KNZ_FIX_TicketGate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                familyName.IndexOf("TicketGate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                familyName.IndexOf("Turnstile", StringComparison.OrdinalIgnoreCase) >= 0 ||
                familyName.IndexOf("改札", StringComparison.Ordinal) >= 0;

            if (!looksLikeTicketGate)
            {
                continue;
            }

            byFamily[familyName] = new ShellImportTypeOption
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

    private static void CheckMissingShellFamilies(
        StationShellDocument sourceDoc,
        ShellImportTypeOption[] openingFamilies,
        ShellImportTypeOption[] ticketGateFamilies,
        List<ShellImportWarning> warnings)
    {
        HashSet<string> loadedOpenings = new(openingFamilies.Select(f => f.FamilyName), StringComparer.OrdinalIgnoreCase);
        HashSet<string> missingOpeningFamilies = new(StringComparer.OrdinalIgnoreCase);
        ShellImportPlanOptions defaults = new();

        foreach (StationShellOpening opening in sourceDoc.Openings)
        {
            if (string.IsNullOrWhiteSpace(opening.HostWallId))
            {
                continue;
            }

            string expectedFamily = ShellImportPlanner.ResolveOpeningFamilyName(opening.DoorKind, defaults);
            if (!loadedOpenings.Contains(expectedFamily) && missingOpeningFamilies.Add(expectedFamily))
            {
                warnings.Add(new ShellImportWarning(
                    "SH-OP-000",
                    "shellImport.warn.openingFamilyNotLoaded",
                    expectedFamily,
                    VerticalImportWarningSeverity.Warning,
                    openingFamilies.Length > 0
                        ? $"Starter Kit opening family '{expectedFamily}' is not loaded; openings will fall back to another loaded door family until loaded."
                        : $"Starter Kit opening family '{expectedFamily}' is not loaded and no OST_Doors family is available in this model."));
            }
        }

        HashSet<string> loadedGates = new(ticketGateFamilies.Select(f => f.FamilyName), StringComparer.OrdinalIgnoreCase);
        if (sourceDoc.TicketGates.Count > 0 &&
            !loadedGates.Contains(ShellImportPlanOptions.DefaultTicketGateFamilyName))
        {
            warnings.Add(new ShellImportWarning(
                "SH-TG-000",
                "shellImport.warn.ticketGateFamilyNotLoaded",
                ShellImportPlanOptions.DefaultTicketGateFamilyName,
                VerticalImportWarningSeverity.Info,
                $"Starter Kit family '{ShellImportPlanOptions.DefaultTicketGateFamilyName}' is not loaded; ticket-gate banks will use DirectShape fallback until loaded."));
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
            FamilySymbol? exact = matches.FirstOrDefault(s =>
                string.Equals(s.Name, preferredTypeName, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }
        }

        return matches[0];
    }

    private static ShellImportLinkFile? TryLoadExistingLinkFile(Document doc, string linkPath, List<ShellImportWarning> warnings)
    {
        if (!File.Exists(linkPath))
        {
            return null;
        }

        ShellImportLinkFile loaded;
        try
        {
            loaded = ShellImportLinkFile.Load(linkPath);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            warnings.Add(new ShellImportWarning(
                "SH-LINK-001",
                "shellImport.warn.linkLoadFailed",
                string.Empty,
                VerticalImportWarningSeverity.Warning,
                $"Existing link file '{Path.GetFileName(linkPath)}' could not be read ({ex.Message}); treating all items as new."));
            return null;
        }

        // P0-1: Refuse sidecars belonging to a different Revit model or containing non-owned/numeric-only targets.
        StandaloneImportSafety.ValidateSidecarModel(
            "station-shell",
            linkPath,
            new StandaloneSidecarModelIdentity(loaded.Model?.ModelId, loaded.Model?.Title, loaded.Model?.Path),
            ReadActiveModelIdentity(doc),
            loaded.Elements.Count);

        StandaloneImportSafety.ValidateShellSidecarLinks(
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

    private static Dictionary<string, ShellImportLinkElement> IndexShellEntriesByUniqueId(ShellImportLinkFile? linkFile)
    {
        Dictionary<string, ShellImportLinkElement> map = new(StringComparer.Ordinal);
        if (linkFile?.Elements is null)
        {
            return map;
        }

        foreach (ShellImportLinkElement entry in linkFile.Elements)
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

    private static bool IsOwnedShellElementLive(
        Document doc,
        string? uniqueId,
        Dictionary<string, ShellImportLinkElement> existingByUniqueId)
    {
        if (string.IsNullOrWhiteSpace(uniqueId))
        {
            return false;
        }

        string uid = uniqueId!.Trim();
        if (existingByUniqueId.TryGetValue(uid, out ShellImportLinkElement? entry))
        {
            return KanizuLinkedElementGuard.ResolveOwnedShellElement(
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

    private static bool IsActionable(ShellImportElementAction action) =>
        action == ShellImportElementAction.Create || action == ShellImportElementAction.Update;

    private static string NonEmptyOrDefault(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value!.Trim();

    private static ShellImportLevelMappingItem ToLevelMappingDto(VerticalImportLevelMatch match) =>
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

    private static ShellImportWarningItem ToWarningDto(ShellImportWarning warning) =>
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
}
