using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;

namespace RevitGeoSuite.FloorPlanExport.Core.ShellImport;

/// <summary>Physical wall classification exported by Kanizu <c>kanizu.station-shell</c> v1.</summary>
public enum StationWallClass
{
    Perimeter = 0,
    Partition = 1,
    Guard = 2,
}

/// <summary>Opening door/passage kind exported by Kanizu <c>kanizu.station-shell</c> v1.</summary>
public enum StationOpeningDoorKind
{
    Opening = 0,
    Swing = 1,
    Slide = 2,
    Auto = 3,
    Shutter = 4,
    TransitGate = 5,
}

/// <summary>One merged physical wall segment from Kanizu <c>kanizu.station-shell</c> v1.</summary>
public sealed class StationShellWall
{
    public StationShellWall(
        string id,
        string buildingKey,
        string levelId,
        StationWallClass wallClass,
        Vec2D startXy,
        Vec2D endXy,
        Vec2D? startWgs84,
        Vec2D? endWgs84,
        double lengthMeters,
        double thicknessMeters,
        double heightMeters,
        double z0Meters,
        double z1Meters,
        IReadOnlyList<string> sourceUnitIds,
        IReadOnlyList<string> sourceRevitKeys)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        BuildingKey = buildingKey ?? string.Empty;
        LevelId = levelId ?? throw new ArgumentNullException(nameof(levelId));
        WallClass = wallClass;
        StartXy = startXy;
        EndXy = endXy;
        StartWgs84 = startWgs84;
        EndWgs84 = endWgs84;
        LengthMeters = lengthMeters;
        ThicknessMeters = thicknessMeters;
        HeightMeters = heightMeters;
        Z0Meters = z0Meters;
        Z1Meters = z1Meters;
        SourceUnitIds = sourceUnitIds ?? Array.Empty<string>();
        SourceRevitKeys = sourceRevitKeys ?? Array.Empty<string>();
    }

    public string Id { get; }

    public string BuildingKey { get; }

    public string LevelId { get; }

    public StationWallClass WallClass { get; }

    public Vec2D StartXy { get; }

    public Vec2D EndXy { get; }

    public Vec2D? StartWgs84 { get; }

    public Vec2D? EndWgs84 { get; }

    public double LengthMeters { get; }

    public double ThicknessMeters { get; }

    public double HeightMeters { get; }

    public double Z0Meters { get; }

    public double Z1Meters { get; }

    public IReadOnlyList<string> SourceUnitIds { get; }

    public IReadOnlyList<string> SourceRevitKeys { get; }
}

