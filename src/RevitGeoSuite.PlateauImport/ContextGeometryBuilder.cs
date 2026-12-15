using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using NetTopologySuite.Algorithm.Locate;
using NetTopologySuite.Geometries;
using NetTopologySuite.Triangulate.Polygon;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.Mesh;
using RevitGeoSuite.Core.Plateau.Dem;
using RevitGeoSuite.Core.Plateau.Tiles3D;

namespace RevitGeoSuite.PlateauImport;

public sealed class ContextGeometryBuilder
{
    private const int Jgd2011GeographicEpsg = 6668;
    private const int Jgd2011CompoundHeightEpsg = 6697;
    private const double MetersToFeet = 1.0 / 0.3048d;
    private const double BridgePlanAreaEpsilon = 1e-6d;
    private const double BridgeMinorComponentAreaRatio = 0.05d;
    private const double MinimumUsableBuildingHeightMeters = 0.01d;
    private const double DegenerateTrianglePlanAreaTwice = 1e-12d;
    private readonly ICoordinateTransformer coordinateTransformer;

    public ContextGeometryBuilder(ICoordinateTransformer? coordinateTransformer = null)
    {
        this.coordinateTransformer = coordinateTransformer ?? new CoordinateTransformer(new CrsRegistry());
    }

    public ContextImportPlan BuildPlan(
        PlateauCityModel cityModel,
        PlateauImportReferenceContext referenceContext,
        PlateauGeometryImportMode geometryImportMode = PlateauGeometryImportMode.LightweightExtrusion)
    {
        if (cityModel is null)
        {
            throw new ArgumentNullException(nameof(cityModel));
        }

        PlateauFolderScanResult scanResult = new PlateauFolderScanResult
        {
            FolderPath = string.IsNullOrWhiteSpace(cityModel.SourcePath) ? string.Empty : (Path.GetDirectoryName(cityModel.SourcePath) ?? string.Empty),
            CityModels = new[] { cityModel }
        };
        return BuildPlan(scanResult, referenceContext, null, null, geometryImportMode);
    }

    public ContextImportPlan BuildPlan(
        PlateauFolderScanResult scanResult,
        PlateauImportReferenceContext referenceContext,
        IReadOnlyCollection<PlateauFeatureType>? selectedFeatureTypes,
        IReadOnlyCollection<string>? selectedTileIds,
        PlateauGeometryImportMode geometryImportMode = PlateauGeometryImportMode.LightweightExtrusion)
    {
        if (scanResult is null)
        {
            throw new ArgumentNullException(nameof(scanResult));
        }

        if (referenceContext is null)
        {
            throw new ArgumentNullException(nameof(referenceContext));
        }

        List<ResolvedContextFeature> resolvedFeatures = ResolveFeatures(scanResult);
        HashSet<PlateauFeatureType> selectedTypes = CreateSelectedTypeSet(resolvedFeatures, selectedFeatureTypes);
        HashSet<string> selectedTiles = CreateSelectedTileSet(resolvedFeatures, selectedTileIds);
        Dictionary<PlateauFeatureType, HashSet<string>> tilesByFeatureType = BuildTilesByFeatureType(resolvedFeatures);
        Dictionary<PlateauCityModel, TransformStrategy> transformStrategies = CreateTransformStrategies(scanResult.CityModels, referenceContext);
        Geometry? landUseClipRegion = BuildLandUseClipRegion(selectedTiles, referenceContext);

        List<ContextShapePlan> shapes = new List<ContextShapePlan>(resolvedFeatures.Count);
        List<string> warnings = new List<string>(scanResult.WarningMessages);
        var skipped = new List<(string TileId, PlateauFeatureType Type)>();
        // A rejected ring has no usable coordinates. Protect every selected child
        // that depends on its parent for that kind, keeping other tiles independent.
        foreach (PlateauCityModel model in scanResult.CityModels)
        {
            string tile = model.FileTileId ?? Path.GetFileNameWithoutExtension(model.SourcePath) ?? string.Empty;
            if (!IsTileSelected(tile, selectedTiles)) continue;
            foreach (var kind in model.RejectedFeatureTypes)
            {
                if (!selectedTypes.Contains(kind)) continue;
                var affected = IsParentFallbackTile(tile, selectedTiles)
                    ? GetUncoveredSelectedChildren(tile, kind, selectedTiles, tilesByFeatureType)
                    : new[] { tile };
                foreach (string id in affected)
                {
                    skipped.Add((id, kind));
                    warnings.Add($"Kept existing {kind} in tile {id} because a source feature has no usable geometry.");
                }
            }
        }
        ParentFallbackScope parentScope = new ParentFallbackScope(this, referenceContext, skipped);
        int sourceFeatureCount = 0;
        int preparedSurfaceCount = 0;
        int preparedTriangleCount = 0;

        DemSampler? reliefSampler = null;
        if (geometryImportMode == PlateauGeometryImportMode.LightweightMassOnRelief)
        {
            // The sampler reads every scanned DEM, whether or not Relief is also an output theme.
            HashSet<PlateauFeatureType> reliefOnly = new HashSet<PlateauFeatureType> { PlateauFeatureType.Relief };
            reliefSampler = TryBuildReliefSampler(resolvedFeatures, reliefOnly, selectedTiles, tilesByFeatureType, transformStrategies, referenceContext, warnings, new List<string>());
        }

        foreach (ResolvedContextFeature resolvedFeature in resolvedFeatures)
        {
            PlateauCityModel cityModel = resolvedFeature.CityModel;
            PlateauContextFeature feature = resolvedFeature.Feature;
            string tileId = resolvedFeature.TileId;
            if (!selectedTypes.Contains(feature.FeatureType) || !IsTileSelected(tileId, selectedTiles))
            {
                continue;
            }

            // A 6-digit parent file stands in for the selected 8-digit children that have no file of
            // their own for this type. Everything it yields belongs to one of those children.
            IReadOnlyList<string>? uncoveredChildren = null;
            if (IsParentFallbackTile(tileId, selectedTiles))
            {
                uncoveredChildren = GetUncoveredSelectedChildren(tileId, feature.FeatureType, selectedTiles, tilesByFeatureType);
                if (uncoveredChildren.Count == 0)
                {
                    continue;
                }
            }

            sourceFeatureCount++;
            TransformStrategy transformStrategy = transformStrategies[cityModel];
            if (geometryImportMode == PlateauGeometryImportMode.DetailedDirectShape)
            {
                if (uncoveredChildren is not null)
                {
                    foreach (ContextShapePlan childShape in BuildParentFallbackDetailedShapes(feature, cityModel.SourcePath, transformStrategy, referenceContext, tileId, uncoveredChildren, parentScope, warnings))
                    {
                        shapes.Add(childShape);
                        preparedSurfaceCount += childShape.SurfaceCount;
                        preparedTriangleCount += childShape.Triangles.Count;
                    }

                    continue;
                }

                if (TryBuildDetailedShape(feature, cityModel.SourcePath, transformStrategy, referenceContext, tileId, warnings, null, out ContextShapePlan? shape))
                {
                    shapes.Add(shape!);
                    preparedSurfaceCount += shape!.SurfaceCount;
                    preparedTriangleCount += shape.Triangles.Count;
                }

                if (shape is null || shape.SurfaceCount < feature.GeometrySurfaces.Count)
                {
                    skipped.Add((tileId, feature.FeatureType));
                }

                continue;
            }

            if (feature.FeatureType == PlateauFeatureType.Bridge
                && TryBuildBridgeFootprintShapes(
                    feature,
                    cityModel,
                    transformStrategy,
                    referenceContext,
                    tileId,
                    uncoveredChildren is null ? null : footprint => parentScope.ResolveOwner(RepresentativePoint(footprint), uncoveredChildren, feature.FeatureType),
                    warnings,
                    out IReadOnlyCollection<ContextShapePlan> bridgeShapes))
            {
                shapes.AddRange(bridgeShapes);
                continue;
            }

            PlateauCoordinate3D[] ring = NormalizeRing(feature.ExteriorRing);
            if (ring.Length < 3)
            {
                warnings.Add($"Skipped {BuildFeatureLabel(feature, cityModel.SourcePath, tileId)} because it has no usable horizontal footprint for lightweight extrusion.");
                RecordFailedFeature(feature, transformStrategy, tileId, uncoveredChildren, parentScope, skipped);
                continue;
            }

            PlateauCoordinate3D[] transformedRing = new PlateauCoordinate3D[ring.Length];
            for (int index = 0; index < ring.Length; index++)
            {
                transformedRing[index] = TransformPoint(ring[index], transformStrategy);
            }

            List<PlateauCoordinate3D[]> transformedInteriorRings = TransformInteriorRings(
                feature.InteriorRings,
                transformStrategy);

            List<(string TileId, ClippedFootprintPart Part)> placedParts = new List<(string TileId, ClippedFootprintPart Part)>();
            if (uncoveredChildren is not null)
            {
                if (ShouldClipParentMeshFeature(feature.FeatureType))
                {
                    Geometry? polygon = TryBuildNtsPolygon(new GeometryFactory(), transformedRing, transformedInteriorRings);
                    if (polygon is null || polygon.IsEmpty)
                    {
                        RecordFailedFeature(feature, transformStrategy, tileId, uncoveredChildren, parentScope, skipped);
                        continue;
                    }

                    foreach (ChildClipRegion region in parentScope.Regions(uncoveredChildren, feature.FeatureType))
                    {
                        if (!TryIntersectParts(polygon, region.Region, transformedRing, out List<ClippedFootprintPart> childParts))
                        {
                            parentScope.Protect(region.TileId, feature.FeatureType);
                            continue;
                        }

                        placedParts.AddRange(childParts.Select(part => (region.TileId, part)));
                    }
                }
                else
                {
                    string? owner = parentScope.ResolveOwner(RepresentativePoint(transformedRing), uncoveredChildren, feature.FeatureType);
                    if (owner is not null)
                    {
                        placedParts.Add((owner, new ClippedFootprintPart(transformedRing, transformedInteriorRings)));
                    }
                }

                // Parts outside every uncovered child belong to other meshes: excluded, not skipped.
                if (placedParts.Count == 0)
                {
                    continue;
                }
            }
            else
            {
                IReadOnlyList<ClippedFootprintPart> clippedParts = ShouldClipToTileGrid(feature.FeatureType)
                    ? ClipPolygonRings(transformedRing, transformedInteriorRings, landUseClipRegion)
                    : new[] { new ClippedFootprintPart(transformedRing, transformedInteriorRings) };
                if (clippedParts.Count == 0)
                {
                    skipped.Add((tileId, feature.FeatureType));
                    continue;
                }

                placedParts.AddRange(clippedParts.Select(part => (tileId, part)));
            }

            (double minimumHeightMeters, double defaultHeightMeters) = GetHeightParameters(feature.FeatureType);
            (double baseElevationMeters, double heightMeters) = ResolveElevationAndHeight(
                feature,
                cityModel,
                transformedRing,
                minimumHeightMeters,
                defaultHeightMeters,
                warnings);

            if (geometryImportMode == PlateauGeometryImportMode.LightweightMassOnRelief
                && reliefSampler is not null
                && feature.FeatureType == PlateauFeatureType.Building)
            {
                double centroidX = 0d;
                double centroidY = 0d;
                for (int index = 0; index < transformedRing.Length; index++)
                {
                    centroidX += transformedRing[index].X;
                    centroidY += transformedRing[index].Y;
                }
                centroidX /= transformedRing.Length;
                centroidY /= transformedRing.Length;
                double groundZ = reliefSampler.SampleElevationOrNearest(centroidX, centroidY, out bool exactSample);
                if (!exactSample)
                {
                    warnings.Add(string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}: footprint centroid was outside the Relief hull; using nearest-triangle elevation {1:F2} m.",
                        BuildFeatureLabel(feature, cityModel.SourcePath, tileId),
                        groundZ));
                }
                baseElevationMeters = groundZ;
            }

