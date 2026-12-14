using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.Core.Mesh;
using RevitGeoSuite.Core.Plateau.Catalog;

namespace RevitGeoSuite.Core.Plateau.Tiles3D;

public sealed class PlateauTilesetDownloadProgress
{
    public PlateauTilesetDownloadProgress(int completed, int total, string currentItem)
    {
        Completed = completed;
        Total = total;
        CurrentItem = currentItem;
    }

    public int Completed { get; }
    public int Total { get; }
    public string CurrentItem { get; }
    public double Fraction => Total > 0 ? (double)Completed / Total : 0;
}

public sealed class PlateauTilesetDownloader
{
    private readonly IPlateauHttpClient http;
    private readonly TilesetWalker walker;
    private readonly GltfMeshDecoder meshDecoder;
    private readonly EcefToProjectTransformer ecefTransformer;
    private readonly PlateauTilesetCache cache;
    private readonly List<string> warnings = new();

    public PlateauTilesetDownloader(
        IPlateauHttpClient http,
        GltfMeshDecoder meshDecoder,
        EcefToProjectTransformer ecefTransformer,
        PlateauTilesetCache? cache = null)
    {
        this.http = http ?? throw new ArgumentNullException(nameof(http));
        walker = new TilesetWalker(http);
        this.meshDecoder = meshDecoder ?? throw new ArgumentNullException(nameof(meshDecoder));
        this.ecefTransformer = ecefTransformer ?? throw new ArgumentNullException(nameof(ecefTransformer));
        this.cache = cache ?? new PlateauTilesetCache();
    }

    public IReadOnlyList<string> Warnings => warnings;

