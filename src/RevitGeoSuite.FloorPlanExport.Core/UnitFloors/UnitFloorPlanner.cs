using System;
using System.Collections.Generic;
using System.Linq;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Union;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;
using Polygon = NetTopologySuite.Geometries.Polygon;

namespace RevitGeoSuite.FloorPlanExport.Core.UnitFloors;

/// <summary>A unit polygon from GIS, already in the project CRS (metres).</summary>
public sealed class UnitFloorSource
{
    public UnitFloorSource(string key, NtsGeometry? geometry, string? label = null)
    {
        Key = key ?? string.Empty;
        Geometry = geometry;
        Label = label;
    }

    /// <summary>The row's key in its file: the chosen key column, or the row's fid.</summary>
    public string Key { get; }

    public NtsGeometry? Geometry { get; }

    public string? Label { get; }
}

/// <summary>An existing Revit floor on the target level, its top outline in the project CRS (metres).</summary>
public sealed class HostFloorOutline
{
    public HostFloorOutline(string uniqueId, long elementId, long typeId, string typeName, NtsGeometry outline)
    {
        UniqueId = uniqueId ?? throw new ArgumentNullException(nameof(uniqueId));
        ElementId = elementId;
        TypeId = typeId;
        TypeName = typeName ?? string.Empty;
        Outline = outline ?? throw new ArgumentNullException(nameof(outline));
    }

    public string UniqueId { get; }

    public long ElementId { get; }

    public long TypeId { get; }

    public string TypeName { get; }

    public NtsGeometry Outline { get; }
}

public enum UnitFloorStatus
{
    /// <summary>A floor will be made with the type of the floor under it.</summary>
    Matched = 0,

    /// <summary>No existing floor lies under enough of the unit; it takes the fallback type.</summary>
    NoHost = 1,

    /// <summary>The row has no polygon (a point, a line or nothing): no floor.</summary>
    NotPolygon = 2,

    /// <summary>Another row has the same key: neither gets a floor, so the link stays one to one.</summary>
    DuplicateKey = 3,
}

public sealed class UnitFloorPlanOptions
{
    /// <summary>The share of a unit's area a floor must cover to give the unit its type.</summary>
    public double MinHostShare { get; set; } = 0.5;

    /// <summary>The share of a floor's area the planned units must cover before the floor counts as replaced.</summary>
    public double ReplaceCoverage { get; set; } = 0.95;

    /// <summary>Polygon parts smaller than this many square metres are dropped as slivers.</summary>
    public double MinPartArea { get; set; } = 0.05;
}

public sealed class PlannedUnitFloor
{
    public PlannedUnitFloor(UnitFloorSource unit, UnitFloorStatus status, IReadOnlyList<Polygon> polygons, HostFloorOutline? host, double hostShare)
    {
        Unit = unit;
        Status = status;
        Polygons = polygons;
        Host = host;
        HostShare = hostShare;
    }

    public UnitFloorSource Unit { get; }

    public UnitFloorStatus Status { get; }

    /// <summary>The unit's cleaned polygon parts. Empty when no floor will be made.</summary>
    public IReadOnlyList<Polygon> Polygons { get; }

    /// <summary>The floor whose type the unit takes, or null.</summary>
    public HostFloorOutline? Host { get; }

    /// <summary>The share of the unit's area that <see cref="Host"/> covers, 0 to 1.</summary>
    public double HostShare { get; }

    public bool WillCreate => Status == UnitFloorStatus.Matched || Status == UnitFloorStatus.NoHost;

    public double Area => Polygons.Sum(polygon => polygon.Area);
}

public sealed class HostFloorCoverage
{
    public HostFloorCoverage(HostFloorOutline host, int unitCount, double coveredShare, bool replaceable)
    {
        Host = host;
        UnitCount = unitCount;
        CoveredShare = coveredShare;
        Replaceable = replaceable;
    }

    public HostFloorOutline Host { get; }

    /// <summary>How many planned units take this floor's type.</summary>
    public int UnitCount { get; }

    /// <summary>The share of this floor's area covered by all units that will get a floor, 0 to 1.</summary>
    public double CoveredShare { get; }

