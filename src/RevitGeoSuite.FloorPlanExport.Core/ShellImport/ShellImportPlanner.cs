using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;

namespace RevitGeoSuite.FloorPlanExport.Core.ShellImport;

/// <summary>
/// Pure-C# (zero <c>Autodesk.Revit.*</c>) planner that turns Kanizu's <c>station_shell.json</c>
/// (<c>kanizu.station-shell</c> v1) into deterministic, testable plans for native Revit <c>Wall</c>s,
/// wall-hosted <c>OST_Doors</c> (<c>KNZ_OPEN_*</c>), and <c>KNZ_FIX_TicketGateBank</c> elements
/// (with <c>DirectShape</c> fallback footprints).
/// </summary>
public static class ShellImportPlanner
{
    private const double DefaultPerimeterThicknessMeters = 0.25d;
    private const double DefaultPartitionThicknessMeters = 0.15d;
    private const double DefaultGuardThicknessMeters = 0.06d;
    private const double DefaultTicketGateHeightMeters = 1.02d;
    private const double MinTicketGateWidthMeters = 0.20d;
    private const double MinTicketGateDepthMeters = 0.20d;

    public static ShellImportPlan Plan(
        StationShellDocument document,
        IReadOnlyList<VerticalImportTargetLevel> targetLevels,
        VerticalImportReferenceFrame? referenceFrame = null,
        ShellImportPlanOptions? options = null,
        ShellImportLinkFile? existingLink = null,
        Func<double, double, (double X, double Y)>? customWgs84ToProject = null)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        if (targetLevels is null)
        {
            throw new ArgumentNullException(nameof(targetLevels));
        }

        ShellImportPlanOptions effectiveOptions = options ?? new ShellImportPlanOptions();
        VerticalImportReferenceFrame frame = referenceFrame ?? VerticalImportReferenceFrame.LocalIdentity();
        VerticalImportCoordinateProjector projector = new(document.OriginWgs84, frame, customWgs84ToProject);

        List<ShellImportWarning> globalWarnings = new();
        if (!string.IsNullOrWhiteSpace(projector.ReprojectionWarning))
        {
            globalWarnings.Add(new ShellImportWarning(
                "SH-CRS-001",
                "shellImport.warn.crsReprojection",
                string.Empty,
                VerticalImportWarningSeverity.Warning,
                projector.ReprojectionWarning!));
        }

        IReadOnlyList<VerticalImportLevelMatch> levelMatches = VerticalImportLevelMatcher.MatchLevels(
            document.Levels,
            targetLevels,
            effectiveOptions.LevelOverridesByKanizuId,
            effectiveOptions.LevelElevationToleranceMeters);

        Dictionary<string, VerticalImportLevelMatch> matchByKanizuId = new(StringComparer.Ordinal);
        foreach (VerticalImportLevelMatch match in levelMatches)
        {
            if (!matchByKanizuId.ContainsKey(match.KanizuLevel.LevelId))
            {
                matchByKanizuId[match.KanizuLevel.LevelId] = match;
            }

            if (!match.IsMatched)
            {
                globalWarnings.Add(new ShellImportWarning(
                    "SH-LVL-001",
                    "shellImport.warn.levelUnmatched",
                    match.KanizuLevel.LevelId,
                    VerticalImportWarningSeverity.Warning,
                    $"Kanizu level '{match.KanizuLevel.Name}' ({match.KanizuLevel.LevelId}, z={match.KanizuLevel.ZMeters:F2} m) could not be matched to a Revit level."));
            }
        }

        Dictionary<string, ShellImportLinkElement> existingById = existingLink != null
            ? existingLink.IndexByCanonicalId()
            : new Dictionary<string, ShellImportLinkElement>(StringComparer.Ordinal);

        // 1. Plan physical walls first so hosted openings can validate and clamp against active wall spans.
        List<WallPlan> wallPlans = new(document.Walls.Count);
        Dictionary<string, WallPlan> wallPlanById = new(StringComparer.Ordinal);
        Dictionary<string, StationShellWall> sourceWallById = new(StringComparer.Ordinal);

        foreach (StationShellWall wall in document.Walls)
        {
            WallPlan wallPlan = PlanWall(
                wall,
                matchByKanizuId,
                projector,
                effectiveOptions,
                existingById,
                globalWarnings);
            wallPlans.Add(wallPlan);
            wallPlanById[wall.Id] = wallPlan;
            sourceWallById[wall.Id] = wall;
        }

        // 2. Plan wall-hosted doors/openings (and unhosted/freestanding openings safely).
        List<OpeningPlan> openingPlans = new(document.Openings.Count);
        Dictionary<string, List<OpeningPlan>> hostedByWallId = new(StringComparer.Ordinal);

        foreach (StationShellOpening opening in document.Openings)
        {
            OpeningPlan openingPlan = PlanOpening(
                opening,
                matchByKanizuId,
                wallPlanById,
                sourceWallById,
                projector,
                effectiveOptions,
                existingById,
                globalWarnings);
            openingPlans.Add(openingPlan);

            if (openingPlan.BuildMode == OpeningBuildMode.HostedDoorFamily &&
                !string.IsNullOrWhiteSpace(openingPlan.HostWallId))
            {
                if (!hostedByWallId.TryGetValue(openingPlan.HostWallId!, out List<OpeningPlan>? list))
                {
                    list = new List<OpeningPlan>();
                    hostedByWallId[openingPlan.HostWallId!] = list;
                }

                list.Add(openingPlan);
            }
        }

        // Warn if multiple hosted openings overlap along the same wall span (diagnostic; does not drop items).
        DetectOverlappingOpeningsOnWalls(hostedByWallId, globalWarnings);

        // 3. Plan ticket-gate banks.
        List<TicketGatePlan> ticketGatePlans = new(document.TicketGates.Count);
        foreach (StationShellTicketGate gate in document.TicketGates)
        {
            ticketGatePlans.Add(PlanTicketGate(
                gate,
                matchByKanizuId,
                projector,
                effectiveOptions,
                existingById,
                globalWarnings));
        }

