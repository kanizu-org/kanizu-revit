using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitGeoSuite.FloorPlanExport.Core.VerticalImport;

/// <summary>WGS84 geodetic anchor for local ENU coordinates in <c>kanizu.vertical-circulation</c> v1.</summary>
public sealed class VerticalCirculationOrigin
{
    public VerticalCirculationOrigin(double lon, double lat, double heightMeters)
    {
        Lon = lon;
        Lat = lat;
        HeightMeters = heightMeters;
    }

    public double Lon { get; }

    public double Lat { get; }

    public double HeightMeters { get; }
}

/// <summary>One level entry in <c>kanizu.vertical-circulation</c> v1.</summary>
public sealed class VerticalCirculationLevel
{
    public VerticalCirculationLevel(
        string levelId,
        string buildingKey,
        long ordinal,
        string name,
        double zMeters,
        double tpMeters,
        string heightBasis)
    {
        LevelId = levelId ?? throw new ArgumentNullException(nameof(levelId));
        BuildingKey = buildingKey ?? string.Empty;
        Ordinal = ordinal;
        Name = name ?? string.Empty;
        ZMeters = zMeters;
        TpMeters = tpMeters;
        HeightBasis = heightBasis ?? string.Empty;
    }

    public string LevelId { get; }

    public string BuildingKey { get; }

    public long Ordinal { get; }

    public string Name { get; }

    public double ZMeters { get; }

    public double TpMeters { get; }

    public string HeightBasis { get; }
}

/// <summary>2D pair in ENU metres or WGS84 degrees (<c>[x, y]</c> or <c>[lon, lat]</c>).</summary>
public readonly struct Vec2D
{
    public Vec2D(double x, double y)
    {
        X = x;
        Y = y;
    }

    public double X { get; }

    public double Y { get; }

    public double Length => Math.Sqrt((X * X) + (Y * Y));

    public Vec2D Normalized()
    {
        double len = Length;
        return len > 1e-12 ? new Vec2D(X / len, Y / len) : new Vec2D(1.0, 0.0);
    }

    public static Vec2D operator +(Vec2D a, Vec2D b) => new(a.X + b.X, a.Y + b.Y);

    public static Vec2D operator -(Vec2D a, Vec2D b) => new(a.X - b.X, a.Y - b.Y);

    public static Vec2D operator *(Vec2D a, double s) => new(a.X * s, a.Y * s);

    public static Vec2D operator *(double s, Vec2D a) => new(a.X * s, a.Y * s);

    public static double Dot(Vec2D a, Vec2D b) => (a.X * b.X) + (a.Y * b.Y);

    public static double Cross(Vec2D a, Vec2D b) => (a.X * b.Y) - (a.Y * b.X);
}

/// <summary>Oriented bounding box in local ENU metres plus WGS84 center.</summary>
public sealed class VerticalCirculationObb
{
    public VerticalCirculationObb(
        Vec2D centerXy,
        Vec2D? centerWgs84,
        Vec2D uAxis,
        Vec2D vAxis,
        double halfLenMeters,
        double halfWidthMeters)
    {
        CenterXy = centerXy;
        CenterWgs84 = centerWgs84;
        UAxis = uAxis;
        VAxis = vAxis;
        HalfLenMeters = halfLenMeters;
        HalfWidthMeters = halfWidthMeters;
    }

    public Vec2D CenterXy { get; }

    public Vec2D? CenterWgs84 { get; }

    /// <summary>Unit climb direction in ENU (<c>-half_len_m</c> lower entry to <c>+half_len_m</c> upper exit).</summary>
    public Vec2D UAxis { get; }

    /// <summary>Orthonormal left vector <c>[-u_y, u_x]</c>.</summary>
    public Vec2D VAxis { get; }

    public double HalfLenMeters { get; }

    public double HalfWidthMeters { get; }

    public double TotalLengthMeters => HalfLenMeters * 2.0;

    public double TotalWidthMeters => HalfWidthMeters * 2.0;

    /// <summary>Point <c>center + s * u + t * v</c> in ENU metres.</summary>
    public Vec2D PointAt(double sMeters, double tMeters) =>
        CenterXy + (sMeters * UAxis) + (tMeters * VAxis);
}

/// <summary>L-shaped stair specification (present when <c>shape == "l_shaped"</c>).</summary>
public sealed class VerticalCirculationLSpec
{
    public VerticalCirculationLSpec(
        Vec2D cornerCenter,
        Vec2D? cornerCenterWgs84,
        Vec2D u1,
        double len1Meters,
        double w1Meters,
        Vec2D u2,
        double len2Meters,
        double w2Meters)
    {
        CornerCenter = cornerCenter;
        CornerCenterWgs84 = cornerCenterWgs84;
        U1 = u1;
        Len1Meters = len1Meters;
        W1Meters = w1Meters;
        U2 = u2;
        Len2Meters = len2Meters;
        W2Meters = w2Meters;
    }

