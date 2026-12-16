namespace RevitGeoSuite.Core.Plateau.Tiles3D;

/// <summary>
/// Per-tile budgets for 3D Tiles payloads. A tile over any budget is rejected before its
/// arrays are allocated, so one malformed or hostile tile cannot exhaust Revit's memory.
/// PLATEAU building tiles are a few megabytes and well under every limit.
/// </summary>
public static class Tiles3DLimits
{
    /// <summary>Largest .b3dm or GLB payload that is read, cached or decoded.</summary>
    public const int MaxTileBytes = 128 * 1024 * 1024;

    /// <summary>Largest number of mesh primitives decoded from one tile.</summary>
    public const int MaxPrimitivesPerTile = 16_384;

    /// <summary>Largest number of vertices decoded from one tile, summed over its primitives.</summary>
    public const int MaxVerticesPerTile = 4_000_000;

    /// <summary>Largest number of triangles decoded from one tile, summed over its primitives.</summary>
    public const int MaxTrianglesPerTile = 2_000_000;
}