            int clippedPartIndex = 0;
            foreach ((string partTileId, ClippedFootprintPart part) in placedParts)
            {
                clippedPartIndex++;
                PlateauCoordinate3D[] partRing = part.ExteriorRing;
                (double XFeet, double YFeet)[] footprintPointsFeet = new (double XFeet, double YFeet)[partRing.Length];
                for (int index = 0; index < partRing.Length; index++)
                {
                    footprintPointsFeet[index] = ToLocalFeet(partRing[index], referenceContext);
                }

                IReadOnlyCollection<IReadOnlyCollection<(double XFeet, double YFeet)>> interiorFootprintRingsFeet =
                    ConvertInteriorRingsToLocalFeet(part.InteriorRings, referenceContext);

                string sourceFeatureId = string.IsNullOrWhiteSpace(feature.Id) ? Guid.NewGuid().ToString("N") : feature.Id;
                if (placedParts.Count > 1)
                {
                    sourceFeatureId = string.Concat(sourceFeatureId, ":part", clippedPartIndex.ToString(CultureInfo.InvariantCulture));
                }

                shapes.Add(new ContextShapePlan
                {
                    DisplayName = string.IsNullOrWhiteSpace(feature.Name) ? feature.Id : feature.Name,
                    SourceFeatureId = sourceFeatureId,
                    FeatureType = feature.FeatureType,
                    TileId = partTileId,
                    SourceFilePath = cityModel.SourcePath,
                    GeometryMode = PlateauGeometryImportMode.LightweightExtrusion,
                    FootprintPointsFeet = footprintPointsFeet,
                    InteriorFootprintRingsFeet = interiorFootprintRingsFeet,
                    BaseElevationFeet = ToLocalElevationFeet(baseElevationMeters, referenceContext),
                    HeightFeet = heightMeters * MetersToFeet,
                    ClassCode = feature.ClassCode,
                    ClassName = feature.ClassName
                });
            }
        }

        return new ContextImportPlan
        {
            SourceFolderPath = scanResult.FolderPath,
            ReferenceContext = referenceContext,
            GeometryImportMode = geometryImportMode,
            SourceModels = scanResult.CityModels,
            SelectedFeatureTypes = selectedTypes.OrderBy(type => type).ToArray(),
            SelectedTileIds = selectedTiles.OrderBy(tileId => tileId, StringComparer.Ordinal).ToArray(),
            Shapes = shapes,
            WarningMessages = warnings,
            UnreadableFilePaths = scanResult.UnreadableFilePaths ?? Array.Empty<string>(),
            IncompleteScan = scanResult.WarningMessages.Count > 0 || scanResult.IsPartialPackage,
            SkippedFeatures = skipped,
            SourceFeatureCount = sourceFeatureCount,
            PreparedSurfaceCount = preparedSurfaceCount,
            PreparedTriangleCount = preparedTriangleCount
        };
    }

    /// <summary>
    /// Builds a <see cref="DemSampler"/> from the Relief (dem) surfaces in <paramref name="scanResult"/>,
    /// in the model's projected CRS. Reuses the same feature-resolution and transform pipeline as
    /// <see cref="BuildPlan(PlateauFolderScanResult, PlateauImportReferenceContext, IReadOnlyCollection{PlateauFeatureType}?, IReadOnlyCollection{string}?, PlateauGeometryImportMode)"/>,
    /// so ground sampled here lines up exactly with imported context geometry. Returns <c>null</c>
    /// when the selection contains no Relief surfaces.
    /// </summary>
    public DemSampler? BuildReliefSampler(
        PlateauFolderScanResult scanResult,
        PlateauImportReferenceContext referenceContext,
        IReadOnlyCollection<string>? selectedTileIds,
        ICollection<string> warnings)
    {
        if (scanResult is null) throw new ArgumentNullException(nameof(scanResult));
        if (referenceContext is null) throw new ArgumentNullException(nameof(referenceContext));
        if (warnings is null) throw new ArgumentNullException(nameof(warnings));

        List<ResolvedContextFeature> resolvedFeatures = ResolveFeatures(scanResult);
        HashSet<string> selectedTiles = CreateSelectedTileSet(resolvedFeatures, selectedTileIds);
        Dictionary<PlateauFeatureType, HashSet<string>> tilesByFeatureType = BuildTilesByFeatureType(resolvedFeatures);
        Dictionary<PlateauCityModel, TransformStrategy> transformStrategies = CreateTransformStrategies(scanResult.CityModels, referenceContext);
        HashSet<PlateauFeatureType> reliefOnly = new HashSet<PlateauFeatureType> { PlateauFeatureType.Relief };

        // Terrain that the selection asked for but the scan could not deliver. The ground import must not
        // replace complete terrain with what is left, so each gap travels with the sampler.
        List<string> gaps = new List<string>();
        if (scanResult.IsPartialPackage)
        {
            gaps.Add("This folder is a grid download with only some of its source's grids, so it can't show that the ground is complete. Import the ground from a complete package or from the online terrain.");
        }

        foreach (string path in scanResult.UnreadableFilePaths)
        {
            gaps.Add(string.Format(
                CultureInfo.InvariantCulture,
                "Could not read '{0}', so its terrain is missing. Fix the file or download it again, or leave its tiles out of the selection.",
                Path.GetFileName(path)));
        }

        foreach (PlateauCityModel model in scanResult.CityModels)
        {
            string tile = model.FileTileId ?? Path.GetFileNameWithoutExtension(model.SourcePath) ?? string.Empty;
            if (!model.RejectedFeatureTypes.Contains(PlateauFeatureType.Relief) || !IsTileSelected(tile, selectedTiles)) continue;
            if (IsParentFallbackTile(tile, selectedTiles)
                && GetUncoveredSelectedChildren(tile, PlateauFeatureType.Relief, selectedTiles, tilesByFeatureType).Count == 0)
            {
                continue;
            }

            gaps.Add(string.Format(
                CultureInfo.InvariantCulture,
                "Some terrain in '{0}' has no usable geometry, so part of the ground is missing. Fix the file or download it again, or leave tile {1} out of the selection.",
                Path.GetFileName(model.SourcePath),
                tile));
        }

        return TryBuildReliefSampler(resolvedFeatures, reliefOnly, selectedTiles, tilesByFeatureType, transformStrategies,
            referenceContext, warnings, gaps, requireCoverage: selectedTileIds is { Count: > 0 });
    }

    private const int MaxReliefTriangles = 10_000_000;

    private (double MinX, double MinY, double MaxX, double MaxY)? ComputeSelectedTileBounds(
        ISet<string> selectedTiles,
        PlateauImportReferenceContext referenceContext)
    {
        JapanMeshCalculator meshCalculator = new JapanMeshCalculator();
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        bool any = false;

        foreach (string tileId in selectedTiles)
        {
            string trimmed = tileId?.Trim() ?? string.Empty;
            if (trimmed.Length != 6 && trimmed.Length != 8) continue;

            bool allDigits = true;
            for (int i = 0; i < trimmed.Length; i++)
            {
                if (!char.IsDigit(trimmed[i])) { allDigits = false; break; }
            }
            if (!allDigits) continue;

            MeshBounds meshBounds;
            try
            {
                meshBounds = meshCalculator.GetBounds(new MeshCode { Value = trimmed });
            }
            catch (ArgumentException)
            {
                continue;
            }

            try
            {
                ProjectedCoordinate sw = coordinateTransformer.Project(
                    new GeographicCoordinate(meshBounds.SouthLatitude, meshBounds.WestLongitude),
                    referenceContext.ProjectCrs);
                ProjectedCoordinate ne = coordinateTransformer.Project(
                    new GeographicCoordinate(meshBounds.NorthLatitude, meshBounds.EastLongitude),
                    referenceContext.ProjectCrs);

                double loX = Math.Min(sw.Easting, ne.Easting);
                double hiX = Math.Max(sw.Easting, ne.Easting);
                double loY = Math.Min(sw.Northing, ne.Northing);
                double hiY = Math.Max(sw.Northing, ne.Northing);

                if (loX < minX) minX = loX;
                if (loY < minY) minY = loY;
                if (hiX > maxX) maxX = hiX;
                if (hiY > maxY) maxY = hiY;
                any = true;
            }
            catch
            {
            }
        }

        return any ? (minX, minY, maxX, maxY) : null;
    }

    private DemSampler? TryBuildReliefSampler(
        IReadOnlyList<ResolvedContextFeature> resolvedFeatures,
        ISet<PlateauFeatureType> selectedTypes,
        ISet<string> selectedTiles,
        IReadOnlyDictionary<PlateauFeatureType, HashSet<string>> tilesByFeatureType,
        IReadOnlyDictionary<PlateauCityModel, TransformStrategy> transformStrategies,
        PlateauImportReferenceContext referenceContext,
        ICollection<string> warnings,
        List<string> gaps,
        bool requireCoverage = false)
    {
        // Ground is replaced as a whole. A file match alone doesn't prove that its parent DEM
        // yielded any terrain in a particular selected child after clipping and subsampling.
        HashSet<string>? uncovered = requireCoverage ? new HashSet<string>(selectedTiles, StringComparer.Ordinal) : null;
        (double MinX, double MinY, double MaxX, double MaxY)? defaultClipBounds = ComputeSelectedTileBounds(selectedTiles, referenceContext);
        List<(string TileId, PlateauFeatureType Type)> unbuildableRegions = new List<(string TileId, PlateauFeatureType Type)>();
        ParentFallbackScope parentScope = new ParentFallbackScope(this, referenceContext, unbuildableRegions);

        int totalCount = 0;
        foreach (ResolvedContextFeature resolvedFeature in resolvedFeatures)
        {
            PlateauContextFeature feature = resolvedFeature.Feature;
            if (feature.FeatureType != PlateauFeatureType.Relief) continue;
            if (!selectedTypes.Contains(feature.FeatureType) || !IsTileSelected(resolvedFeature.TileId, selectedTiles)) continue;
            if (IsParentFallbackTile(resolvedFeature.TileId, selectedTiles)
                && GetUncoveredSelectedChildren(resolvedFeature.TileId, PlateauFeatureType.Relief, selectedTiles, tilesByFeatureType).Count == 0)
            {
                continue;
            }

            foreach (PlateauGeometrySurface surface in feature.GeometrySurfaces)
            {
                PlateauCoordinate3D[] ring = NormalizeRing(surface.ExteriorRing);
                if (ring.Length < 3) continue;
                totalCount += ring.Length - 2;
            }
        }

        if (totalCount == 0)
        {
            warnings.Add("Mass on Relief mode is selected but no Relief surfaces were found in the selection; falling back to building min-Z elevation.");
            return null;
        }

        int stride = totalCount > MaxReliefTriangles ? (totalCount + MaxReliefTriangles - 1) / MaxReliefTriangles : 1;
        int capacity = stride > 1 ? MaxReliefTriangles : totalCount;
        List<(Vector3d A, Vector3d B, Vector3d C)> triangles = new List<(Vector3d, Vector3d, Vector3d)>(capacity);
        int emitted = 0;
        int skippedOutside = 0;
        int failedClips = 0;
        int cursor = 0;
        List<(Point3 A, Point3 B, Point3 C)> clippedTriangles = new List<(Point3 A, Point3 B, Point3 C)>();

        foreach (ResolvedContextFeature resolvedFeature in resolvedFeatures)
        {
            PlateauContextFeature feature = resolvedFeature.Feature;
            if (feature.FeatureType != PlateauFeatureType.Relief) continue;
            if (!selectedTypes.Contains(feature.FeatureType) || !IsTileSelected(resolvedFeature.TileId, selectedTiles)) continue;

            // Parent relief is clipped to each uncovered child, so it never overlaps a child's own DEM.
            IReadOnlyList<ChildClipRegion>? childRegions = null;
            if (IsParentFallbackTile(resolvedFeature.TileId, selectedTiles))
            {
                IReadOnlyList<string> uncoveredChildren = GetUncoveredSelectedChildren(
                    resolvedFeature.TileId,
                    PlateauFeatureType.Relief,
                    selectedTiles,
                    tilesByFeatureType);
                if (uncoveredChildren.Count == 0)
                {
                    continue;
                }

                childRegions = parentScope.Regions(uncoveredChildren, PlateauFeatureType.Relief);
            }

            TransformStrategy transformStrategy = transformStrategies[resolvedFeature.CityModel];
            foreach (PlateauGeometrySurface surface in feature.GeometrySurfaces)
            {
                PlateauCoordinate3D[] ring = NormalizeRing(surface.ExteriorRing);
                if (ring.Length < 3) continue;

                Vector3d[] transformed = new Vector3d[ring.Length];
                for (int index = 0; index < ring.Length; index++)
                {
                    PlateauCoordinate3D projected = TransformPoint(ring[index], transformStrategy);
                    transformed[index] = new Vector3d(projected.X, projected.Y, projected.Z);
                }

                for (int i = 1; i < transformed.Length - 1; i++)
                {
                    if (childRegions is not null)
                    {
                        if (cursor++ % stride != 0)
                        {
                            continue;
                        }

                        int before = triangles.Count;
                        foreach (ChildClipRegion region in childRegions)
                        {
                            clippedTriangles.Clear();
                            if (!TryClipTriangle(ToPoint3(transformed[0]), ToPoint3(transformed[i]), ToPoint3(transformed[i + 1]), region, clippedTriangles))
                            {
                                failedClips++;
                                continue;
                            }

                            foreach ((Point3 a, Point3 b, Point3 c) in clippedTriangles)
                            {
                                AddTriangle(region.TileId, ToVector3d(a), ToVector3d(b), ToVector3d(c));
                            }
                        }

                        emitted += triangles.Count - before;
                        if (triangles.Count == before)
                        {
                            skippedOutside++;
                        }

                        continue;
                    }

                    if (defaultClipBounds.HasValue)
                    {
                        double cx = (transformed[0].X + transformed[i].X + transformed[i + 1].X) / 3.0;
                        double cy = (transformed[0].Y + transformed[i].Y + transformed[i + 1].Y) / 3.0;
                        if (cx < defaultClipBounds.Value.MinX || cx > defaultClipBounds.Value.MaxX ||
                            cy < defaultClipBounds.Value.MinY || cy > defaultClipBounds.Value.MaxY)
                        {
                            skippedOutside++;
                            continue;
                        }
                    }

                    if (cursor % stride == 0)
                    {
                        if (AddTriangle(resolvedFeature.TileId, transformed[0], transformed[i], transformed[i + 1])) emitted++;
                    }
                    cursor++;
                }
            }
        }

        foreach (string tileId in unbuildableRegions.Select(region => region.TileId).Distinct(StringComparer.Ordinal))
        {
            string message = string.Format(
                CultureInfo.InvariantCulture,
                "Could not compute the extent of mesh {0}; its parent-mesh relief was not used.",
                tileId);
            warnings.Add(message);
            gaps.Add(message + " Select tiles that have their own DEM file, or check the mesh code.");
        }

        if (failedClips > 0)
        {
            string message = string.Format(
                CultureInfo.InvariantCulture,
                "Could not clip {0:N0} parent-mesh relief triangles to their selected mesh; they were left out.",
                failedClips);
            warnings.Add(message);
            gaps.Add(message + " Select the parent mesh itself, or tiles that have their own DEM file.");
        }

        if (stride > 1)
        {
            warnings.Add(string.Format(
                CultureInfo.InvariantCulture,
                "Relief data contained {0:N0} triangles; subsampled to {1:N0} (1 in {2}) to stay within memory limits. Ground elevation is uniformly covered but coarser.",
                totalCount,
                emitted,
                stride));
        }

        if (skippedOutside > 0)
        {
            warnings.Add(string.Format(
                CultureInfo.InvariantCulture,
                "Skipped {0:N0} relief triangles outside the selected tile bounds.",
                skippedOutside));
        }

        if (triangles.Count == 0)
        {
            warnings.Add("No relief triangles fell within the selected tile bounds; falling back to building min-Z elevation.");
            return null;
        }

        if (uncovered is { Count: > 0 } && gaps.Count == 0)
        {
            string missing = string.Join(", ", uncovered.OrderBy(id => id, StringComparer.Ordinal));
            gaps.Add($"No usable terrain in mesh {missing}. Supply DEM data for the missing meshes or leave them out of the selection.");
        }

        return new DemSampler(triangles, gaps: gaps);

        bool AddTriangle(string tile, Vector3d a, Vector3d b, Vector3d c)
        {
            if (!DemSampler.IsUsableTriangle(a, b, c)) return false;
            triangles.Add((a, b, c));
            if (uncovered is { Count: > 0 })
            {
                uncovered.Remove(tile);
                if (tile.Length > 6 && uncovered.Count > 0) uncovered.Remove(tile.Substring(0, 6));
            }
            return true;
        }
    }

    private bool TryBuildBridgeFootprintShapes(
        PlateauContextFeature feature,
        PlateauCityModel cityModel,
        TransformStrategy transformStrategy,
        PlateauImportReferenceContext referenceContext,
        string tileId,
        Func<Geometry, string?>? resolveParentOwner,
        ICollection<string> warnings,
        out IReadOnlyCollection<ContextShapePlan> shapes)
    {
        shapes = Array.Empty<ContextShapePlan>();
        IReadOnlyCollection<PlateauGeometrySurface> sourceSurfaces = GetHighestLodSurfaces(feature.GeometrySurfaces);
        if (sourceSurfaces.Count == 0)
        {
            return false;
        }

        GeometryFactory geometryFactory = new GeometryFactory();
        List<Geometry> surfacePolygons = new List<Geometry>(sourceSurfaces.Count);
        List<PlateauCoordinate3D> transformedElevationPoints = new List<PlateauCoordinate3D>();
        foreach (PlateauGeometrySurface surface in sourceSurfaces)
        {
            PlateauCoordinate3D[] ring = NormalizeRing(surface.ExteriorRing);
            if (ring.Length < 3)
            {
                continue;
            }

            PlateauCoordinate3D[] transformedRing = new PlateauCoordinate3D[ring.Length];
            for (int index = 0; index < ring.Length; index++)
            {
                transformedRing[index] = TransformPoint(ring[index], transformStrategy);
            }

            List<PlateauCoordinate3D[]> transformedInteriors = TransformInteriorRings(surface.InteriorRings, transformStrategy);
            Geometry? polygon = CreateBridgeSurfacePolygon(geometryFactory, transformedRing, transformedInteriors);
            if (polygon is null || polygon.IsEmpty)
            {
                continue;
            }

            AddPolygonalGeometries(polygon, surfacePolygons);
            transformedElevationPoints.AddRange(transformedRing);
        }

        if (surfacePolygons.Count == 0)
        {
            return false;
        }

        Geometry unioned;
        try
        {
            unioned = geometryFactory.CreateGeometryCollection(surfacePolygons.ToArray()).Union();
        }
        catch (Exception ex) when (ex is TopologyException || ex is ArgumentException || ex is InvalidOperationException)
        {
            warnings.Add($"Bridge footprint dissolve failed for {BuildFeatureLabel(feature, cityModel.SourcePath, tileId)} ({ex.Message}); using separate valid surface footprints.");
            unioned = geometryFactory.CreateGeometryCollection(surfacePolygons.ToArray());
        }

        List<Polygon> footprintPolygons = new List<Polygon>();
        AddPolygons(unioned, footprintPolygons);
        if (footprintPolygons.Count == 0)
        {
            return false;
        }

        footprintPolygons.Sort(CompareBridgeFootprintPolygons);

        // A bridge from a parent mesh stays whole and belongs to the child that holds its largest deck.
        if (resolveParentOwner is not null)
        {
            string? owner = resolveParentOwner(footprintPolygons[0]);
            if (owner is null)
            {
                return true;
            }

            tileId = owner;
        }
        double largestArea = footprintPolygons[0].Area;
        List<Polygon> selectedPolygons = new List<Polygon>(footprintPolygons.Count);
        for (int index = 0; index < footprintPolygons.Count; index++)
        {
            Polygon polygon = footprintPolygons[index];
            if (polygon.Area <= BridgePlanAreaEpsilon)
            {
                continue;
            }

            if (index == 0 || polygon.Area >= largestArea * BridgeMinorComponentAreaRatio)
            {
                selectedPolygons.Add(polygon);
            }
        }

        if (selectedPolygons.Count == 0)
        {
            selectedPolygons.Add(footprintPolygons[0]);
        }

        (double minimumHeightMeters, double defaultHeightMeters) = GetHeightParameters(feature.FeatureType);
        (double baseElevationMeters, double heightMeters) = ResolveElevationAndHeight(
            feature,
            cityModel,
            transformedElevationPoints,
            minimumHeightMeters,
            defaultHeightMeters,
            warnings);

        List<ContextShapePlan> bridgeShapes = new List<ContextShapePlan>(selectedPolygons.Count);
        bool needsSuffix = selectedPolygons.Count > 1;
        for (int index = 0; index < selectedPolygons.Count; index++)
        {
            Polygon polygon = selectedPolygons[index];
            (double XFeet, double YFeet)[] footprintPointsFeet = BuildFootprintPointsFeet(polygon, referenceContext);
            if (footprintPointsFeet.Length < 3)
            {
                continue;
            }

            IReadOnlyCollection<IReadOnlyCollection<(double XFeet, double YFeet)>> interiorFootprintRingsFeet =
                BuildInteriorFootprintRingsFeet(polygon, referenceContext);

            string sourceFeatureId = string.IsNullOrWhiteSpace(feature.Id) ? Guid.NewGuid().ToString("N") : feature.Id;
            string displayName = string.IsNullOrWhiteSpace(feature.Name) ? sourceFeatureId : feature.Name;
            if (needsSuffix)
            {
                sourceFeatureId = string.Format(CultureInfo.InvariantCulture, "{0}::{1}", sourceFeatureId, index + 1);
                displayName = string.Format(CultureInfo.InvariantCulture, "{0} [{1}]", displayName, index + 1);
            }

            bridgeShapes.Add(new ContextShapePlan
            {
                DisplayName = displayName,
                SourceFeatureId = sourceFeatureId,
                FeatureType = feature.FeatureType,
                TileId = tileId,
                SourceFilePath = cityModel.SourcePath,
                GeometryMode = PlateauGeometryImportMode.LightweightExtrusion,
                FootprintPointsFeet = footprintPointsFeet,
                InteriorFootprintRingsFeet = interiorFootprintRingsFeet,
                BaseElevationFeet = ToLocalElevationFeet(baseElevationMeters, referenceContext),
                HeightFeet = heightMeters * MetersToFeet,
                ClassCode = feature.ClassCode,
                ClassName = feature.ClassName
            });
        }

        shapes = bridgeShapes;
        return bridgeShapes.Count > 0;
    }

    private bool TryBuildDetailedShape(
        PlateauContextFeature feature,
        string sourcePath,
        TransformStrategy transformStrategy,
        PlateauImportReferenceContext referenceContext,
        string tileId,
        ICollection<string> warnings,
        List<int>? triangleSurfaceOrdinals,
        out ContextShapePlan? shape)
    {
        shape = null;
        List<ContextShapeTriangle> triangles = new List<ContextShapeTriangle>();
        int importedSurfaceCount = 0;
        int surfaceOrdinal = -1;
        foreach (PlateauGeometrySurface surface in feature.GeometrySurfaces)
        {
            surfaceOrdinal++;
            PlateauCoordinate3D[] normalizedRing = NormalizeRing(surface.ExteriorRing);
            if (normalizedRing.Length < 3)
            {
                continue;
            }

            List<ContextShapePoint3D> localPoints = new List<ContextShapePoint3D>(normalizedRing.Length);
            for (int index = 0; index < normalizedRing.Length; index++)
            {
                PlateauCoordinate3D transformedPoint = TransformPoint(normalizedRing[index], transformStrategy);
                localPoints.Add(ToLocalPointFeet(transformedPoint, referenceContext));
            }

            if (localPoints.Count < 3)
            {
                warnings.Add($"Skipped a detailed surface for {BuildFeatureLabel(feature, sourcePath, tileId)} because it collapsed below the minimum point count after coordinate conversion.");
                continue;
            }

            List<List<ContextShapePoint3D>> interiorPointRings = new List<List<ContextShapePoint3D>>();
            foreach (IReadOnlyCollection<PlateauCoordinate3D> interiorRing in surface.InteriorRings)
            {
                PlateauCoordinate3D[] normalizedInteriorRing = NormalizeRing(interiorRing);
                if (normalizedInteriorRing.Length < 3)
                {
                    continue;
                }

                List<ContextShapePoint3D> localInteriorPoints = new List<ContextShapePoint3D>(normalizedInteriorRing.Length);
                for (int index = 0; index < normalizedInteriorRing.Length; index++)
                {
                    PlateauCoordinate3D transformedPoint = TransformPoint(normalizedInteriorRing[index], transformStrategy);
                    localInteriorPoints.Add(ToLocalPointFeet(transformedPoint, referenceContext));
                }

                if (localInteriorPoints.Count >= 3)
                {
                    interiorPointRings.Add(localInteriorPoints);
                }
            }

            IReadOnlyCollection<ContextShapeTriangle> surfaceTriangles;
            int keptHoleCount = 0;
            bool triangulated = interiorPointRings.Count > 0
                ? PlateauPolygonTriangulator.TryTriangulate(localPoints, interiorPointRings, out surfaceTriangles, out keptHoleCount)
                : PlateauPolygonTriangulator.TryTriangulate(localPoints, out surfaceTriangles);
            if (!triangulated)
            {
                warnings.Add($"Skipped a detailed surface for {BuildFeatureLabel(feature, sourcePath, tileId)} because the polygon could not be triangulated safely.");
                continue;
            }

            // An opt-in theme never fills a hole it can't keep: the surface counts as lost, which protects earlier shapes.
            if (keptHoleCount < surface.InteriorRings.Count && feature.FeatureType.IsExtendedLocalTheme())
            {
                warnings.Add($"Skipped a detailed surface for {BuildFeatureLabel(feature, sourcePath, tileId)} because {surface.InteriorRings.Count - keptHoleCount} of its holes have no usable area.");
                continue;
            }

            triangles.AddRange(surfaceTriangles);
            triangleSurfaceOrdinals?.AddRange(Enumerable.Repeat(surfaceOrdinal, surfaceTriangles.Count));
            importedSurfaceCount++;
        }

        if (triangles.Count == 0)
        {
            warnings.Add($"Skipped {BuildFeatureLabel(feature, sourcePath, tileId)} because none of its detailed surfaces could be triangulated into importable geometry.");
            return false;
        }

        shape = new ContextShapePlan
        {
            DisplayName = string.IsNullOrWhiteSpace(feature.Name) ? feature.Id : feature.Name,
            SourceFeatureId = string.IsNullOrWhiteSpace(feature.Id) ? Guid.NewGuid().ToString("N") : feature.Id,
            FeatureType = feature.FeatureType,
            TileId = tileId,
            SourceFilePath = sourcePath,
            GeometryMode = PlateauGeometryImportMode.DetailedDirectShape,
            SurfaceCount = importedSurfaceCount,
            Triangles = triangles,
            ClassCode = feature.ClassCode,
            ClassName = feature.ClassName
        };
        return true;
    }

    private static (double BaseElevationMeters, double HeightMeters) ResolveElevationAndHeight(
        PlateauContextFeature feature,
        PlateauCityModel cityModel,
        IReadOnlyList<PlateauCoordinate3D> transformedRing,
        double minimumHeightMeters,
        double defaultHeightMeters,
        ICollection<string> warnings)
    {
        double minZ = double.PositiveInfinity;
        double maxZ = double.NegativeInfinity;
        for (int index = 0; index < transformedRing.Count; index++)
        {
            PlateauCoordinate3D point = transformedRing[index];
            if (point.Z < minZ)
            {
                minZ = point.Z;
            }

            if (point.Z > maxZ)
            {
                maxZ = point.Z;
            }
        }

        double baseElevationMeters = double.IsPositiveInfinity(minZ) ? 0d : minZ;
        double topElevationMeters = double.IsNegativeInfinity(maxZ) ? 0d : maxZ;

        if (feature is PlateauBuildingFeature buildingFeature)
        {
            if (buildingFeature.BaseElevationMeters.HasValue)
            {
                baseElevationMeters = buildingFeature.BaseElevationMeters.Value;
            }

            // Ring relief is not a roof. Without an observed top, defer to measuredHeight.
            topElevationMeters = buildingFeature.TopElevationMeters ?? baseElevationMeters;
        }
        else if (feature.FeatureType.IsExtendedLocalTheme())
        {
            if (feature.BaseElevationMeters.HasValue)
            {
                baseElevationMeters = feature.BaseElevationMeters.Value;
            }

            topElevationMeters = feature.TopElevationMeters ?? baseElevationMeters;
            double observedHeightMeters = Math.Max(0d, topElevationMeters - baseElevationMeters);
            if (observedHeightMeters > MinimumUsableBuildingHeightMeters)
            {
                return (baseElevationMeters, observedHeightMeters);
            }

            return (baseElevationMeters, defaultHeightMeters);
        }

        double derivedHeightMeters = Math.Max(0d, topElevationMeters - baseElevationMeters);
        if (feature.FeatureType == PlateauFeatureType.Building)
        {
            if (derivedHeightMeters > MinimumUsableBuildingHeightMeters)
            {
                return (baseElevationMeters, derivedHeightMeters);
            }

            if (feature is PlateauBuildingFeature measuredBuilding
                && measuredBuilding.MeasuredHeightMeters.HasValue
                && !double.IsNaN(measuredBuilding.MeasuredHeightMeters.Value)
                && !double.IsInfinity(measuredBuilding.MeasuredHeightMeters.Value)
                && measuredBuilding.MeasuredHeightMeters.Value > MinimumUsableBuildingHeightMeters)
            {
                return (baseElevationMeters, measuredBuilding.MeasuredHeightMeters.Value);
            }

            if (feature is PlateauBuildingFeature)
            {
                warnings.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "Used the default {0:F1} m height for building '{1}' in '{2}' because no usable roof/top elevation could be derived from the CityGML geometry.",
                    defaultHeightMeters,
                    string.IsNullOrWhiteSpace(feature.Name) ? feature.Id : feature.Name,
                    Path.GetFileName(cityModel.SourcePath)));
            }

            return (baseElevationMeters, defaultHeightMeters);
        }

        double heightMeters = Math.Max(minimumHeightMeters, derivedHeightMeters);
        if (heightMeters <= minimumHeightMeters)
        {
            heightMeters = defaultHeightMeters;
        }

        return (baseElevationMeters, heightMeters);
    }

    private static string ResolveTileId(PlateauContextFeature feature, PlateauCityModel? model)
    {
        if (!string.IsNullOrWhiteSpace(feature.TileId))
        {
            return feature.TileId;
        }

        if (model is not null)
        {
            string modelTileId = model.FileTileId ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(modelTileId))
            {
                return modelTileId;
            }
        }

        string fileName = model is null
            ? string.Empty
            : (Path.GetFileNameWithoutExtension(model.SourcePath) ?? string.Empty);
        return string.IsNullOrWhiteSpace(fileName) ? "unassigned" : fileName;
    }

    private Dictionary<PlateauCityModel, TransformStrategy> CreateTransformStrategies(
        IReadOnlyCollection<PlateauCityModel> cityModels,
        PlateauImportReferenceContext referenceContext)
    {
        Dictionary<PlateauCityModel, TransformStrategy> strategies = new Dictionary<PlateauCityModel, TransformStrategy>(cityModels.Count);
        foreach (PlateauCityModel cityModel in cityModels)
        {
            if (strategies.ContainsKey(cityModel))
            {
                continue;
            }

            strategies[cityModel] = ResolveTransformStrategy(cityModel, referenceContext);
        }

        return strategies;
    }

    private TransformStrategy ResolveTransformStrategy(PlateauCityModel cityModel, PlateauImportReferenceContext referenceContext)
    {
        if (!cityModel.EpsgCode.HasValue || cityModel.EpsgCode.Value == referenceContext.ProjectCrs.EpsgCode)
        {
            return TransformStrategy.Identity(referenceContext.ProjectCrs);
        }

        int sourceEpsg = cityModel.EpsgCode.Value;
        if (IsSupportedProjectedJgd2011(sourceEpsg))
        {
            return TransformStrategy.ProjectedJgd2011(
                new CrsReference { EpsgCode = sourceEpsg, NameSnapshot = cityModel.SrsName },
                referenceContext.ProjectCrs);
        }

        if (IsSupportedGeographicJgd2011(sourceEpsg))
        {
            return TransformStrategy.GeographicJgd2011(referenceContext.ProjectCrs);
        }

        throw new InvalidOperationException($"The CityGML file uses EPSG:{sourceEpsg}, which is not supported yet for PLATEAU import. Supported file CRSs are EPSG:6668, EPSG:6697, and projected Japanese zones EPSG:6669-6687.");
    }

    private PlateauCoordinate3D TransformPoint(PlateauCoordinate3D point, TransformStrategy transformStrategy)
    {
        switch (transformStrategy.Kind)
        {
            case TransformKind.Identity:
                return point;
            case TransformKind.ProjectedJgd2011:
                GeographicCoordinate geographic = coordinateTransformer.Unproject(
                    new ProjectedCoordinate(point.X, point.Y),
                    transformStrategy.SourceCrs!);
                ProjectedCoordinate projected = coordinateTransformer.Project(geographic, transformStrategy.TargetCrs);
                return new PlateauCoordinate3D(projected.Easting, projected.Northing, point.Z);
            case TransformKind.GeographicJgd2011:
                GeographicCoordinate geographicPoint = new GeographicCoordinate(point.X, point.Y);
                ProjectedCoordinate projectedPoint = coordinateTransformer.Project(geographicPoint, transformStrategy.TargetCrs);
                return new PlateauCoordinate3D(projectedPoint.Easting, projectedPoint.Northing, point.Z);
            default:
                throw new InvalidOperationException("The requested PLATEAU coordinate transform mode is not supported.");
        }
    }

    private static List<ResolvedContextFeature> ResolveFeatures(PlateauFolderScanResult scanResult)
    {
        List<ResolvedContextFeature> resolvedFeatures = new List<ResolvedContextFeature>();
        foreach (PlateauCityModel cityModel in scanResult.CityModels)
        {
            foreach (PlateauContextFeature feature in cityModel.Features)
            {
                resolvedFeatures.Add(new ResolvedContextFeature(cityModel, feature, ResolveTileId(feature, cityModel)));
            }
        }

        return resolvedFeatures;
    }

    private static HashSet<PlateauFeatureType> CreateSelectedTypeSet(
        IReadOnlyCollection<ResolvedContextFeature> resolvedFeatures,
        IReadOnlyCollection<PlateauFeatureType>? selectedFeatureTypes)
    {
        if (selectedFeatureTypes is not null && selectedFeatureTypes.Count > 0)
        {
            return new HashSet<PlateauFeatureType>(selectedFeatureTypes);
        }

        HashSet<PlateauFeatureType> selectedTypes = new HashSet<PlateauFeatureType>();
        foreach (ResolvedContextFeature resolvedFeature in resolvedFeatures)
        {
            selectedTypes.Add(resolvedFeature.Feature.FeatureType);
        }

        return selectedTypes;
    }

    private Geometry? BuildLandUseClipRegion(
        ICollection<string> selectedTileIds,
        PlateauImportReferenceContext referenceContext)
    {
        if (selectedTileIds.Count == 0)
        {
            return null;
        }

        JapanMeshCalculator meshCalculator = new JapanMeshCalculator();
        GeometryFactory geometryFactory = new GeometryFactory();
        List<Polygon> tilePolygons = new List<Polygon>(selectedTileIds.Count);

        foreach (string tileId in selectedTileIds)
        {
            string trimmed = tileId?.Trim() ?? string.Empty;
            if (trimmed.Length == 0 || (trimmed.Length != 6 && trimmed.Length != 8))
            {
                continue;
            }

            bool isAllDigits = true;
            for (int index = 0; index < trimmed.Length; index++)
            {
                if (!char.IsDigit(trimmed[index]))
                {
                    isAllDigits = false;
                    break;
                }
            }
            if (!isAllDigits)
            {
                continue;
            }

            MeshBounds meshBounds;
            try
            {
                meshBounds = meshCalculator.GetBounds(new MeshCode { Value = trimmed });
            }
            catch (ArgumentException)
            {
                continue;
            }

            Polygon? projected = TryProjectMeshBoundsToProjectCrs(meshBounds, referenceContext.ProjectCrs, geometryFactory);
            if (projected is not null && !projected.IsEmpty)
            {
                tilePolygons.Add(projected);
            }
        }

        if (tilePolygons.Count == 0)
        {
            return null;
        }

        Geometry union = tilePolygons.Count == 1
            ? tilePolygons[0]
            : geometryFactory.BuildGeometry(tilePolygons).Union();

        return union.IsEmpty ? null : union;
    }

    private Polygon? TryProjectMeshBoundsToProjectCrs(MeshBounds meshBounds, CrsReference projectCrs, GeometryFactory geometryFactory)
    {
        const int samplesPerEdge = 12;
        List<Coordinate> ring = new List<Coordinate>((samplesPerEdge * 4) + 1);

        double minLat = Math.Min(meshBounds.SouthLatitude, meshBounds.NorthLatitude);
        double maxLat = Math.Max(meshBounds.SouthLatitude, meshBounds.NorthLatitude);
        double minLon = Math.Min(meshBounds.WestLongitude, meshBounds.EastLongitude);
        double maxLon = Math.Max(meshBounds.WestLongitude, meshBounds.EastLongitude);

        for (int i = 0; i < samplesPerEdge; i++)
        {
            double t = (double)i / samplesPerEdge;
            AppendProjectedCoordinate(ring, minLat, minLon + (t * (maxLon - minLon)), projectCrs);
        }
        for (int i = 0; i < samplesPerEdge; i++)
        {
            double t = (double)i / samplesPerEdge;
            AppendProjectedCoordinate(ring, minLat + (t * (maxLat - minLat)), maxLon, projectCrs);
        }
        for (int i = 0; i < samplesPerEdge; i++)
        {
            double t = (double)i / samplesPerEdge;
            AppendProjectedCoordinate(ring, maxLat, maxLon - (t * (maxLon - minLon)), projectCrs);
        }
        for (int i = 0; i < samplesPerEdge; i++)
        {
            double t = (double)i / samplesPerEdge;
            AppendProjectedCoordinate(ring, maxLat - (t * (maxLat - minLat)), minLon, projectCrs);
        }

        if (ring.Count < 3)
        {
            return null;
        }

        if (!ring[0].Equals2D(ring[ring.Count - 1]))
        {
            ring.Add(new Coordinate(ring[0].X, ring[0].Y));
        }

        try
        {
            LinearRing shell = geometryFactory.CreateLinearRing(ring.ToArray());
            Polygon polygon = geometryFactory.CreatePolygon(shell);
            return polygon.IsValid ? polygon : polygon.Buffer(0d) as Polygon;
        }
        catch (Exception ex) when (ex is ArgumentException || ex is TopologyException)
        {
            return null;
        }
    }

    private void AppendProjectedCoordinate(List<Coordinate> ring, double latitude, double longitude, CrsReference projectCrs)
    {
        try
        {
            ProjectedCoordinate projected = coordinateTransformer.Project(
                new GeographicCoordinate(latitude, longitude),
                projectCrs);
            ring.Add(new Coordinate(projected.Easting, projected.Northing));
        }
        catch
        {
        }
    }

    private static bool ShouldClipToTileGrid(PlateauFeatureType featureType)
    {
        return featureType == PlateauFeatureType.LandUse || featureType == PlateauFeatureType.Relief;
    }

    private static bool ShouldClipParentMeshFeature(PlateauFeatureType featureType)
    {
        return featureType == PlateauFeatureType.LandUse
            || featureType == PlateauFeatureType.Relief
            || featureType == PlateauFeatureType.Road
            || featureType == PlateauFeatureType.Sidewalk
            || featureType == PlateauFeatureType.Railway
            || featureType == PlateauFeatureType.WaterBody
            || featureType == PlateauFeatureType.Square;
    }

    private List<PlateauCoordinate3D[]> TransformInteriorRings(
        IReadOnlyCollection<IReadOnlyCollection<PlateauCoordinate3D>> interiorRings,
        TransformStrategy transformStrategy)
    {
        List<PlateauCoordinate3D[]> transformed = new List<PlateauCoordinate3D[]>();
        if (interiorRings is null || interiorRings.Count == 0)
        {
            return transformed;
        }

        foreach (IReadOnlyCollection<PlateauCoordinate3D> interiorRing in interiorRings)
        {
            PlateauCoordinate3D[] normalized = NormalizeRing(interiorRing);
            if (normalized.Length < 3)
            {
                continue;
            }

            PlateauCoordinate3D[] transformedRing = new PlateauCoordinate3D[normalized.Length];
            for (int index = 0; index < normalized.Length; index++)
            {
                transformedRing[index] = TransformPoint(normalized[index], transformStrategy);
            }

            transformed.Add(transformedRing);
        }

        return transformed;
    }

    private static IReadOnlyCollection<IReadOnlyCollection<(double XFeet, double YFeet)>> ConvertInteriorRingsToLocalFeet(
        IReadOnlyList<PlateauCoordinate3D[]> interiorRings,
        PlateauImportReferenceContext referenceContext)
    {
        if (interiorRings.Count == 0)
        {
            return Array.Empty<IReadOnlyCollection<(double XFeet, double YFeet)>>();
        }

        List<IReadOnlyCollection<(double XFeet, double YFeet)>> localRings =
            new List<IReadOnlyCollection<(double XFeet, double YFeet)>>(interiorRings.Count);
        foreach (PlateauCoordinate3D[] ring in interiorRings)
        {
            if (ring.Length < 3)
            {
                continue;
            }

            (double XFeet, double YFeet)[] pointsFeet = new (double XFeet, double YFeet)[ring.Length];
            for (int index = 0; index < ring.Length; index++)
            {
                pointsFeet[index] = ToLocalFeet(ring[index], referenceContext);
            }

            localRings.Add(pointsFeet);
        }

        return localRings.Count == 0
            ? Array.Empty<IReadOnlyCollection<(double XFeet, double YFeet)>>()
            : localRings.ToArray();
    }

    private static IReadOnlyList<ClippedFootprintPart> ClipPolygonRings(
        PlateauCoordinate3D[] transformedRing,
        IReadOnlyList<PlateauCoordinate3D[]> transformedInteriorRings,
        Geometry? clipRegion)
    {
        if (clipRegion is null || clipRegion.IsEmpty)
        {
            return new[] { new ClippedFootprintPart(transformedRing, transformedInteriorRings) };
        }

        Geometry? polygon = TryBuildNtsPolygon(clipRegion.Factory, transformedRing, transformedInteriorRings);
        if (polygon is null
            || polygon.IsEmpty
            || !TryIntersectParts(polygon, clipRegion, transformedRing, out List<ClippedFootprintPart> parts))
        {
            return Array.Empty<ClippedFootprintPart>();
        }

        return parts;
    }

    /// <summary>
    /// Intersects a footprint with a clip region. Returns false only when the overlay itself fails;
    /// an empty <paramref name="parts"/> means the footprint lies outside the region.
    /// </summary>
    private static bool TryIntersectParts(
        Geometry polygon,
        Geometry clipRegion,
        PlateauCoordinate3D[] sourceRing,
        out List<ClippedFootprintPart> parts)
    {
        parts = new List<ClippedFootprintPart>();
        if (!polygon.EnvelopeInternal.Intersects(clipRegion.EnvelopeInternal))
        {
            return true;
        }

        Geometry intersection;
        try
        {
            intersection = polygon.Intersection(clipRegion);
        }
        catch (Exception ex) when (ex is TopologyException || ex is ArgumentException || ex is InvalidOperationException)
        {
            return false;
        }

        ExtractClippedParts(intersection, sourceRing, parts);
        return true;
    }

    private static Geometry? TryBuildNtsPolygon(
        GeometryFactory geometryFactory,
        PlateauCoordinate3D[] exteriorRing,
        IReadOnlyList<PlateauCoordinate3D[]>? interiorRings)
    {
        LinearRing? shell = CreateNtsLinearRing(geometryFactory, exteriorRing);
        if (shell is null)
        {
            return null;
        }

        List<LinearRing> holes = new List<LinearRing>();
        if (interiorRings is not null)
        {
            foreach (PlateauCoordinate3D[] interiorRing in interiorRings)
            {
                LinearRing? hole = CreateNtsLinearRing(geometryFactory, interiorRing);
                if (hole is not null)
                {
                    holes.Add(hole);
                }
            }
        }

        Polygon polygon;
        try
        {
            polygon = holes.Count > 0
                ? geometryFactory.CreatePolygon(shell, holes.ToArray())
                : geometryFactory.CreatePolygon(shell);
        }
        catch (Exception ex) when (ex is ArgumentException || ex is TopologyException)
        {
            try
            {
                polygon = geometryFactory.CreatePolygon(shell);
            }
            catch (Exception fallbackEx) when (fallbackEx is ArgumentException || fallbackEx is TopologyException)
            {
                return null;
            }
        }

        if (polygon.IsValid)
        {
            return polygon;
        }

        try
        {
            Geometry repaired = polygon.Buffer(0d);
            return repaired.IsEmpty ? null : repaired;
        }
        catch (Exception ex) when (ex is ArgumentException || ex is TopologyException)
        {
            return null;
        }
    }

    private static LinearRing? CreateNtsLinearRing(GeometryFactory geometryFactory, PlateauCoordinate3D[] ring)
    {
        if (ring.Length < 3)
        {
            return null;
        }

        List<Coordinate> coordinates = new List<Coordinate>(ring.Length + 1);
        for (int index = 0; index < ring.Length; index++)
        {
            Coordinate coordinate = new Coordinate(ring[index].X, ring[index].Y);
            if (coordinates.Count == 0 || !SameCoordinate(coordinates[coordinates.Count - 1], coordinate))
            {
                coordinates.Add(coordinate);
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
        try
        {
            return geometryFactory.CreateLinearRing(coordinates.ToArray());
        }
        catch (Exception ex) when (ex is ArgumentException || ex is TopologyException)
        {
            return null;
        }
    }

    private static void ExtractClippedParts(Geometry geometry, PlateauCoordinate3D[] sourceRing, List<ClippedFootprintPart> parts)
    {
        double averageZ = 0d;
        for (int i = 0; i < sourceRing.Length; i++)
        {
            averageZ += sourceRing[i].Z;
        }
        averageZ /= Math.Max(1, sourceRing.Length);

        foreach (Polygon polygon in CollectAreaPolygons(geometry))
        {
            if (polygon.ExteriorRing is null || polygon.ExteriorRing.NumPoints < 4)
            {
                continue;
            }

            PlateauCoordinate3D[]? exterior = BuildOpenRingFromLineString(polygon.ExteriorRing, averageZ);
            if (exterior is null)
            {
                continue;
            }

            List<PlateauCoordinate3D[]> interiors = new List<PlateauCoordinate3D[]>(polygon.NumInteriorRings);
            for (int holeIndex = 0; holeIndex < polygon.NumInteriorRings; holeIndex++)
            {
                PlateauCoordinate3D[]? hole = BuildOpenRingFromLineString(polygon.GetInteriorRingN(holeIndex), averageZ);
                if (hole is not null)
                {
                    interiors.Add(hole);
                }
            }

            parts.Add(new ClippedFootprintPart(exterior, interiors));
        }
    }

    /// <summary>
    /// Returns the polygons with area in <paramref name="geometry"/>, descending only into geometry
    /// collections. Points and lines (whose GetGeometryN(0) is themselves) and degenerate polygons
    /// are dropped.
    /// </summary>
    internal static List<Polygon> CollectAreaPolygons(Geometry geometry)
    {
        List<Polygon> polygons = new List<Polygon>();
        Stack<Geometry> pending = new Stack<Geometry>();
        pending.Push(geometry);
        while (pending.Count > 0)
        {
            Geometry current = pending.Pop();
            if (current is Polygon polygon)
            {
                if (!polygon.IsEmpty && polygon.Area > 0d)
                {
                    polygons.Add(polygon);
                }
            }
            else if (current is GeometryCollection collection)
            {
                for (int index = collection.NumGeometries - 1; index >= 0; index--)
                {
                    pending.Push(collection.GetGeometryN(index));
                }
            }
        }

        return polygons;
    }

    private static PlateauCoordinate3D[]? BuildOpenRingFromLineString(LineString lineString, double z)
    {
        Coordinate[] coords = lineString.Coordinates;
        int count = coords.Length;
        if (count > 1 && SameCoordinate(coords[0], coords[count - 1]))
        {
            count--;
        }

        if (count < 3)
        {
            return null;
        }

        PlateauCoordinate3D[] ring = new PlateauCoordinate3D[count];
        for (int index = 0; index < count; index++)
        {
            ring[index] = new PlateauCoordinate3D(coords[index].X, coords[index].Y, z);
        }

        return ring;
    }

    private static Dictionary<PlateauFeatureType, HashSet<string>> BuildTilesByFeatureType(IReadOnlyCollection<ResolvedContextFeature> resolvedFeatures)
    {
        Dictionary<PlateauFeatureType, HashSet<string>> tilesByType = new Dictionary<PlateauFeatureType, HashSet<string>>();
        foreach (ResolvedContextFeature resolved in resolvedFeatures)
        {
            if (!tilesByType.TryGetValue(resolved.Feature.FeatureType, out HashSet<string>? tiles))
            {
                tiles = new HashSet<string>(StringComparer.Ordinal);
                tilesByType[resolved.Feature.FeatureType] = tiles;
            }

            tiles.Add(resolved.TileId);
        }

        return tilesByType;
    }

    private static bool IsParentFallbackTile(string tileId, ISet<string> selectedTileIds)
    {
        return tileId.Length == 6 && !selectedTileIds.Contains(tileId);
    }

    private static IReadOnlyList<string> GetUncoveredSelectedChildren(
        string parentTileId,
        PlateauFeatureType featureType,
        ISet<string> selectedTileIds,
        IReadOnlyDictionary<PlateauFeatureType, HashSet<string>> tilesByFeatureType)
    {
        tilesByFeatureType.TryGetValue(featureType, out HashSet<string>? availableTilesForType);
        List<string> uncovered = new List<string>();
        foreach (string selectedTileId in selectedTileIds)
        {
            if (selectedTileId.Length <= parentTileId.Length
                || !selectedTileId.StartsWith(parentTileId, StringComparison.Ordinal))
            {
                continue;
            }

            bool hasFinerCoverage = availableTilesForType is not null
                && availableTilesForType.Any(availableTileId =>
                    availableTileId.Length >= selectedTileId.Length
                    && availableTileId.StartsWith(selectedTileId, StringComparison.Ordinal));
            if (!hasFinerCoverage)
            {
                uncovered.Add(selectedTileId);
            }
        }

        uncovered.Sort(StringComparer.Ordinal);
        return uncovered;
    }

    private static HashSet<string> CreateSelectedTileSet(
        IReadOnlyCollection<ResolvedContextFeature> resolvedFeatures,
        IReadOnlyCollection<string>? selectedTileIds)
    {
        if (selectedTileIds is not null && selectedTileIds.Count > 0)
        {
            return new HashSet<string>(selectedTileIds, StringComparer.Ordinal);
        }

        HashSet<string> selectedTiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (ResolvedContextFeature resolvedFeature in resolvedFeatures)
        {
            selectedTiles.Add(resolvedFeature.TileId);
        }

        return selectedTiles;
    }

    private static bool IsTileSelected(string tileId, ISet<string> selectedTileIds)
    {
        if (selectedTileIds.Contains(tileId))
        {
            return true;
        }

        if (tileId.Length == 6)
        {
            return selectedTileIds.Any(selectedTileId =>
                selectedTileId.Length > tileId.Length
                && selectedTileId.StartsWith(tileId, StringComparison.Ordinal));
        }

        return selectedTileIds.Any(selectedTileId =>
            selectedTileId.Length == 6
            && tileId.Length > selectedTileId.Length
            && tileId.StartsWith(selectedTileId, StringComparison.Ordinal));
    }

    private static (double XFeet, double YFeet) ToLocalFeet(PlateauCoordinate3D point, PlateauImportReferenceContext referenceContext)
    {
        return PlateauReferenceFrame.ToLocalFeet(point.X, point.Y, referenceContext);
    }

    private static ContextShapePoint3D ToLocalPointFeet(PlateauCoordinate3D point, PlateauImportReferenceContext referenceContext)
    {
        (double xFeet, double yFeet) = ToLocalFeet(point, referenceContext);
        return new ContextShapePoint3D(xFeet, yFeet, ToLocalElevationFeet(point.Z, referenceContext));
    }

    private static double ToLocalElevationFeet(double pointElevationMeters, PlateauImportReferenceContext referenceContext)
    {
        return PlateauReferenceFrame.ToLocalElevationFeet(pointElevationMeters, referenceContext);
    }

    private static IReadOnlyCollection<PlateauGeometrySurface> GetHighestLodSurfaces(IReadOnlyCollection<PlateauGeometrySurface> surfaces)
    {
        if (surfaces is null || surfaces.Count == 0)
        {
            return Array.Empty<PlateauGeometrySurface>();
        }

        int highestLod = 0;
        foreach (PlateauGeometrySurface surface in surfaces)
        {
            if (surface.Lod > highestLod)
            {
                highestLod = surface.Lod;
            }
        }

        List<PlateauGeometrySurface> highest = new List<PlateauGeometrySurface>();
        foreach (PlateauGeometrySurface surface in surfaces)
        {
            if (surface.Lod == highestLod)
            {
                highest.Add(surface);
            }
        }

        return highest;
    }

    private static Geometry? CreateBridgeSurfacePolygon(
        GeometryFactory geometryFactory,
        IReadOnlyList<PlateauCoordinate3D> ring,
        IReadOnlyList<PlateauCoordinate3D[]>? interiorRings = null)
    {
        if (ring.Count < 3)
        {
            return null;
        }

        LinearRing? shell = CreateBridgeLinearRing(geometryFactory, ring);
        if (shell is null)
        {
            return null;
        }

        List<LinearRing> holes = new List<LinearRing>();
        if (interiorRings is not null)
        {
            foreach (PlateauCoordinate3D[] interiorRing in interiorRings)
            {
                LinearRing? hole = CreateBridgeLinearRing(geometryFactory, interiorRing);
                if (hole is not null)
                {
                    holes.Add(hole);
                }
            }
        }

        try
        {
            Polygon polygon;
            try
            {
                polygon = holes.Count > 0
                    ? geometryFactory.CreatePolygon(shell, holes.ToArray())
                    : geometryFactory.CreatePolygon(shell);
            }
            catch (Exception ex) when (ex is TopologyException || ex is ArgumentException || ex is InvalidOperationException)
            {
                polygon = geometryFactory.CreatePolygon(shell);
            }

            if (polygon.IsEmpty || polygon.Area <= BridgePlanAreaEpsilon)
            {
                return null;
            }

            Geometry geometry = polygon.IsValid ? polygon : polygon.Buffer(0d);
            return geometry.IsEmpty || geometry.Area <= BridgePlanAreaEpsilon ? null : geometry;
        }
        catch (Exception ex) when (ex is TopologyException || ex is ArgumentException || ex is InvalidOperationException)
        {
            return null;
        }
    }

    private static LinearRing? CreateBridgeLinearRing(GeometryFactory geometryFactory, IReadOnlyList<PlateauCoordinate3D> ring)
    {
        List<Coordinate> coordinates = new List<Coordinate>(ring.Count + 1);
        for (int index = 0; index < ring.Count; index++)
        {
            Coordinate coordinate = new Coordinate(ring[index].X, ring[index].Y);
            if (coordinates.Count == 0 || !SameCoordinate(coordinates[coordinates.Count - 1], coordinate))
            {
                coordinates.Add(coordinate);
            }
        }

        while (coordinates.Count > 1 && SameCoordinate(coordinates[0], coordinates[coordinates.Count - 1]))
        {
            coordinates.RemoveAt(coordinates.Count - 1);
        }

        if (coordinates.Count < 3 || Math.Abs(ComputeSignedArea(coordinates)) <= BridgePlanAreaEpsilon)
        {
            return null;
        }

        coordinates.Add(new Coordinate(coordinates[0]));
        try
        {
            return geometryFactory.CreateLinearRing(coordinates.ToArray());
        }
        catch (Exception ex) when (ex is TopologyException || ex is ArgumentException)
        {
            return null;
        }
    }

    private static void AddPolygonalGeometries(Geometry geometry, ICollection<Geometry> polygons)
    {
        foreach (Polygon polygon in CollectAreaPolygons(geometry))
        {
            polygons.Add(polygon);
        }
    }

    private static void AddPolygons(Geometry geometry, ICollection<Polygon> polygons)
    {
        foreach (Polygon polygon in CollectAreaPolygons(geometry))
        {
            polygons.Add(polygon);
        }
    }

    private static (double XFeet, double YFeet)[] BuildFootprintPointsFeet(Polygon polygon, PlateauImportReferenceContext referenceContext)
    {
        if (polygon.ExteriorRing is null)
        {
            return Array.Empty<(double XFeet, double YFeet)>();
        }

        return BuildRingPointsFeet(polygon.ExteriorRing, referenceContext);
    }

    private static IReadOnlyCollection<IReadOnlyCollection<(double XFeet, double YFeet)>> BuildInteriorFootprintRingsFeet(
        Polygon polygon,
        PlateauImportReferenceContext referenceContext)
    {
        if (polygon.NumInteriorRings == 0)
        {
            return Array.Empty<IReadOnlyCollection<(double XFeet, double YFeet)>>();
        }

        List<IReadOnlyCollection<(double XFeet, double YFeet)>> interiors =
            new List<IReadOnlyCollection<(double XFeet, double YFeet)>>(polygon.NumInteriorRings);
        for (int holeIndex = 0; holeIndex < polygon.NumInteriorRings; holeIndex++)
        {
            (double XFeet, double YFeet)[] holePoints = BuildRingPointsFeet(polygon.GetInteriorRingN(holeIndex), referenceContext);
            if (holePoints.Length >= 3)
            {
                interiors.Add(holePoints);
            }
        }

        return interiors.Count == 0
            ? Array.Empty<IReadOnlyCollection<(double XFeet, double YFeet)>>()
            : interiors.ToArray();
    }

    private static (double XFeet, double YFeet)[] BuildRingPointsFeet(LineString lineString, PlateauImportReferenceContext referenceContext)
    {
        Coordinate[] coordinates = lineString.Coordinates;
        int count = coordinates.Length;
        if (count > 1 && SameCoordinate(coordinates[0], coordinates[count - 1]))
        {
            count--;
        }

        if (count < 3)
        {
            return Array.Empty<(double XFeet, double YFeet)>();
        }

        (double XFeet, double YFeet)[] points = new (double XFeet, double YFeet)[count];
        for (int index = 0; index < count; index++)
        {
            points[index] = ToLocalFeet(new PlateauCoordinate3D(coordinates[index].X, coordinates[index].Y, 0d), referenceContext);
        }

        return points;
    }

    private static int CompareBridgeFootprintPolygons(Polygon left, Polygon right)
    {
        int comparison = right.Area.CompareTo(left.Area);
        if (comparison != 0)
        {
            return comparison;
        }

        Envelope leftEnvelope = left.EnvelopeInternal;
        Envelope rightEnvelope = right.EnvelopeInternal;
        comparison = leftEnvelope.MinX.CompareTo(rightEnvelope.MinX);
        if (comparison != 0)
        {
            return comparison;
        }

        return leftEnvelope.MinY.CompareTo(rightEnvelope.MinY);
    }

    private static double ComputeSignedArea(IReadOnlyList<Coordinate> coordinates)
    {
        double areaTwice = 0d;
        for (int index = 0; index < coordinates.Count; index++)
        {
            Coordinate current = coordinates[index];
            Coordinate next = coordinates[(index + 1) % coordinates.Count];
            areaTwice += (current.X * next.Y) - (next.X * current.Y);
        }

        return areaTwice * 0.5d;
    }

    private static bool SameCoordinate(Coordinate left, Coordinate right)
    {
        return left.X == right.X && left.Y == right.Y;
    }

    private static bool IsSupportedProjectedJgd2011(int epsgCode)
    {
        return epsgCode >= 6669 && epsgCode <= 6687;
    }

    private static bool IsSupportedGeographicJgd2011(int epsgCode)
    {
        return epsgCode == Jgd2011GeographicEpsg || epsgCode == Jgd2011CompoundHeightEpsg;
    }

    private static PlateauCoordinate3D[] NormalizeRing(IReadOnlyCollection<PlateauCoordinate3D> ring)
    {
        if (ring is null || ring.Count == 0)
        {
            return Array.Empty<PlateauCoordinate3D>();
        }

        PlateauCoordinate3D[] points = ring as PlateauCoordinate3D[] ?? ring.ToArray();
        if (points.Length > 1)
        {
            PlateauCoordinate3D first = points[0];
            PlateauCoordinate3D last = points[points.Length - 1];
            if (AreEqual(first, last))
            {
                PlateauCoordinate3D[] trimmed = new PlateauCoordinate3D[points.Length - 1];
                Array.Copy(points, trimmed, trimmed.Length);
                return trimmed;
            }
        }

        return points;
    }

    private static bool AreEqual(PlateauCoordinate3D left, PlateauCoordinate3D right)
    {
        return left.X == right.X && left.Y == right.Y && left.Z == right.Z;
    }

    private static string BuildFeatureLabel(PlateauContextFeature feature, string sourcePath, string tileId)
    {
        string displayName = string.IsNullOrWhiteSpace(feature.Name) ? feature.Id : feature.Name;
        string sourceFileName = string.IsNullOrWhiteSpace(sourcePath)
            ? "unknown file"
            : Path.GetFileName(sourcePath);
        return $"'{displayName}' in tile {tileId} ({sourceFileName})";
    }

    private static (double MinimumHeightMeters, double DefaultHeightMeters) GetHeightParameters(PlateauFeatureType featureType)
    {
        switch (featureType)
        {
            case PlateauFeatureType.Building:
                return (3.0d, 10.0d);
            case PlateauFeatureType.Bridge:
                return (0.5d, 2.0d);
            case PlateauFeatureType.Road:
                return (0.2d, 0.5d);
            case PlateauFeatureType.Sidewalk:
                return (0.05d, 0.15d);
            case PlateauFeatureType.Vegetation:
                return (1.0d, 3.0d);
            case PlateauFeatureType.Relief:
                return (0.2d, 1.0d);
            case PlateauFeatureType.Railway:
                return (0.2d, 0.5d);
            case PlateauFeatureType.WaterBody:
                return (0.05d, 0.2d);
            case PlateauFeatureType.Square:
                return (0.1d, 0.2d);
            case PlateauFeatureType.CityFurniture:
                return (0.05d, 0.2d);
            default:
                return (3.0d, 10.0d);
        }
    }

    private void RecordFailedFeature(
        PlateauContextFeature feature,
        TransformStrategy transformStrategy,
        string tileId,
        IReadOnlyList<string>? uncoveredChildren,
        ParentFallbackScope parentScope,
        ICollection<(string TileId, PlateauFeatureType Type)> skipped)
    {
        if (uncoveredChildren is null)
        {
            skipped.Add((tileId, feature.FeatureType));
        }
        else
        {
            parentScope.ProtectTouched(FeatureExtent(feature, transformStrategy), uncoveredChildren, feature.FeatureType);
        }
    }

    /// <summary>The plan extent of every source point of <paramref name="feature"/>, or null when none can be placed.</summary>
    private Envelope? FeatureExtent(PlateauContextFeature feature, TransformStrategy transformStrategy)
    {
        Envelope extent = new Envelope();
        try
        {
            IEnumerable<IReadOnlyCollection<PlateauCoordinate3D>> rings = new[] { feature.ExteriorRing }
                .Concat((feature.GeometrySurfaces ?? Array.Empty<PlateauGeometrySurface>()).Select(surface => surface.ExteriorRing));
            foreach (IReadOnlyCollection<PlateauCoordinate3D>? ring in rings)
            {
                if (ring is null)
                {
                    continue;
                }

                foreach (PlateauCoordinate3D point in ring)
                {
                    PlateauCoordinate3D transformed = TransformPoint(point, transformStrategy);
                    extent.ExpandToInclude(transformed.X, transformed.Y);
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }

        return extent.IsNull ? null : extent;
    }

    private IReadOnlyList<ContextShapePlan> BuildParentFallbackDetailedShapes(
        PlateauContextFeature feature,
        string sourcePath,
        TransformStrategy transformStrategy,
        PlateauImportReferenceContext referenceContext,
        string parentTileId,
        IReadOnlyList<string> uncoveredChildren,
        ParentFallbackScope parentScope,
        ICollection<string> warnings)
    {
        if (!ShouldClipParentMeshFeature(feature.FeatureType))
        {
            string? owner = parentScope.ResolveOwner(DetailedRepresentativePoint(feature, transformStrategy), uncoveredChildren, feature.FeatureType);
            if (owner is null)
            {
                return Array.Empty<ContextShapePlan>();
            }

            bool built = TryBuildDetailedShape(feature, sourcePath, transformStrategy, referenceContext, owner, warnings, null, out ContextShapePlan? whole);
            if (!built || whole!.SurfaceCount < feature.GeometrySurfaces.Count)
            {
                parentScope.Protect(owner, feature.FeatureType);
            }

            return built ? new[] { whole! } : Array.Empty<ContextShapePlan>();
        }

        // Most of a parent mesh lies in other children: skip it before triangulating.
        Envelope? extent = FeatureExtent(feature, transformStrategy);
        IReadOnlyList<ChildClipRegion> projectedRegions = parentScope.Regions(uncoveredChildren, feature.FeatureType);
        if (extent is not null && !projectedRegions.Any(region => region.Envelope.Intersects(extent)))
        {
            return Array.Empty<ContextShapePlan>();
        }

        List<int> surfaceOrdinals = new List<int>();
        if (!TryBuildDetailedShape(feature, sourcePath, transformStrategy, referenceContext, parentTileId, warnings, surfaceOrdinals, out ContextShapePlan? source))
        {
            parentScope.ProtectTouched(extent, uncoveredChildren, feature.FeatureType);
            return Array.Empty<ContextShapePlan>();
        }

        if (source!.SurfaceCount < feature.GeometrySurfaces.Count)
        {
            // A surface that failed to triangulate is somewhere within the feature's extent.
            parentScope.ProtectTouched(extent, uncoveredChildren, feature.FeatureType);
        }

        ContextShapeTriangle[] sourceTriangles = source.Triangles as ContextShapeTriangle[] ?? source.Triangles.ToArray();
        List<ContextShapePlan> childShapes = new List<ContextShapePlan>();
        List<(Point3 A, Point3 B, Point3 C)> clipped = new List<(Point3 A, Point3 B, Point3 C)>();
        foreach (ChildClipRegion projectedRegion in projectedRegions)
        {
            ChildClipRegion region = projectedRegion.InLocalFeet(referenceContext);
            List<ContextShapeTriangle> childTriangles = new List<ContextShapeTriangle>();
            HashSet<int> childSurfaces = new HashSet<int>();
            bool failed = false;
            for (int index = 0; index < sourceTriangles.Length; index++)
            {
                ContextShapeTriangle triangle = sourceTriangles[index];
                clipped.Clear();
                if (!TryClipTriangle(ToPoint3(triangle.A), ToPoint3(triangle.B), ToPoint3(triangle.C), region, clipped))
                {
                    failed = true;
                    break;
                }

                if (clipped.Count == 0)
                {
                    continue;
                }

                childSurfaces.Add(surfaceOrdinals[index]);
                foreach ((Point3 a, Point3 b, Point3 c) in clipped)
                {
                    childTriangles.Add(new ContextShapeTriangle(ToShapePoint(a), ToShapePoint(b), ToShapePoint(c)));
                }
            }

            if (failed)
            {
                parentScope.Protect(region.TileId, feature.FeatureType);
                continue;
            }

            if (childTriangles.Count == 0)
            {
                continue;
            }

            childShapes.Add(new ContextShapePlan
            {
                DisplayName = source.DisplayName,
                SourceFeatureId = source.SourceFeatureId,
                FeatureType = source.FeatureType,
                TileId = region.TileId,
                SourceFilePath = source.SourceFilePath,
                GeometryMode = PlateauGeometryImportMode.DetailedDirectShape,
                SurfaceCount = childSurfaces.Count,
                Triangles = childTriangles,
                ClassCode = source.ClassCode,
                ClassName = source.ClassName
            });
        }

        if (childShapes.Count > 1)
        {
            for (int index = 0; index < childShapes.Count; index++)
            {
                childShapes[index].SourceFeatureId = string.Concat(source.SourceFeatureId, ":part", (index + 1).ToString(CultureInfo.InvariantCulture));
            }
        }

        return childShapes;
    }

    private Coordinate? DetailedRepresentativePoint(PlateauContextFeature feature, TransformStrategy transformStrategy)
    {
        PlateauCoordinate3D[] ring = NormalizeRing(feature.ExteriorRing);
        if (ring.Length >= 3)
        {
            return RepresentativePoint(ring.Select(point => TransformPoint(point, transformStrategy)).ToArray());
        }

        Envelope envelope = new Envelope();
        foreach (PlateauGeometrySurface surface in feature.GeometrySurfaces)
        {
            foreach (PlateauCoordinate3D point in NormalizeRing(surface.ExteriorRing))
            {
                PlateauCoordinate3D transformed = TransformPoint(point, transformStrategy);
                envelope.ExpandToInclude(transformed.X, transformed.Y);
            }
        }

        return envelope.IsNull ? null : envelope.Centre;
    }

    private static Coordinate? RepresentativePoint(PlateauCoordinate3D[] transformedRing)
    {
        if (transformedRing.Length == 0)
        {
            return null;
        }

        Geometry? polygon = TryBuildNtsPolygon(new GeometryFactory(), transformedRing, null);
        Coordinate? interior = polygon is null || polygon.IsEmpty ? null : RepresentativePoint(polygon);
        if (interior is not null)
        {
            return interior;
        }

        double x = 0d;
        double y = 0d;
        foreach (PlateauCoordinate3D point in transformedRing)
        {
            x += point.X;
            y += point.Y;
        }

        return new Coordinate(x / transformedRing.Length, y / transformedRing.Length);
    }

    private static Coordinate? RepresentativePoint(Geometry footprint)
    {
        try
        {
            Point point = footprint.InteriorPoint;
            return point is null || point.IsEmpty ? null : point.Coordinate;
        }
        catch (Exception ex) when (ex is TopologyException || ex is ArgumentException || ex is InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Clips a planar triangle to a region, appending the pieces inside it with Z interpolated on the
    /// triangle's own plane and its winding kept. Returns false only when the overlay fails.
    /// </summary>
    private static bool TryClipTriangle(Point3 a, Point3 b, Point3 c, ChildClipRegion region, List<(Point3 A, Point3 B, Point3 C)> output)
    {
        Envelope envelope = new Envelope(Math.Min(a.X, Math.Min(b.X, c.X)), Math.Max(a.X, Math.Max(b.X, c.X)), Math.Min(a.Y, Math.Min(b.Y, c.Y)), Math.Max(a.Y, Math.Max(b.Y, c.Y)));
        if (!region.Envelope.Intersects(envelope))
        {
            return true;
        }

        if (region.Locate(a.X, a.Y) == Location.Interior
            && region.Locate(b.X, b.Y) == Location.Interior
            && region.Locate(c.X, c.Y) == Location.Interior)
        {
            output.Add((a, b, c));
            return true;
        }

        double cross = ((b.X - a.X) * (c.Y - a.Y)) - ((c.X - a.X) * (b.Y - a.Y));
        if (Math.Abs(cross) <= DegenerateTrianglePlanAreaTwice)
        {
            // A vertical face has no plan area to clip; it goes whole to the region holding its centroid.
            if (region.Locate((a.X + b.X + c.X) / 3d, (a.Y + b.Y + c.Y) / 3d) == Location.Interior)
            {
                output.Add((a, b, c));
            }

            return true;
        }

        try
        {
            GeometryFactory factory = region.Region.Factory;
            Coordinate start = new Coordinate(a.X, a.Y);
            Polygon triangle = factory.CreatePolygon(new[] { start, new Coordinate(b.X, b.Y), new Coordinate(c.X, c.Y), new Coordinate(start) });
            foreach (Polygon piece in CollectAreaPolygons(triangle.Intersection(region.Region)))
            {
                foreach (Polygon part in CollectAreaPolygons(PolygonTriangulator.Triangulate(piece)))
                {
                    Coordinate[] corners = part.ExteriorRing.Coordinates;
                    Point3 p0 = LiftToPlane(corners[0], a, b, c, cross);
                    Point3 p1 = LiftToPlane(corners[1], a, b, c, cross);
                    Point3 p2 = LiftToPlane(corners[2], a, b, c, cross);
                    double partCross = ((p1.X - p0.X) * (p2.Y - p0.Y)) - ((p2.X - p0.X) * (p1.Y - p0.Y));
                    output.Add(Math.Sign(partCross) == Math.Sign(cross) ? (p0, p1, p2) : (p0, p2, p1));
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is TopologyException || ex is ArgumentException || ex is InvalidOperationException)
        {
            return false;
        }
    }

    private static Point3 LiftToPlane(Coordinate point, Point3 a, Point3 b, Point3 c, double cross)
    {
        double wb = (((point.X - a.X) * (c.Y - a.Y)) - ((c.X - a.X) * (point.Y - a.Y))) / cross;
        double wc = (((b.X - a.X) * (point.Y - a.Y)) - ((point.X - a.X) * (b.Y - a.Y))) / cross;
        return new Point3(point.X, point.Y, a.Z + (wb * (b.Z - a.Z)) + (wc * (c.Z - a.Z)));
    }

    private static Point3 ToPoint3(Vector3d vector) => new Point3(vector.X, vector.Y, vector.Z);

    private static Point3 ToPoint3(ContextShapePoint3D point) => new Point3(point.XFeet, point.YFeet, point.ZFeet);

    private static Vector3d ToVector3d(Point3 point) => new Vector3d(point.X, point.Y, point.Z);

    private static ContextShapePoint3D ToShapePoint(Point3 point) => new ContextShapePoint3D(point.X, point.Y, point.Z);

    private readonly struct Point3
    {
        public Point3(double x, double y, double z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public double X { get; }

        public double Y { get; }

        public double Z { get; }
    }

    /// <summary>One selected 8-digit mesh as a plan polygon, with a fast point locator.</summary>
    private sealed class ChildClipRegion
    {
        private readonly IPointOnGeometryLocator locator;
        private ChildClipRegion? localFeet;

        public ChildClipRegion(string tileId, Geometry region)
        {
            TileId = tileId;
            Region = region;
            Envelope = region.EnvelopeInternal;
            locator = new IndexedPointInAreaLocator(region);
        }

        public string TileId { get; }

        public Geometry Region { get; }

        public Envelope Envelope { get; }

        public Location Locate(double x, double y) => locator.Locate(new Coordinate(x, y));

        /// <summary>The same region in the Revit frame; one reference context is used per plan.</summary>
        public ChildClipRegion InLocalFeet(PlateauImportReferenceContext referenceContext)
        {
            if (localFeet is null)
            {
                Geometry local = Region.Copy();
                local.Apply(new LocalFeetFilter(referenceContext));
                local.GeometryChanged();
                localFeet = new ChildClipRegion(TileId, local);
            }

            return localFeet;
        }
    }

    private sealed class LocalFeetFilter : ICoordinateSequenceFilter
    {
        private readonly PlateauImportReferenceContext referenceContext;

        public LocalFeetFilter(PlateauImportReferenceContext referenceContext)
        {
            this.referenceContext = referenceContext;
        }

        public bool Done => false;

        public bool GeometryChanged => true;

        public void Filter(CoordinateSequence seq, int i)
        {
            (double xFeet, double yFeet) = PlateauReferenceFrame.ToLocalFeet(seq.GetX(i), seq.GetY(i), referenceContext);
            seq.SetOrdinate(i, 0, xFeet);
            seq.SetOrdinate(i, 1, yFeet);
        }
    }

    /// <summary>
    /// Places parent-mesh geometry in the selected children it stands in for, and records the child
    /// partitions whose previous import must be protected because placement failed.
    /// </summary>
    private sealed class ParentFallbackScope
    {
        private readonly ContextGeometryBuilder builder;
        private readonly PlateauImportReferenceContext referenceContext;
        private readonly ICollection<(string TileId, PlateauFeatureType Type)> skipped;
        private readonly HashSet<(string TileId, PlateauFeatureType Type)> protectedPartitions = new HashSet<(string TileId, PlateauFeatureType Type)>();
        private readonly Dictionary<string, ChildClipRegion?> regions = new Dictionary<string, ChildClipRegion?>(StringComparer.Ordinal);
        private readonly JapanMeshCalculator meshCalculator = new JapanMeshCalculator();

        public ParentFallbackScope(
            ContextGeometryBuilder builder,
            PlateauImportReferenceContext referenceContext,
            ICollection<(string TileId, PlateauFeatureType Type)> skipped)
        {
            this.builder = builder;
            this.referenceContext = referenceContext;
            this.skipped = skipped;
        }

        public void Protect(string tileId, PlateauFeatureType featureType)
        {
            if (protectedPartitions.Add((tileId, featureType)))
            {
                skipped.Add((tileId, featureType));
            }
        }

        public void ProtectAll(IEnumerable<string> tileIds, PlateauFeatureType featureType)
        {
            foreach (string tileId in tileIds)
            {
                Protect(tileId, featureType);
            }
        }

        /// <summary>
        /// Protects the children whose extent <paramref name="extent"/> touches: failed geometry may lie
        /// anywhere within it. Without an extent every child is protected.
        /// </summary>
        public void ProtectTouched(Envelope? extent, IReadOnlyList<string> children, PlateauFeatureType featureType)
        {
            if (extent is null)
            {
                ProtectAll(children, featureType);
                return;
            }

            foreach (ChildClipRegion region in Regions(children, featureType))
            {
                if (region.Envelope.Intersects(extent))
                {
                    Protect(region.TileId, featureType);
                }
            }
        }

        /// <summary>The regions of <paramref name="children"/>; a child whose extent cannot be computed is protected.</summary>
        public IReadOnlyList<ChildClipRegion> Regions(IReadOnlyList<string> children, PlateauFeatureType featureType)
        {
            List<ChildClipRegion> result = new List<ChildClipRegion>(children.Count);
            foreach (string child in children)
            {
                if (!regions.TryGetValue(child, out ChildClipRegion? region))
                {
                    Geometry? geometry = builder.BuildLandUseClipRegion(new[] { child }, referenceContext);
                    region = geometry is null || geometry.IsEmpty ? null : new ChildClipRegion(child, geometry);
                    regions[child] = region;
                }

                if (region is null)
                {
                    Protect(child, featureType);
                }
                else
                {
                    result.Add(region);
                }
            }

            return result;
        }

        /// <summary>
        /// The one child holding <paramref name="point"/>, by its 8-digit mesh code, so a whole feature
        /// lands in the same child however the selection changes. Null when it lies in another mesh,
        /// or when the point cannot be located (then every child is protected).
        /// </summary>
        public string? ResolveOwner(Coordinate? point, IReadOnlyList<string> children, PlateauFeatureType featureType)
        {
            if (point is null)
            {
                ProtectAll(children, featureType);
                return null;
            }

            string code;
            try
            {
                GeographicCoordinate geographic = builder.coordinateTransformer.Unproject(new ProjectedCoordinate(point.X, point.Y), referenceContext.ProjectCrs);
                code = meshCalculator.Calculate(geographic.Latitude, geographic.Longitude, JapanMeshLevel.Tertiary).Value;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ProtectAll(children, featureType);
                return null;
            }

            return children.FirstOrDefault(child => string.Equals(child, code, StringComparison.Ordinal));
        }
    }

    private sealed class ClippedFootprintPart
    {
        public ClippedFootprintPart(
            PlateauCoordinate3D[] exteriorRing,
            IReadOnlyList<PlateauCoordinate3D[]> interiorRings)
        {
            ExteriorRing = exteriorRing;
            InteriorRings = interiorRings;
        }

        public PlateauCoordinate3D[] ExteriorRing { get; }

        public IReadOnlyList<PlateauCoordinate3D[]> InteriorRings { get; }
    }

    private sealed class ResolvedContextFeature
    {
        public ResolvedContextFeature(PlateauCityModel cityModel, PlateauContextFeature feature, string tileId)
        {
            CityModel = cityModel;
            Feature = feature;
            TileId = tileId;
        }

        public PlateauCityModel CityModel { get; }

        public PlateauContextFeature Feature { get; }

        public string TileId { get; }
    }

    private sealed class TransformStrategy
    {
        private TransformStrategy(TransformKind kind, CrsReference? sourceCrs, CrsReference targetCrs)
        {
            Kind = kind;
            SourceCrs = sourceCrs;
            TargetCrs = targetCrs;
        }

        public TransformKind Kind { get; }

        public CrsReference? SourceCrs { get; }

        public CrsReference TargetCrs { get; }

        public static TransformStrategy Identity(CrsReference targetCrs)
        {
            return new TransformStrategy(TransformKind.Identity, null, targetCrs);
        }

        public static TransformStrategy ProjectedJgd2011(CrsReference sourceCrs, CrsReference targetCrs)
        {
            return new TransformStrategy(TransformKind.ProjectedJgd2011, sourceCrs, targetCrs);
        }

        public static TransformStrategy GeographicJgd2011(CrsReference targetCrs)
        {
            return new TransformStrategy(TransformKind.GeographicJgd2011, null, targetCrs);
        }
    }

    private enum TransformKind
    {
        Identity,
        ProjectedJgd2011,
        GeographicJgd2011
    }
}