    public Vec2D CornerCenter { get; }

    public Vec2D? CornerCenterWgs84 { get; }

    public Vec2D U1 { get; }

    public double Len1Meters { get; }

    public double W1Meters { get; }

    public Vec2D U2 { get; }

    public double Len2Meters { get; }

    public double W2Meters { get; }
}

/// <summary>U-turn stair specification (present when <c>shape == "u_turn"</c>).</summary>
public sealed class VerticalCirculationUSpec
{
    public VerticalCirculationUSpec(
        VerticalCirculationObb obb,
        double sLandingStartMeters,
        double tSlotLoMeters,
        double tSlotHiMeters)
    {
        Obb = obb ?? throw new ArgumentNullException(nameof(obb));
        SLandingStartMeters = sLandingStartMeters;
        TSlotLoMeters = tSlotLoMeters;
        TSlotHiMeters = tSlotHiMeters;
    }

    public VerticalCirculationObb Obb { get; }

    public double SLandingStartMeters { get; }

    public double TSlotLoMeters { get; }

    public double TSlotHiMeters { get; }
}

public enum VerticalFlightRecipe
{
    Stairs = 0,
    Escalator = 1,
    MovingWalkway = 2,
}

public enum VerticalFlightShape
{
    Straight = 0,
    LShaped = 1,
    UTurn = 2,
    Irregular = 3,
}

public enum VerticalTravelDirection
{
    Unknown = 0,
    Up = 1,
    Down = 2,
    Bidirectional = 3,
}

/// <summary>One solved flight (stair, escalator, or moving walkway) from Kanizu.</summary>
public sealed class VerticalCirculationFlight
{
    public VerticalCirculationFlight(
        string id,
        string buildingKey,
        string name,
        VerticalFlightRecipe recipe,
        VerticalFlightShape shape,
        string lowerLevelId,
        string? upperLevelId,
        double z0Meters,
        double z1Meters,
        VerticalCirculationObb obb,
        VerticalCirculationLSpec? lSpec,
        VerticalCirculationUSpec? uSpec,
        IReadOnlyList<Vec2D> outlineRingXy,
        IReadOnlyList<Vec2D> outlineRingWgs84,
        VerticalTravelDirection direction,
        double upperBridgeSMeters,
        bool topDownStub,
        IReadOnlyList<string> sourceUnitIds,
        IReadOnlyList<string> sourceRevitKeys,
        string orientationSource,
        bool complex)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        BuildingKey = buildingKey ?? string.Empty;
        Name = name ?? string.Empty;
        Recipe = recipe;
        Shape = shape;
        LowerLevelId = lowerLevelId ?? throw new ArgumentNullException(nameof(lowerLevelId));
        UpperLevelId = string.IsNullOrWhiteSpace(upperLevelId) ? null : upperLevelId;
        Z0Meters = z0Meters;
        Z1Meters = z1Meters;
        Obb = obb ?? throw new ArgumentNullException(nameof(obb));
        LSpec = lSpec;
        USpec = uSpec;
        OutlineRingXy = outlineRingXy ?? Array.Empty<Vec2D>();
        OutlineRingWgs84 = outlineRingWgs84 ?? Array.Empty<Vec2D>();
        Direction = direction;
        UpperBridgeSMeters = upperBridgeSMeters;
        TopDownStub = topDownStub;
        SourceUnitIds = sourceUnitIds ?? Array.Empty<string>();
        SourceRevitKeys = sourceRevitKeys ?? Array.Empty<string>();
        OrientationSource = orientationSource ?? string.Empty;
        Complex = complex;
    }

    public string Id { get; }

    public string BuildingKey { get; }

    public string Name { get; }

    public VerticalFlightRecipe Recipe { get; }

    public VerticalFlightShape Shape { get; }

    public string LowerLevelId { get; }

    public string? UpperLevelId { get; }

    public double Z0Meters { get; }

    public double Z1Meters { get; }

    public VerticalCirculationObb Obb { get; }

    public VerticalCirculationLSpec? LSpec { get; }

    public VerticalCirculationUSpec? USpec { get; }

    public IReadOnlyList<Vec2D> OutlineRingXy { get; }

    public IReadOnlyList<Vec2D> OutlineRingWgs84 { get; }

    public VerticalTravelDirection Direction { get; }

    public double UpperBridgeSMeters { get; }

    public bool TopDownStub { get; }

    public IReadOnlyList<string> SourceUnitIds { get; }

    public IReadOnlyList<string> SourceRevitKeys { get; }

    public string OrientationSource { get; }

    public bool Complex { get; }
}