/// <summary>One door or wall opening entry from Kanizu <c>kanizu.station-shell</c> v1.</summary>
public sealed class StationShellOpening
{
    public StationShellOpening(
        string id,
        string buildingKey,
        string levelId,
        string? hostWallId,
        double? hostWallOffsetMeters,
        Vec2D centerXy,
        Vec2D? centerWgs84,
        Vec2D startXy,
        Vec2D endXy,
        Vec2D? startWgs84,
        Vec2D? endWgs84,
        double widthMeters,
        double heightMeters,
        double sillHeightMeters,
        string category,
        StationOpeningDoorKind doorKind,
        string name,
        string sourceOpeningId,
        string? sourceRevitKey)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        BuildingKey = buildingKey ?? string.Empty;
        LevelId = levelId ?? throw new ArgumentNullException(nameof(levelId));
        HostWallId = string.IsNullOrWhiteSpace(hostWallId) ? null : hostWallId!.Trim();
        HostWallOffsetMeters = HostWallId != null ? hostWallOffsetMeters : null;
        CenterXy = centerXy;
        CenterWgs84 = centerWgs84;
        StartXy = startXy;
        EndXy = endXy;
        StartWgs84 = startWgs84;
        EndWgs84 = endWgs84;
        WidthMeters = widthMeters;
        HeightMeters = heightMeters;
        SillHeightMeters = sillHeightMeters;
        Category = (category ?? string.Empty).Trim().ToLowerInvariant();
        DoorKind = doorKind;
        Name = name ?? string.Empty;
        SourceOpeningId = sourceOpeningId ?? string.Empty;
        SourceRevitKey = string.IsNullOrWhiteSpace(sourceRevitKey) ? null : sourceRevitKey!.Trim();
    }

    public string Id { get; }

    public string BuildingKey { get; }

    public string LevelId { get; }

    /// <summary>References a merged <see cref="StationShellWall.Id"/> when hosted; null for freestanding openings.</summary>
    public string? HostWallId { get; }

    /// <summary>Distance along the host wall from <c>start_xy</c> to <c>center_xy</c>; null when unhosted.</summary>
    public double? HostWallOffsetMeters { get; }

    public Vec2D CenterXy { get; }

    public Vec2D? CenterWgs84 { get; }

    public Vec2D StartXy { get; }

    public Vec2D EndXy { get; }

    public Vec2D? StartWgs84 { get; }

    public Vec2D? EndWgs84 { get; }

    public double WidthMeters { get; }

    public double HeightMeters { get; }

    public double SillHeightMeters { get; }

    public string Category { get; }

    public StationOpeningDoorKind DoorKind { get; }

    public string Name { get; }

    public string SourceOpeningId { get; }

    public string? SourceRevitKey { get; }
}

/// <summary>One grouped ticket-gate bank from Kanizu <c>kanizu.station-shell</c> v1.</summary>
public sealed class StationShellTicketGate
{
    public StationShellTicketGate(
        string id,
        string buildingKey,
        string levelId,
        VerticalCirculationObb obb,
        double widthMeters,
        double depthMeters,
        double heightMeters,
        int laneCount,
        string name,
        IReadOnlyList<string> sourceFixtureIds,
        string? sourceOpeningId,
        IReadOnlyList<string> sourceRevitKeys)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        BuildingKey = buildingKey ?? string.Empty;
        LevelId = levelId ?? throw new ArgumentNullException(nameof(levelId));
        Obb = obb ?? throw new ArgumentNullException(nameof(obb));
        WidthMeters = widthMeters;
        DepthMeters = depthMeters;
        HeightMeters = heightMeters;
        LaneCount = laneCount;
        Name = name ?? string.Empty;
        SourceFixtureIds = sourceFixtureIds ?? Array.Empty<string>();
        SourceOpeningId = string.IsNullOrWhiteSpace(sourceOpeningId) ? null : sourceOpeningId!.Trim();
        SourceRevitKeys = sourceRevitKeys ?? Array.Empty<string>();
    }

    public string Id { get; }

    public string BuildingKey { get; }

    public string LevelId { get; }

    /// <summary>
    /// Oriented bounding box where <c>UAxis</c> runs along the bank width across lanes (<c>WidthMeters == 2 * HalfLenMeters</c>)
    /// and <c>VAxis = [-UAxis.Y, UAxis.X]</c> runs along passenger walk-through depth (<c>DepthMeters == 2 * HalfWidthMeters</c>).
    /// </summary>
    public VerticalCirculationObb Obb { get; }

    public double WidthMeters { get; }

    public double DepthMeters { get; }

    public double HeightMeters { get; }

    public int LaneCount { get; }

    public string Name { get; }

    public IReadOnlyList<string> SourceFixtureIds { get; }

    public string? SourceOpeningId { get; }

    public IReadOnlyList<string> SourceRevitKeys { get; }
}

/// <summary>Parsed <c>kanizu.station-shell</c> v1 handover document exported by Kanizu.</summary>
public sealed class StationShellDocument
{
    public const string ExpectedSchema = "kanizu.station-shell";
    public const int SupportedSchemaVersion = 1;