        return new ShellImportPlan(
            document.StationName,
            frame.ProjectEpsg,
            levelMatches,
            Array.AsReadOnly(wallPlans.ToArray()),
            Array.AsReadOnly(openingPlans.ToArray()),
            Array.AsReadOnly(ticketGatePlans.ToArray()),
            Array.AsReadOnly(globalWarnings.ToArray()));
    }

    private static WallPlan PlanWall(
        StationShellWall wall,
        Dictionary<string, VerticalImportLevelMatch> matchByKanizuId,
        VerticalImportCoordinateProjector projector,
        ShellImportPlanOptions options,
        Dictionary<string, ShellImportLinkElement> existingById,
        List<ShellImportWarning> globalWarnings)
    {
        List<string> warningKeys = new();
        List<string> warnings = new();

        void AddWarn(string code, string key, VerticalImportWarningSeverity severity, string message)
        {
            warningKeys.Add(key);
            warnings.Add(message);
            globalWarnings.Add(new ShellImportWarning(code, key, wall.Id, severity, message));
        }

        matchByKanizuId.TryGetValue(wall.LevelId, out VerticalImportLevelMatch? levelMatch);
        VerticalImportTargetLevel? targetLevel = levelMatch != null && levelMatch.IsMatched
            ? levelMatch.TargetLevel
            : null;

        VerticalImportPoint2D start = projector.ProjectPreferWgs84(wall.StartXy, wall.StartWgs84);
        VerticalImportPoint2D end = projector.ProjectPreferWgs84(wall.EndXy, wall.EndWgs84);
        double lengthMeters = start.DistanceMetersTo(end);
        double lengthFeet = start.DistanceFeetTo(end);

        Vec2D dirLocal = new Vec2D(end.XFeet - start.XFeet, end.YFeet - start.YFeet).Normalized();
        double yawRadians = VerticalImportCoordinateProjector.ComputeYawRadians(dirLocal);

        double thicknessMeters = wall.ThicknessMeters > 0.005d
            ? wall.ThicknessMeters
            : DefaultThicknessForClass(wall.WallClass);
        double thicknessFeet = thicknessMeters * VerticalImportReferenceFrame.MetersToFeet;

        double rawHeightMeters = wall.HeightMeters > 0.0d
            ? wall.HeightMeters
            : Math.Max(0.0d, wall.Z1Meters - wall.Z0Meters);
        double minWallHeight = Math.Max(0.30d, options.MinWallHeightMeters);
        bool wasHeightClamped = false;
        double plannedHeightMeters = rawHeightMeters;
        if (plannedHeightMeters < minWallHeight)
        {
            plannedHeightMeters = minWallHeight;
            wasHeightClamped = true;
            AddWarn(
                "SH-WL-003",
                "shellImport.warn.wallHeightClamped",
                VerticalImportWarningSeverity.Warning,
                $"Wall '{wall.Id}' height ({rawHeightMeters:F2} m) was below minimum {minWallHeight:F2} m and was clamped to {plannedHeightMeters:F2} m.");
        }

        double heightFeet = plannedHeightMeters * VerticalImportReferenceFrame.MetersToFeet;

        // Anchor directly to matched TargetLevel.ElevationFeet so Revit local elevation is never mixed with AnchorElevationMeters.
        double baseElevMeters;
        double baseElevFeet;
        if (targetLevel != null)
        {
            baseElevMeters = targetLevel.ElevationMeters;
            baseElevFeet = targetLevel.ElevationFeet;
        }
        else
        {
            baseElevMeters = wall.Z0Meters;
            baseElevFeet = projector.ToLocalElevationFeet(baseElevMeters);
        }

        double topElevMeters = baseElevMeters + plannedHeightMeters;
        double topElevFeet = baseElevFeet + heightFeet;

        (string preferredWallTypeName, long? preferredWallTypeId) = ResolveWallTypePreference(wall.WallClass, options);
        string resolvedLevelId = ResolveRoundTripLevelId(targetLevel, wall.LevelId);
        string gisRevitKey = wall.SourceRevitKeys.Count > 0 ? wall.SourceRevitKeys[0] : string.Empty;

        string contentHash = ComputeHash(
            "wall",
            wall.Id,
            FormatWallClass(wall.WallClass),
            preferredWallTypeName,
            preferredWallTypeId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            resolvedLevelId,
            baseElevMeters,
            start.EastingMeters,
            start.NorthingMeters,
            end.EastingMeters,
            end.NorthingMeters,
            plannedHeightMeters,
            thicknessMeters);

        ShellImportMetadata metadata = new(
            canonicalSourceId: wall.Id,
            gisId: wall.Id,
            gisRevitKey: gisRevitKey,
            sourceIds: wall.SourceUnitIds,
            sourceRevitKeys: wall.SourceRevitKeys,
            name: wall.Id,
            buildingKey: wall.BuildingKey,
            levelId: resolvedLevelId,
            gisOpeningCategory: string.Empty,
            gisDoor: string.Empty,
            gisAccessCon: string.Empty,
            gisKind: string.Empty,
            gisCategory: string.Empty,
            gisFixtureType: string.Empty,
            contentHash: contentHash);

        bool classEnabled = IsWallClassEnabled(wall.WallClass, options);
        double minWallLength = Math.Max(0.05d, options.MinWallLengthMeters);

        WallBuildMode buildMode;
        ShellImportElementAction action;
        string? existingUniqueId = null;

        if (!classEnabled)
        {
            buildMode = WallBuildMode.Skipped;
            action = ShellImportElementAction.SkipDisabled;
        }
        else if (targetLevel is null)
        {
            buildMode = WallBuildMode.Skipped;
            action = ShellImportElementAction.SkipUnmatchedLevel;
            AddWarn(
                "SH-WL-001",
                "shellImport.warn.wallLevelUnmatched",
                VerticalImportWarningSeverity.Warning,
                $"Wall '{wall.Id}' skipped because level '{wall.LevelId}' is unmatched.");
        }
        else if (double.IsNaN(lengthMeters) || double.IsInfinity(lengthMeters) || lengthMeters < minWallLength)
        {
            buildMode = WallBuildMode.Skipped;
            action = ShellImportElementAction.SkipInvalid;
            AddWarn(
                "SH-WL-002",
                "shellImport.warn.wallTooShort",
                VerticalImportWarningSeverity.Warning,
                $"Wall '{wall.Id}' skipped because its length ({lengthMeters:F4} m) is below the minimum {minWallLength:F2} m.");
        }
        else
        {
            buildMode = WallBuildMode.NativeBasicWall;
            (action, existingUniqueId) = ResolveAction(wall.Id, contentHash, existingById, options);
        }

        return new WallPlan(
            id: wall.Id,
            wallClass: wall.WallClass,
            buildMode: buildMode,
            action: action,
            existingElementUniqueId: existingUniqueId,
            kanizuLevelId: wall.LevelId,
            targetLevel: targetLevel,
            start: start,
            end: end,
            lengthMeters: lengthMeters,
            lengthFeet: lengthFeet,
            thicknessMeters: thicknessMeters,
            thicknessFeet: thicknessFeet,
            heightMeters: plannedHeightMeters,
            heightFeet: heightFeet,
            baseElevationMeters: baseElevMeters,
            topElevationMeters: topElevMeters,
            baseElevationFeet: baseElevFeet,
            topElevationFeet: topElevFeet,
            wasHeightClamped: wasHeightClamped,
            directionUnitLocal: dirLocal,
            yawRadians: yawRadians,
            preferredWallTypeName: preferredWallTypeName,
            preferredWallTypeId: preferredWallTypeId,
            fallbackWallTypeName: options.FallbackBasicWallTypeName ?? string.Empty,
            fallbackWallTypeId: options.FallbackBasicWallTypeId,
            metadata: metadata,
            warningKeys: Array.AsReadOnly(warningKeys.ToArray()),
            warnings: Array.AsReadOnly(warnings.ToArray()));
    }

    private static OpeningPlan PlanOpening(
        StationShellOpening opening,
        Dictionary<string, VerticalImportLevelMatch> matchByKanizuId,
        Dictionary<string, WallPlan> wallPlanById,
        Dictionary<string, StationShellWall> sourceWallById,
        VerticalImportCoordinateProjector projector,
        ShellImportPlanOptions options,
        Dictionary<string, ShellImportLinkElement> existingById,
        List<ShellImportWarning> globalWarnings)
    {
        List<string> warningKeys = new();
        List<string> warnings = new();

        void AddWarn(string code, string key, VerticalImportWarningSeverity severity, string message)
        {
            warningKeys.Add(key);
            warnings.Add(message);
            globalWarnings.Add(new ShellImportWarning(code, key, opening.Id, severity, message));
        }

        string familyName = ResolveOpeningFamilyName(opening.DoorKind, options);
        string gisDoor = ResolveGisDoor(opening.DoorKind);
        string gisOpeningCategory = ResolveGisOpeningCategory(opening.Category, opening.DoorKind);
        string gisAccessCon = ResolveGisAccessControl(opening.DoorKind, gisOpeningCategory);

        matchByKanizuId.TryGetValue(opening.LevelId, out VerticalImportLevelMatch? levelMatch);
        VerticalImportTargetLevel? openingTargetLevel = levelMatch != null && levelMatch.IsMatched
            ? levelMatch.TargetLevel
            : null;

        VerticalImportPoint2D rawCenter = projector.ProjectPreferWgs84(opening.CenterXy, opening.CenterWgs84);
        VerticalImportPoint2D rawStart = projector.ProjectPreferWgs84(opening.StartXy, opening.StartWgs84);
        VerticalImportPoint2D rawEnd = projector.ProjectPreferWgs84(opening.EndXy, opening.EndWgs84);

        double requestedWidthMeters = opening.WidthMeters > 0.0d
            ? opening.WidthMeters
            : rawStart.DistanceMetersTo(rawEnd);
        double minOpeningWidth = Math.Max(0.10d, options.MinOpeningWidthMeters);
        double minOpeningHeight = Math.Max(0.20d, options.MinOpeningHeightMeters);
        double hostMargin = Math.Max(0.10d, options.MinOpeningHostMarginMeters);

        string gisId = !string.IsNullOrWhiteSpace(opening.SourceOpeningId)
            ? opening.SourceOpeningId
            : opening.Id;
        string gisRevitKey = opening.SourceRevitKey ?? string.Empty;
        IReadOnlyList<string> sourceIds = !string.IsNullOrWhiteSpace(opening.SourceOpeningId)
            ? Array.AsReadOnly(new[] { opening.SourceOpeningId })
            : Array.Empty<string>();
        IReadOnlyList<string> sourceRevitKeys = !string.IsNullOrWhiteSpace(opening.SourceRevitKey)
            ? Array.AsReadOnly(new[] { opening.SourceRevitKey! })
            : Array.Empty<string>();

        // Disabled toggle short-circuit (still reports normalized geometry/family for preview).
        if (!options.IncludeOpenings)
        {
            double disabledSillM = Math.Max(0.0d, opening.SillHeightMeters);
            double disabledHeightM = Math.Max(minOpeningHeight, opening.HeightMeters);
            double disabledWidthM = Math.Max(minOpeningWidth, requestedWidthMeters);
            double baseElevM = openingTargetLevel?.ElevationMeters ?? (levelMatch?.KanizuLevel.ZMeters ?? 0.0d);
            double baseElevFt = openingTargetLevel?.ElevationFeet ?? projector.ToLocalElevationFeet(baseElevM);
            string levelToken = ResolveRoundTripLevelId(openingTargetLevel, opening.LevelId);

            return BuildOpeningPlan(
                opening,
                gisOpeningCategory,
                OpeningBuildMode.Skipped,
                ShellImportElementAction.SkipDisabled,
                existingElementUniqueId: null,
                targetLevel: openingTargetLevel,
                hostWallId: opening.HostWallId,
                hostWallOffsetMeters: opening.HostWallOffsetMeters,
                center: rawCenter,
                start: rawStart,
                end: rawEnd,
                requestedWidthMeters: requestedWidthMeters,
                widthMeters: disabledWidthM,
                heightMeters: disabledHeightM,
                sillHeightMeters: disabledSillM,
                baseElevationMeters: baseElevM,
                baseElevationFeet: baseElevFt,
                wasWidthClamped: false,
                wasOffsetClamped: false,
                wasHeightClamped: false,
                familyName: familyName,
                gisId: gisId,
                gisRevitKey: gisRevitKey,
                gisDoor: gisDoor,
                gisAccessCon: gisAccessCon,
                levelToken: levelToken,
                sourceIds: sourceIds,
                sourceRevitKeys: sourceRevitKeys,
                hostWallHash: string.Empty,
                warningKeys: warningKeys,
                warnings: warnings);
        }

        // Case A: Freestanding / unhosted opening (e.g. pedestrian.transit fareline threshold without a wall).
        if (string.IsNullOrWhiteSpace(opening.HostWallId))
        {
            AddWarn(
                "SH-OP-001",
                "shellImport.warn.openingUnhosted",
                VerticalImportWarningSeverity.Info,
                $"Opening '{opening.Id}' ({opening.Category}, {FormatDoorKind(opening.DoorKind)}) has no host wall and will be skipped as an unhosted opening.");

            return BuildUnhostedOpeningPlan(
                opening,
                gisOpeningCategory,
                ShellImportElementAction.SkipUnhosted,
                openingTargetLevel,
                levelMatch,
                rawCenter,
                rawStart,
                rawEnd,
                requestedWidthMeters,
                minOpeningWidth,
                minOpeningHeight,
                projector,
                familyName,
                gisId,
                gisRevitKey,
                gisDoor,
                gisAccessCon,
                sourceIds,
                sourceRevitKeys,
                warningKeys,
                warnings);
        }

        // Case B: host_wall_id does not resolve to any wall in station_shell.json.
        if (!wallPlanById.TryGetValue(opening.HostWallId!, out WallPlan? hostWallPlan) ||
            !sourceWallById.TryGetValue(opening.HostWallId!, out StationShellWall? sourceHostWall))
        {
            AddWarn(
                "SH-OP-002",
                "shellImport.warn.openingHostWallMissing",
                VerticalImportWarningSeverity.Warning,
                $"Opening '{opening.Id}' references missing host wall '{opening.HostWallId}' and will be skipped as unhosted.");

            return BuildUnhostedOpeningPlan(
                opening,
                gisOpeningCategory,
                ShellImportElementAction.SkipUnhosted,
                openingTargetLevel,
                levelMatch,
                rawCenter,
                rawStart,
                rawEnd,
                requestedWidthMeters,
                minOpeningWidth,
                minOpeningHeight,
                projector,
                familyName,
                gisId,
                gisRevitKey,
                gisDoor,
                gisAccessCon,
                sourceIds,
                sourceRevitKeys,
                warningKeys,
                warnings);
        }

        // Case C: host wall exists but is inactive (disabled, unmatched level, or skipped as too short).
        if (!hostWallPlan.IsActiveHost)
        {
            ShellImportElementAction skipAction = hostWallPlan.Action == ShellImportElementAction.SkipDisabled
                ? ShellImportElementAction.SkipDisabled
                : (hostWallPlan.Action == ShellImportElementAction.SkipUnmatchedLevel
                    ? ShellImportElementAction.SkipUnmatchedLevel
                    : ShellImportElementAction.SkipUnhosted);
            VerticalImportWarningSeverity severity = skipAction == ShellImportElementAction.SkipDisabled
                ? VerticalImportWarningSeverity.Info
                : VerticalImportWarningSeverity.Warning;

            AddWarn(
                "SH-OP-003",
                "shellImport.warn.openingHostWallSkipped",
                severity,
                $"Opening '{opening.Id}' skipped because host wall '{hostWallPlan.Id}' is inactive ({hostWallPlan.Action}).");

            return BuildUnhostedOpeningPlan(
                opening,
                gisOpeningCategory,
                skipAction,
                openingTargetLevel ?? hostWallPlan.TargetLevel,
                levelMatch,
                rawCenter,
                rawStart,
                rawEnd,
                requestedWidthMeters,
                minOpeningWidth,
                minOpeningHeight,
                projector,
                familyName,
                gisId,
                gisRevitKey,
                gisDoor,
                gisAccessCon,
                sourceIds,
                sourceRevitKeys,
                warningKeys,
                warnings);
        }

        // Case D: Active host wall — validate & clamp width, offset, and height safely inside the wall span.
        double hostLenMeters = hostWallPlan.LengthMeters;
        double maxAllowedWidth = hostLenMeters - hostMargin;
        if (maxAllowedWidth < minOpeningWidth)
        {
            AddWarn(
                "SH-OP-004",
                "shellImport.warn.openingHostWallTooShort",
                VerticalImportWarningSeverity.Warning,
                $"Opening '{opening.Id}' skipped because host wall '{hostWallPlan.Id}' ({hostLenMeters:F2} m) cannot accommodate minimum width {minOpeningWidth:F2} m with {hostMargin:F2} m safety margin.");

            string shortLevelToken = ResolveRoundTripLevelId(hostWallPlan.TargetLevel, opening.LevelId);
            return BuildOpeningPlan(
                opening,
                gisOpeningCategory,
                OpeningBuildMode.Skipped,
                ShellImportElementAction.SkipInvalid,
                existingElementUniqueId: null,
                targetLevel: hostWallPlan.TargetLevel,
                hostWallId: hostWallPlan.Id,
                hostWallOffsetMeters: opening.HostWallOffsetMeters,
                center: rawCenter,
                start: rawStart,
                end: rawEnd,
                requestedWidthMeters: requestedWidthMeters,
                widthMeters: Math.Max(0.0d, maxAllowedWidth),
                heightMeters: Math.Max(minOpeningHeight, opening.HeightMeters),
                sillHeightMeters: Math.Max(0.0d, opening.SillHeightMeters),
                baseElevationMeters: hostWallPlan.BaseElevationMeters,
                baseElevationFeet: hostWallPlan.BaseElevationFeet,
                wasWidthClamped: false,
                wasOffsetClamped: false,
                wasHeightClamped: false,
                familyName: familyName,
                gisId: gisId,
                gisRevitKey: gisRevitKey,
                gisDoor: gisDoor,
                gisAccessCon: gisAccessCon,
                levelToken: shortLevelToken,
                sourceIds: sourceIds,
                sourceRevitKeys: sourceRevitKeys,
                hostWallHash: hostWallPlan.Metadata.ContentHash,
                warningKeys: warningKeys,
                warnings: warnings);
        }

        bool wasWidthClamped = false;
        double plannedWidthMeters = requestedWidthMeters;
        if (plannedWidthMeters < minOpeningWidth)
        {
            plannedWidthMeters = minOpeningWidth;
            wasWidthClamped = true;
            AddWarn(
                "SH-OP-005",
                "shellImport.warn.openingWidthClamped",
                VerticalImportWarningSeverity.Info,
                $"Opening '{opening.Id}' width ({requestedWidthMeters:F2} m) was below minimum {minOpeningWidth:F2} m and was clamped to {plannedWidthMeters:F2} m.");
        }
        else if (plannedWidthMeters > maxAllowedWidth)
        {
            plannedWidthMeters = maxAllowedWidth;
            wasWidthClamped = true;
            AddWarn(
                "SH-OP-005",
                "shellImport.warn.openingWidthClamped",
                VerticalImportWarningSeverity.Warning,
                $"Opening '{opening.Id}' width ({requestedWidthMeters:F2} m) exceeded host wall '{hostWallPlan.Id}' safe span ({maxAllowedWidth:F2} m) and was clamped to {plannedWidthMeters:F2} m.");
        }

        double endMargin = hostMargin * 0.5d;
        double minOffset = endMargin + (plannedWidthMeters * 0.5d);
        double maxOffset = hostLenMeters - endMargin - (plannedWidthMeters * 0.5d);
        if (minOffset > maxOffset)
        {
            double mid = hostLenMeters * 0.5d;
            minOffset = mid;
            maxOffset = mid;
        }

        double rawOffset = ResolveRawHostOffsetMeters(opening, sourceHostWall, hostLenMeters);
        double plannedOffset = Clamp(rawOffset, minOffset, maxOffset);
        bool wasOffsetClamped = Math.Abs(plannedOffset - rawOffset) > 1e-4d;
        if (wasOffsetClamped)
        {
            AddWarn(
                "SH-OP-006",
                "shellImport.warn.openingOffsetClamped",
                VerticalImportWarningSeverity.Info,
                $"Opening '{opening.Id}' offset along host wall '{hostWallPlan.Id}' was clamped from {rawOffset:F2} m to {plannedOffset:F2} m to preserve wall end clearance.");
        }

        // Interpolate opening center & endpoints directly along the planned host wall so LocationPoint lies strictly on the Revit LocationCurve.
        double tCenter = hostLenMeters > 1e-9d ? plannedOffset / hostLenMeters : 0.5d;
        double tStart = hostLenMeters > 1e-9d ? (plannedOffset - (plannedWidthMeters * 0.5d)) / hostLenMeters : 0.0d;
        double tEnd = hostLenMeters > 1e-9d ? (plannedOffset + (plannedWidthMeters * 0.5d)) / hostLenMeters : 1.0d;

        VerticalImportPoint2D clampedCenter = LerpPoint(hostWallPlan.Start, hostWallPlan.End, tCenter);
        VerticalImportPoint2D clampedStart = LerpPoint(hostWallPlan.Start, hostWallPlan.End, tStart);
        VerticalImportPoint2D clampedEnd = LerpPoint(hostWallPlan.Start, hostWallPlan.End, tEnd);

        // Clamp sill and height cleanly inside the host wall's unconnected height.
        double sillMeters = Math.Max(0.0d, opening.SillHeightMeters);
        double maxSillMeters = Math.Max(0.0d, hostWallPlan.HeightMeters - minOpeningHeight);
        bool wasHeightClamped = false;
        if (sillMeters > maxSillMeters)
        {
            sillMeters = maxSillMeters;
            wasHeightClamped = true;
        }

        double maxHeightMeters = Math.Max(minOpeningHeight, hostWallPlan.HeightMeters - sillMeters);
        double plannedHeightMeters = Clamp(opening.HeightMeters, minOpeningHeight, maxHeightMeters);
        if (Math.Abs(plannedHeightMeters - opening.HeightMeters) > 1e-4d)
        {
            wasHeightClamped = true;
        }

        if (wasHeightClamped)
        {
            AddWarn(
                "SH-OP-007",
                "shellImport.warn.openingHeightClamped",
                VerticalImportWarningSeverity.Info,
                $"Opening '{opening.Id}' height/sill was clamped to height={plannedHeightMeters:F2} m, sill={sillMeters:F2} m to fit host wall '{hostWallPlan.Id}' ({hostWallPlan.HeightMeters:F2} m).");
        }

        string resolvedLevelToken = ResolveRoundTripLevelId(hostWallPlan.TargetLevel, opening.LevelId);
        string contentHash = ComputeOpeningContentHash(
            opening.Id,
            familyName,
            hostWallPlan.Id,
            hostWallPlan.Metadata.ContentHash,
            resolvedLevelToken,
            hostWallPlan.BaseElevationMeters,
            clampedCenter,
            plannedWidthMeters,
            plannedHeightMeters,
            sillMeters,
            gisDoor,
            gisOpeningCategory,
            gisAccessCon,
            gisId,
            opening.Name);

        (ShellImportElementAction action, string? existingUniqueId) = ResolveAction(opening.Id, contentHash, existingById, options);

        // Deleting & recreating a host wall in Revit deletes its hosted doors, so upgrade SkipExisting -> Update when the host wall is being updated or recreated.
        if ((hostWallPlan.Action == ShellImportElementAction.Update || hostWallPlan.Action == ShellImportElementAction.Create) &&
            action == ShellImportElementAction.SkipExisting)
        {
            action = hostWallPlan.Action == ShellImportElementAction.Create && string.IsNullOrWhiteSpace(existingUniqueId)
                ? ShellImportElementAction.Create
                : ShellImportElementAction.Update;
        }

        return BuildOpeningPlan(
            opening,
            gisOpeningCategory,
            OpeningBuildMode.HostedDoorFamily,
            action,
            existingUniqueId,
            hostWallPlan.TargetLevel,
            hostWallPlan.Id,
            plannedOffset,
            clampedCenter,
            clampedStart,
            clampedEnd,
            requestedWidthMeters,
            plannedWidthMeters,
            plannedHeightMeters,
            sillMeters,
            hostWallPlan.BaseElevationMeters,
            hostWallPlan.BaseElevationFeet,
            wasWidthClamped,
            wasOffsetClamped,
            wasHeightClamped,
            familyName,
            gisId,
            gisRevitKey,
            gisDoor,
            gisAccessCon,
            resolvedLevelToken,
            sourceIds,
            sourceRevitKeys,
            hostWallPlan.Metadata.ContentHash,
            warningKeys,
            warnings);
    }

    private static OpeningPlan BuildUnhostedOpeningPlan(
        StationShellOpening opening,
        string gisOpeningCategory,
        ShellImportElementAction action,
        VerticalImportTargetLevel? targetLevel,
        VerticalImportLevelMatch? levelMatch,
        VerticalImportPoint2D center,
        VerticalImportPoint2D start,
        VerticalImportPoint2D end,
        double requestedWidthMeters,
        double minOpeningWidth,
        double minOpeningHeight,
        VerticalImportCoordinateProjector projector,
        string familyName,
        string gisId,
        string gisRevitKey,
        string gisDoor,
        string gisAccessCon,
        IReadOnlyList<string> sourceIds,
        IReadOnlyList<string> sourceRevitKeys,
        List<string> warningKeys,
        List<string> warnings)
    {
        double baseElevMeters = targetLevel?.ElevationMeters ?? (levelMatch?.KanizuLevel.ZMeters ?? 0.0d);
        double baseElevFeet = targetLevel?.ElevationFeet ?? projector.ToLocalElevationFeet(baseElevMeters);
        double sillMeters = Math.Max(0.0d, opening.SillHeightMeters);
        double heightMeters = Math.Max(minOpeningHeight, opening.HeightMeters);
        double widthMeters = Math.Max(minOpeningWidth, requestedWidthMeters);
        string levelToken = ResolveRoundTripLevelId(targetLevel, opening.LevelId);

        return BuildOpeningPlan(
            opening,
            gisOpeningCategory,
            OpeningBuildMode.UnhostedOpening,
            action,
            existingElementUniqueId: null,
            targetLevel: targetLevel,
            hostWallId: opening.HostWallId,
            hostWallOffsetMeters: null,
            center: center,
            start: start,
            end: end,
            requestedWidthMeters: requestedWidthMeters,
            widthMeters: widthMeters,
            heightMeters: heightMeters,
            sillHeightMeters: sillMeters,
            baseElevationMeters: baseElevMeters,
            baseElevationFeet: baseElevFeet,
            wasWidthClamped: false,
            wasOffsetClamped: false,
            wasHeightClamped: false,
            familyName: familyName,
            gisId: gisId,
            gisRevitKey: gisRevitKey,
            gisDoor: gisDoor,
            gisAccessCon: gisAccessCon,
            levelToken: levelToken,
            sourceIds: sourceIds,
            sourceRevitKeys: sourceRevitKeys,
            hostWallHash: string.Empty,
            warningKeys: warningKeys,
            warnings: warnings);
    }

    private static OpeningPlan BuildOpeningPlan(
        StationShellOpening opening,
        string gisOpeningCategory,
        OpeningBuildMode buildMode,
        ShellImportElementAction action,
        string? existingElementUniqueId,
        VerticalImportTargetLevel? targetLevel,
        string? hostWallId,
        double? hostWallOffsetMeters,
        VerticalImportPoint2D center,
        VerticalImportPoint2D start,
        VerticalImportPoint2D end,
        double requestedWidthMeters,
        double widthMeters,
        double heightMeters,
        double sillHeightMeters,
        double baseElevationMeters,
        double baseElevationFeet,
        bool wasWidthClamped,
        bool wasOffsetClamped,
        bool wasHeightClamped,
        string familyName,
        string gisId,
        string gisRevitKey,
        string gisDoor,
        string gisAccessCon,
        string levelToken,
        IReadOnlyList<string> sourceIds,
        IReadOnlyList<string> sourceRevitKeys,
        string hostWallHash,
        List<string> warningKeys,
        List<string> warnings)
    {
        double widthFeet = widthMeters * VerticalImportReferenceFrame.MetersToFeet;
        double heightFeet = heightMeters * VerticalImportReferenceFrame.MetersToFeet;
        double sillHeightFeet = sillHeightMeters * VerticalImportReferenceFrame.MetersToFeet;
        double sillElevationFeet = baseElevationFeet + sillHeightFeet;

        Dictionary<string, double> dimsMm = new(StringComparer.Ordinal)
        {
            ["Width"] = Math.Round(widthMeters * 1000.0d, 1),
            ["Height"] = Math.Round(heightMeters * 1000.0d, 1),
        };

        string contentHash = ComputeOpeningContentHash(
            opening.Id,
            familyName,
            hostWallId ?? string.Empty,
            hostWallHash,
            levelToken,
            baseElevationMeters,
            center,
            widthMeters,
            heightMeters,
            sillHeightMeters,
            gisDoor,
            gisOpeningCategory,
            gisAccessCon,
            gisId,
            opening.Name);

        ShellImportMetadata metadata = new(
            canonicalSourceId: opening.Id,
            gisId: gisId,
            gisRevitKey: gisRevitKey,
            sourceIds: sourceIds,
            sourceRevitKeys: sourceRevitKeys,
            name: opening.Name,
            buildingKey: opening.BuildingKey,
            levelId: levelToken,
            gisOpeningCategory: gisOpeningCategory,
            gisDoor: gisDoor,
            gisAccessCon: gisAccessCon,
            gisKind: string.Empty,
            gisCategory: string.Empty,
            gisFixtureType: string.Empty,
            contentHash: contentHash);

        return new OpeningPlan(
            id: opening.Id,
            name: opening.Name,
            doorKind: opening.DoorKind,
            category: gisOpeningCategory,
            buildMode: buildMode,
            action: action,
            existingElementUniqueId: existingElementUniqueId,
            kanizuLevelId: opening.LevelId,
            targetLevel: targetLevel,
            hostWallId: hostWallId,
            hostWallOffsetMeters: hostWallOffsetMeters,
            center: center,
            start: start,
            end: end,
            requestedWidthMeters: requestedWidthMeters,
            widthMeters: widthMeters,
            widthFeet: widthFeet,
            heightMeters: heightMeters,
            heightFeet: heightFeet,
            sillHeightMeters: sillHeightMeters,
            sillHeightFeet: sillHeightFeet,
            baseElevationMeters: baseElevationMeters,
            baseElevationFeet: baseElevationFeet,
            sillElevationFeet: sillElevationFeet,
            wasWidthClamped: wasWidthClamped,
            wasOffsetClamped: wasOffsetClamped,
            wasHeightClamped: wasHeightClamped,
            familyName: familyName,
            dimensionsMm: dimsMm,
            metadata: metadata,
            warningKeys: Array.AsReadOnly(warningKeys.ToArray()),
            warnings: Array.AsReadOnly(warnings.ToArray()));
    }

    private static TicketGatePlan PlanTicketGate(
        StationShellTicketGate gate,
        Dictionary<string, VerticalImportLevelMatch> matchByKanizuId,
        VerticalImportCoordinateProjector projector,
        ShellImportPlanOptions options,
        Dictionary<string, ShellImportLinkElement> existingById,
        List<ShellImportWarning> globalWarnings)
    {
        List<string> warningKeys = new();
        List<string> warnings = new();

        void AddWarn(string code, string key, VerticalImportWarningSeverity severity, string message)
        {
            warningKeys.Add(key);
            warnings.Add(message);
            globalWarnings.Add(new ShellImportWarning(code, key, gate.Id, severity, message));
        }

        matchByKanizuId.TryGetValue(gate.LevelId, out VerticalImportLevelMatch? levelMatch);
        VerticalImportTargetLevel? targetLevel = levelMatch != null && levelMatch.IsMatched
            ? levelMatch.TargetLevel
            : null;

        double widthMeters = gate.WidthMeters > 0.05d ? gate.WidthMeters : gate.Obb.TotalLengthMeters;
        double depthMeters = gate.DepthMeters > 0.05d ? gate.DepthMeters : gate.Obb.TotalWidthMeters;
        double heightMeters = gate.HeightMeters > 0.10d ? gate.HeightMeters : DefaultTicketGateHeightMeters;

        double widthFeet = widthMeters * VerticalImportReferenceFrame.MetersToFeet;
        double depthFeet = depthMeters * VerticalImportReferenceFrame.MetersToFeet;
        double heightFeet = heightMeters * VerticalImportReferenceFrame.MetersToFeet;

        // Starter Kit KNZ_FIX_TicketGateBank local coordinate convention (standards/starter-kit/families/KNZ_FIX_TicketGateBank.family.json):
        // origin (0, 0, 0) at lower-left corner, +X = bank width across lanes (u_axis), +Y = walk-through depth (v_axis = [-u_y, u_x]).
        Vec2D uEnu = gate.Obb.UAxis.Normalized();
        Vec2D vEnu = new(-uEnu.Y, uEnu.X);

        double halfW = widthMeters * 0.5d;
        double halfD = depthMeters * 0.5d;
        Vec2D originEnu = gate.Obb.CenterXy - (halfW * uEnu) - (halfD * vEnu);

        VerticalImportPoint2D center = projector.ProjectPreferWgs84(gate.Obb.CenterXy, gate.Obb.CenterWgs84);
        VerticalImportPoint2D placementOrigin = projector.ProjectEnu(originEnu);
        Vec2D uLocal = projector.EnuDirectionToLocalUnit(gate.Obb.CenterXy, uEnu);
        Vec2D vLocal = new(-uLocal.Y, uLocal.X);

        // CCW rotation around +Z aligning family +X with uLocal (and identically family +Y with vLocal).
        double familyRotationRad = VerticalImportCoordinateProjector.ComputeYawRadians(uLocal);

        // Build CCW 4-corner footprint ring for DirectShape fallback extrusion.
        VerticalImportPoint2D c0 = placementOrigin;
        VerticalImportPoint2D c1 = projector.ProjectEnu(gate.Obb.CenterXy + (halfW * uEnu) - (halfD * vEnu));
        VerticalImportPoint2D c2 = projector.ProjectEnu(gate.Obb.CenterXy + (halfW * uEnu) + (halfD * vEnu));
        VerticalImportPoint2D c3 = projector.ProjectEnu(gate.Obb.CenterXy - (halfW * uEnu) + (halfD * vEnu));
        VerticalImportRing footprintRing = new(
            Array.AsReadOnly(new[] { c0, c1, c2, c3 }),
            Math.Max(0.0d, widthMeters * depthMeters));

        // Anchor directly to matched TargetLevel.ElevationFeet (never mix Revit local elevation with AnchorElevationMeters).
        double baseElevMeters;
        double baseElevFeet;
        if (targetLevel != null)
        {
            baseElevMeters = targetLevel.ElevationMeters;
            baseElevFeet = targetLevel.ElevationFeet;
        }
        else
        {
            baseElevMeters = levelMatch?.KanizuLevel.ZMeters ?? 0.0d;
            baseElevFeet = projector.ToLocalElevationFeet(baseElevMeters);
        }

        double topElevMeters = baseElevMeters + heightMeters;
        double topElevFeet = baseElevFeet + heightFeet;

        int laneCount = Math.Max(1, gate.LaneCount);
        int clampedLaneCount = ClampInt(
            laneCount,
            StarterKitArrayExpander.MinTicketGateLaneCount,
            StarterKitArrayExpander.MaxTicketGateLaneCount);
        if (laneCount > StarterKitArrayExpander.MaxTicketGateLaneCount)
        {
            AddWarn(
                "SH-TG-003",
                "shellImport.warn.ticketGateLaneCountClamped",
                VerticalImportWarningSeverity.Info,
                $"Ticket gate bank '{gate.Id}' has {laneCount} lanes; Starter Kit family variant type clamped to {clampedLaneCount}-Lane while preserving full planned width ({widthMeters:F2} m).");
        }

        string familyName = string.IsNullOrWhiteSpace(options.TicketGateFamilyName)
            ? ShellImportPlanOptions.DefaultTicketGateFamilyName
            : options.TicketGateFamilyName.Trim();
        string preferredTypeName = StarterKitArrayExpander.FormatTicketGateLaneTypeName(clampedLaneCount);

        string resolvedLevelToken = ResolveRoundTripLevelId(targetLevel, gate.LevelId);
        string gisId = gate.SourceFixtureIds.Count > 0
            ? gate.SourceFixtureIds[0]
            : (!string.IsNullOrWhiteSpace(gate.SourceOpeningId) ? gate.SourceOpeningId! : gate.Id);
        string gisRevitKey = gate.SourceRevitKeys.Count > 0 ? gate.SourceRevitKeys[0] : string.Empty;

        Dictionary<string, double> dimsMm = new(StringComparer.Ordinal)
        {
            ["Width"] = Math.Round(widthMeters * 1000.0d, 1),
            ["Depth"] = Math.Round(depthMeters * 1000.0d, 1),
            ["Height"] = Math.Round(heightMeters * 1000.0d, 1),
        };

        TicketGateBuildMode buildMode;
        ShellImportElementAction action;
        string? existingUniqueId = null;

        if (!options.IncludeTicketGates)
        {
            buildMode = TicketGateBuildMode.Skipped;
            action = ShellImportElementAction.SkipDisabled;
        }
        else if (targetLevel is null)
        {
            buildMode = TicketGateBuildMode.Skipped;
            action = ShellImportElementAction.SkipUnmatchedLevel;
            AddWarn(
                "SH-TG-001",
                "shellImport.warn.ticketGateLevelUnmatched",
                VerticalImportWarningSeverity.Warning,
                $"Ticket gate bank '{gate.Id}' skipped because level '{gate.LevelId}' is unmatched.");
        }
        else if (widthMeters < MinTicketGateWidthMeters || depthMeters < MinTicketGateDepthMeters)
        {
            buildMode = TicketGateBuildMode.Skipped;
            action = ShellImportElementAction.SkipInvalid;
            AddWarn(
                "SH-TG-002",
                "shellImport.warn.ticketGateInvalidGeometry",
                VerticalImportWarningSeverity.Warning,
                $"Ticket gate bank '{gate.Id}' skipped because its footprint ({widthMeters:F2} m x {depthMeters:F2} m) is below minimum dimensions.");
        }
        else if (!options.TicketGateFamilyAvailable)
        {
            buildMode = TicketGateBuildMode.FallbackDirectShape;
            AddWarn(
                "SH-TG-004",
                "shellImport.warn.ticketGateFamilyFallback",
                VerticalImportWarningSeverity.Info,
                $"Starter Kit family '{familyName}' is not loaded; ticket gate bank '{gate.Id}' will be placed as a DirectShape fallback.");
            action = ShellImportElementAction.Create;
        }
        else
        {
            buildMode = TicketGateBuildMode.FamilyInstance;
            action = ShellImportElementAction.Create;
        }

        string contentHash = ComputeHash(
            "ticket_gate",
            gate.Id,
            buildMode.ToString(),
            familyName,
            preferredTypeName,
            resolvedLevelToken,
            baseElevMeters,
            placementOrigin.EastingMeters,
            placementOrigin.NorthingMeters,
            familyRotationRad,
            widthMeters,
            depthMeters,
            heightMeters,
            laneCount,
            gisId,
            gate.Name);

        if (buildMode != TicketGateBuildMode.Skipped)
        {
            (action, existingUniqueId) = ResolveAction(gate.Id, contentHash, existingById, options);
        }

        ShellImportMetadata metadata = new(
            canonicalSourceId: gate.Id,
            gisId: gisId,
            gisRevitKey: gisRevitKey,
            sourceIds: gate.SourceFixtureIds,
            sourceRevitKeys: gate.SourceRevitKeys,
            name: gate.Name,
            buildingKey: gate.BuildingKey,
            levelId: resolvedLevelToken,
            gisOpeningCategory: string.Empty,
            gisDoor: string.Empty,
            gisAccessCon: string.Empty,
            gisKind: "ticket_gate",
            gisCategory: "fixture",
            gisFixtureType: "turnstile",
            contentHash: contentHash);

        return new TicketGatePlan(
            id: gate.Id,
            name: gate.Name,
            buildMode: buildMode,
            action: action,
            existingElementUniqueId: existingUniqueId,
            kanizuLevelId: gate.LevelId,
            targetLevel: targetLevel,
            center: center,
            placementOrigin: placementOrigin,
            widthAxisUnitLocal: uLocal,
            depthAxisUnitLocal: vLocal,
            familyRotationRadians: familyRotationRad,
            widthMeters: widthMeters,
            widthFeet: widthFeet,
            depthMeters: depthMeters,
            depthFeet: depthFeet,
            heightMeters: heightMeters,
            heightFeet: heightFeet,
            baseElevationMeters: baseElevMeters,
            topElevationMeters: topElevMeters,
            baseElevationFeet: baseElevFeet,
            topElevationFeet: topElevFeet,
            laneCount: laneCount,
            clampedVariantLaneCount: clampedLaneCount,
            familyName: familyName,
            preferredFamilyTypeName: preferredTypeName,
            sourceOpeningId: gate.SourceOpeningId,
            footprintRing: footprintRing,
            dimensionsMm: dimsMm,
            metadata: metadata,
            warningKeys: Array.AsReadOnly(warningKeys.ToArray()),
            warnings: Array.AsReadOnly(warnings.ToArray()));
    }

    private static void DetectOverlappingOpeningsOnWalls(
        Dictionary<string, List<OpeningPlan>> hostedByWallId,
        List<ShellImportWarning> globalWarnings)
    {
        foreach (KeyValuePair<string, List<OpeningPlan>> pair in hostedByWallId)
        {
            List<OpeningPlan> list = pair.Value;
            if (list.Count < 2)
            {
                continue;
            }

            List<OpeningPlan> sorted = list
                .Where(o => o.HostWallOffsetMeters.HasValue)
                .OrderBy(o => o.HostWallOffsetMeters!.Value)
                .ToList();

            for (int i = 1; i < sorted.Count; i++)
            {
                OpeningPlan prev = sorted[i - 1];
                OpeningPlan curr = sorted[i];
                double prevEnd = prev.HostWallOffsetMeters!.Value + (prev.WidthMeters * 0.5d);
                double currStart = curr.HostWallOffsetMeters!.Value - (curr.WidthMeters * 0.5d);
                if (prevEnd > currStart + 1e-3d)
                {
                    globalWarnings.Add(new ShellImportWarning(
                        "SH-OP-008",
                        "shellImport.warn.openingOverlapOnHostWall",
                        curr.Id,
                        VerticalImportWarningSeverity.Warning,
                        $"Openings '{prev.Id}' and '{curr.Id}' overlap along host wall '{pair.Key}' by {(prevEnd - currStart):F2} m."));
                }
            }
        }
    }

    private static double ResolveRawHostOffsetMeters(
        StationShellOpening opening,
        StationShellWall hostWall,
        double projectedHostLenMeters)
    {
        if (opening.HostWallOffsetMeters.HasValue &&
            !double.IsNaN(opening.HostWallOffsetMeters.Value) &&
            !double.IsInfinity(opening.HostWallOffsetMeters.Value))
        {
            double sourceLen = (hostWall.EndXy - hostWall.StartXy).Length;
            if (sourceLen > 1e-9d && Math.Abs(projectedHostLenMeters - sourceLen) > 1e-4d)
            {
                return opening.HostWallOffsetMeters.Value * (projectedHostLenMeters / sourceLen);
            }

            return opening.HostWallOffsetMeters.Value;
        }

        Vec2D wallVec = hostWall.EndXy - hostWall.StartXy;
        double lenSq = (wallVec.X * wallVec.X) + (wallVec.Y * wallVec.Y);
        if (lenSq <= 1e-12d)
        {
            return projectedHostLenMeters * 0.5d;
        }

        double t = (((opening.CenterXy.X - hostWall.StartXy.X) * wallVec.X) +
                    ((opening.CenterXy.Y - hostWall.StartXy.Y) * wallVec.Y)) / lenSq;
        return t * projectedHostLenMeters;
    }

    private static VerticalImportPoint2D LerpPoint(VerticalImportPoint2D start, VerticalImportPoint2D end, double t)
    {
        double clampedT = Clamp(t, 0.0d, 1.0d);
        return new VerticalImportPoint2D(
            start.EastingMeters + ((end.EastingMeters - start.EastingMeters) * clampedT),
            start.NorthingMeters + ((end.NorthingMeters - start.NorthingMeters) * clampedT),
            start.XFeet + ((end.XFeet - start.XFeet) * clampedT),
            start.YFeet + ((end.YFeet - start.YFeet) * clampedT));
    }

    private static bool IsWallClassEnabled(StationWallClass wallClass, ShellImportPlanOptions options)
    {
        return wallClass switch
        {
            StationWallClass.Perimeter => options.IncludePerimeterWalls,
            StationWallClass.Partition => options.IncludePartitionWalls,
            StationWallClass.Guard => options.IncludeGuardWalls,
            _ => false,
        };
    }

    private static double DefaultThicknessForClass(StationWallClass wallClass)
    {
        return wallClass switch
        {
            StationWallClass.Perimeter => DefaultPerimeterThicknessMeters,
            StationWallClass.Partition => DefaultPartitionThicknessMeters,
            StationWallClass.Guard => DefaultGuardThicknessMeters,
            _ => DefaultPartitionThicknessMeters,
        };
    }

    private static (string Name, long? TypeId) ResolveWallTypePreference(
        StationWallClass wallClass,
        ShellImportPlanOptions options)
    {
        return wallClass switch
        {
            StationWallClass.Perimeter => (
                string.IsNullOrWhiteSpace(options.PerimeterWallTypeName)
                    ? ShellImportPlanOptions.DefaultPerimeterWallTypeName
                    : options.PerimeterWallTypeName.Trim(),
                options.PerimeterWallTypeId),
            StationWallClass.Partition => (
                string.IsNullOrWhiteSpace(options.PartitionWallTypeName)
                    ? ShellImportPlanOptions.DefaultPartitionWallTypeName
                    : options.PartitionWallTypeName.Trim(),
                options.PartitionWallTypeId),
            StationWallClass.Guard => (
                string.IsNullOrWhiteSpace(options.GuardWallTypeName)
                    ? ShellImportPlanOptions.DefaultGuardWallTypeName
                    : options.GuardWallTypeName.Trim(),
                options.GuardWallTypeId),
            _ => (ShellImportPlanOptions.DefaultPartitionWallTypeName, options.PartitionWallTypeId),
        };
    }

    public static string ResolveOpeningFamilyName(StationOpeningDoorKind doorKind, ShellImportPlanOptions options)
    {
        if (options is null)
        {
            throw new ArgumentNullException(nameof(options));
        }

        return doorKind switch
        {
            StationOpeningDoorKind.Swing => NonEmptyOrDefault(options.DoorSwingFamilyName, ShellImportPlanOptions.DefaultDoorSwingFamilyName),
            StationOpeningDoorKind.Slide => NonEmptyOrDefault(options.DoorSlideFamilyName, ShellImportPlanOptions.DefaultDoorSlideFamilyName),
            StationOpeningDoorKind.Auto => NonEmptyOrDefault(options.DoorAutoFamilyName, ShellImportPlanOptions.DefaultDoorAutoFamilyName),
            StationOpeningDoorKind.Shutter => NonEmptyOrDefault(options.ShutterFamilyName, ShellImportPlanOptions.DefaultShutterFamilyName),
            StationOpeningDoorKind.Opening => NonEmptyOrDefault(options.OpeningFamilyName, ShellImportPlanOptions.DefaultOpeningFamilyName),
            StationOpeningDoorKind.TransitGate => NonEmptyOrDefault(options.OpeningFamilyName, ShellImportPlanOptions.DefaultOpeningFamilyName),
            _ => ShellImportPlanOptions.DefaultOpeningFamilyName,
        };
    }

    public static string ResolveGisDoor(StationOpeningDoorKind doorKind)
    {
        return doorKind switch
        {
            StationOpeningDoorKind.Swing => "swinging",
            StationOpeningDoorKind.Slide => "sliding",
            StationOpeningDoorKind.Auto => "automatic",
            StationOpeningDoorKind.Shutter => "shutter",
            StationOpeningDoorKind.Opening => "open",
            StationOpeningDoorKind.TransitGate => "open",
            _ => "open",
        };
    }

    public static string ResolveGisOpeningCategory(string rawCategory, StationOpeningDoorKind doorKind)
    {
        if (GisStandardDomains.TryNormalizeOpeningCategory(rawCategory, out string canonical))
        {
            return canonical;
        }

        return doorKind == StationOpeningDoorKind.TransitGate
            ? "pedestrian.transit"
            : OpeningFamilyRules.DefaultOpeningCategory;
    }

    public static string ResolveGisAccessControl(StationOpeningDoorKind doorKind, string normalizedOpeningCategory)
    {
        if (string.Equals(normalizedOpeningCategory, OpeningFamilyRules.EmergencyExitOpeningCategory, StringComparison.Ordinal))
        {
            return OpeningFamilyRules.EmergencyAccessControl;
        }

        return doorKind == StationOpeningDoorKind.Shutter ? "scheduled" : "none";
    }

    public static string FormatWallClass(StationWallClass wallClass)
    {
        return wallClass switch
        {
            StationWallClass.Perimeter => "perimeter",
            StationWallClass.Partition => "partition",
            StationWallClass.Guard => "guard",
            _ => "partition",
        };
    }

    public static string FormatDoorKind(StationOpeningDoorKind doorKind)
    {
        return doorKind switch
        {
            StationOpeningDoorKind.Opening => "opening",
            StationOpeningDoorKind.Swing => "swing",
            StationOpeningDoorKind.Slide => "slide",
            StationOpeningDoorKind.Auto => "auto",
            StationOpeningDoorKind.Shutter => "shutter",
            StationOpeningDoorKind.TransitGate => "transit_gate",
            _ => "opening",
        };
    }

    private static string ResolveRoundTripLevelId(VerticalImportTargetLevel? targetLevel, string kanizuLevelId)
    {
        if (targetLevel != null && !string.IsNullOrWhiteSpace(targetLevel.GisLevelId))
        {
            return targetLevel.GisLevelId!;
        }

        return kanizuLevelId ?? string.Empty;
    }

    private static (ShellImportElementAction Action, string? ExistingUniqueId) ResolveAction(
        string canonicalId,
        string contentHash,
        Dictionary<string, ShellImportLinkElement> existingById,
        ShellImportPlanOptions options)
    {
        if (!existingById.TryGetValue(canonicalId, out ShellImportLinkElement? existing))
        {
            return (ShellImportElementAction.Create, null);
        }

        if (string.IsNullOrWhiteSpace(existing.ElementUniqueId)
            || (options.ElementExistsByUniqueId is not null && !options.ElementExistsByUniqueId(existing.ElementUniqueId)))
        {
            return (ShellImportElementAction.Create, null);
        }

        if (!options.UpdateExistingOnChange ||
            string.Equals(existing.ContentHash, contentHash, StringComparison.OrdinalIgnoreCase))
        {
            return (ShellImportElementAction.SkipExisting, existing.ElementUniqueId);
        }

        return (ShellImportElementAction.Update, existing.ElementUniqueId);
    }

    private static string ComputeOpeningContentHash(
        string id,
        string familyName,
        string hostWallId,
        string hostWallHash,
        string levelId,
        double baseElevMeters,
        VerticalImportPoint2D center,
        double widthMeters,
        double heightMeters,
        double sillHeightMeters,
        string gisDoor,
        string gisOpeningCategory,
        string gisAccessCon,
        string gisId,
        string name)
    {
        return ComputeHash(
            "opening",
            id,
            familyName,
            hostWallId,
            hostWallHash,
            levelId,
            baseElevMeters,
            center.EastingMeters,
            center.NorthingMeters,
            widthMeters,
            heightMeters,
            sillHeightMeters,
            gisDoor,
            gisOpeningCategory,
            gisAccessCon,
            gisId,
            name);
    }

    private static string ComputeHash(params object[] parts)
    {
        StringBuilder sb = new();
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0)
            {
                sb.Append('|');
            }

            if (parts[i] is double d)
            {
                sb.Append(Math.Round(d, 4).ToString("F4", CultureInfo.InvariantCulture));
            }
            else
            {
                sb.Append(Convert.ToString(parts[i], CultureInfo.InvariantCulture));
            }
        }

        using SHA256 sha = SHA256.Create();
        byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
        StringBuilder hex = new(16);
        for (int i = 0; i < 8 && i < bytes.Length; i++)
        {
            hex.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
        }

        return hex.ToString();
    }

    private static string NonEmptyOrDefault(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value!.Trim();

    private static double Clamp(double value, double min, double max) =>
        value < min ? min : (value > max ? max : value);

    private static int ClampInt(int value, int min, int max) =>
        value < min ? min : (value > max ? max : value);
}