/// <summary>Per-stop landing door facing vector for an elevator shaft.</summary>
public sealed class VerticalCirculationStopDoor
{
    public VerticalCirculationStopDoor(string levelId, Vec2D doorFacingXy)
    {
        LevelId = levelId ?? throw new ArgumentNullException(nameof(levelId));
        DoorFacingXy = doorFacingXy;
    }

    public string LevelId { get; }

    public Vec2D DoorFacingXy { get; }
}

/// <summary>One elevator shaft spanning two or more stops (or a single-stop stub).</summary>
public sealed class VerticalCirculationShaft
{
    public VerticalCirculationShaft(
        string id,
        string buildingKey,
        string name,
        IReadOnlyList<string> stopLevelIds,
        double minZMeters,
        double maxZMeters,
        VerticalCirculationObb obb,
        IReadOnlyList<Vec2D> outlineRingXy,
        IReadOnlyList<Vec2D> outlineRingWgs84,
        Vec2D? doorFacingXy,
        IReadOnlyList<VerticalCirculationStopDoor> stopDoors,
        IReadOnlyList<string> sourceUnitIds,
        IReadOnlyList<string> sourceRevitKeys)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        BuildingKey = buildingKey ?? string.Empty;
        Name = name ?? string.Empty;
        StopLevelIds = stopLevelIds ?? Array.Empty<string>();
        MinZMeters = minZMeters;
        MaxZMeters = maxZMeters;
        Obb = obb ?? throw new ArgumentNullException(nameof(obb));
        OutlineRingXy = outlineRingXy ?? Array.Empty<Vec2D>();
        OutlineRingWgs84 = outlineRingWgs84 ?? Array.Empty<Vec2D>();
        DoorFacingXy = doorFacingXy;
        StopDoors = stopDoors ?? Array.Empty<VerticalCirculationStopDoor>();
        SourceUnitIds = sourceUnitIds ?? Array.Empty<string>();
        SourceRevitKeys = sourceRevitKeys ?? Array.Empty<string>();
    }

    public string Id { get; }

    public string BuildingKey { get; }

    public string Name { get; }

    public IReadOnlyList<string> StopLevelIds { get; }

    public double MinZMeters { get; }

    public double MaxZMeters { get; }

    public VerticalCirculationObb Obb { get; }

    public IReadOnlyList<Vec2D> OutlineRingXy { get; }

    public IReadOnlyList<Vec2D> OutlineRingWgs84 { get; }

    public Vec2D? DoorFacingXy { get; }

    public IReadOnlyList<VerticalCirculationStopDoor> StopDoors { get; }

    public IReadOnlyList<string> SourceUnitIds { get; }

    public IReadOnlyList<string> SourceRevitKeys { get; }
}

/// <summary>One stairwell or shaft slab opening cutout on a target level.</summary>
public sealed class VerticalCirculationVoid
{
    public VerticalCirculationVoid(
        string id,
        string buildingKey,
        string levelId,
        IReadOnlyList<Vec2D> ringXy,
        IReadOnlyList<Vec2D> ringWgs84,
        double areaSquareMeters,
        string reason,
        string sourceUnitId,
        string? sourceFlightId,
        string? sourceShaftId)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        BuildingKey = buildingKey ?? string.Empty;
        LevelId = levelId ?? throw new ArgumentNullException(nameof(levelId));
        RingXy = ringXy ?? Array.Empty<Vec2D>();
        RingWgs84 = ringWgs84 ?? Array.Empty<Vec2D>();
        AreaSquareMeters = areaSquareMeters;
        Reason = reason ?? string.Empty;
        SourceUnitId = sourceUnitId ?? string.Empty;
        SourceFlightId = string.IsNullOrWhiteSpace(sourceFlightId) ? null : sourceFlightId;
        SourceShaftId = string.IsNullOrWhiteSpace(sourceShaftId) ? null : sourceShaftId;
    }

    public string Id { get; }

    public string BuildingKey { get; }

    public string LevelId { get; }

    public IReadOnlyList<Vec2D> RingXy { get; }

    public IReadOnlyList<Vec2D> RingWgs84 { get; }

    public double AreaSquareMeters { get; }

    public string Reason { get; }

    public string SourceUnitId { get; }

    public string? SourceFlightId { get; }

    public string? SourceShaftId { get; }
}