    public StationShellDocument(
        string schema,
        int schemaVersion,
        string stationName,
        string crs,
        string localFrame,
        VerticalCirculationOrigin originWgs84,
        double originTpMeters,
        IReadOnlyList<VerticalCirculationLevel> levels,
        IReadOnlyList<StationShellWall> walls,
        IReadOnlyList<StationShellOpening> openings,
        IReadOnlyList<StationShellTicketGate> ticketGates)
    {
        Schema = schema ?? throw new ArgumentNullException(nameof(schema));
        SchemaVersion = schemaVersion;
        StationName = stationName ?? string.Empty;
        Crs = crs ?? string.Empty;
        LocalFrame = localFrame ?? string.Empty;
        OriginWgs84 = originWgs84 ?? throw new ArgumentNullException(nameof(originWgs84));
        OriginTpMeters = originTpMeters;
        Levels = levels ?? Array.Empty<VerticalCirculationLevel>();
        Walls = walls ?? Array.Empty<StationShellWall>();
        Openings = openings ?? Array.Empty<StationShellOpening>();
        TicketGates = ticketGates ?? Array.Empty<StationShellTicketGate>();
    }

    public string Schema { get; }

    public int SchemaVersion { get; }

    public string StationName { get; }

    public string Crs { get; }

    public string LocalFrame { get; }

    public VerticalCirculationOrigin OriginWgs84 { get; }

    public double OriginTpMeters { get; }

    public IReadOnlyList<VerticalCirculationLevel> Levels { get; }

    public IReadOnlyList<StationShellWall> Walls { get; }

    public IReadOnlyList<StationShellOpening> Openings { get; }

    public IReadOnlyList<StationShellTicketGate> TicketGates { get; }
}