    public async Task<PlateauTilesetModel> DownloadAsync(
        PlateauDatasetEntry entry,
        string areaCode,
        IProgress<PlateauTilesetDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        return await DownloadAsync(entry, areaCode, selectedMeshIds: null, progress, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PlateauTilesetModel> DownloadAsync(
        Uri tilesetUrl,
        string sourceLabel,
        BoundingBoxDegrees? bbox,
        IProgress<PlateauTilesetDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (tilesetUrl is null) throw new ArgumentNullException(nameof(tilesetUrl));
        warnings.Clear();

        string datasetFolder = Path.Combine(
            cache.GetDatasetFolder("ion", sourceLabel.Replace(' ', '-').ToLowerInvariant(), null, null));

        Func<TilesetRegion, bool>? regionFilter = null;
        if (bbox.HasValue)
        {
            BoundingBoxDegrees b = bbox.Value;
            regionFilter = region => region.IntersectsDegrees(
                b.WestLongitude,
                b.SouthLatitude,
                b.EastLongitude,
                b.NorthLatitude);
        }

        IReadOnlyList<TilesetLeaf> leaves = await walker.WalkAsync(tilesetUrl, regionFilter, cancellationToken).ConfigureAwait(false);
        if (bbox.HasValue)
        {
            BoundingBoxDegrees b = bbox.Value;
            leaves = leaves
                .Where(leaf => ShouldDownloadLeafByBbox(leaf, b))
                .ToArray();
        }

        Dictionary<string, PlateauTilesetFeatureBuilder> byId = new(StringComparer.Ordinal);
        JapanMeshCalculator meshCalculator = new JapanMeshCalculator();
        HashSet<string> emptySelectedMeshIds = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < leaves.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TilesetLeaf leaf = leaves[i];
            progress?.Report(new PlateauTilesetDownloadProgress(i, leaves.Count, leaf.B3dmUrl.AbsoluteUri));

            var meshes = await ReadMeshesAsync(datasetFolder, leaf.B3dmUrl, cancellationToken).ConfigureAwait(false);
            if (meshes is null) continue;
            ProjectFeatures(leaf.Id, leaf.Transform, meshes, emptySelectedMeshIds, meshCalculator, byId);
        }

        progress?.Report(new PlateauTilesetDownloadProgress(leaves.Count, leaves.Count, "completed"));

        List<PlateauTilesetFeature> features = new(byId.Count);
        foreach (var pair in byId)
        {
            features.Add(new PlateauTilesetFeature(
                pair.Key,
                pair.Value.Attributes,
                pair.Value.Triangles,
                pair.Value.GridId ?? pair.Value.FallbackLeafId));
        }
        return new PlateauTilesetModel(tilesetUrl.AbsoluteUri, sourceLabel, null, null, null, features);
    }

    public async Task<PlateauTilesetModel> DownloadAsync(
        PlateauDatasetEntry entry,
        string areaCode,
        IReadOnlyCollection<string>? selectedMeshIds,
        IProgress<PlateauTilesetDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (entry is null) throw new ArgumentNullException(nameof(entry));
        warnings.Clear();
        string? sourceUrl = entry.PreferredUrl ?? throw new InvalidOperationException("Dataset entry has no URL.");
        Uri tilesetUri = new Uri(sourceUrl);
        string datasetFolder = cache.GetDatasetFolder(areaCode, entry.TypeEn ?? "unknown", entry.Lod, entry.Texture);

        IReadOnlyList<SelectedMeshBounds> selectedBounds = BuildSelectedMeshBounds(selectedMeshIds);
        // Record the extents we did not read. Neither the selected grid list nor the
        // bounds of a surviving fragment prove that all leaves of a building arrived.
        var omitted = new List<(double, double, double, double)>();
        bool IncludeRegion(TilesetRegion region)
        {
            if (selectedBounds.Any(bounds => region.IntersectsDegrees(
                bounds.WestLongitude, bounds.SouthLatitude, bounds.EastLongitude, bounds.NorthLatitude))) return true;

            Vector3d Project(double lat, double lon) => ecefTransformer.TransformGeographicToProject(
                lat, lon, inputDatum: ecefTransformer.OutputVerticalDatum);
            var corners = new[]
            {
                Project(region.SouthDegrees, region.WestDegrees),
                Project(region.SouthDegrees, region.EastDegrees),
                Project(region.NorthDegrees, region.WestDegrees),
                Project(region.NorthDegrees, region.EastDegrees)
            };
            omitted.Add((corners.Min(p => p.X), corners.Min(p => p.Y), corners.Max(p => p.X), corners.Max(p => p.Y)));
            return false;
        }

        Func<TilesetRegion, bool>? regionFilter = selectedBounds.Count > 0 ? IncludeRegion : null;
        IReadOnlyList<TilesetLeaf> leaves = await walker.WalkAsync(tilesetUri, regionFilter, cancellationToken).ConfigureAwait(false);
        if (regionFilter is not null)
        {
            leaves = leaves.Where(leaf => leaf.BoundingRegion is not TilesetRegion region || IncludeRegion(region)).ToArray();
        }

        Dictionary<string, PlateauTilesetFeatureBuilder> byId = new(StringComparer.Ordinal);
        JapanMeshCalculator meshCalculator = new JapanMeshCalculator();
        HashSet<string> selectedMeshIdSet = new HashSet<string>(
            selectedBounds.Select(bounds => bounds.MeshId),
            StringComparer.Ordinal);

        for (int i = 0; i < leaves.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TilesetLeaf leaf = leaves[i];
            progress?.Report(new PlateauTilesetDownloadProgress(i, leaves.Count, leaf.B3dmUrl.AbsoluteUri));

            var meshes = await ReadMeshesAsync(datasetFolder, leaf.B3dmUrl, cancellationToken).ConfigureAwait(false);
            if (meshes is null) continue;
            ProjectFeatures(leaf.Id, leaf.Transform, meshes, selectedMeshIdSet, meshCalculator, byId);
        }

        progress?.Report(new PlateauTilesetDownloadProgress(leaves.Count, leaves.Count, "completed"));

        List<PlateauTilesetFeature> features = new(byId.Count);
        foreach (var pair in byId)
        {
            features.Add(new PlateauTilesetFeature(
                pair.Key,
                pair.Value.Attributes,
                pair.Value.Triangles,
                pair.Value.GridId ?? pair.Value.FallbackLeafId));
        }
        return new PlateauTilesetModel(sourceUrl, entry.TypeEn ?? string.Empty, entry.Lod, entry.Texture, areaCode, features, selectedMeshIds, omitted);
    }

    private async Task<IReadOnlyList<PlateauTilesetFeatureMesh>?> ReadMeshesAsync(
        string folder, Uri uri, CancellationToken cancellationToken)
    {
        if (cache.TryGet(folder, uri, out string path))
        {
            try
            {
                return meshDecoder.Decode(B3dmParser.Parse(File.ReadAllBytes(path)));
            }
            catch (Exception ex) when (ex is not DracoDecoderUnavailableException and not OperationCanceledException)
            {
                // Older versions cached responses before decoding. Retry once without
                // modifying a legacy entry or treating a successful retry as a skipped tile.
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        byte[] bytes = await http.GetBytesAsync(uri, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<PlateauTilesetFeatureMesh> meshes;
        try
        {
            meshes = meshDecoder.Decode(B3dmParser.Parse(bytes));
        }
        catch (Exception ex) when (ex is not DracoDecoderUnavailableException and not OperationCanceledException)
        {
            warnings.Add($"Skipped {uri.AbsoluteUri}: {ex.Message}");
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        cache.Store(cache.GetFilePath(folder, uri), bytes);
        return meshes;
    }

    private static IReadOnlyList<SelectedMeshBounds> BuildSelectedMeshBounds(IReadOnlyCollection<string>? selectedMeshIds)
    {
        if (selectedMeshIds is null || selectedMeshIds.Count == 0)
        {
            return Array.Empty<SelectedMeshBounds>();
        }

        JapanMeshCalculator meshCalculator = new JapanMeshCalculator();
        List<SelectedMeshBounds> result = new List<SelectedMeshBounds>();
        foreach (string raw in selectedMeshIds)
        {
            string meshId = raw?.Trim() ?? string.Empty;
            if (meshId.Length == 0)
            {
                continue;
            }

            try
            {
                MeshBounds bounds = meshCalculator.GetBounds(new MeshCode { Value = meshId });
                result.Add(new SelectedMeshBounds(
                    meshId,
                    bounds.WestLongitude,
                    bounds.SouthLatitude,
                    bounds.EastLongitude,
                    bounds.NorthLatitude));
            }
            catch
            {
                // Ignore malformed mesh IDs here; the handler validates user-facing payloads.
            }
        }

        return result;
    }

    private static bool ShouldDownloadLeafByBbox(TilesetLeaf leaf, BoundingBoxDegrees bbox)
    {
        if (leaf.BoundingRegion is not TilesetRegion region)
        {
            return true;
        }

        return region.IntersectsDegrees(
            bbox.WestLongitude,
            bbox.SouthLatitude,
            bbox.EastLongitude,
            bbox.NorthLatitude);
    }

    private void ProjectFeatures(
        string leafId,
        Matrix4x4d tileTransform,
        IReadOnlyList<PlateauTilesetFeatureMesh> meshes,
        HashSet<string> selectedMeshIds,
        JapanMeshCalculator meshCalculator,
        Dictionary<string, PlateauTilesetFeatureBuilder> byId)
    {
        foreach (PlateauTilesetFeatureMesh feature in meshes)
        {
            string id = !string.IsNullOrWhiteSpace(feature.GmlId)
                ? feature.GmlId!
                : $"tile-{leafId}-batch-{feature.BatchId}";
            if (!byId.TryGetValue(id, out PlateauTilesetFeatureBuilder? builder))
            {
                builder = new PlateauTilesetFeatureBuilder(feature.Attributes, leafId);
                byId[id] = builder;
            }

            bool needsGridLookup = selectedMeshIds.Count > 0
                ? !builder.HasMatchedSelectedGrid
                : builder.GridId is null;

            foreach (PlateauTilesetTriangle tri in feature.Triangles)
            {
                Vector3d ecefA = tileTransform.TransformPoint(tri.A);
                Vector3d ecefB = tileTransform.TransformPoint(tri.B);
                Vector3d ecefC = tileTransform.TransformPoint(tri.C);

                if (needsGridLookup)
                {
                    TryUpdateFeatureGridId(builder, ecefA, selectedMeshIds, meshCalculator);
                    if (selectedMeshIds.Count > 0 && !builder.HasMatchedSelectedGrid)
                    {
                        TryUpdateFeatureGridId(builder, ecefB, selectedMeshIds, meshCalculator);
                    }
                    if (selectedMeshIds.Count > 0 && !builder.HasMatchedSelectedGrid)
                    {
                        TryUpdateFeatureGridId(builder, ecefC, selectedMeshIds, meshCalculator);
                    }

                    needsGridLookup = selectedMeshIds.Count > 0
                        ? !builder.HasMatchedSelectedGrid
                        : builder.GridId is null;
                }

                Vector3d a = ecefTransformer.TransformEcefToProject(ecefA);
                Vector3d b = ecefTransformer.TransformEcefToProject(ecefB);
                Vector3d c = ecefTransformer.TransformEcefToProject(ecefC);
                builder.Triangles.Add(new PlateauTilesetTriangle(a, b, c));
            }
        }
    }

    private static void TryUpdateFeatureGridId(
        PlateauTilesetFeatureBuilder builder,
        Vector3d ecef,
        HashSet<string> selectedMeshIds,
        JapanMeshCalculator meshCalculator)
    {
        GeodeticCoordinate geo = EcefGeodeticConverter.ToGeodetic(ecef);
        if (!JapanMeshDomain.IsSupportedCoordinate(geo.LatitudeDegrees, geo.LongitudeDegrees))
        {
            return;
        }

        string meshId = meshCalculator.Calculate(geo.LatitudeDegrees, geo.LongitudeDegrees, JapanMeshLevel.Tertiary).Value;
        if (selectedMeshIds.Count > 0)
        {
            if (selectedMeshIds.Contains(meshId))
            {
                builder.GridId = meshId;
                builder.HasMatchedSelectedGrid = true;
            }
            else if (builder.GridId is null)
            {
                builder.GridId = meshId;
            }
        }
        else if (builder.GridId is null)
        {
            builder.GridId = meshId;
        }
    }

    private sealed class PlateauTilesetFeatureBuilder
    {
        public PlateauTilesetFeatureBuilder(IReadOnlyDictionary<string, object?> attributes, string fallbackLeafId)
        {
            Attributes = attributes;
            FallbackLeafId = fallbackLeafId;
        }

        public IReadOnlyDictionary<string, object?> Attributes { get; }
        public string FallbackLeafId { get; }
        public string? GridId { get; set; }
        public bool HasMatchedSelectedGrid { get; set; }
        public List<PlateauTilesetTriangle> Triangles { get; } = new();
    }

    private sealed class SelectedMeshBounds
    {
        public SelectedMeshBounds(
            string meshId,
            double westLongitude,
            double southLatitude,
            double eastLongitude,
            double northLatitude)
        {
            MeshId = meshId;
            WestLongitude = westLongitude;
            SouthLatitude = southLatitude;
            EastLongitude = eastLongitude;
            NorthLatitude = northLatitude;
        }

        public string MeshId { get; }

        public double WestLongitude { get; }

        public double SouthLatitude { get; }

        public double EastLongitude { get; }

        public double NorthLatitude { get; }
    }
}