    /// <summary>True when the new floors cover it well enough that deleting it loses nothing.</summary>
    public bool Replaceable { get; }
}

public sealed class UnitFloorRingPreparation
{
    public UnitFloorRingPreparation(
        IReadOnlyList<IReadOnlyList<(double X, double Y)>> rings,
        IReadOnlyList<Polygon> emittedPolygons,
        IReadOnlyList<Polygon> droppedPolygons)
    {
        Rings = rings ?? throw new ArgumentNullException(nameof(rings));
        EmittedPolygons = emittedPolygons ?? throw new ArgumentNullException(nameof(emittedPolygons));
        DroppedPolygons = droppedPolygons ?? throw new ArgumentNullException(nameof(droppedPolygons));
    }

    public IReadOnlyList<IReadOnlyList<(double X, double Y)>> Rings { get; }

    public IReadOnlyList<Polygon> EmittedPolygons { get; }

    public IReadOnlyList<Polygon> DroppedPolygons { get; }

    public bool IsComplete => EmittedPolygons.Count > 0 && DroppedPolygons.Count == 0;
}

public sealed class UnitFloorPlan
{
    public UnitFloorPlan(IReadOnlyList<PlannedUnitFloor> units, IReadOnlyList<HostFloorCoverage> hosts)
    {
        Units = units;
        Hosts = hosts;
    }

    public IReadOnlyList<PlannedUnitFloor> Units { get; }

    public IReadOnlyList<HostFloorCoverage> Hosts { get; }

    public int CreateCount => Units.Count(unit => unit.WillCreate);

    public int CountOf(UnitFloorStatus status) => Units.Count(unit => unit.Status == status);
}

/// <summary>
/// Plans one Revit floor per GIS unit polygon. Each unit takes the type of the existing floor that
/// covers most of it, so categories carried by floor type names (for example <c>j ラチ外店舗_床</c>, which is outside the gates, or <c>j ラチ内店舗_床</c>, which is inside) follow
/// the unit. Existing floors that the new ones cover almost completely are marked replaceable.
/// Pure geometry with no Revit dependency, so it is unit tested; coordinates are metres in the
/// project CRS on both sides.
/// </summary>
public static class UnitFloorPlanner
{
    public static UnitFloorPlan Plan(
        IReadOnlyList<UnitFloorSource> units,
        IReadOnlyList<HostFloorOutline> hosts,
        UnitFloorPlanOptions? options = null)
    {
        if (units is null)
        {
            throw new ArgumentNullException(nameof(units));
        }

        if (hosts is null)
        {
            throw new ArgumentNullException(nameof(hosts));
        }

        options ??= new UnitFloorPlanOptions();

        Dictionary<string, int> keyCounts = new(StringComparer.Ordinal);
        foreach (UnitFloorSource unit in units)
        {
            keyCounts[unit.Key] = keyCounts.TryGetValue(unit.Key, out int count) ? count + 1 : 1;
        }

        List<(HostFloorOutline Host, NtsGeometry Outline)> cleanHosts = hosts
            .Select(host => (host, Clean(host.Outline)))
            .ToList();

        List<PlannedUnitFloor> planned = new(units.Count);
        foreach (UnitFloorSource unit in units)
        {
            if (string.IsNullOrWhiteSpace(unit.Key) || keyCounts[unit.Key] > 1)
            {
                planned.Add(new PlannedUnitFloor(unit, UnitFloorStatus.DuplicateKey, Array.Empty<Polygon>(), null, 0));
                continue;
            }

            IReadOnlyList<Polygon> polygons = Polygons(unit.Geometry, options.MinPartArea);
            if (polygons.Count == 0)
            {
                planned.Add(new PlannedUnitFloor(unit, UnitFloorStatus.NotPolygon, polygons, null, 0));
                continue;
            }

            NtsGeometry shape = polygons.Count == 1
                ? polygons[0]
                : polygons[0].Factory.CreateMultiPolygon(polygons.ToArray());
            double area = shape.Area;
            HostFloorOutline? best = null;
            double bestShare = 0;
            foreach ((HostFloorOutline host, NtsGeometry outline) in cleanHosts)
            {
                if (!outline.EnvelopeInternal.Intersects(shape.EnvelopeInternal))
                {
                    continue;
                }

                double share = area > 0 ? SafeIntersectionArea(outline, shape) / area : 0;
                if (share > bestShare)
                {
                    bestShare = share;
                    best = host;
                }
            }

            planned.Add(bestShare >= options.MinHostShare
                ? new PlannedUnitFloor(unit, UnitFloorStatus.Matched, polygons, best, bestShare)
                : new PlannedUnitFloor(unit, UnitFloorStatus.NoHost, polygons, null, bestShare));
        }

        IReadOnlyList<HostFloorCoverage> coverage = EvaluateHosts(
            cleanHosts,
            planned.Where(unit => unit.WillCreate).ToList(),
            Array.Empty<PlannedUnitFloor>(),
            options);

        return new UnitFloorPlan(planned, coverage);
    }

