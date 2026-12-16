using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Mesh;
using RevitGeoSuite.Core.Plateau.Catalog;

namespace RevitGeoSuite.Core.Plateau.Tiles3D;

/// <summary>What building tileset metadata says about one tertiary grid. It never counts buildings.</summary>
public enum BuildingTileEvidence
{
    /// <summary>The metadata is inconclusive for this grid.</summary>
    Unknown = 0,

    /// <summary>A downloadable building leaf overlaps the grid in positive area, or names it as its mesh.</summary>
    Building = 1,

    /// <summary>Complete, trusted metadata has no downloadable building leaf for the grid.</summary>
    NoBuilding = 2
}

public sealed class PlateauBuildingTileCoverageLimits
{
    /// <summary>Shared time budget across all municipalities while opening the grid list.</summary>
    public TimeSpan MaxAreaLookupTime { get; set; } = TimeSpan.FromSeconds(8);

    public int MaxDepth { get; set; } = TilesetWalker.DefaultMaxDepth;

    public int MaxDocuments { get; set; } = 256;

    public int MaxTiles { get; set; } = 200_000;

    public int MaxDocumentChars { get; set; } = 32 * 1024 * 1024;
}

public sealed class PlateauBuildingTileCoverageRequest
{
    public PlateauBuildingTileCoverageRequest(string areaCode, Uri tilesetUrl, IReadOnlyCollection<string> gridIds)
    {
        AreaCode = areaCode ?? throw new ArgumentNullException(nameof(areaCode));
        TilesetUrl = tilesetUrl ?? throw new ArgumentNullException(nameof(tilesetUrl));
        GridIds = gridIds ?? throw new ArgumentNullException(nameof(gridIds));
    }

    public string AreaCode { get; }

    public Uri TilesetUrl { get; }

    public IReadOnlyCollection<string> GridIds { get; }
}

public sealed class BuildingTileAreaPartition
{
    public BuildingTileAreaPartition(string[] building, string[] noBuilding, string[] unknown)
    {
        Building = building;
        NoBuilding = noBuilding;
        Unknown = unknown;
    }

    public string[] Building { get; }

    public string[] NoBuilding { get; }

    public string[] Unknown { get; }
}

/// <summary>
/// Classifies tertiary grids from a building 3D Tiles tileset's metadata only (tileset JSON, including
/// external tileset JSON). Content tiles are never requested. Every failure except cancellation degrades
/// to <see cref="BuildingTileEvidence.Unknown"/> for the grids it could affect.
/// </summary>
public sealed class PlateauBuildingTileCoverage
{
    // A leaf bound counts as evidence for each grid it overlaps only when it spans at most 2 x 2 tertiary cells.
    private const double MaxEvidenceLatitudeSpan = 2.0 / 120.0;
    private const double MaxEvidenceLongitudeSpan = 2.0 / 80.0;
    // About 0.1 mm: below it an overlap is a shared edge or rounding, not positive area.
    private const double OverlapEpsilonDegrees = 1e-9;

    private readonly IPlateauHttpClient http;
    private readonly PlateauBuildingTileCoverageLimits limits;

    public PlateauBuildingTileCoverage(IPlateauHttpClient http, PlateauBuildingTileCoverageLimits? limits = null)
    {
        this.http = http ?? throw new ArgumentNullException(nameof(http));
        this.limits = limits ?? new PlateauBuildingTileCoverageLimits();
    }

