using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;
using RevitGeoSuite.Core.Mesh;
using RevitGeoSuite.Core.Plateau.Catalog;
using RevitGeoSuite.Core.Plateau.Tiles3D;

namespace RevitGeoSuite.PlateauImport.Online;

/// <summary>The features one online municipality area contributed, as index ranges into shared lists.</summary>
public sealed class PlateauOnlineAreaFeatureSlice
{
    public PlateauOnlineAreaFeatureSlice(
        string areaCode,
        IReadOnlyList<string> gridIds,
        bool isComplete,
        int outlineStart,
        int outlineEnd,
        int areaStart,
        int areaEnd,
        int lineStart,
        int lineEnd,
        IReadOnlyCollection<string>? incompleteGridIds = null)
    {
        if (string.IsNullOrWhiteSpace(areaCode))
        {
            throw new ArgumentException("An area code is required.", nameof(areaCode));
        }

        AreaCode = areaCode.Trim();
        GridIds = gridIds ?? throw new ArgumentNullException(nameof(gridIds));
        IsComplete = isComplete;
        OutlineStart = outlineStart;
        OutlineEnd = outlineEnd;
        AreaStart = areaStart;
        AreaEnd = areaEnd;
        LineStart = lineStart;
        LineEnd = lineEnd;
        IncompleteGridIds = incompleteGridIds is null || incompleteGridIds.Count == 0
            ? Array.Empty<string>()
            : incompleteGridIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .Distinct(StringComparer.Ordinal)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToArray();
    }

    public string AreaCode { get; }

    public IReadOnlyList<string> GridIds { get; }

    public bool IsComplete { get; }

    public int OutlineStart { get; }

    public int OutlineEnd { get; }

    public int AreaStart { get; }

    public int AreaEnd { get; }

    public int LineStart { get; }

    public int LineEnd { get; }

    public IReadOnlyList<string> IncompleteGridIds { get; }
}

/// <summary>Result of filtering downloaded online buildings against omitted 3D Tiles regions.</summary>
public sealed class PlateauOnlineOmittedBuildingsResult
{
    public PlateauOnlineOmittedBuildingsResult(
        PlateauTilesetModel model,
        IReadOnlyList<string> incompleteGridIds,
        int skippedUncertainCount)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
        IncompleteGridIds = incompleteGridIds ?? throw new ArgumentNullException(nameof(incompleteGridIds));
        SkippedUncertainCount = skippedUncertainCount;
    }

    public PlateauTilesetModel Model { get; }

    public IReadOnlyList<string> IncompleteGridIds { get; }

    public int SkippedUncertainCount { get; }
}

/// <summary>One online (grid, municipality area) partition's 2D linework ready to stage and link.</summary>
public sealed class PlateauOnlineGridLinework
{
    public PlateauOnlineGridLinework(
        string gridId,
        string areaCode,
        bool isComplete,
        IReadOnlyList<PlateauContextOutlinesDxfWriter.OutlineFeature> outlines,
        IReadOnlyList<PlateauContextOutlinesDxfWriter.AreaFeature> areas,
        IReadOnlyList<PlateauContextOutlinesDxfWriter.LineFeature> lines)
    {
        GridId = gridId;
        AreaCode = areaCode;
        PartitionId = PlateauOnlineLineworkGridSplitter.BuildPartitionId(gridId, areaCode);
        IsComplete = isComplete;
        Outlines = outlines;
        Areas = areas;
        Lines = lines;
    }

    public string GridId { get; }

    public string AreaCode { get; }

    /// <summary>Stable partition identifier preserving both mesh grid and source municipality code.</summary>
    public string PartitionId { get; }

    public bool IsComplete { get; }

    public IReadOnlyList<PlateauContextOutlinesDxfWriter.OutlineFeature> Outlines { get; }

    public IReadOnlyList<PlateauContextOutlinesDxfWriter.AreaFeature> Areas { get; }

    public IReadOnlyList<PlateauContextOutlinesDxfWriter.LineFeature> Lines { get; }

    public int FeatureCount => Outlines.Count + Areas.Count + Lines.Count;
}

/// <summary>
/// Splits online basemap linework into per-(grid, municipality) partitions:
/// <list type="bullet">
/// <item>Area features (roads, land use) are geometrically intersected with each grid's projected bounds, preserving interior holes.</item>
/// <item>Line features are geometrically clipped per grid with half-open [South, North) x [West, East) seam ownership so adjacent grids neither lose nor duplicate shared-seam lines.</item>
/// <item>Building outlines (and their courtyard rings) are assigned to the grid containing the building's geographic centre without forcing out-of-grid buildings into another selected grid.</item>
/// <item>Each (grid, areaCode) keeps its own partition identity so importing one municipality after two never erases the other and completeness never has to be guessed across municipalities.</item>
/// </list>
/// </summary>
public static class PlateauOnlineLineworkGridSplitter
{
    private const double AreaEpsilon = 1e-9d;
    private const double LengthEpsilon = 1e-9d;
    private const double BoundaryToleranceMetres = 1e-6d;
    private const string CourtyardMarker = "-courtyard-";

    /// <summary>Builds the stable online DXF partition id preserving grid and municipality identity.</summary>
    public static string BuildPartitionId(string gridId, string areaCode)
    {
        if (string.IsNullOrWhiteSpace(gridId) || !string.Equals(gridId, gridId.Trim(), StringComparison.Ordinal) || gridId.IndexOf('|') >= 0)
        {
            throw new ArgumentException("A valid grid id is required.", nameof(gridId));
        }

        if (string.IsNullOrWhiteSpace(areaCode) || !string.Equals(areaCode, areaCode.Trim(), StringComparison.Ordinal) || areaCode.IndexOf('|') >= 0)
        {
            throw new ArgumentException("A valid area code is required.", nameof(areaCode));
        }

        return string.Concat(gridId, "-", areaCode);
    }