    /// <summary>
    /// Converts every polygon part of <paramref name="unit"/> to Revit floor rings via
    /// <see cref="UnitFloorRings.FromPolygon"/>. Each part's emitted polygon is rebuilt from the
    /// rings the floor sketch will actually get, so coverage is measured on what Revit receives.
    /// A part is dropped when its shell collapses, when it loses a hole, or when the simplified
    /// rings no longer form a valid polygon; callers treat any dropped part as an incomplete unit
    /// (P0-3).
    /// </summary>
    public static UnitFloorRingPreparation PrepareCreationRings(
        PlannedUnitFloor unit,
        double minSegmentMetres = UnitFloorRings.DefaultMinSegmentMetres)
    {
        if (unit is null)
        {
            throw new ArgumentNullException(nameof(unit));
        }

        List<IReadOnlyList<(double X, double Y)>> allRings = new();
        List<Polygon> emittedPolygons = new();
        List<Polygon> droppedPolygons = new();

        foreach (Polygon polygon in unit.Polygons)
        {
            if (polygon is null || polygon.IsEmpty)
            {
                continue;
            }

            IReadOnlyList<IReadOnlyList<(double X, double Y)>> rings = UnitFloorRings.FromPolygon(polygon, minSegmentMetres);
            Polygon? emitted = rings.Count == 1 + polygon.NumInteriorRings ? EmittedPolygon(polygon.Factory, rings) : null;
            if (emitted is null)
            {
                droppedPolygons.Add(polygon);
                continue;
            }

            allRings.AddRange(rings);
            emittedPolygons.Add(emitted);
        }

        return new UnitFloorRingPreparation(allRings, emittedPolygons, droppedPolygons);
    }

    /// <summary>The polygon the sketch rings describe, or null when they do not form a valid one.</summary>
    private static Polygon? EmittedPolygon(GeometryFactory factory, IReadOnlyList<IReadOnlyList<(double X, double Y)>> rings)
    {
        LinearRing[] closed = rings
            .Select(ring => factory.CreateLinearRing(ring
                .Append(ring[0])
                .Select(point => new Coordinate(point.X, point.Y))
                .ToArray()))
            .ToArray();
        Polygon emitted = factory.CreatePolygon(closed[0], closed.Skip(1).ToArray());
        return emitted.IsValid ? emitted : null;
    }

    /// <summary>
    /// Computes host-floor deletion eligibility strictly from the geometric union of surviving
    /// ring-convertible polygon parts of actually created unit floors, and guarantees that any host
    /// floor with any failed or incomplete unit floor (either assigned to that host or overlapping
    /// its outline) is never eligible for deletion (P0-3).
    /// </summary>
    public static IReadOnlyList<HostFloorCoverage> EvaluateDeletionEligibility(
        UnitFloorPlan plan,
        IReadOnlyCollection<PlannedUnitFloor> createdUnits,
        IReadOnlyCollection<PlannedUnitFloor> failedUnits,
        UnitFloorPlanOptions? options = null)
    {
        if (plan is null)
        {
            throw new ArgumentNullException(nameof(plan));
        }

        if (createdUnits is null)
        {
            throw new ArgumentNullException(nameof(createdUnits));
        }

        if (failedUnits is null)
        {
            throw new ArgumentNullException(nameof(failedUnits));
        }

        return EvaluateHosts(
            plan.Hosts.Select(coverage => (coverage.Host, Clean(coverage.Host.Outline))).ToList(),
            createdUnits,
            failedUnits,
            options ?? new UnitFloorPlanOptions());
    }