    /// <summary>Classifies each area's grids, walking every distinct tileset URL once for all areas that share it.</summary>
    public static async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, BuildingTileEvidence>>> ClassifyAreasAsync(
        IPlateauHttpClient http,
        IEnumerable<PlateauBuildingTileCoverageRequest> requests,
        CancellationToken cancellationToken,
        PlateauBuildingTileCoverageLimits? limits = null)
    {
        limits ??= new PlateauBuildingTileCoverageLimits();
        using var deadline = new CancellationTokenSource(limits.MaxAreaLookupTime);
        return await ClassifyAreasAsync(http, requests, cancellationToken, deadline.Token, limits).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, BuildingTileEvidence>>> ClassifyAreasAsync(
        IPlateauHttpClient http,
        IEnumerable<PlateauBuildingTileCoverageRequest> requests,
        CancellationToken cancellationToken,
        CancellationToken deadlineToken,
        PlateauBuildingTileCoverageLimits? limits = null)
    {
        if (requests is null) throw new ArgumentNullException(nameof(requests));
        PlateauBuildingTileCoverage coverage = new PlateauBuildingTileCoverage(http, limits);
        Dictionary<string, IReadOnlyDictionary<string, BuildingTileEvidence>> byArea = new(StringComparer.Ordinal);
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadlineToken);
        try
        {
            foreach (IGrouping<string, PlateauBuildingTileCoverageRequest> dataset in requests
                .GroupBy(request => request.TilesetUrl.AbsoluteUri, StringComparer.Ordinal))
            {
                string[] union = dataset.SelectMany(request => request.GridIds).Distinct(StringComparer.Ordinal).ToArray();
                IReadOnlyDictionary<string, BuildingTileEvidence> evidence = await coverage
                    .ClassifyAsync(dataset.First().TilesetUrl, union, lookup.Token)
                    .ConfigureAwait(false);
                foreach (PlateauBuildingTileCoverageRequest request in dataset)
                {
                    byArea[request.AreaCode] = request.GridIds
                        .Distinct(StringComparer.Ordinal)
                        .ToDictionary(id => id, id => evidence[id], StringComparer.Ordinal);
                }
            }
        }
        catch (OperationCanceledException) when (deadlineToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Keep finished areas. Partition reports every unfinished area as unknown.
        }

        cancellationToken.ThrowIfCancellationRequested();
        return byArea;
    }

    /// <summary>Puts each distinct area code of a grid in exactly one array. Missing evidence is unknown.</summary>
    public static BuildingTileAreaPartition Partition(
        string gridId,
        IEnumerable<string> areaCodes,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, BuildingTileEvidence>> evidenceByArea)
    {
        List<string> building = new();
        List<string> noBuilding = new();
        List<string> unknown = new();
        foreach (string areaCode in areaCodes.Distinct(StringComparer.Ordinal))
        {
            BuildingTileEvidence evidence = BuildingTileEvidence.Unknown;
            if (evidenceByArea.TryGetValue(areaCode, out IReadOnlyDictionary<string, BuildingTileEvidence>? grids)
                && grids.TryGetValue(gridId, out BuildingTileEvidence found))
            {
                evidence = found;
            }

            (evidence == BuildingTileEvidence.Building ? building
                : evidence == BuildingTileEvidence.NoBuilding ? noBuilding
                : unknown).Add(areaCode);
        }

        return new BuildingTileAreaPartition(building.ToArray(), noBuilding.ToArray(), unknown.ToArray());
    }