    /// <summary>An online basemap grid is complete only when all three basemap categories were requested.</summary>
    public static bool IsCategorySelectionComplete(bool includeBuildings, bool includeRoads, bool includeLandUse)
        => includeBuildings && includeRoads && includeLandUse;

    /// <summary>
    /// Validates that an MVT category has selected grids, a catalog dataset, and a TileJSON URL.
    /// Any missing item warns and returns false so a partial run never replaces a full grid link.
    /// </summary>
    public static bool TryValidateMvtDataset(
        PlateauDatasetEntry? dataset,
        int gridCount,
        string areaLabel,
        string categoryLabel,
        ICollection<string> warnings,
        out string? tileJsonUrl)
    {
        if (warnings is null) throw new ArgumentNullException(nameof(warnings));

        tileJsonUrl = null;
        if (gridCount <= 0)
        {
            warnings.Add($"Skipped {categoryLabel} MVT for {areaLabel}: no selected grid bounds were available.");
            return false;
        }

        if (dataset is null)
        {
            warnings.Add($"No {categoryLabel} MVT dataset was found for {areaLabel}.");
            return false;
        }

        string? preferredUrl = dataset.PreferredUrl;
        if (string.IsNullOrWhiteSpace(preferredUrl))
        {
            warnings.Add($"Skipped {categoryLabel} MVT for {areaLabel}: dataset has no TileJSON URL.");
            return false;
        }

        tileJsonUrl = preferredUrl;
        return true;
    }

    /// <summary>
    /// Filters downloaded online building features against <see cref="PlateauTilesetModel.OmittedRegions"/>
    /// before building 2D DXF outlines. Any building whose geometry touches or overlaps an omitted tileset
    /// region may be missing triangles from neighbouring leaves (truncation) or have a shifted centre
    /// (duplication under another grid), so it is skipped and any selected grid that could own its complete
    /// footprint is marked incomplete to preserve earlier complete links.
    /// </summary>
    public static PlateauOnlineOmittedBuildingsResult FilterBuildingsForOmittedRegions(
        PlateauTilesetModel buildings,
        IReadOnlyList<string> selectedGridIds,
        Func<double, double, (double X, double Y)> projectGeographic,
        string areaLabel,
        ICollection<string> warnings)
    {
        if (buildings is null) throw new ArgumentNullException(nameof(buildings));
        if (selectedGridIds is null) throw new ArgumentNullException(nameof(selectedGridIds));
        if (projectGeographic is null) throw new ArgumentNullException(nameof(projectGeographic));
        if (warnings is null) throw new ArgumentNullException(nameof(warnings));

        if (buildings.OmittedRegions.Count == 0 || buildings.Features.Count == 0)
        {
            return new PlateauOnlineOmittedBuildingsResult(buildings, Array.Empty<string>(), 0);
        }

        GeometryFactory factory = new GeometryFactory();
        JapanMeshCalculator calculator = new JapanMeshCalculator();
        List<GridMaskEntry> sliceGrids = BuildSliceGrids(selectedGridIds, calculator, projectGeographic, factory);
        if (sliceGrids.Count == 0)
        {
            return new PlateauOnlineOmittedBuildingsResult(buildings, Array.Empty<string>(), 0);
        }

        STRtree<(double MinX, double MinY, double MaxX, double MaxY)> omittedTree = new STRtree<(double, double, double, double)>();
        foreach ((double rawMinX, double rawMinY, double rawMaxX, double rawMaxY) in buildings.OmittedRegions)
        {
            if (!IsFinite(rawMinX) || !IsFinite(rawMinY) || !IsFinite(rawMaxX) || !IsFinite(rawMaxY))
            {
                string[] allGridIds = sliceGrids.Select(g => g.GridId).ToArray();
                warnings.Add(
                    $"Skipped {buildings.Features.Count} building outline(s) for {areaLabel} (grid(s): {string.Join(", ", allGridIds)}) because an omitted tileset region had invalid bounds; include neighbouring grids to import or refresh them.");
                PlateauTilesetModel emptyModel = new PlateauTilesetModel(
                    buildings.SourceUrl,
                    buildings.TypeEn,
                    buildings.Lod,
                    buildings.Texture,
                    buildings.AreaCode,
                    Array.Empty<PlateauTilesetFeature>(),
                    buildings.SelectedMeshIds,
                    buildings.OmittedRegions);
                return new PlateauOnlineOmittedBuildingsResult(emptyModel, allGridIds, buildings.Features.Count);
            }

            double minX = Math.Min(rawMinX, rawMaxX);
            double maxX = Math.Max(rawMinX, rawMaxX);
            double minY = Math.Min(rawMinY, rawMaxY);
            double maxY = Math.Max(rawMinY, rawMaxY);
            omittedTree.Insert(new Envelope(minX, maxX, minY, maxY), (minX, minY, maxX, maxY));
        }

        List<PlateauTilesetFeature> keptFeatures = new List<PlateauTilesetFeature>(buildings.Features.Count);
        HashSet<string> incompleteGridSet = new HashSet<string>(StringComparer.Ordinal);
        int skippedAffectingSelectedGrids = 0;

        foreach (PlateauTilesetFeature feature in buildings.Features)
        {
            if (!TryGetFeatureBounds2D(feature, out double featMinX, out double featMinY, out double featMaxX, out double featMaxY))
            {
                keptFeatures.Add(feature);
                continue;
            }

            double qMinX = featMinX - BoundaryToleranceMetres;
            double qMaxX = featMaxX + BoundaryToleranceMetres;
            double qMinY = featMinY - BoundaryToleranceMetres;
            double qMaxY = featMaxY + BoundaryToleranceMetres;
            IList<(double MinX, double MinY, double MaxX, double MaxY)> candidates =
                omittedTree.Query(new Envelope(qMinX, qMaxX, qMinY, qMaxY));

            bool intersectsOmitted = false;
            double possibleMinX = featMinX;
            double possibleMaxX = featMaxX;
            double possibleMinY = featMinY;
            double possibleMaxY = featMaxY;

            for (int c = 0; c < candidates.Count; c++)
            {
                (double rMinX, double rMinY, double rMaxX, double rMaxY) = candidates[c];
                if (rMaxX >= qMinX && rMinX <= qMaxX && rMaxY >= qMinY && rMinY <= qMaxY)
                {
                    intersectsOmitted = true;
                    if (rMinX < possibleMinX) possibleMinX = rMinX;
                    if (rMaxX > possibleMaxX) possibleMaxX = rMaxX;
                    if (rMinY < possibleMinY) possibleMinY = rMinY;
                    if (rMaxY > possibleMaxY) possibleMaxY = rMaxY;
                }
            }

            if (!intersectsOmitted)
            {
                keptFeatures.Add(feature);
                continue;
            }

            // A building whose downloaded fragment touches/overlaps an omitted leaf may have missing
            // triangles in that leaf. Compute the full interval of possible true centres:
            // minX_full in [possibleMinX, featMinX], maxX_full in [featMaxX, possibleMaxX].
            double centreMinX = (possibleMinX + featMaxX) / 2d;
            double centreMaxX = (featMinX + possibleMaxX) / 2d;
            double centreMinY = (possibleMinY + featMaxY) / 2d;
            double centreMaxY = (featMinY + possibleMaxY) / 2d;
            Geometry possibleCentre = BuildBoxGeometry(factory, centreMinX, centreMinY, centreMaxX, centreMaxY);

            bool affectsSelectedGrid = false;
            for (int g = 0; g < sliceGrids.Count; g++)
            {
                GridMaskEntry grid = sliceGrids[g];
                if (possibleCentre.EnvelopeInternal.Intersects(grid.Mask.EnvelopeInternal)
                    && possibleCentre.Intersects(grid.Mask))
                {
                    incompleteGridSet.Add(grid.GridId);
                    affectsSelectedGrid = true;
                }
            }

            if (affectsSelectedGrid)
            {
                skippedAffectingSelectedGrids++;
            }
        }

        string[] incompleteGrids = incompleteGridSet.Count == 0
            ? Array.Empty<string>()
            : incompleteGridSet.OrderBy(id => id, StringComparer.Ordinal).ToArray();

        if (skippedAffectingSelectedGrids > 0)
        {
            warnings.Add(
                $"Skipped {skippedAffectingSelectedGrids} building outline(s) overlapping omitted tileset regions for {areaLabel} (grid(s): {string.Join(", ", incompleteGrids)}); include neighbouring grids to import or refresh them.");
        }

        if (keptFeatures.Count == buildings.Features.Count)
        {
            return new PlateauOnlineOmittedBuildingsResult(buildings, incompleteGrids, skippedAffectingSelectedGrids);
        }

        PlateauTilesetModel filteredModel = new PlateauTilesetModel(
            buildings.SourceUrl,
            buildings.TypeEn,
            buildings.Lod,
            buildings.Texture,
            buildings.AreaCode,
            keptFeatures,
            buildings.SelectedMeshIds,
            buildings.OmittedRegions);
        return new PlateauOnlineOmittedBuildingsResult(filteredModel, incompleteGrids, skippedAffectingSelectedGrids);
    }