    /// <summary>
    /// Host coverage from the emitted sketch polygons of <paramref name="createdUnits"/>. A host is
    /// never replaceable while a failed or incomplete unit lies on it.
    /// </summary>
    private static IReadOnlyList<HostFloorCoverage> EvaluateHosts(
        IReadOnlyList<(HostFloorOutline Host, NtsGeometry Outline)> hosts,
        IReadOnlyCollection<PlannedUnitFloor> createdUnits,
        IReadOnlyCollection<PlannedUnitFloor> failedUnits,
        UnitFloorPlanOptions options)
    {
        List<Polygon> createdPolygons = new();
        List<PlannedUnitFloor> incompleteCreatedUnits = new();
        foreach (PlannedUnitFloor unit in createdUnits)
        {
            if (unit is null)
            {
                continue;
            }

            UnitFloorRingPreparation ringPrep = PrepareCreationRings(unit);
            createdPolygons.AddRange(ringPrep.EmittedPolygons);
            if (!ringPrep.IsComplete)
            {
                incompleteCreatedUnits.Add(unit);
            }
        }

        List<HostFloorCoverage> evaluated = new(hosts.Count);
        foreach ((HostFloorOutline host, NtsGeometry outline) in hosts)
        {
            int createdUnitCount = createdUnits.Count(unit =>
                unit is not null && IsSameHost(unit.Host, host));

            bool hasFailedOrIncompleteUnit = failedUnits.Any(unit =>
                unit is not null && AffectsHost(unit, host, outline))
                || incompleteCreatedUnits.Any(unit =>
                    AffectsHost(unit, host, outline));

            double share = ComputeCoveredShare(outline, createdPolygons);
            bool replaceable = !hasFailedOrIncompleteUnit && share >= options.ReplaceCoverage;
            evaluated.Add(new HostFloorCoverage(host, createdUnitCount, share, replaceable));
        }

        return evaluated;
    }

    private static bool IsSameHost(HostFloorOutline? candidate, HostFloorOutline target)
    {
        if (candidate is null)
        {
            return false;
        }

        return ReferenceEquals(candidate, target)
            || (!string.IsNullOrWhiteSpace(candidate.UniqueId)
                && string.Equals(candidate.UniqueId, target.UniqueId, StringComparison.Ordinal));
    }

    private static bool AffectsHost(PlannedUnitFloor unit, HostFloorOutline host, NtsGeometry cleanHostOutline)
    {
        if (IsSameHost(unit.Host, host))
        {
            return true;
        }

        if (cleanHostOutline.IsEmpty || unit.Polygons.Count == 0)
        {
            return false;
        }

        foreach (Polygon polygon in unit.Polygons)
        {
            if (polygon is not null
                && !polygon.IsEmpty
                && polygon.EnvelopeInternal.Intersects(cleanHostOutline.EnvelopeInternal)
                && SafeIntersectionArea(cleanHostOutline, polygon) > 1e-6d)
            {
                return true;
            }
        }

        return false;
    }

    private static double ComputeCoveredShare(NtsGeometry hostOutline, IReadOnlyList<Polygon> coveringPolygons)
    {
        double hostArea = hostOutline.Area;
        if (hostArea <= 0d || coveringPolygons.Count == 0)
        {
            return 0d;
        }

        List<NtsGeometry> candidates = new();
        foreach (Polygon polygon in coveringPolygons)
        {
            if (polygon is not null
                && !polygon.IsEmpty
                && polygon.EnvelopeInternal.Intersects(hostOutline.EnvelopeInternal))
            {
                candidates.Add(polygon);
            }
        }

        if (candidates.Count == 0)
        {
            return 0d;
        }

        NtsGeometry union = SafeUnion(candidates);
        if (union.IsEmpty)
        {
            return 0d;
        }

        double covered = SafeIntersectionArea(hostOutline, union);
        return Math.Min(1d, Math.Max(0d, covered / hostArea));
    }