    public async Task<IReadOnlyDictionary<string, BuildingTileEvidence>> ClassifyAsync(
        Uri tilesetUrl,
        IReadOnlyCollection<string> gridIds,
        CancellationToken cancellationToken)
    {
        if (tilesetUrl is null) throw new ArgumentNullException(nameof(tilesetUrl));
        if (gridIds is null) throw new ArgumentNullException(nameof(gridIds));
        cancellationToken.ThrowIfCancellationRequested();

        Walk walk = new Walk(this, BuildCandidates(gridIds), cancellationToken);
        if (walk.Candidates.Count > 0)
        {
            try
            {
                await walk.DocumentAsync(tilesetUrl, inherited: null, Refine.Replace, depth: 0).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                // Budget limits, or anything unexpected: keep the positive evidence found so far, prove no absence.
                walk.Complete = false;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        bool absenceProvable = walk.Complete && walk.SawLeaf;
        Dictionary<string, BuildingTileEvidence> result = new(StringComparer.Ordinal);
        foreach (string id in gridIds)
        {
            result[id] = walk.Positive.Contains(id) ? BuildingTileEvidence.Building
                : absenceProvable && walk.Candidates.ContainsKey(id) && !walk.Tainted.Contains(id) ? BuildingTileEvidence.NoBuilding
                : BuildingTileEvidence.Unknown;
        }

        return result;
    }

    private static Dictionary<string, Rect> BuildCandidates(IEnumerable<string> gridIds)
    {
        JapanMeshCalculator calculator = new JapanMeshCalculator();
        Dictionary<string, Rect> candidates = new(StringComparer.Ordinal);
        foreach (string id in gridIds)
        {
            MeshCode code = new MeshCode { Value = id ?? string.Empty };
            if (!JapanMeshDomain.IsValidTertiaryMeshCode(code))
            {
                continue;
            }

            MeshBounds bounds = calculator.GetBounds(code);
            if (JapanMeshDomain.IsSupportedCoordinate(bounds.CenterLatitude, bounds.CenterLongitude))
            {
                candidates[id!] = new Rect(bounds.WestLongitude, bounds.SouthLatitude, bounds.EastLongitude, bounds.NorthLatitude);
            }
        }

        return candidates;
    }

    private enum Refine
    {
        Replace = 0,
        Add = 1
    }

    private readonly struct Rect
    {
        public Rect(double west, double south, double east, double north)
        {
            West = west;
            South = south;
            East = east;
            North = north;
        }

        public double West { get; }

        public double South { get; }

        public double East { get; }

        public double North { get; }

        public bool IsFine => North - South <= MaxEvidenceLatitudeSpan + OverlapEpsilonDegrees
            && East - West <= MaxEvidenceLongitudeSpan + OverlapEpsilonDegrees;

        /// <summary>Positive-area overlap: a shared edge does not count.</summary>
        public bool Overlaps(Rect other) => Overlap(other) > OverlapEpsilonDegrees;

        /// <summary>Overlap or contact, for decisions that must stay conservative.</summary>
        public bool Touches(Rect other) => Overlap(other) > -OverlapEpsilonDegrees;

        private double Overlap(Rect other) => Math.Min(
            Math.Min(East, other.East) - Math.Max(West, other.West),
            Math.Min(North, other.North) - Math.Max(South, other.South));

        /// <summary>Reads a 3D Tiles region (radians). Invalid or antimeridian-crossing regions are no bound.</summary>
        public static Rect? FromRegion(double[]? region)
        {
            if (region is null || region.Length < 6 || region.Any(value => double.IsNaN(value) || double.IsInfinity(value)))
            {
                return null;
            }

            double west = region[0];
            double south = region[1];
            double east = region[2];
            double north = region[3];
            if (west < -Math.PI || east > Math.PI || south < -Math.PI / 2 || north > Math.PI / 2 || east <= west || north <= south)
            {
                return null;
            }

            const double toDegrees = 180.0 / Math.PI;
            return new Rect(west * toDegrees, south * toDegrees, east * toDegrees, north * toDegrees);
        }
    }

    private sealed class Walk
    {
        private readonly PlateauBuildingTileCoverage owner;
        private readonly CancellationToken ct;
        private readonly Dictionary<string, CoverageTileset?> documents = new(StringComparer.Ordinal);
        private readonly HashSet<string> activeDocuments = new(StringComparer.Ordinal);
        private int tiles;

        public Walk(PlateauBuildingTileCoverage owner, Dictionary<string, Rect> candidates, CancellationToken ct)
        {
            this.owner = owner;
            Candidates = candidates;
            this.ct = ct;
        }

        public Dictionary<string, Rect> Candidates { get; }

        public HashSet<string> Positive { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Tainted { get; } = new(StringComparer.Ordinal);

        public bool Complete { get; set; } = true;

        public bool SawLeaf { get; private set; }

        private PlateauBuildingTileCoverageLimits Limits => owner.limits;

        /// <summary>Marks every candidate the bound could reach as inconclusive; no bound reaches all of them.</summary>
        private void Taint(Rect? bound)
        {
            foreach (KeyValuePair<string, Rect> candidate in Candidates)
            {
                if (bound is not Rect rect || rect.Touches(candidate.Value))
                {
                    Tainted.Add(candidate.Key);
                }
            }
        }

        public async Task DocumentAsync(Uri url, Rect? inherited, Refine refine, int depth)
        {
            ct.ThrowIfCancellationRequested();
            string key = url.AbsoluteUri;
            if (depth > Limits.MaxDepth || !activeDocuments.Add(key))
            {
                Taint(inherited);
                return;
            }

            try
            {
                if (!documents.TryGetValue(key, out CoverageTileset? tileset))
                {
                    if (documents.Count >= Limits.MaxDocuments)
                    {
                        throw new BudgetExceededException();
                    }

                    tileset = await FetchAsync(url).ConfigureAwait(false);
                    documents[key] = tileset;
                }

                if (tileset?.Root is not CoverageTile root)
                {
                    Taint(inherited);
                    return;
                }

                await TileAsync(root, url, inherited, refine, depth).ConfigureAwait(false);
            }
            finally
            {
                activeDocuments.Remove(key);
            }
        }

        private async Task<CoverageTileset?> FetchAsync(Uri url)
        {
            try
            {
                string body = await owner.http.GetStringAsync(url, ct).ConfigureAwait(false);
                return body is null || body.Length > Limits.MaxDocumentChars
                    ? null
                    : JsonConvert.DeserializeObject<CoverageTileset>(body);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                // Unavailable, timed out, truncated or malformed metadata: the caller marks its bound unknown.
                return null;
            }
        }

        /// <summary>Returns whether the subtree held anything a REPLACE parent's content would defer to.</summary>
        private async Task<bool> TileAsync(CoverageTile tile, Uri baseUrl, Rect? inherited, Refine inheritedRefine, int depth)
        {
            ct.ThrowIfCancellationRequested();
            if (++tiles > Limits.MaxTiles)
            {
                throw new BudgetExceededException();
            }

            Rect? own = Rect.FromRegion(tile.BoundingVolume?.Region);
            if (own is Rect ownRect && !Candidates.Values.Any(candidate => ownRect.Touches(candidate)))
            {
                // 3D Tiles bounding volumes enclose their content and children, as the import walker also assumes.
                return true;
            }

            Rect? bound = own ?? inherited;
            if (depth > Limits.MaxDepth || tile.ImplicitTiling is not null || tile.Contents is not null
                || (tile.Extensions?.ContainsKey("3DTILES_implicit_tiling") ?? false)
                || (tile.Children?.Any(child => child is null) ?? false))
            {
                Taint(bound);
                return true;
            }

            Refine refine = ParseRefine(tile.Refine, inheritedRefine);
            bool childrenFound = false;
            foreach (CoverageTile? child in tile.Children ?? new List<CoverageTile?>())
            {
                childrenFound |= await TileAsync(child!, baseUrl, bound, refine, depth + 1).ConfigureAwait(false);
            }

            // REPLACE children supersede the parent's content, as in TilesetWalker.
            if (refine == Refine.Replace && childrenFound)
            {
                return true;
            }

            return await ContentAsync(tile.Content, baseUrl, own, bound, refine, depth).ConfigureAwait(false) || childrenFound;
        }

        private async Task<bool> ContentAsync(CoverageContent? content, Uri baseUrl, Rect? own, Rect? bound, Refine refine, int depth)
        {
            if (content is null)
            {
                return false;
            }

            string? raw = string.IsNullOrEmpty(content.Uri) ? content.Url : content.Uri;
            if (string.IsNullOrEmpty(raw) || !Uri.TryCreate(baseUrl, raw, out Uri? uri))
            {
                Taint(bound);
                return true;
            }

            string path = uri.AbsolutePath;
            if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                await DocumentAsync(uri, bound, refine, depth + 1).ConfigureAwait(false);
                return true;
            }

            if (!path.EndsWith(".b3dm", StringComparison.OrdinalIgnoreCase))
            {
                // Content the import cannot read: its buildings, if any, are unaccounted for.
                Taint(bound);
                return true;
            }

            SawLeaf = true;
            Rect? explicitBound = Rect.FromRegion(content.BoundingVolume?.Region) ?? own;
            AddIdentityEvidence(uri, explicitBound ?? bound);
            if (explicitBound is Rect leaf && leaf.IsFine)
            {
                foreach (KeyValuePair<string, Rect> candidate in Candidates)
                {
                    if (leaf.Overlaps(candidate.Value))
                    {
                        Positive.Add(candidate.Key);
                    }
                }
            }
            else
            {
                Taint(explicitBound ?? bound);
            }

            return true;
        }

        /// <summary>A leaf file named after a tertiary mesh is evidence for that grid unless its bound contradicts it.</summary>
        private void AddIdentityEvidence(Uri uri, Rect? bound)
        {
            string name = uri.Segments.Length > 0 ? Uri.UnescapeDataString(uri.Segments[uri.Segments.Length - 1]) : string.Empty;
            int start = -1;
            for (int i = 0; i <= name.Length; i++)
            {
                bool digit = i < name.Length && name[i] >= '0' && name[i] <= '9';
                if (digit && start < 0)
                {
                    start = i;
                }
                else if (!digit && start >= 0)
                {
                    if (i - start == (int)JapanMeshLevel.Tertiary)
                    {
                        string id = name.Substring(start, i - start);
                        if (Candidates.TryGetValue(id, out Rect mesh)
                            && (bound is not Rect rect || rect.Overlaps(mesh)))
                        {
                            Positive.Add(id);
                        }
                    }

                    start = -1;
                }
            }
        }

        private static Refine ParseRefine(string? refine, Refine inherited)
        {
            string normalized = refine?.Trim() ?? string.Empty;
            if (string.Equals(normalized, "ADD", StringComparison.OrdinalIgnoreCase)) return Refine.Add;
            if (string.Equals(normalized, "REPLACE", StringComparison.OrdinalIgnoreCase)) return Refine.Replace;
            return inherited;
        }
    }

    private sealed class BudgetExceededException : Exception
    {
    }

    private sealed class CoverageTileset
    {
        [JsonProperty("root")]
        public CoverageTile? Root { get; set; }
    }

    private sealed class CoverageTile
    {
        [JsonProperty("boundingVolume")]
        public CoverageBoundingVolume? BoundingVolume { get; set; }

        [JsonProperty("refine")]
        public string? Refine { get; set; }

        [JsonProperty("content")]
        public CoverageContent? Content { get; set; }

        [JsonProperty("contents")]
        public JToken? Contents { get; set; }

        [JsonProperty("implicitTiling")]
        public JToken? ImplicitTiling { get; set; }

        [JsonProperty("extensions")]
        public Dictionary<string, JToken?>? Extensions { get; set; }

        [JsonProperty("children")]
        public List<CoverageTile?>? Children { get; set; }
    }

    private sealed class CoverageContent
    {
        [JsonProperty("uri")]
        public string? Uri { get; set; }

        [JsonProperty("url")]
        public string? Url { get; set; }

        [JsonProperty("boundingVolume")]
        public CoverageBoundingVolume? BoundingVolume { get; set; }
    }

    private sealed class CoverageBoundingVolume
    {
        [JsonProperty("region")]
        public double[]? Region { get; set; }
    }
}