/// <summary>Parsed <c>kanizu.vertical-circulation</c> v1 handover document.</summary>
public sealed class VerticalCirculationDocument
{
    public const string ExpectedSchema = "kanizu.vertical-circulation";
    public const int SupportedSchemaVersion = 1;

    public VerticalCirculationDocument(
        string schema,
        int schemaVersion,
        string stationName,
        string crs,
        string localFrame,
        VerticalCirculationOrigin originWgs84,
        double originTpMeters,
        IReadOnlyList<VerticalCirculationLevel> levels,
        IReadOnlyList<VerticalCirculationFlight> flights,
        IReadOnlyList<VerticalCirculationShaft> shafts,
        IReadOnlyList<VerticalCirculationVoid> voidedOpenings)
    {
        Schema = schema ?? throw new ArgumentNullException(nameof(schema));
        SchemaVersion = schemaVersion;
        StationName = stationName ?? string.Empty;
        Crs = crs ?? string.Empty;
        LocalFrame = localFrame ?? string.Empty;
        OriginWgs84 = originWgs84 ?? throw new ArgumentNullException(nameof(originWgs84));
        OriginTpMeters = originTpMeters;
        Levels = levels ?? Array.Empty<VerticalCirculationLevel>();
        Flights = flights ?? Array.Empty<VerticalCirculationFlight>();
        Shafts = shafts ?? Array.Empty<VerticalCirculationShaft>();
        VoidedOpenings = voidedOpenings ?? Array.Empty<VerticalCirculationVoid>();
    }

    public string Schema { get; }

    public int SchemaVersion { get; }

    public string StationName { get; }

    public string Crs { get; }

    public string LocalFrame { get; }

    public VerticalCirculationOrigin OriginWgs84 { get; }

    public double OriginTpMeters { get; }

    public IReadOnlyList<VerticalCirculationLevel> Levels { get; }

    public IReadOnlyList<VerticalCirculationFlight> Flights { get; }

    public IReadOnlyList<VerticalCirculationShaft> Shafts { get; }

    public IReadOnlyList<VerticalCirculationVoid> VoidedOpenings { get; }
}