    private static NtsGeometry SafeUnion(IReadOnlyList<NtsGeometry> geometries)
    {
        if (geometries.Count == 1)
        {
            return geometries[0];
        }

        try
        {
            return UnaryUnionOp.Union(geometries);
        }
        catch (TopologyException)
        {
            List<NtsGeometry> cleaned = geometries.Select(geometry => geometry.Buffer(0)).ToList();
            return UnaryUnionOp.Union(cleaned);
        }
    }

    /// <summary>
    /// Polygons from the loops of one face. A Revit face can hold several separate regions, each
    /// with its own holes, so a loop is a shell when an even number of the other loops contain it
    /// and a hole of the smallest loop around it otherwise. Orientation is not trusted.
    /// </summary>
    public static IReadOnlyList<Polygon> PolygonsFromRings(IReadOnlyList<LinearRing> rings, GeometryFactory? factory = null)
    {
        if (rings is null)
        {
            throw new ArgumentNullException(nameof(rings));
        }

        factory ??= rings.Count > 0 ? rings[0].Factory : new GeometryFactory();
        List<(LinearRing Ring, Polygon Area)> sorted = rings
            .Where(ring => ring is not null && !ring.IsEmpty)
            .Select(ring => (Ring: ring, Area: factory.CreatePolygon(ring)))
            .OrderByDescending(item => item.Area.Area)
            .ToList();

        // For each loop, the larger loops that contain it, largest first.
        List<int> parent = new(sorted.Count);
        List<int> depth = new(sorted.Count);
        for (int i = 0; i < sorted.Count; i++)
        {
            Coordinate probe = sorted[i].Ring.GetCoordinateN(0);
            int found = -1;
            int count = 0;
            for (int j = 0; j < i; j++)
            {
                if (sorted[j].Area.EnvelopeInternal.Covers(sorted[i].Area.EnvelopeInternal) && Contains(sorted[j].Area, sorted[i].Area, probe))
                {
                    count++;
                    found = j;
                }
            }

            parent.Add(found);
            depth.Add(count);
        }

        List<Polygon> polygons = new();
        for (int i = 0; i < sorted.Count; i++)
        {
            if (depth[i] % 2 != 0)
            {
                continue;
            }

            LinearRing[] holes = Enumerable.Range(0, sorted.Count)
                .Where(k => depth[k] % 2 != 0 && parent[k] == i)
                .Select(k => sorted[k].Ring)
                .ToArray();
            polygons.Add(factory.CreatePolygon(sorted[i].Ring, holes));
        }

        return polygons;
    }

    private static bool Contains(Polygon outer, Polygon inner, Coordinate probe)
    {
        try
        {
            return outer.Covers(inner);
        }
        catch (TopologyException)
        {
            return outer.Covers(outer.Factory.CreatePoint(probe));
        }
    }

    /// <summary>The polygon parts of a geometry, made valid, with slivers dropped.</summary>
    public static IReadOnlyList<Polygon> Polygons(NtsGeometry? geometry, double minPartArea)
    {
        if (geometry is null || geometry.IsEmpty)
        {
            return Array.Empty<Polygon>();
        }

        NtsGeometry clean = Clean(geometry);
        List<Polygon> parts = new();
        Collect(clean, parts);
        return parts.Where(part => part.Area >= minPartArea).ToList();
    }

    private static void Collect(NtsGeometry geometry, List<Polygon> parts)
    {
        switch (geometry)
        {
            case Polygon polygon when !polygon.IsEmpty:
                parts.Add(polygon);
                break;
            case GeometryCollection collection:
                for (int i = 0; i < collection.NumGeometries; i++)
                {
                    Collect(collection.GetGeometryN(i), parts);
                }

                break;
        }
    }

    private static NtsGeometry Clean(NtsGeometry geometry)
    {
        NtsGeometry flat = geometry;
        if (geometry is Polygon || geometry is MultiPolygon || geometry is GeometryCollection)
        {
            return geometry.IsValid ? flat : flat.Buffer(0);
        }

        return geometry.Factory.CreateGeometryCollection();
    }

    private static double SafeIntersectionArea(NtsGeometry a, NtsGeometry b)
    {
        try
        {
            return a.Intersection(b).Area;
        }
        catch (TopologyException)
        {
            return a.Buffer(0).Intersection(b.Buffer(0)).Area;
        }
    }
}