/// <summary>Strict parser and validator for Kanizu's <c>station_shell.json</c> (<c>kanizu.station-shell</c> v1).</summary>
public static class StationShellParser
{
    public static StationShellDocument Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Station shell file path is required.", nameof(path));
        }

        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Station shell file '{path}' was not found.", path);
        }

        string json = File.ReadAllText(path, Encoding.UTF8);
        return ParseJson(json, path);
    }

    public static StationShellDocument ParseJson(string json, string? sourceLabel = null)
    {
        string label = string.IsNullOrWhiteSpace(sourceLabel) ? "station_shell.json" : sourceLabel!;
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidDataException($"{label}: JSON content is empty.");
        }

        JObject root;
        try
        {
            root = JObject.Parse(json);
        }
        catch (JsonReaderException ex)
        {
            throw new InvalidDataException($"{label}: invalid JSON ({ex.Message}).", ex);
        }

        string schema = RequireString(root, "schema", label);
        if (!string.Equals(schema, StationShellDocument.ExpectedSchema, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"{label}: expected schema '{StationShellDocument.ExpectedSchema}', found '{schema}'.");
        }

        int schemaVersion = RequireInt(root, "schema_version", label);
        if (schemaVersion != StationShellDocument.SupportedSchemaVersion)
        {
            throw new InvalidDataException(
                $"{label}: unsupported schema_version {schemaVersion}; supported version is {StationShellDocument.SupportedSchemaVersion}.");
        }

        string stationName = ReadString(root, "station_name");
        string crs = ReadString(root, "crs", "EPSG:4326");
        string localFrame = ReadString(root, "local_frame", "enu_meters");

        JObject originObj = RequireObject(root, "origin_wgs84", label);
        double originLon = RequireFiniteDouble(originObj, "lon", $"{label}.origin_wgs84");
        double originLat = RequireFiniteDouble(originObj, "lat", $"{label}.origin_wgs84");
        if (originLon < -180.0d || originLon > 180.0d)
        {
            throw new InvalidDataException($"{label}.origin_wgs84: 'lon' {originLon} is out of [-180, 180] range.");
        }

        if (originLat < -90.0d || originLat > 90.0d)
        {
            throw new InvalidDataException($"{label}.origin_wgs84: 'lat' {originLat} is out of [-90, 90] range.");
        }

        VerticalCirculationOrigin origin = new(
            originLon,
            originLat,
            ReadFiniteDouble(originObj, "height_m", 0.0d, $"{label}.origin_wgs84"));

        double originTpMeters = ReadFiniteDouble(root, "origin_tp_m", 0.0d, label);

        List<VerticalCirculationLevel> levels = new();
        HashSet<string> levelIds = new(StringComparer.Ordinal);
        foreach (JToken token in ReadArray(root, "levels", label))
        {
            JObject obj = AsObject(token, $"{label}.levels[]");
            string levelId = RequireString(obj, "level_id", $"{label}.levels[]");
            if (!levelIds.Add(levelId))
            {
                throw new InvalidDataException($"{label}.levels[]: duplicate level_id '{levelId}'.");
            }

            double zMeters = RequireFiniteDouble(obj, "z_m", $"{label}.levels['{levelId}']");
            double tpMeters = ReadFiniteDouble(obj, "tp_m", originTpMeters + zMeters, $"{label}.levels['{levelId}']");
            string heightBasis = ReadString(obj, "height_basis", "set");
            ValidateHeightBasis(heightBasis, $"{label}.levels['{levelId}']");

            levels.Add(new VerticalCirculationLevel(
                levelId,
                ReadString(obj, "building_key"),
                ReadLong(obj, "ordinal", 0L),
                ReadString(obj, "name"),
                zMeters,
                tpMeters,
                heightBasis));
        }

        // F10: Enforce canonical ID uniqueness across ALL element kinds (walls, openings, ticket_gates)
        // because ShellImportLinkFile indexes all imported elements in a single CanonicalId dictionary.
        Dictionary<string, string> allCanonicalIds = new(StringComparer.Ordinal);

        List<StationShellWall> walls = new();
        foreach (JToken token in ReadArray(root, "walls", label))
        {
            StationShellWall wall = ParseWall(AsObject(token, $"{label}.walls[]"), label);
            if (allCanonicalIds.TryGetValue(wall.Id, out string? existingKind))
            {
                throw new InvalidDataException(
                    string.Equals(existingKind, "wall", StringComparison.Ordinal)
                        ? $"{label}.walls[]: duplicate wall id '{wall.Id}'."
                        : $"{label}.walls[]: duplicate canonical id '{wall.Id}' (already used by {existingKind}).");
            }

            allCanonicalIds[wall.Id] = "wall";
            walls.Add(wall);
        }

        List<StationShellOpening> openings = new();
        foreach (JToken token in ReadArray(root, "openings", label))
        {
            StationShellOpening opening = ParseOpening(AsObject(token, $"{label}.openings[]"), label);
            if (allCanonicalIds.TryGetValue(opening.Id, out string? existingKind))
            {
                throw new InvalidDataException(
                    string.Equals(existingKind, "opening", StringComparison.Ordinal)
                        ? $"{label}.openings[]: duplicate opening id '{opening.Id}'."
                        : $"{label}.openings[]: duplicate canonical id '{opening.Id}' (already used by {existingKind}).");
            }

            allCanonicalIds[opening.Id] = "opening";
            openings.Add(opening);
        }

        List<StationShellTicketGate> ticketGates = new();
        foreach (JToken token in ReadArray(root, "ticket_gates", label))
        {
            StationShellTicketGate gate = ParseTicketGate(AsObject(token, $"{label}.ticket_gates[]"), label);
            if (allCanonicalIds.TryGetValue(gate.Id, out string? existingKind))
            {
                throw new InvalidDataException(
                    string.Equals(existingKind, "ticket_gate", StringComparison.Ordinal)
                        ? $"{label}.ticket_gates[]: duplicate ticket gate id '{gate.Id}'."
                        : $"{label}.ticket_gates[]: duplicate canonical id '{gate.Id}' (already used by {existingKind}).");
            }

            allCanonicalIds[gate.Id] = "ticket_gate";
            ticketGates.Add(gate);
        }

        return new StationShellDocument(
            schema,
            schemaVersion,
            stationName,
            crs,
            localFrame,
            origin,
            originTpMeters,
            Array.AsReadOnly(levels.ToArray()),
            Array.AsReadOnly(walls.ToArray()),
            Array.AsReadOnly(openings.ToArray()),
            Array.AsReadOnly(ticketGates.ToArray()));
    }

    private static StationShellWall ParseWall(JObject obj, string label)
    {
        string id = RequireString(obj, "id", $"{label}.walls[]");
        string context = $"{label}.walls['{id}']";
        string levelId = RequireString(obj, "level_id", context);
        StationWallClass wallClass = ParseWallClass(RequireString(obj, "wall_class", context), context);

        Vec2D startXy = ParseVec2(RequireArray(obj, "start_xy", context), $"{context}.start_xy");
        Vec2D endXy = ParseVec2(RequireArray(obj, "end_xy", context), $"{context}.end_xy");
        Vec2D? startWgs84 = ParseOptionalVec2(obj["start_wgs84"], $"{context}.start_wgs84");
        Vec2D? endWgs84 = ParseOptionalVec2(obj["end_wgs84"], $"{context}.end_wgs84");

        double computedLength = (endXy - startXy).Length;
        double lengthMeters = ReadFiniteDouble(obj, "length_m", computedLength, context);
        double thicknessMeters = RequireFiniteDouble(obj, "thickness_m", context);
        double heightMeters = RequireFiniteDouble(obj, "height_m", context);
        double z0Meters = RequireFiniteDouble(obj, "z0_m", context);
        double z1Meters = ReadFiniteDouble(obj, "z1_m", z0Meters + heightMeters, context);

        if (lengthMeters < 0.0d)
        {
            throw new InvalidDataException($"{context}: 'length_m' must be non-negative.");
        }

        if (thicknessMeters <= 0.0d)
        {
            throw new InvalidDataException($"{context}: 'thickness_m' must be positive.");
        }

        if (heightMeters < 0.0d)
        {
            throw new InvalidDataException($"{context}: 'height_m' must be non-negative.");
        }

        return new StationShellWall(
            id,
            ReadString(obj, "building_key"),
            levelId,
            wallClass,
            startXy,
            endXy,
            startWgs84,
            endWgs84,
            lengthMeters,
            thicknessMeters,
            heightMeters,
            z0Meters,
            z1Meters,
            ReadStringList(obj, "source_unit_ids"),
            ReadStringList(obj, "source_revit_keys"));
    }

    private static StationShellOpening ParseOpening(JObject obj, string label)
    {
        string id = RequireString(obj, "id", $"{label}.openings[]");
        string context = $"{label}.openings['{id}']";
        string levelId = RequireString(obj, "level_id", context);
        string? hostWallId = ReadOptionalString(obj, "host_wall_id");
        double? hostWallOffsetMeters = ReadOptionalFiniteDouble(obj, "host_wall_offset_m", context);

        Vec2D centerXy = ParseVec2(RequireArray(obj, "center_xy", context), $"{context}.center_xy");
        Vec2D? centerWgs84 = ParseOptionalVec2(obj["center_wgs84"], $"{context}.center_wgs84");
        Vec2D startXy = ParseVec2(RequireArray(obj, "start_xy", context), $"{context}.start_xy");
        Vec2D endXy = ParseVec2(RequireArray(obj, "end_xy", context), $"{context}.end_xy");
        Vec2D? startWgs84 = ParseOptionalVec2(obj["start_wgs84"], $"{context}.start_wgs84");
        Vec2D? endWgs84 = ParseOptionalVec2(obj["end_wgs84"], $"{context}.end_wgs84");

        double widthMeters = RequireFiniteDouble(obj, "width_m", context);
        double heightMeters = RequireFiniteDouble(obj, "height_m", context);
        double sillHeightMeters = ReadFiniteDouble(obj, "sill_height_m", 0.0d, context);

        if (widthMeters < 0.0d)
        {
            throw new InvalidDataException($"{context}: 'width_m' must be non-negative.");
        }

        if (heightMeters < 0.0d)
        {
            throw new InvalidDataException($"{context}: 'height_m' must be non-negative.");
        }

        if (sillHeightMeters < 0.0d)
        {
            throw new InvalidDataException($"{context}: 'sill_height_m' must be non-negative.");
        }

        string category = ReadString(obj, "category", "pedestrian").ToLowerInvariant();
        StationOpeningDoorKind doorKind = ParseDoorKind(RequireString(obj, "door_kind", context), context);
        string name = ReadString(obj, "name");
        string sourceOpeningId = ReadString(obj, "source_opening_id");
        string? sourceRevitKey = ReadOptionalString(obj, "source_revit_key");

        return new StationShellOpening(
            id,
            ReadString(obj, "building_key"),
            levelId,
            hostWallId,
            hostWallOffsetMeters,
            centerXy,
            centerWgs84,
            startXy,
            endXy,
            startWgs84,
            endWgs84,
            widthMeters,
            heightMeters,
            sillHeightMeters,
            category,
            doorKind,
            name,
            sourceOpeningId,
            sourceRevitKey);
    }

    private static StationShellTicketGate ParseTicketGate(JObject obj, string label)
    {
        string id = RequireString(obj, "id", $"{label}.ticket_gates[]");
        string context = $"{label}.ticket_gates['{id}']";
        string levelId = RequireString(obj, "level_id", context);
        VerticalCirculationObb obb = ParseObb(RequireObject(obj, "obb", context), $"{context}.obb");

        double widthMeters = RequireFiniteDouble(obj, "width_m", context);
        double depthMeters = RequireFiniteDouble(obj, "depth_m", context);
        double heightMeters = RequireFiniteDouble(obj, "height_m", context);
        int laneCount = RequireInt(obj, "lane_count", context);

        if (widthMeters <= 0.0d)
        {
            throw new InvalidDataException($"{context}: 'width_m' must be positive.");
        }

        if (depthMeters <= 0.0d)
        {
            throw new InvalidDataException($"{context}: 'depth_m' must be positive.");
        }

        if (heightMeters <= 0.0d)
        {
            throw new InvalidDataException($"{context}: 'height_m' must be positive.");
        }

        if (laneCount < 1)
        {
            throw new InvalidDataException($"{context}: 'lane_count' must be >= 1, found {laneCount}.");
        }

        return new StationShellTicketGate(
            id,
            ReadString(obj, "building_key"),
            levelId,
            obb,
            widthMeters,
            depthMeters,
            heightMeters,
            laneCount,
            ReadString(obj, "name"),
            ReadStringList(obj, "source_fixture_ids"),
            ReadOptionalString(obj, "source_opening_id"),
            ReadStringList(obj, "source_revit_keys"));
    }

    private static VerticalCirculationObb ParseObb(JObject obj, string context)
    {
        Vec2D centerXy = ParseVec2(RequireArray(obj, "center_xy", context), $"{context}.center_xy");
        Vec2D? centerWgs84 = ParseOptionalVec2(obj["center_wgs84"], $"{context}.center_wgs84");
        Vec2D uAxis = ParseVec2(RequireArray(obj, "u_axis", context), $"{context}.u_axis");
        Vec2D vAxis = obj["v_axis"] is JArray vArr
            ? ParseVec2(vArr, $"{context}.v_axis")
            : new Vec2D(-uAxis.Y, uAxis.X);
        double halfLen = RequireFiniteDouble(obj, "half_len_m", context);
        double halfWidth = RequireFiniteDouble(obj, "half_width_m", context);

        if (halfLen <= 0.0d || halfWidth <= 0.0d)
        {
            throw new InvalidDataException($"{context}: OBB half extents must be positive.");
        }

        if (uAxis.Length < 1e-6d)
        {
            throw new InvalidDataException($"{context}: OBB u_axis must be non-zero.");
        }

        Vec2D uNorm = uAxis.Normalized();
        Vec2D vNorm = vAxis.Length >= 1e-6d ? vAxis.Normalized() : new Vec2D(-uNorm.Y, uNorm.X);
        return new VerticalCirculationObb(centerXy, centerWgs84, uNorm, vNorm, halfLen, halfWidth);
    }

    private static StationWallClass ParseWallClass(string raw, string context)
    {
        return raw.Trim().ToLowerInvariant() switch
        {
            "perimeter" => StationWallClass.Perimeter,
            "partition" => StationWallClass.Partition,
            "guard" => StationWallClass.Guard,
            _ => throw new InvalidDataException(
                $"{context}: unsupported wall_class '{raw}'. Expected 'perimeter', 'partition', or 'guard'."),
        };
    }

    private static StationOpeningDoorKind ParseDoorKind(string raw, string context)
    {
        return raw.Trim().ToLowerInvariant() switch
        {
            "opening" => StationOpeningDoorKind.Opening,
            "swing" => StationOpeningDoorKind.Swing,
            "slide" => StationOpeningDoorKind.Slide,
            "auto" => StationOpeningDoorKind.Auto,
            "shutter" => StationOpeningDoorKind.Shutter,
            "transit_gate" => StationOpeningDoorKind.TransitGate,
            _ => throw new InvalidDataException(
                $"{context}: unsupported door_kind '{raw}'. Expected 'opening', 'swing', 'slide', 'auto', 'shutter', or 'transit_gate'."),
        };
    }

    private static void ValidateHeightBasis(string raw, string context)
    {
        string normalized = raw.Trim().ToLowerInvariant();
        if (normalized is not ("set" or "network" or "ground" or "default"))
        {
            throw new InvalidDataException(
                $"{context}: unsupported height_basis '{raw}'. Expected 'set', 'network', 'ground', or 'default'.");
        }
    }

    private static Vec2D? ParseOptionalVec2(JToken? token, string context)
    {
        if (token is null || token.Type == JTokenType.Null)
        {
            return null;
        }

        if (token is not JArray array)
        {
            throw new InvalidDataException($"{context}: expected 2-element coordinate array or null.");
        }

        return ParseVec2(array, context);
    }

    private static Vec2D ParseVec2(JArray array, string context)
    {
        if (array.Count < 2)
        {
            throw new InvalidDataException($"{context}: expected 2 coordinates, found {array.Count}.");
        }

        double x = RequireFiniteNumber(array[0], $"{context}[0]");
        double y = RequireFiniteNumber(array[1], $"{context}[1]");
        return new Vec2D(x, y);
    }

    private static JObject RequireObject(JObject parent, string name, string context)
    {
        if (parent[name] is JObject obj)
        {
            return obj;
        }

        throw new InvalidDataException($"{context}: missing required object '{name}'.");
    }

    private static JArray RequireArray(JObject parent, string name, string context)
    {
        if (parent[name] is JArray arr)
        {
            return arr;
        }

        throw new InvalidDataException($"{context}: missing required array '{name}'.");
    }

    private static JArray ReadArray(JObject parent, string name, string context)
    {
        JToken? token = parent[name];
        if (token is null || token.Type == JTokenType.Null)
        {
            return new JArray();
        }

        if (token is JArray arr)
        {
            return arr;
        }

        throw new InvalidDataException($"{context}: '{name}' must be a JSON array.");
    }

    private static JObject AsObject(JToken token, string context)
    {
        if (token is JObject obj)
        {
            return obj;
        }

        throw new InvalidDataException($"{context}: expected JSON object.");
    }

    private static string RequireString(JObject obj, string name, string context)
    {
        JToken? token = obj[name];
        if (token is null || token.Type != JTokenType.String)
        {
            throw new InvalidDataException($"{context}: missing required string '{name}'.");
        }

        string value = ((string)token!).Trim();
        if (value.Length == 0)
        {
            throw new InvalidDataException($"{context}: '{name}' must not be empty.");
        }

        return value;
    }

    private static string ReadString(JObject obj, string name, string fallback = "")
    {
        JToken? token = obj[name];
        if (token is null || token.Type == JTokenType.Null)
        {
            return fallback;
        }

        return token.Type == JTokenType.String ? ((string)token!).Trim() : fallback;
    }

    private static string? ReadOptionalString(JObject obj, string name)
    {
        JToken? token = obj[name];
        if (token is null || token.Type == JTokenType.Null)
        {
            return null;
        }

        if (token.Type == JTokenType.String)
        {
            string value = ((string)token!).Trim();
            return value.Length == 0 ? null : value;
        }

        return null;
    }

    private static IReadOnlyList<string> ReadStringList(JObject obj, string name)
    {
        if (obj[name] is not JArray arr)
        {
            return Array.Empty<string>();
        }

        List<string> values = new(arr.Count);
        foreach (JToken token in arr)
        {
            if (token.Type == JTokenType.String)
            {
                string trimmed = ((string)token!).Trim();
                if (trimmed.Length > 0)
                {
                    values.Add(trimmed);
                }
            }
        }

        return Array.AsReadOnly(values.ToArray());
    }

    private static int RequireInt(JObject obj, string name, string context)
    {
        JToken? token = obj[name];
        if (token is null || (token.Type != JTokenType.Integer && token.Type != JTokenType.Float))
        {
            throw new InvalidDataException($"{context}: missing required integer '{name}'.");
        }

        if (token.Type == JTokenType.Integer)
        {
            return token.Value<int>();
        }

        double raw = token.Value<double>();
        if (double.IsNaN(raw) || double.IsInfinity(raw) || Math.Abs(raw - Math.Round(raw)) > 1e-9d)
        {
            throw new InvalidDataException($"{context}: '{name}' must be an integer.");
        }

        return Convert.ToInt32(Math.Round(raw), CultureInfo.InvariantCulture);
    }

    private static long ReadLong(JObject obj, string name, long fallback)
    {
        JToken? token = obj[name];
        if (token is null || token.Type == JTokenType.Null)
        {
            return fallback;
        }

        return token.Type == JTokenType.Integer ? token.Value<long>() : fallback;
    }

    private static double RequireFiniteDouble(JObject obj, string name, string context)
    {
        JToken? token = obj[name];
        if (token is null || (token.Type != JTokenType.Float && token.Type != JTokenType.Integer))
        {
            throw new InvalidDataException($"{context}: missing required number '{name}'.");
        }

        return RequireFiniteNumber(token, $"{context}.{name}");
    }

    private static double ReadFiniteDouble(JObject obj, string name, double fallback, string context)
    {
        JToken? token = obj[name];
        if (token is null || token.Type == JTokenType.Null)
        {
            return fallback;
        }

        return RequireFiniteNumber(token, $"{context}.{name}");
    }

    private static double? ReadOptionalFiniteDouble(JObject obj, string name, string context)
    {
        JToken? token = obj[name];
        if (token is null || token.Type == JTokenType.Null)
        {
            return null;
        }

        return RequireFiniteNumber(token, $"{context}.{name}");
    }

    private static double RequireFiniteNumber(JToken token, string context)
    {
        if (token.Type != JTokenType.Float && token.Type != JTokenType.Integer)
        {
            throw new InvalidDataException($"{context}: expected finite number.");
        }

        double value = token.Value<double>();
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new InvalidDataException($"{context}: value must be finite.");
        }

        return value;
    }
}
