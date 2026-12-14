using System;
using System.Collections.Generic;
using System.Linq;
using NetTopologySuite.Operation.Union;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace RevitGeoSuite.FloorPlanExport.Core.Bootstrap;

/// <summary>Raised when host discovery cannot evaluate one candidate floor, so the void must fail instead of cutting fewer hosts.</summary>
public sealed class VoidHostDiscoveryException : InvalidOperationException
{
    public VoidHostDiscoveryException(long hostId, string message, Exception innerException)
        : base(message, innerException)
    {
        HostId = hostId;
    }

    public long HostId { get; }
}

/// <summary>
/// Finds every floor a void overlaps (F11B). A floor whose geometry or overlap cannot be evaluated is never skipped:
/// discovery throws <see cref="VoidHostDiscoveryException"/>, so the import rolls back instead of committing a cut through
/// only the hosts that happened to evaluate cleanly.
/// </summary>
public static class VoidHostDiscovery
{
    /// <param name="floors">Candidate host floors on the void's level.</param>
    /// <param name="hostId">The floor's element id, used in failure messages.</param>
    /// <param name="readTopFaceParts">Returns the floor's top-face polygons in plan coordinates. Throws on failure.</param>
    public static List<(THost Host, NtsGeometry Outline)> ReadOutlines<THost>(
        IEnumerable<THost> floors,
        Func<THost, long> hostId,
        Func<THost, IReadOnlyList<NtsGeometry>> readTopFaceParts)
    {
        List<(THost, NtsGeometry)> result = new();
        foreach (THost floor in floors)
        {
            long id = hostId(floor);
            List<NtsGeometry> parts;
            try
            {
                parts = readTopFaceParts(floor).Where(part => part is not null && !part.IsEmpty).ToList();
            }
            catch (Exception ex)
            {
                throw new VoidHostDiscoveryException(
                    id,
                    $"Could not read the top-face geometry of floor {id}; refusing to cut a void through only the remaining floors: {ex.Message}",
                    ex);
            }

            // A floor without top faces cannot host an opening.
            if (parts.Count == 0)
            {
                continue;
            }

            NtsGeometry outline;
            try
            {
                outline = parts.Count == 1 ? parts[0] : UnaryUnionOp.Union(parts).Buffer(0.0d);
            }
            catch (Exception ex)
            {
                throw new VoidHostDiscoveryException(
                    id,
                    $"Could not merge the top faces of floor {id} into one outline: {ex.Message}",
                    ex);
            }

            if (!outline.IsEmpty)
            {
                result.Add((floor, outline));
            }
        }

        return result;
    }

    /// <param name="outlines">Floor outlines from <see cref="ReadOutlines{THost}"/>.</param>
    /// <param name="hostId">The floor's element id, used in failure messages.</param>
    /// <param name="voidPolygon">The void boundary in the same plan coordinates.</param>
    /// <param name="minOverlapArea">Smallest overlap area that makes a floor a host.</param>
    /// <param name="intersect">Overlay used for the overlap; defaults to NTS <c>Geometry.Intersection</c>.</param>
    public static List<THost> SelectHosts<THost>(
        IEnumerable<(THost Host, NtsGeometry Outline)> outlines,
        Func<THost, long> hostId,
        NtsGeometry voidPolygon,
        double minOverlapArea,
        Func<NtsGeometry, NtsGeometry, NtsGeometry>? intersect = null)
    {
        Func<NtsGeometry, NtsGeometry, NtsGeometry> overlay = intersect ?? ((outline, polygon) => outline.Intersection(polygon));
        List<THost> hosts = new();
        foreach ((THost floor, NtsGeometry outline) in outlines)
        {
            if (!outline.EnvelopeInternal.Intersects(voidPolygon.EnvelopeInternal))
            {
                continue;
            }

            NtsGeometry overlap;
            try
            {
                overlap = overlay(outline, voidPolygon);
            }
            catch (Exception ex)
            {
                long id = hostId(floor);
                throw new VoidHostDiscoveryException(
                    id,
                    $"Could not test whether floor {id} overlaps the void; refusing to cut the void through only the remaining floors: {ex.Message}",
                    ex);
            }

            if (!overlap.IsEmpty && overlap.Area >= minOverlapArea)
            {
                hosts.Add(floor);
            }
        }

        return hosts;
    }
}