/// <summary>Strict parser and validator for Kanizu's <c>vertical_circulation.json</c> (<c>kanizu.vertical-circulation</c> v1).</summary>
public static class VerticalCirculationParser
{
    public static VerticalCirculationDocument Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Vertical circulation file path is required.", nameof(path));
        }

        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Vertical circulation file '{path}' was not found.", path);
        }

        string json = File.ReadAllText(path, Encoding.UTF8);
        return ParseJson(json, path);
    }

    public static VerticalCirculationDocument ParseJson(string json, string? sourceLabel = null)
    {
        string label = string.IsNullOrWhiteSpace(sourceLabel) ? "vertical_circulation.json" : sourceLabel!;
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
        if (!string.Equals(schema, VerticalCirculationDocument.ExpectedSchema, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"{label}: expected schema '{VerticalCirculationDocument.ExpectedSchema}', found '{schema}'.");
        }

        int schemaVersion = RequireInt(root, "schema_version", label);
        if (schemaVersion != VerticalCirculationDocument.SupportedSchemaVersion)
        {
            throw new InvalidDataException(
                $"{label}: unsupported schema_version {schemaVersion}; supported version is {VerticalCirculationDocument.SupportedSchemaVersion}.");
        }

        string stationName = ReadString(root, "station_name");
        string crs = ReadString(root, "crs", "EPSG:4326");
        string localFrame = ReadString(root, "local_frame", "enu_meters");

        JObject originObj = RequireObject(root, "origin_wgs84", label);
        VerticalCirculationOrigin origin = new(
            RequireFiniteDouble(originObj, "lon", $"{label}.origin_wgs84"),
            RequireFiniteDouble(originObj, "lat", $"{label}.origin_wgs84"),
            ReadFiniteDouble(originObj, "height_m", 0.0, $"{label}.origin_wgs84"));

        double originTpMeters = ReadFiniteDouble(root, "origin_tp_m", 0.0, label);

        List<VerticalCirculationLevel> levels = new();
        foreach (JToken token in ReadArray(root, "levels", label))
        {
            JObject obj = AsObject(token, $"{label}.levels[]");
            levels.Add(new VerticalCirculationLevel(
                RequireString(obj, "level_id", $"{label}.levels[]"),
                ReadString(obj, "building_key"),
                ReadLong(obj, "ordinal", 0L),
                ReadString(obj, "name"),
                RequireFiniteDouble(obj, "z_m", $"{label}.levels[]"),
                ReadFiniteDouble(obj, "tp_m", originTpMeters + ReadFiniteDouble(obj, "z_m", 0.0, $"{label}.levels[]"), $"{label}.levels[]"),
                ReadString(obj, "height_basis", "set")));
        }

        // F10: Enforce canonical ID uniqueness across ALL element kinds (flights, shafts, voided_openings)
        // because VerticalImportLinkFile indexes all imported elements in a single CanonicalId dictionary.
        Dictionary<string, string> allCanonicalIds = new(StringComparer.Ordinal);

        List<VerticalCirculationFlight> flights = new();
        foreach (JToken token in ReadArray(root, "flights", label))
        {
            VerticalCirculationFlight flight = ParseFlight(AsObject(token, $"{label}.flights[]"), label);
            RejectReservedCanonicalId(flight.Id, $"{label}.flights[]");
            if (allCanonicalIds.TryGetValue(flight.Id, out string? existingKind))
            {
                throw new InvalidDataException(
                    string.Equals(existingKind, "flight", StringComparison.Ordinal)
                        ? $"{label}.flights[]: duplicate flight id '{flight.Id}'."
                        : $"{label}.flights[]: duplicate canonical id '{flight.Id}' (already used by {existingKind}).");
            }

            allCanonicalIds[flight.Id] = "flight";
            flights.Add(flight);
        }

        List<VerticalCirculationShaft> shafts = new();
        foreach (JToken token in ReadArray(root, "shafts", label))
        {
            VerticalCirculationShaft shaft = ParseShaft(AsObject(token, $"{label}.shafts[]"), label);
            RejectReservedCanonicalId(shaft.Id, $"{label}.shafts[]");
            if (allCanonicalIds.TryGetValue(shaft.Id, out string? existingKind))
            {
                throw new InvalidDataException(
                    string.Equals(existingKind, "shaft", StringComparison.Ordinal)
                        ? $"{label}.shafts[]: duplicate shaft id '{shaft.Id}'."
                        : $"{label}.shafts[]: duplicate canonical id '{shaft.Id}' (already used by {existingKind}).");
            }

            allCanonicalIds[shaft.Id] = "shaft";
            shafts.Add(shaft);
        }

        List<VerticalCirculationVoid> voids = new();
        foreach (JToken token in ReadArray(root, "voided_openings", label))
        {
            VerticalCirculationVoid voidOpening = ParseVoid(AsObject(token, $"{label}.voided_openings[]"), label);
            RejectReservedCanonicalId(voidOpening.Id, $"{label}.voided_openings[]");
            if (allCanonicalIds.TryGetValue(voidOpening.Id, out string? existingKind))
            {
                throw new InvalidDataException(
                    string.Equals(existingKind, "voided_opening", StringComparison.Ordinal)
                        ? $"{label}.voided_openings[]: duplicate voided_opening id '{voidOpening.Id}'."
                        : $"{label}.voided_openings[]: duplicate canonical id '{voidOpening.Id}' (already used by {existingKind}).");
            }

            allCanonicalIds[voidOpening.Id] = "voided_opening";
            voids.Add(voidOpening);
        }

        return new VerticalCirculationDocument(
            schema,
            schemaVersion,
            stationName,
            crs,
            localFrame,
            origin,
            originTpMeters,
            Array.AsReadOnly(levels.ToArray()),
            Array.AsReadOnly(flights.ToArray()),
            Array.AsReadOnly(shafts.ToArray()),
            Array.AsReadOnly(voids.ToArray()));
    }

    /// <summary>
    /// F10: Source canonical IDs must never contain <see cref="VerticalImportLinkFile.VoidAdditionalHostSeparator"/>,
    /// which is reserved for generated secondary host-opening linkage keys (<c>&lt;voidId&gt;::host:&lt;floorId&gt;</c>).
    /// Without this, a source void named <c>v::host:501</c> collides with the key generated for void <c>v</c>.
    /// </summary>
    private static void RejectReservedCanonicalId(string id, string context)
    {
        if (id.IndexOf(VerticalImportLinkFile.VoidAdditionalHostSeparator, StringComparison.Ordinal) >= 0)
        {
            throw new InvalidDataException(
                $"{context}: canonical id '{id}' contains the reserved separator '{VerticalImportLinkFile.VoidAdditionalHostSeparator}', which is reserved for generated secondary host-opening linkage keys.");
        }
    }

    private static VerticalCirculationFlight ParseFlight(JObject obj, string label)
    {
        string id = RequireString(obj, "id", $"{label}.flights[]");
        string context = $"{label}.flights['{id}']";
        VerticalFlightRecipe recipe = ParseRecipe(RequireString(obj, "recipe", context), context);
        VerticalFlightShape shape = ParseShape(RequireString(obj, "shape", context), context);
        string lowerLevelId = RequireString(obj, "lower_level_id", context);
        string? upperLevelId = ReadOptionalString(obj, "upper_level_id");
        double z0 = RequireFiniteDouble(obj, "z0_m", context);
        double z1 = RequireFiniteDouble(obj, "z1_m", context);
        VerticalCirculationObb obb = ParseObb(RequireObject(obj, "obb", context), $"{context}.obb");

        VerticalCirculationLSpec? lSpec = obj["l_spec"] is JObject lObj
            ? ParseLSpec(lObj, $"{context}.l_spec")
            : null;
        VerticalCirculationUSpec? uSpec = obj["u_spec"] is JObject uObj
            ? ParseUSpec(uObj, $"{context}.u_spec")
            : null;

        IReadOnlyList<Vec2D> ringXy = ParseRing(obj["outline_ring_xy"], $"{context}.outline_ring_xy");
        IReadOnlyList<Vec2D> ringWgs84 = ParseRing(obj["outline_ring_wgs84"], $"{context}.outline_ring_wgs84");
        VerticalTravelDirection direction = ParseDirection(ReadString(obj, "direction", "unknown"), context);

        return new VerticalCirculationFlight(
            id,
            ReadString(obj, "building_key"),
            ReadString(obj, "name"),
            recipe,
            shape,
            lowerLevelId,
            upperLevelId,
            z0,
            z1,
            obb,
            lSpec,
            uSpec,
            ringXy,
            ringWgs84,
            direction,
            ReadFiniteDouble(obj, "upper_bridge_s_m", 0.0, context),
            ReadBool(obj, "top_down_stub", false),
            ReadStringList(obj, "source_unit_ids"),
            ReadStringList(obj, "source_revit_keys"),
            ReadString(obj, "orientation_source", "unresolved"),
            ReadBool(obj, "complex", false));
    }

    private static VerticalCirculationShaft ParseShaft(JObject obj, string label)
    {
        string id = RequireString(obj, "id", $"{label}.shafts[]");
        string context = $"{label}.shafts['{id}']";
        VerticalCirculationObb obb = ParseObb(RequireObject(obj, "obb", context), $"{context}.obb");
        Vec2D? doorFacing = obj["door_facing_xy"] is JArray dfArr
            ? ParseVec2(dfArr, $"{context}.door_facing_xy")
            : (Vec2D?)null;

        List<VerticalCirculationStopDoor> stopDoors = new();
        if (obj["stop_doors"] is JArray stopDoorArr)
        {
            foreach (JToken token in stopDoorArr)
            {
                JObject sdObj = AsObject(token, $"{context}.stop_doors[]");
                stopDoors.Add(new VerticalCirculationStopDoor(
                    RequireString(sdObj, "level_id", $"{context}.stop_doors[]"),
                    ParseVec2(RequireArray(sdObj, "door_facing_xy", $"{context}.stop_doors[]"), $"{context}.stop_doors[].door_facing_xy")));
            }
        }

        return new VerticalCirculationShaft(
            id,
            ReadString(obj, "building_key"),
            ReadString(obj, "name"),
            ReadStringList(obj, "stop_level_ids"),
            RequireFiniteDouble(obj, "min_z_m", context),
            RequireFiniteDouble(obj, "max_z_m", context),
            obb,
            ParseRing(obj["outline_ring_xy"], $"{context}.outline_ring_xy"),
            ParseRing(obj["outline_ring_wgs84"], $"{context}.outline_ring_wgs84"),
            doorFacing,
            Array.AsReadOnly(stopDoors.ToArray()),
            ReadStringList(obj, "source_unit_ids"),
            ReadStringList(obj, "source_revit_keys"));
    }

    private static VerticalCirculationVoid ParseVoid(JObject obj, string label)
    {
        string id = RequireString(obj, "id", $"{label}.voided_openings[]");
        string context = $"{label}.voided_openings['{id}']";
        return new VerticalCirculationVoid(
            id,
            ReadString(obj, "building_key"),
            RequireString(obj, "level_id", context),
            ParseRing(obj["ring_xy"], $"{context}.ring_xy"),
            ParseRing(obj["ring_wgs84"], $"{context}.ring_wgs84"),
            ReadFiniteDouble(obj, "area_m2", 0.0, context),
            ReadString(obj, "reason", "flight_upper"),
            ReadString(obj, "source_unit_id"),
            ReadOptionalString(obj, "source_flight_id"),
            ReadOptionalString(obj, "source_shaft_id"));
    }

    private static VerticalCirculationObb ParseObb(JObject obj, string context)
    {
        Vec2D centerXy = ParseVec2(RequireArray(obj, "center_xy", context), $"{context}.center_xy");
        Vec2D? centerWgs84 = obj["center_wgs84"] is JArray cwArr
            ? ParseVec2(cwArr, $"{context}.center_wgs84")
            : (Vec2D?)null;
        Vec2D uAxis = ParseVec2(RequireArray(obj, "u_axis", context), $"{context}.u_axis").Normalized();
        Vec2D vAxis = obj["v_axis"] is JArray vArr
            ? ParseVec2(vArr, $"{context}.v_axis").Normalized()
            : new Vec2D(-uAxis.Y, uAxis.X);
        double halfLen = RequireFiniteDouble(obj, "half_len_m", context);
        double halfWidth = RequireFiniteDouble(obj, "half_width_m", context);
        if (halfLen < 0.0 || halfWidth < 0.0)
        {
            throw new InvalidDataException($"{context}: half_len_m and half_width_m must be non-negative.");
        }

        return new VerticalCirculationObb(centerXy, centerWgs84, uAxis, vAxis, halfLen, halfWidth);
    }

    private static VerticalCirculationLSpec ParseLSpec(JObject obj, string context)
    {
        Vec2D cornerCenter = ParseVec2(RequireArray(obj, "corner_center", context), $"{context}.corner_center");
        Vec2D? cornerCenterWgs84 = obj["corner_center_wgs84"] is JArray cwArr
            ? ParseVec2(cwArr, $"{context}.corner_center_wgs84")
            : (Vec2D?)null;
        Vec2D u1 = ParseVec2(RequireArray(obj, "u1", context), $"{context}.u1").Normalized();
        double len1 = RequireFiniteDouble(obj, "len1_m", context);
        double w1 = RequireFiniteDouble(obj, "w1_m", context);
        Vec2D u2 = ParseVec2(RequireArray(obj, "u2", context), $"{context}.u2").Normalized();
        double len2 = RequireFiniteDouble(obj, "len2_m", context);
        double w2 = RequireFiniteDouble(obj, "w2_m", context);

        return new VerticalCirculationLSpec(cornerCenter, cornerCenterWgs84, u1, len1, w1, u2, len2, w2);
    }

    private static VerticalCirculationUSpec ParseUSpec(JObject obj, string context)
    {
        VerticalCirculationObb obb = ParseObb(RequireObject(obj, "obb", context), $"{context}.obb");
        double sLandingStart = RequireFiniteDouble(obj, "s_landing_start_m", context);
        double tSlotLo = RequireFiniteDouble(obj, "t_slot_lo_m", context);
        double tSlotHi = RequireFiniteDouble(obj, "t_slot_hi_m", context);
        return new VerticalCirculationUSpec(obb, sLandingStart, tSlotLo, tSlotHi);
    }

    private static VerticalFlightRecipe ParseRecipe(string value, string context)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "stairs":
                return VerticalFlightRecipe.Stairs;
            case "escalator":
                return VerticalFlightRecipe.Escalator;
            case "movingwalkway":
            case "moving_walkway":
                return VerticalFlightRecipe.MovingWalkway;
            default:
                throw new InvalidDataException($"{context}: unrecognized recipe '{value}'.");
        }
    }

    private static VerticalFlightShape ParseShape(string value, string context)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "straight":
                return VerticalFlightShape.Straight;
            case "l_shaped":
                return VerticalFlightShape.LShaped;
            case "u_turn":
                return VerticalFlightShape.UTurn;
            case "irregular":
                return VerticalFlightShape.Irregular;
            default:
                throw new InvalidDataException($"{context}: unrecognized shape '{value}'.");
        }
    }

    private static VerticalTravelDirection ParseDirection(string value, string context)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "up":
                return VerticalTravelDirection.Up;
            case "down":
                return VerticalTravelDirection.Down;
            case "bidirectional":
            case "both":
                return VerticalTravelDirection.Bidirectional;
            case "unknown":
            case "":
                return VerticalTravelDirection.Unknown;
            default:
                throw new InvalidDataException($"{context}: unrecognized direction '{value}'.");
        }
    }

    private static IReadOnlyList<Vec2D> ParseRing(JToken? token, string context)
    {
        if (token is null || token.Type == JTokenType.Null)
        {
            return Array.Empty<Vec2D>();
        }

        if (token is not JArray arr)
        {
            throw new InvalidDataException($"{context}: expected coordinate array.");
        }

        List<Vec2D> points = new(arr.Count);
        for (int i = 0; i < arr.Count; i++)
        {
            if (arr[i] is not JArray pair)
            {
                throw new InvalidDataException($"{context}[{i}]: expected [x, y] pair.");
            }

            points.Add(ParseVec2(pair, $"{context}[{i}]"));
        }

        return Array.AsReadOnly(points.ToArray());
    }

    private static Vec2D ParseVec2(JArray arr, string context)
    {
        if (arr.Count < 2)
        {
            throw new InvalidDataException($"{context}: expected 2 coordinates, found {arr.Count}.");
        }

        double x = ParseFiniteNumber(arr[0], $"{context}[0]");
        double y = ParseFiniteNumber(arr[1], $"{context}[1]");
        return new Vec2D(x, y);
    }

    private static double ParseFiniteNumber(JToken token, string context)
    {
        if (token.Type != JTokenType.Float && token.Type != JTokenType.Integer)
        {
            throw new InvalidDataException($"{context}: expected numeric value.");
        }

        double val = token.Value<double>();
        if (double.IsNaN(val) || double.IsInfinity(val))
        {
            throw new InvalidDataException($"{context}: coordinate value must be finite.");
        }

        return val;
    }

    private static JObject AsObject(JToken token, string context) =>
        token as JObject ?? throw new InvalidDataException($"{context}: expected JSON object.");

    private static JObject RequireObject(JObject obj, string property, string context) =>
        obj[property] as JObject ?? throw new InvalidDataException($"{context}: missing required object '{property}'.");

    private static JArray RequireArray(JObject obj, string property, string context) =>
        obj[property] as JArray ?? throw new InvalidDataException($"{context}: missing required array '{property}'.");

    private static IEnumerable<JToken> ReadArray(JObject obj, string property, string context)
    {
        JToken? token = obj[property];
        if (token is null || token.Type == JTokenType.Null)
        {
            return Array.Empty<JToken>();
        }

        if (token is not JArray arr)
        {
            throw new InvalidDataException($"{context}: '{property}' must be an array.");
        }

        return arr;
    }

    private static string RequireString(JObject obj, string property, string context)
    {
        string? value = ReadOptionalString(obj, property);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidDataException($"{context}: missing required string '{property}'.");
        }

        return value!;
    }

    private static string ReadString(JObject obj, string property, string defaultValue = "") =>
        ReadOptionalString(obj, property) ?? defaultValue;

    private static string? ReadOptionalString(JObject obj, string property)
    {
        JToken? token = obj[property];
        if (token is null || token.Type == JTokenType.Null)
        {
            return null;
        }

        return token.Type == JTokenType.String ? token.Value<string>() : token.ToString();
    }

    private static IReadOnlyList<string> ReadStringList(JObject obj, string property)
    {
        if (obj[property] is not JArray arr)
        {
            return Array.Empty<string>();
        }

        List<string> items = new(arr.Count);
        foreach (JToken token in arr)
        {
            if (token.Type == JTokenType.Null)
            {
                continue;
            }

            string? text = token.Type == JTokenType.String ? token.Value<string>() : token.ToString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                items.Add(text!.Trim());
            }
        }

        return Array.AsReadOnly(items.ToArray());
    }

    private static int RequireInt(JObject obj, string property, string context)
    {
        JToken? token = obj[property];
        if (token is null || token.Type != JTokenType.Integer)
        {
            throw new InvalidDataException($"{context}: missing required integer '{property}'.");
        }

        return token.Value<int>();
    }

    private static long ReadLong(JObject obj, string property, long defaultValue)
    {
        JToken? token = obj[property];
        if (token is null || token.Type == JTokenType.Null)
        {
            return defaultValue;
        }

        return token.Type == JTokenType.Integer ? token.Value<long>() : defaultValue;
    }

    private static double RequireFiniteDouble(JObject obj, string property, string context)
    {
        JToken? token = obj[property];
        if (token is null || (token.Type != JTokenType.Float && token.Type != JTokenType.Integer))
        {
            throw new InvalidDataException($"{context}: missing required number '{property}'.");
        }

        return ParseFiniteNumber(token, $"{context}.{property}");
    }

    private static double ReadFiniteDouble(JObject obj, string property, double defaultValue, string context)
    {
        JToken? token = obj[property];
        if (token is null || token.Type == JTokenType.Null)
        {
            return defaultValue;
        }

        return ParseFiniteNumber(token, $"{context}.{property}");
    }

    private static bool ReadBool(JObject obj, string property, bool defaultValue)
    {
        JToken? token = obj[property];
        if (token is null || token.Type == JTokenType.Null)
        {
            return defaultValue;
        }

        return token.Type == JTokenType.Boolean ? token.Value<bool>() : defaultValue;
    }
}