    public static IReadOnlyList<PlateauOnlineGridLinework> Split(
        IReadOnlyList<PlateauContextOutlinesDxfWriter.OutlineFeature> outlines,
        IReadOnlyList<PlateauContextOutlinesDxfWriter.AreaFeature> areas,
        IReadOnlyList<PlateauContextOutlinesDxfWriter.LineFeature> lines,
        IReadOnlyList<PlateauOnlineAreaFeatureSlice> slices,
        Func<double, double, (double X, double Y)> projectGeographic,
        Func<(double X, double Y), (double Latitude, double Longitude)?> toGeographic,
        ICollection<string> warnings)
    {
        if (outlines is null) throw new ArgumentNullException(nameof(outlines));
        if (areas is null) throw new ArgumentNullException(nameof(areas));
        if (lines is null) throw new ArgumentNullException(nameof(lines));
        if (slices is null) throw new ArgumentNullException(nameof(slices));
        if (projectGeographic is null) throw new ArgumentNullException(nameof(projectGeographic));
        if (toGeographic is null) throw new ArgumentNullException(nameof(toGeographic));
        if (warnings is null) throw new ArgumentNullException(nameof(warnings));

        GeometryFactory factory = new GeometryFactory();
        JapanMeshCalculator calculator = new JapanMeshCalculator();
        Dictionary<string, GridBucket> buckets = new Dictionary<string, GridBucket>(StringComparer.Ordinal);

        foreach (PlateauOnlineAreaFeatureSlice slice in slices)
        {
            List<GridMaskEntry> sliceGrids = BuildSliceGrids(slice.GridIds, calculator, projectGeographic, factory);
            if (sliceGrids.Count == 0)
            {
                continue;
            }

            List<GridBucket> sliceBuckets = new List<GridBucket>(sliceGrids.Count);
            Dictionary<string, GridBucket> sliceBucketByGridId = new Dictionary<string, GridBucket>(StringComparer.Ordinal);
            HashSet<string>? incompleteGrids = slice.IncompleteGridIds.Count > 0
                ? new HashSet<string>(slice.IncompleteGridIds, StringComparer.Ordinal)
                : null;
            foreach (GridMaskEntry grid in sliceGrids)
            {
                bool gridComplete = slice.IsComplete && (incompleteGrids is null || !incompleteGrids.Contains(grid.GridId));
                string partitionId = BuildPartitionId(grid.GridId, slice.AreaCode);
                if (!buckets.TryGetValue(partitionId, out GridBucket? bucket))
                {
                    bucket = new GridBucket(grid.GridId, slice.AreaCode, gridComplete);
                    buckets[partitionId] = bucket;
                }
                else
                {
                    bucket.IsComplete &= gridComplete;
                }

                sliceBuckets.Add(bucket);
                sliceBucketByGridId[grid.GridId] = bucket;
            }

            AssignOutlines(outlines, slice, sliceGrids, sliceBucketByGridId, toGeographic);
            SplitAreas(areas, slice, sliceGrids, sliceBuckets, factory, warnings);
            SplitLines(lines, slice, sliceGrids, sliceBuckets, factory, warnings);
        }

        return buckets.Values
            .OrderBy(bucket => bucket.GridId, StringComparer.Ordinal)
            .ThenBy(bucket => bucket.AreaCode, StringComparer.Ordinal)
            .Select(bucket => new PlateauOnlineGridLinework(
                bucket.GridId,
                bucket.AreaCode,
                bucket.IsComplete,
                bucket.Outlines,
                bucket.Areas,
                bucket.Lines))
            .ToArray();
    }

    private static List<GridMaskEntry> BuildSliceGrids(
        IReadOnlyList<string> gridIds,
        JapanMeshCalculator calculator,
        Func<double, double, (double X, double Y)> projectGeographic,
        GeometryFactory factory)
    {
        List<GridMaskEntry> result = new List<GridMaskEntry>();
        foreach (string gridId in gridIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal))
        {
            MeshBounds bounds = calculator.GetBounds(new MeshCode { Value = gridId });
            (double X, double Y) sw = projectGeographic(bounds.SouthLatitude, bounds.WestLongitude);
            (double X, double Y) se = projectGeographic(bounds.SouthLatitude, bounds.EastLongitude);
            (double X, double Y) ne = projectGeographic(bounds.NorthLatitude, bounds.EastLongitude);
            (double X, double Y) nw = projectGeographic(bounds.NorthLatitude, bounds.WestLongitude);

            Coordinate cSw = new Coordinate(sw.X, sw.Y);
            Coordinate cSe = new Coordinate(se.X, se.Y);
            Coordinate cNe = new Coordinate(ne.X, ne.Y);
            Coordinate cNw = new Coordinate(nw.X, nw.Y);

            Geometry mask;
            try
            {
                Polygon polygon = factory.CreatePolygon(new[] { cSw, cSe, cNe, cNw, new Coordinate(cSw) });
                mask = polygon.IsValid ? polygon : polygon.Buffer(0d);
            }
            catch (Exception ex) when (ex is TopologyException || ex is ArgumentException || ex is InvalidOperationException)
            {
                throw new InvalidOperationException($"The project's georeference could not project grid '{gridId}', so nothing was linked. Check the georeference.", ex);
            }

            if (mask.IsEmpty || mask.Area <= AreaEpsilon)
            {
                throw new InvalidOperationException($"The project's georeference produced a degenerate boundary for grid '{gridId}', so nothing was linked. Check the georeference.");
            }

            result.Add(new GridMaskEntry(
                gridId,
                bounds,
                mask,
                southStart: sw,
                southEnd: se,
                westStart: sw,
                westEnd: nw,
                northStart: nw,
                northEnd: ne,
                eastStart: se,
                eastEnd: ne));
        }

        return result;
    }

    private static void AssignOutlines(
        IReadOnlyList<PlateauContextOutlinesDxfWriter.OutlineFeature> outlines,
        PlateauOnlineAreaFeatureSlice slice,
        IReadOnlyList<GridMaskEntry> sliceGrids,
        IReadOnlyDictionary<string, GridBucket> sliceBucketByGridId,
        Func<(double X, double Y), (double Latitude, double Longitude)?> toGeographic)
    {
        Dictionary<string, string?> ownerBySourceId = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? lastExteriorSourceId = null;
        string? lastExteriorOwnerGridId = null;

        for (int i = slice.OutlineStart; i < slice.OutlineEnd; i++)
        {
            PlateauContextOutlinesDxfWriter.OutlineFeature outline = outlines[i];
            string? ownerGridId;

            if (TryGetCourtyardParentId(outline.SourceId, out string? parentId))
            {
                if (string.Equals(lastExteriorSourceId, parentId, StringComparison.Ordinal))
                {
                    ownerGridId = lastExteriorOwnerGridId;
                }
                else if (ownerBySourceId.TryGetValue(parentId!, out string? cachedOwner))
                {
                    ownerGridId = cachedOwner;
                }
                else
                {
                    ownerGridId = FindContainingGrid(Centre(outline.VerticesMetres), sliceGrids, toGeographic);
                }
            }
            else
            {
                ownerGridId = FindContainingGrid(Centre(outline.VerticesMetres), sliceGrids, toGeographic);
                lastExteriorSourceId = outline.SourceId;
                lastExteriorOwnerGridId = ownerGridId;
                if (!string.IsNullOrEmpty(outline.SourceId) && !ownerBySourceId.ContainsKey(outline.SourceId!))
                {
                    ownerBySourceId[outline.SourceId!] = ownerGridId;
                }
            }

            if (ownerGridId is not null && sliceBucketByGridId.TryGetValue(ownerGridId, out GridBucket? bucket))
            {
                bucket.Outlines.Add(outline);
            }
        }
    }

    private static void SplitAreas(
        IReadOnlyList<PlateauContextOutlinesDxfWriter.AreaFeature> areas,
        PlateauOnlineAreaFeatureSlice slice,
        IReadOnlyList<GridMaskEntry> sliceGrids,
        IReadOnlyList<GridBucket> sliceBuckets,
        GeometryFactory factory,
        ICollection<string> warnings)
    {
        for (int i = slice.AreaStart; i < slice.AreaEnd; i++)
        {
            PlateauContextOutlinesDxfWriter.AreaFeature areaFeature = areas[i];
            Geometry? areaGeometry = BuildAreaGeometry(factory, areaFeature, warnings);
            if (areaGeometry is null || areaGeometry.IsEmpty)
            {
                MarkAllIncomplete(sliceBuckets);
                continue;
            }

            for (int g = 0; g < sliceGrids.Count; g++)
            {
                GridMaskEntry grid = sliceGrids[g];
                if (!areaGeometry.EnvelopeInternal.Intersects(grid.Mask.EnvelopeInternal))
                {
                    continue;
                }

                Geometry clipped;
                try
                {
                    clipped = areaGeometry.Intersection(grid.Mask);
                }
                catch (Exception ex) when (ex is TopologyException || ex is ArgumentException || ex is InvalidOperationException)
                {
                    warnings.Add($"Grid {grid.GridId}: failed to clip area '{areaFeature.SourceId ?? areaFeature.Layer}' ({ex.Message}).");
                    sliceBuckets[g].IsComplete = false;
                    continue;
                }

                List<Polygon> polygons = new List<Polygon>();
                CollectPolygons(clipped, polygons);
                int partIndex = 0;
                foreach (Polygon polygon in polygons)
                {
                    IReadOnlyList<(double X, double Y)> exterior = ToRing(polygon.ExteriorRing.Coordinates);
                    if (exterior.Count < 3)
                    {
                        continue;
                    }

                    List<IReadOnlyList<(double X, double Y)>> interiors = new List<IReadOnlyList<(double X, double Y)>>(polygon.NumInteriorRings);
                    for (int h = 0; h < polygon.NumInteriorRings; h++)
                    {
                        IReadOnlyList<(double X, double Y)> hole = ToRing(polygon.GetInteriorRingN(h).Coordinates);
                        if (hole.Count >= 3)
                        {
                            interiors.Add(hole);
                        }
                    }

                    partIndex++;
                    string? sourceId = FormatPartSourceId(areaFeature.SourceId, polygons.Count, partIndex);
                    sliceBuckets[g].Areas.Add(new PlateauContextOutlinesDxfWriter.AreaFeature(
                        areaFeature.Layer,
                        exterior,
                        interiors,
                        sourceId,
                        areaFeature.LayerColor));
                }
            }
        }
    }

    private static void SplitLines(
        IReadOnlyList<PlateauContextOutlinesDxfWriter.LineFeature> lines,
        PlateauOnlineAreaFeatureSlice slice,
        IReadOnlyList<GridMaskEntry> sliceGrids,
        IReadOnlyList<GridBucket> sliceBuckets,
        GeometryFactory factory,
        ICollection<string> warnings)
    {
        for (int i = slice.LineStart; i < slice.LineEnd; i++)
        {
            PlateauContextOutlinesDxfWriter.LineFeature lineFeature = lines[i];
            LineString? lineGeometry = BuildLineGeometry(factory, lineFeature);
            if (lineGeometry is null)
            {
                continue;
            }

            for (int g = 0; g < sliceGrids.Count; g++)
            {
                GridMaskEntry grid = sliceGrids[g];
                Envelope expandedGridEnv = new Envelope(grid.Mask.EnvelopeInternal);
                expandedGridEnv.ExpandBy(BoundaryToleranceMetres);
                if (!lineGeometry.EnvelopeInternal.Intersects(expandedGridEnv))
                {
                    continue;
                }

                Geometry clipped;
                try
                {
                    clipped = lineGeometry.Intersection(grid.Mask);
                }
                catch (Exception ex) when (ex is TopologyException || ex is ArgumentException || ex is InvalidOperationException)
                {
                    warnings.Add($"Grid {grid.GridId}: failed to clip line '{lineFeature.SourceId ?? lineFeature.Layer}' ({ex.Message}).");
                    sliceBuckets[g].IsComplete = false;
                    continue;
                }

                List<LineString> clippedLines = new List<LineString>();
                CollectLineStrings(clipped, clippedLines);

                List<IReadOnlyList<(double X, double Y)>> keptChains = new List<IReadOnlyList<(double X, double Y)>>();
                foreach (LineString clippedLine in clippedLines)
                {
                    ExtractOwnedLineChains(clippedLine.Coordinates, grid, keptChains);
                }

                // Under rotated frames, a line collinear with a grid's owned South or West boundary can sit
                // ~1e-13 m outside grid.Mask due to floating-point rounding and be missed by Intersection(mask),
                // while the neighbouring grid drops it from its excluded North/East boundary. Recover those
                // exact owned seam segments without duplicating anything already kept above.
                RecoverOwnedIncludedBoundarySegments(lineGeometry.Coordinates, grid, keptChains);

                int partIndex = 0;
                foreach (IReadOnlyList<(double X, double Y)> chain in keptChains)
                {
                    partIndex++;
                    string? sourceId = FormatPartSourceId(lineFeature.SourceId, keptChains.Count, partIndex);
                    sliceBuckets[g].Lines.Add(new PlateauContextOutlinesDxfWriter.LineFeature(
                        lineFeature.Layer,
                        chain,
                        sourceId,
                        lineFeature.LayerColor));
                }
            }
        }
    }

    /// <summary>
    /// Drops any line segment lying strictly on a grid's North or East edge (within tolerance) so that
    /// adjacent grids partition seam-collinear lines cleanly under half-open [South, North) x [West, East)
    /// ownership without losing or duplicating segments regardless of rotation.
    /// </summary>
    private static void ExtractOwnedLineChains(
        IReadOnlyList<Coordinate> coordinates,
        GridMaskEntry grid,
        ICollection<IReadOnlyList<(double X, double Y)>> output)
    {
        List<(double X, double Y)>? current = null;
        for (int i = 0; i + 1 < coordinates.Count; i++)
        {
            (double X, double Y) a = (coordinates[i].X, coordinates[i].Y);
            (double X, double Y) b = (coordinates[i + 1].X, coordinates[i + 1].Y);
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            if ((dx * dx) + (dy * dy) <= LengthEpsilon * LengthEpsilon)
            {
                continue;
            }

            if (LiesOnExcludedBoundary(a, b, grid))
            {
                FlushChain(ref current, output);
                continue;
            }

            if (current is null)
            {
                current = new List<(double X, double Y)> { a, b };
            }
            else
            {
                if (!SamePoint(current[current.Count - 1], a))
                {
                    FlushChain(ref current, output);
                    current = new List<(double X, double Y)> { a, b };
                }
                else
                {
                    current.Add(b);
                }
            }
        }

        FlushChain(ref current, output);
    }

    private static void FlushChain(
        ref List<(double X, double Y)>? current,
        ICollection<IReadOnlyList<(double X, double Y)>> output)
    {
        if (current is not null && current.Count >= 2)
        {
            output.Add(current.ToArray());
        }

        current = null;
    }

    private static bool LiesOnExcludedBoundary((double X, double Y) a, (double X, double Y) b, GridMaskEntry grid)
    {
        bool onNorth = DistancePointToSegment(a, grid.NorthStart, grid.NorthEnd) <= BoundaryToleranceMetres
            && DistancePointToSegment(b, grid.NorthStart, grid.NorthEnd) <= BoundaryToleranceMetres;
        if (onNorth)
        {
            return true;
        }

        return DistancePointToSegment(a, grid.EastStart, grid.EastEnd) <= BoundaryToleranceMetres
            && DistancePointToSegment(b, grid.EastStart, grid.EastEnd) <= BoundaryToleranceMetres;
    }

    private static void RecoverOwnedIncludedBoundarySegments(
        IReadOnlyList<Coordinate> coordinates,
        GridMaskEntry grid,
        IList<IReadOnlyList<(double X, double Y)>> keptChains)
    {
        for (int i = 0; i + 1 < coordinates.Count; i++)
        {
            (double X, double Y) a = (coordinates[i].X, coordinates[i].Y);
            (double X, double Y) b = (coordinates[i + 1].X, coordinates[i + 1].Y);
            TryRecoverCollinearOverlap(a, b, grid.SouthStart, grid.SouthEnd, keptChains);
            TryRecoverCollinearOverlap(a, b, grid.WestStart, grid.WestEnd, keptChains);
        }
    }

    private static void TryRecoverCollinearOverlap(
        (double X, double Y) segA,
        (double X, double Y) segB,
        (double X, double Y) edgeStart,
        (double X, double Y) edgeEnd,
        IList<IReadOnlyList<(double X, double Y)>> keptChains)
    {
        double ex = edgeEnd.X - edgeStart.X;
        double ey = edgeEnd.Y - edgeStart.Y;
        double edgeLen = Math.Sqrt((ex * ex) + (ey * ey));
        if (edgeLen <= LengthEpsilon)
        {
            return;
        }

        double ux = ex / edgeLen;
        double uy = ey / edgeLen;

        double tA = ((segA.X - edgeStart.X) * ux) + ((segA.Y - edgeStart.Y) * uy);
        double tB = ((segB.X - edgeStart.X) * ux) + ((segB.Y - edgeStart.Y) * uy);

        double tMin = Math.Min(tA, tB);
        double tMax = Math.Max(tA, tB);
        double clampedStart = Math.Max(0d, tMin);
        double clampedEnd = Math.Min(edgeLen, tMax);
        if ((clampedEnd - clampedStart) <= LengthEpsilon)
        {
            return;
        }

        // Interpolate perpendicular distances at the clamped overlap endpoints.
        double span = tB - tA;
        if (Math.Abs(span) <= LengthEpsilon)
        {
            return;
        }

        double frac0 = (clampedStart - tA) / span;
        double frac1 = (clampedEnd - tA) / span;
        double perp0 = Math.Abs(((segA.X + (frac0 * (segB.X - segA.X)) - edgeStart.X) * -uy)
            + ((segA.Y + (frac0 * (segB.Y - segA.Y)) - edgeStart.Y) * ux));
        double perp1 = Math.Abs(((segA.X + (frac1 * (segB.X - segA.X)) - edgeStart.X) * -uy)
            + ((segA.Y + (frac1 * (segB.Y - segA.Y)) - edgeStart.Y) * ux));
        if (perp0 > BoundaryToleranceMetres || perp1 > BoundaryToleranceMetres)
        {
            return;
        }

        (double X, double Y) p0 = (edgeStart.X + (clampedStart * ux), edgeStart.Y + (clampedStart * uy));
        (double X, double Y) p1 = (edgeStart.X + (clampedEnd * ux), edgeStart.Y + (clampedEnd * uy));
        if (SegmentAlreadyCovered(p0, p1, keptChains))
        {
            return;
        }

        keptChains.Add(new[] { p0, p1 });
    }

    private static bool SegmentAlreadyCovered(
        (double X, double Y) p0,
        (double X, double Y) p1,
        IList<IReadOnlyList<(double X, double Y)>> keptChains)
    {
        (double X, double Y) mid = ((p0.X + p1.X) / 2d, (p0.Y + p1.Y) / 2d);
        for (int c = 0; c < keptChains.Count; c++)
        {
            IReadOnlyList<(double X, double Y)> chain = keptChains[c];
            for (int i = 0; i + 1 < chain.Count; i++)
            {
                if (DistancePointToSegment(p0, chain[i], chain[i + 1]) <= BoundaryToleranceMetres
                    && DistancePointToSegment(mid, chain[i], chain[i + 1]) <= BoundaryToleranceMetres
                    && DistancePointToSegment(p1, chain[i], chain[i + 1]) <= BoundaryToleranceMetres)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static double DistancePointToSegment((double X, double Y) point, (double X, double Y) segStart, (double X, double Y) segEnd)
    {
        double vx = segEnd.X - segStart.X;
        double vy = segEnd.Y - segStart.Y;
        double lenSq = (vx * vx) + (vy * vy);
        if (lenSq <= 0d)
        {
            double dx0 = point.X - segStart.X;
            double dy0 = point.Y - segStart.Y;
            return Math.Sqrt((dx0 * dx0) + (dy0 * dy0));
        }

        double t = (((point.X - segStart.X) * vx) + ((point.Y - segStart.Y) * vy)) / lenSq;
        if (t < 0d) t = 0d;
        else if (t > 1d) t = 1d;

        double projX = segStart.X + (t * vx);
        double projY = segStart.Y + (t * vy);
        double dx = point.X - projX;
        double dy = point.Y - projY;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    private static string? FindContainingGrid(
        (double X, double Y) point,
        IReadOnlyList<GridMaskEntry> grids,
        Func<(double X, double Y), (double Latitude, double Longitude)?> toGeographic)
    {
        (double Latitude, double Longitude) geographic = toGeographic(point)
            ?? throw new InvalidOperationException("The project's georeference can't place the online linework in its grids, so nothing was linked. Check the georeference.");

        foreach (GridMaskEntry grid in grids)
        {
            MeshBounds bounds = grid.Bounds;
            if (geographic.Latitude >= bounds.SouthLatitude && geographic.Latitude < bounds.NorthLatitude
                && geographic.Longitude >= bounds.WestLongitude && geographic.Longitude < bounds.EastLongitude)
            {
                return grid.GridId;
            }
        }

        return null;
    }

    private static bool TryGetCourtyardParentId(string? sourceId, out string? parentId)
    {
        parentId = null;
        if (string.IsNullOrEmpty(sourceId))
        {
            return false;
        }

        int markerIndex = sourceId!.LastIndexOf(CourtyardMarker, StringComparison.Ordinal);
        if (markerIndex <= 0)
        {
            return false;
        }

        string suffix = sourceId.Substring(markerIndex + CourtyardMarker.Length);
        if (!int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out int index) || index <= 0)
        {
            return false;
        }

        parentId = sourceId.Substring(0, markerIndex);
        return true;
    }

    private static Geometry? BuildAreaGeometry(
        GeometryFactory factory,
        PlateauContextOutlinesDxfWriter.AreaFeature feature,
        ICollection<string> warnings)
    {
        LinearRing? shell = CreateLinearRing(factory, feature.ExteriorRingMetres);
        if (shell is null)
        {
            warnings.Add($"Skipped invalid area '{feature.SourceId ?? feature.Layer}': exterior ring collapsed to fewer than 3 points.");
            return null;
        }

        List<LinearRing> holes = new List<LinearRing>(feature.InteriorRingsMetres.Count);
        foreach (IReadOnlyList<(double X, double Y)> interior in feature.InteriorRingsMetres)
        {
            LinearRing? hole = CreateLinearRing(factory, interior);
            if (hole is not null)
            {
                holes.Add(hole);
            }
        }

        try
        {
            Polygon polygon = factory.CreatePolygon(shell, holes.ToArray());
            if (polygon.IsEmpty)
            {
                return null;
            }

            Geometry repaired = polygon.IsValid ? polygon : polygon.Buffer(0d);
            return repaired.IsEmpty || repaired.Area <= AreaEpsilon ? null : repaired;
        }
        catch (Exception ex) when (ex is TopologyException || ex is ArgumentException || ex is InvalidOperationException)
        {
            warnings.Add($"Skipped invalid area '{feature.SourceId ?? feature.Layer}' ({ex.Message}).");
            return null;
        }
    }

    private static LinearRing? CreateLinearRing(GeometryFactory factory, IReadOnlyList<(double X, double Y)> points)
    {
        if (points.Count < 3)
        {
            return null;
        }

        List<Coordinate> coordinates = new List<Coordinate>(points.Count + 1);
        foreach ((double x, double y) in points)
        {
            Coordinate c = new Coordinate(x, y);
            if (coordinates.Count == 0 || !SameCoordinate(coordinates[coordinates.Count - 1], c))
            {
                coordinates.Add(c);
            }
        }

        while (coordinates.Count > 1 && SameCoordinate(coordinates[0], coordinates[coordinates.Count - 1]))
        {
            coordinates.RemoveAt(coordinates.Count - 1);
        }

        if (coordinates.Count < 3)
        {
            return null;
        }

        coordinates.Add(new Coordinate(coordinates[0]));
        return factory.CreateLinearRing(coordinates.ToArray());
    }

    private static LineString? BuildLineGeometry(GeometryFactory factory, PlateauContextOutlinesDxfWriter.LineFeature feature)
    {
        if (feature.VerticesMetres.Count < 2)
        {
            return null;
        }

        List<Coordinate> coordinates = new List<Coordinate>(feature.VerticesMetres.Count);
        foreach ((double x, double y) in feature.VerticesMetres)
        {
            Coordinate c = new Coordinate(x, y);
            if (coordinates.Count == 0 || !SameCoordinate(coordinates[coordinates.Count - 1], c))
            {
                coordinates.Add(c);
            }
        }

        return coordinates.Count >= 2 ? factory.CreateLineString(coordinates.ToArray()) : null;
    }

    private static void CollectPolygons(Geometry geometry, ICollection<Polygon> result)
    {
        if (geometry.IsEmpty)
        {
            return;
        }

        if (geometry is Polygon polygon)
        {
            if (polygon.Area > AreaEpsilon)
            {
                result.Add(polygon);
            }

            return;
        }

        if (geometry is GeometryCollection collection)
        {
            for (int i = 0; i < collection.NumGeometries; i++)
            {
                Geometry child = collection.GetGeometryN(i);
                if (!ReferenceEquals(child, geometry))
                {
                    CollectPolygons(child, result);
                }
            }
        }
    }

    private static void CollectLineStrings(Geometry geometry, ICollection<LineString> result)
    {
        if (geometry.IsEmpty)
        {
            return;
        }

        if (geometry is LineString lineString)
        {
            if (lineString.NumPoints >= 2 && lineString.Length > LengthEpsilon)
            {
                result.Add(lineString);
            }

            return;
        }

        if (geometry is GeometryCollection collection)
        {
            for (int i = 0; i < collection.NumGeometries; i++)
            {
                Geometry child = collection.GetGeometryN(i);
                if (!ReferenceEquals(child, geometry))
                {
                    CollectLineStrings(child, result);
                }
            }
        }
    }

    private static bool TryGetFeatureBounds2D(
        PlateauTilesetFeature feature,
        out double minX,
        out double minY,
        out double maxX,
        out double maxY)
    {
        minX = double.PositiveInfinity;
        minY = double.PositiveInfinity;
        maxX = double.NegativeInfinity;
        maxY = double.NegativeInfinity;
        bool any = false;

        foreach (PlateauTilesetTriangle tri in feature.Triangles)
        {
            AccumulatePoint(tri.A, ref minX, ref minY, ref maxX, ref maxY, ref any);
            AccumulatePoint(tri.B, ref minX, ref minY, ref maxX, ref maxY, ref any);
            AccumulatePoint(tri.C, ref minX, ref minY, ref maxX, ref maxY, ref any);
        }

        return any;
    }

    private static void AccumulatePoint(
        Vector3d point,
        ref double minX,
        ref double minY,
        ref double maxX,
        ref double maxY,
        ref bool any)
    {
        if (!IsFinite(point.X) || !IsFinite(point.Y))
        {
            return;
        }

        any = true;
        if (point.X < minX) minX = point.X;
        if (point.X > maxX) maxX = point.X;
        if (point.Y < minY) minY = point.Y;
        if (point.Y > maxY) maxY = point.Y;
    }

    private static Geometry BuildBoxGeometry(GeometryFactory factory, double minX, double minY, double maxX, double maxY)
    {
        bool flatX = Math.Abs(maxX - minX) <= LengthEpsilon;
        bool flatY = Math.Abs(maxY - minY) <= LengthEpsilon;
        if (flatX && flatY)
        {
            return factory.CreatePoint(new Coordinate((minX + maxX) / 2d, (minY + maxY) / 2d));
        }

        if (flatX || flatY)
        {
            return factory.CreateLineString(new[]
            {
                new Coordinate(minX, minY),
                new Coordinate(maxX, maxY)
            });
        }

        return factory.CreatePolygon(new[]
        {
            new Coordinate(minX, minY),
            new Coordinate(maxX, minY),
            new Coordinate(maxX, maxY),
            new Coordinate(minX, maxY),
            new Coordinate(minX, minY)
        });
    }

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    private static IReadOnlyList<(double X, double Y)> ToRing(IReadOnlyList<Coordinate> coordinates)
    {
        List<(double X, double Y)> ring = new List<(double X, double Y)>(coordinates.Count);
        foreach (Coordinate c in coordinates)
        {
            (double X, double Y) pt = (c.X, c.Y);
            if (ring.Count == 0 || !SamePoint(ring[ring.Count - 1], pt))
            {
                ring.Add(pt);
            }
        }

        while (ring.Count > 1 && SamePoint(ring[0], ring[ring.Count - 1]))
        {
            ring.RemoveAt(ring.Count - 1);
        }

        return ring.ToArray();
    }

    private static (double X, double Y) Centre(IReadOnlyList<(double X, double Y)> vertices)
    {
        if (vertices.Count == 0)
        {
            return (0d, 0d);
        }

        double minX = vertices[0].X;
        double maxX = minX;
        double minY = vertices[0].Y;
        double maxY = minY;
        for (int i = 1; i < vertices.Count; i++)
        {
            double x = vertices[i].X;
            double y = vertices[i].Y;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }

        return ((minX + maxX) / 2d, (minY + maxY) / 2d);
    }

    private static string? FormatPartSourceId(string? sourceId, int totalParts, int partIndex)
    {
        if (string.IsNullOrEmpty(sourceId) || totalParts <= 1)
        {
            return sourceId;
        }

        return string.Concat(sourceId, ":part", partIndex.ToString(CultureInfo.InvariantCulture));
    }

    private static void MarkAllIncomplete(IReadOnlyList<GridBucket> buckets)
    {
        for (int i = 0; i < buckets.Count; i++)
        {
            buckets[i].IsComplete = false;
        }
    }

    private static bool SameCoordinate(Coordinate left, Coordinate right) => left.X == right.X && left.Y == right.Y;

    private static bool SamePoint((double X, double Y) left, (double X, double Y) right) => left.X == right.X && left.Y == right.Y;

    private sealed class GridMaskEntry
    {
        public GridMaskEntry(
            string gridId,
            MeshBounds bounds,
            Geometry mask,
            (double X, double Y) southStart,
            (double X, double Y) southEnd,
            (double X, double Y) westStart,
            (double X, double Y) westEnd,
            (double X, double Y) northStart,
            (double X, double Y) northEnd,
            (double X, double Y) eastStart,
            (double X, double Y) eastEnd)
        {
            GridId = gridId;
            Bounds = bounds;
            Mask = mask;
            SouthStart = southStart;
            SouthEnd = southEnd;
            WestStart = westStart;
            WestEnd = westEnd;
            NorthStart = northStart;
            NorthEnd = northEnd;
            EastStart = eastStart;
            EastEnd = eastEnd;
        }

        public string GridId { get; }

        public MeshBounds Bounds { get; }

        public Geometry Mask { get; }

        public (double X, double Y) SouthStart { get; }

        public (double X, double Y) SouthEnd { get; }

        public (double X, double Y) WestStart { get; }

        public (double X, double Y) WestEnd { get; }

        public (double X, double Y) NorthStart { get; }

        public (double X, double Y) NorthEnd { get; }

        public (double X, double Y) EastStart { get; }

        public (double X, double Y) EastEnd { get; }
    }

    private sealed class GridBucket
    {
        public GridBucket(string gridId, string areaCode, bool isComplete)
        {
            GridId = gridId;
            AreaCode = areaCode;
            IsComplete = isComplete;
        }

        public string GridId { get; }

        public string AreaCode { get; }

        public bool IsComplete { get; set; }

        public List<PlateauContextOutlinesDxfWriter.OutlineFeature> Outlines { get; } = new();

        public List<PlateauContextOutlinesDxfWriter.AreaFeature> Areas { get; } = new();

        public List<PlateauContextOutlinesDxfWriter.LineFeature> Lines { get; } = new();
    }
}
