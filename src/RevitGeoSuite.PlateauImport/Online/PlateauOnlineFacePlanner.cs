using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using RevitGeoSuite.Core.Plateau.Tiles3D;

namespace RevitGeoSuite.PlateauImport.Online;

public enum PlateauOnlineFaceKind
{
    Wall = 0,
    Roof = 1,
}

/// <summary>A planar face in project metres. <see cref="Loops"/>[0] is the outer boundary,
/// counter-clockwise about the outward normal; any further loops are holes, clockwise.</summary>
public sealed class PlateauOnlineFace
{
    internal PlateauOnlineFace(PlateauOnlineFaceKind kind, IReadOnlyList<IReadOnlyList<Vector3d>> loops)
    {
        Kind = kind;
        Loops = loops;
    }

    public PlateauOnlineFaceKind Kind { get; }

    public IReadOnlyList<IReadOnlyList<Vector3d>> Loops { get; }
}

public sealed class PlateauOnlineFeatureFaces
{
    internal PlateauOnlineFeatureFaces(IReadOnlyList<PlateauOnlineFace> faces, int sourceTriangleCount, int vertexCount)
    {
        Faces = faces;
        SourceTriangleCount = sourceTriangleCount;
        VertexCount = vertexCount;
    }

    public IReadOnlyList<PlateauOnlineFace> Faces { get; }

    /// <summary>Input triangles that were not degenerate.</summary>
    public int SourceTriangleCount { get; }

    /// <summary>Distinct shared vertices referenced by <see cref="Faces"/>.</summary>
    public int VertexCount { get; }
}

/// <summary>
/// Provisional bounds on face planning. A PLATEAU LOD2 building is usually well under 5,000
/// triangles; the per-feature limit only stops a pathological mesh. The dataset limit keeps planning
/// time and memory proportional to a few dense 1 km grids. The face limit bounds the quadratic
/// boundary check for one merged face. Exceeding a limit never drops geometry: the feature (or
/// dataset) keeps its original triangles, or the region its triangles.
/// </summary>
public sealed class PlateauOnlineFaceLimits
{
    public const int DefaultMaxTrianglesPerFeature = 100_000;
    public const long DefaultMaxTrianglesPerDataset = 4_000_000;
    public const int DefaultMaxVerticesPerFace = 1_024;

    public static readonly PlateauOnlineFaceLimits Default = new PlateauOnlineFaceLimits(
        DefaultMaxTrianglesPerFeature, DefaultMaxTrianglesPerDataset, DefaultMaxVerticesPerFace);

    public PlateauOnlineFaceLimits(int maxTrianglesPerFeature, long maxTrianglesPerDataset, int maxVerticesPerFace)
    {
        if (maxTrianglesPerFeature < 1) throw new ArgumentOutOfRangeException(nameof(maxTrianglesPerFeature));
        if (maxTrianglesPerDataset < 1) throw new ArgumentOutOfRangeException(nameof(maxTrianglesPerDataset));
        if (maxVerticesPerFace < 3) throw new ArgumentOutOfRangeException(nameof(maxVerticesPerFace));
        MaxTrianglesPerFeature = maxTrianglesPerFeature;
        MaxTrianglesPerDataset = maxTrianglesPerDataset;
        MaxVerticesPerFace = maxVerticesPerFace;
    }

    public int MaxTrianglesPerFeature { get; }

    public long MaxTrianglesPerDataset { get; }

    public int MaxVerticesPerFace { get; }
}

/// <summary>Planned faces of one dataset. Features without an entry keep their original triangles.</summary>
public sealed class PlateauOnlinePreparedFaces
{
    private readonly Dictionary<PlateauTilesetFeature, PlateauOnlineFeatureFaces> byFeature;

    internal PlateauOnlinePreparedFaces(
        Dictionary<PlateauTilesetFeature, PlateauOnlineFeatureFaces> byFeature,
        IReadOnlyList<string> warnings)
    {
        this.byFeature = byFeature;
        Warnings = warnings;
    }

    public IReadOnlyList<string> Warnings { get; }

    public int PlannedFeatureCount => byFeature.Count;

    public bool TryGet(PlateauTilesetFeature feature, out PlateauOnlineFeatureFaces faces)
    {
        return byFeature.TryGetValue(feature, out faces!);
    }
}

/// <summary>
/// Turns the triangles of one online building into a deterministic list of planar faces, off the
/// Revit thread. It welds vertices, then merges edge-connected triangles into one face only when it
/// can prove the result: shared edges are manifold and consistently wound, every vertex lies on the
/// seed plane, the boundary chains into exactly one outer loop and non-touching holes, and no two
/// boundary edges cross. Anything else keeps its triangles. Faces facing up within 60° of horizontal
/// are roofs; everything else, including undersides, uses the wall appearance.
/// </summary>
public static class PlateauOnlineFacePlanner
{
    public const double WeldToleranceMeters = 1e-4;
    public const double PlaneToleranceMeters = 5e-4;
    public const double StraightToleranceMeters = 1e-4;

    /// <summary>cos 1°: neighbours whose normals differ more are never merged, even if tiny.</summary>
    public const double MinNormalCosine = 0.99984769515639127;

    /// <summary>cos 60°: a face is a roof when its unit normal's Z is at least this.</summary>
    public const double RoofMinNormalZ = 0.5;

    // The importer drops triangles whose cross product is at most 1e-8 ft²; the same in m².
    private const double DegenerateCrossMeters = 1e-8 * 0.3048 * 0.3048;
    private const int CancellationStride = 4096;

    public static PlateauOnlinePreparedFaces Prepare(
        PlateauTilesetModel dataset,
        CancellationToken cancellationToken,
        PlateauOnlineFaceLimits? limits = null)
    {
        if (dataset is null) throw new ArgumentNullException(nameof(dataset));
        cancellationToken.ThrowIfCancellationRequested();
        limits ??= PlateauOnlineFaceLimits.Default;

        var byFeature = new Dictionary<PlateauTilesetFeature, PlateauOnlineFeatureFaces>(FeatureIdentity.Instance);
        var warnings = new List<string>();
        long total = 0;
        foreach (PlateauTilesetFeature feature in dataset.Features)
        {
            cancellationToken.ThrowIfCancellationRequested();
            total += feature.Triangles.Count;
        }

        if (total > limits.MaxTrianglesPerDataset)
        {
            warnings.Add(string.Format(
                CultureInfo.InvariantCulture,
                "Kept the original triangles for dataset {0}: its {1} triangles exceed the face-merge limit of {2}. Select fewer grids to merge building faces.",
                DescribeDataset(dataset), total, limits.MaxTrianglesPerDataset));
            return new PlateauOnlinePreparedFaces(byFeature, warnings);
        }

        foreach (PlateauTilesetFeature feature in dataset.Features)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (feature.Triangles.Count > limits.MaxTrianglesPerFeature)
            {
                warnings.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "Kept the original triangles for {0}: its {1} triangles exceed the per-building face-merge limit of {2}.",
                    feature.Id, feature.Triangles.Count, limits.MaxTrianglesPerFeature));
                continue;
            }

            PlateauOnlineFeatureFaces? faces = PlanFeature(feature.Triangles, limits, cancellationToken, out bool hitVertexLimit);
            if (faces is null)
            {
                warnings.Add($"Kept the original triangles for {feature.Id} because joining nearby vertices would change a surface.");
                continue;
            }

            if (hitVertexLimit)
            {
                warnings.Add($"Kept individual triangles in {feature.Id} where a merged face exceeded {limits.MaxVerticesPerFace} vertices.");
            }

            if (faces.Faces.Count > 0)
            {
                byFeature[feature] = faces;
            }
        }

        return new PlateauOnlinePreparedFaces(byFeature, warnings);
    }

    internal static PlateauOnlineFeatureFaces? PlanFeature(
        IReadOnlyList<PlateauTilesetTriangle> source,
        PlateauOnlineFaceLimits limits,
        CancellationToken cancellationToken,
        out bool hitVertexLimit)
    {
        hitVertexLimit = false;
        var mesh = new Mesh(source.Count);
        for (int i = 0; i < source.Count; i++)
        {
            if (i % CancellationStride == 0) cancellationToken.ThrowIfCancellationRequested();
            if (!mesh.TryAddTriangle(source[i])) return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        mesh.IndexEdges();
        int[] regionOf = mesh.GrowRegions(cancellationToken);

        var regions = new List<List<int>>();
        var regionIndex = new Dictionary<int, int>();
        for (int t = 0; t < mesh.Triangles.Count; t++)
        {
            if (!regionIndex.TryGetValue(regionOf[t], out int r))
            {
                r = regions.Count;
                regionIndex.Add(regionOf[t], r);
                regions.Add(new List<int>());
            }

            regions[r].Add(t);
        }

        // Faces in order of their first source triangle.
        var planned = new List<PlannedFace>(regions.Count);
        foreach (List<int> region in regions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Tri seed = mesh.Triangles[regionOf[region[0]]];
            List<List<int>>? loops = region.Count > 1 ? mesh.TryBuildPolygon(region, seed.Normal, limits.MaxVerticesPerFace) : null;
            if (loops is not null)
            {
                planned.Add(new PlannedFace(Classify(seed.Normal), loops));
                continue;
            }

            foreach (int t in region)
            {
                Tri tri = mesh.Triangles[t];
                planned.Add(new PlannedFace(Classify(tri.Normal), new List<List<int>> { new List<int> { tri.A, tri.B, tri.C } }));
            }
        }

        bool[] removable = mesh.FindStraightVertices(planned);
        var faces = new List<PlateauOnlineFace>(planned.Count);
        var used = new HashSet<int>();
        foreach (PlannedFace face in planned)
        {
            var loops = new List<IReadOnlyList<Vector3d>>(face.Loops.Count);
            foreach (List<int> loop in face.Loops)
            {
                var points = new List<Vector3d>(loop.Count);
                foreach (int v in loop)
                {
                    if (removable[v]) continue;
                    points.Add(mesh.Positions[v]);
                    used.Add(v);
                }

                loops.Add(points);
            }

            faces.Add(new PlateauOnlineFace(face.Kind, loops));
        }

        cancellationToken.ThrowIfCancellationRequested();
        hitVertexLimit = mesh.HitVertexLimit;
        return new PlateauOnlineFeatureFaces(faces, mesh.Triangles.Count, used.Count);
    }

    internal static PlateauOnlineFaceKind Classify(Vector3d unitNormal) =>
        unitNormal.Z >= RoofMinNormalZ ? PlateauOnlineFaceKind.Roof : PlateauOnlineFaceKind.Wall;

    private static string DescribeDataset(PlateauTilesetModel dataset)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(dataset.AreaCode)) parts.Add(dataset.AreaCode!.Trim());
        if (!string.IsNullOrWhiteSpace(dataset.TypeEn)) parts.Add(dataset.TypeEn.Trim());
        if (!string.IsNullOrWhiteSpace(dataset.Lod)) parts.Add("LOD" + dataset.Lod!.Trim());
        return parts.Count == 0 ? dataset.SourceUrl : string.Join(" ", parts);
    }

    private static double Dot(Vector3d a, Vector3d b) => (a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z);

    private static Vector3d Cross(Vector3d a, Vector3d b) =>
        new Vector3d((a.Y * b.Z) - (a.Z * b.Y), (a.Z * b.X) - (a.X * b.Z), (a.X * b.Y) - (a.Y * b.X));

    private sealed class PlannedFace
    {
        public PlannedFace(PlateauOnlineFaceKind kind, List<List<int>> loops)
        {
            Kind = kind;
            Loops = loops;
        }

        public PlateauOnlineFaceKind Kind { get; }

        public List<List<int>> Loops { get; }
    }

    private readonly struct Tri
    {
        public Tri(int a, int b, int c, Vector3d normal, double area)
        {
            A = a;
            B = b;
            C = c;
            Normal = normal;
            Area = area;
        }

        public int A { get; }

        public int B { get; }

        public int C { get; }

        public Vector3d Normal { get; }

        public double Area { get; }

        public int this[int corner] => corner == 0 ? A : corner == 1 ? B : C;
    }

    private sealed class Mesh
    {
        private readonly Dictionary<(long, long, long), List<int>> cells = new Dictionary<(long, long, long), List<int>>();
        private Dictionary<long, int> directedUses = new Dictionary<long, int>();
        private Dictionary<long, int> directedOwner = new Dictionary<long, int>();

        public Mesh(int capacity)
        {
            Triangles = new List<Tri>(capacity);
        }

        public List<Vector3d> Positions { get; } = new List<Vector3d>();

        public List<Tri> Triangles { get; }

        public bool HitVertexLimit { get; private set; }

        public bool TryAddTriangle(PlateauTilesetTriangle source)
        {
            // Apply the importer's degeneracy test to the original triangle. A rejected
            // point must not become the snap target of a later, valid face.
            Vector3d original = Cross(source.B - source.A, source.C - source.A);
            double originalLength = original.Length;
            if (originalLength <= DegenerateCrossMeters) return true;

            int a = Weld(source.A);
            int b = Weld(source.B);
            int c = Weld(source.C);
            if (a == b || b == c || c == a) return false;

            Vector3d cross = Cross(Positions[b] - Positions[a], Positions[c] - Positions[a]);
            double length = cross.Length;
            // Falling back per building keeps adjacent faces on the same vertex set.
            if (!(length > DegenerateCrossMeters)
                || !(Dot(original, cross) >= MinNormalCosine * originalLength * length)) return false;
            Triangles.Add(new Tri(a, b, c, cross * (1.0 / length), length / 2.0));
            return true;
        }

        public void IndexEdges()
        {
            directedUses = new Dictionary<long, int>(Triangles.Count * 3);
            directedOwner = new Dictionary<long, int>(Triangles.Count * 3);
            for (int t = 0; t < Triangles.Count; t++)
            {
                Tri tri = Triangles[t];
                for (int corner = 0; corner < 3; corner++)
                {
                    long key = EdgeKey(tri[corner], tri[(corner + 1) % 3]);
                    directedUses.TryGetValue(key, out int uses);
                    directedUses[key] = uses + 1;
                    if (uses == 0) directedOwner[key] = t;
                }
            }
        }

        /// <summary>Region id per triangle: the seed triangle's index. Seeds go largest first.</summary>
        public int[] GrowRegions(CancellationToken cancellationToken)
        {
            int count = Triangles.Count;
            int[] order = new int[count];
            for (int i = 0; i < count; i++) order[i] = i;
            Array.Sort(order, (x, y) =>
            {
                int byArea = Triangles[y].Area.CompareTo(Triangles[x].Area);
                return byArea != 0 ? byArea : x.CompareTo(y);
            });

            int[] regionOf = new int[count];
            for (int i = 0; i < count; i++) regionOf[i] = -1;
            var queue = new Queue<int>();
            int visited = 0;
            foreach (int seed in order)
            {
                if (regionOf[seed] >= 0) continue;
                Tri seedTri = Triangles[seed];
                Vector3d normal = seedTri.Normal;
                double offset = Dot(normal, Positions[seedTri.A]);
                regionOf[seed] = seed;
                queue.Enqueue(seed);
                while (queue.Count > 0)
                {
                    if (++visited % CancellationStride == 0) cancellationToken.ThrowIfCancellationRequested();
                    Tri tri = Triangles[queue.Dequeue()];
                    for (int corner = 0; corner < 3; corner++)
                    {
                        int u = tri[corner];
                        int v = tri[(corner + 1) % 3];
                        if (!TryManifoldNeighbour(u, v, out int next) || regionOf[next] >= 0) continue;
                        Tri candidate = Triangles[next];
                        if (Dot(candidate.Normal, normal) < MinNormalCosine
                            || !OnPlane(candidate, normal, offset)) continue;
                        regionOf[next] = seed;
                        queue.Enqueue(next);
                    }
                }
            }

            return regionOf;
        }

        /// <summary>
        /// Loops of vertex indices (outer first) when the region is provably one planar polygon with
        /// holes, else null.
        /// </summary>
        public List<List<int>>? TryBuildPolygon(List<int> region, Vector3d normal, int maxVertices)
        {
            var uses = new Dictionary<long, int>(region.Count * 3);
            foreach (int t in region)
            {
                Tri tri = Triangles[t];
                for (int corner = 0; corner < 3; corner++)
                {
                    long key = EdgeKey(tri[corner], tri[(corner + 1) % 3]);
                    if (uses.ContainsKey(key)) return null;
                    uses.Add(key, 1);
                }
            }

            var next = new Dictionary<int, int>();
            var targets = new HashSet<int>();
            foreach (int t in region)
            {
                Tri tri = Triangles[t];
                for (int corner = 0; corner < 3; corner++)
                {
                    int u = tri[corner];
                    int v = tri[(corner + 1) % 3];
                    if (uses.ContainsKey(EdgeKey(v, u))) continue;
                    if (next.ContainsKey(u) || !targets.Add(v)) return null; // A pinched vertex.
                    next.Add(u, v);
                }
            }

            if (next.Count > maxVertices)
            {
                HitVertexLimit = true;
                return null;
            }

            var starts = new List<int>(next.Keys);
            starts.Sort();
            var seen = new HashSet<int>();
            var loops = new List<List<int>>();
            foreach (int start in starts)
            {
                if (seen.Contains(start)) continue;
                var loop = new List<int>();
                int v = start;
                do
                {
                    if (!seen.Add(v) || !next.TryGetValue(v, out int after)) return null;
                    loop.Add(v);
                    v = after;
                }
                while (v != start);
                loops.Add(loop);
            }

            Basis basis = new Basis(normal);
            var projected = new List<(double X, double Y)[]>(loops.Count);
            int outer = -1;
            double loopArea = 0;
            for (int i = 0; i < loops.Count; i++)
            {
                (double X, double Y)[] points = basis.Project(Positions, loops[i]);
                projected.Add(points);
                double area = SignedArea(points);
                loopArea += area;
                if (area > 0)
                {
                    if (outer >= 0) return null;
                    outer = i;
                }
                else if (!(area < 0))
                {
                    return null;
                }
            }

            if (outer < 0) return null;

            double triangleArea = 0;
            foreach (int t in region)
            {
                Tri tri = Triangles[t];
                (double X, double Y)[] points = basis.Project(Positions, new[] { tri.A, tri.B, tri.C });
                triangleArea += SignedArea(points);
            }

            if (Math.Abs(loopArea - triangleArea) > 1e-9 + (1e-9 * Math.Abs(triangleArea))) return null;
            if (HasCrossingEdges(loops, projected)) return null;

            (double X, double Y)[] outerPoints = projected[outer];
            for (int i = 0; i < loops.Count; i++)
            {
                if (i == outer) continue;
                (double X, double Y) probe = projected[i][0];
                if (!Inside(outerPoints, probe)) return null;
                for (int j = 0; j < loops.Count; j++)
                {
                    if (j != outer && j != i && Inside(projected[j], probe)) return null;
                }
            }

            var ordered = new List<List<int>>(loops.Count) { loops[outer] };
            for (int i = 0; i < loops.Count; i++)
            {
                if (i != outer) ordered.Add(loops[i]);
            }

            return ordered;
        }

        /// <summary>
        /// Vertices that lie straight between their neighbours in every loop that uses them, including
        /// kept triangles. Removing them from all such loops leaves every shared edge identical on both
        /// sides.
        /// </summary>
        public bool[] FindStraightVertices(List<PlannedFace> faces)
        {
            var straight = new bool[Positions.Count];
            var bent = new bool[Positions.Count];
            foreach (PlannedFace face in faces)
            {
                foreach (List<int> loop in face.Loops)
                {
                    for (int i = 0; i < loop.Count; i++)
                    {
                        int v = loop[i];
                        if (bent[v]) continue;
                        Vector3d previous = Positions[loop[(i + loop.Count - 1) % loop.Count]];
                        Vector3d following = Positions[loop[(i + 1) % loop.Count]];
                        if (IsStraight(previous, Positions[v], following)) straight[v] = true;
                        else bent[v] = true;
                    }
                }
            }

            for (int v = 0; v < straight.Length; v++)
            {
                straight[v] &= !bent[v];
            }

            // Each removed run must stay within tolerance of the edge that replaces it, so a gentle
            // curve of nearly straight steps is kept. Keeping a vertex only shortens other runs, so
            // repeat until no loop changes.
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (PlannedFace face in faces)
                {
                    foreach (List<int> loop in face.Loops)
                    {
                        changed |= KeepUnsupportedRuns(loop, straight);
                    }
                }
            }

            return straight;
        }

        private bool KeepUnsupportedRuns(List<int> loop, bool[] straight)
        {
            var kept = new List<int>();
            for (int i = 0; i < loop.Count; i++)
            {
                if (!straight[loop[i]]) kept.Add(i);
            }

            bool changed = false;
            if (kept.Count < 3)
            {
                foreach (int v in loop)
                {
                    changed |= straight[v];
                    straight[v] = false;
                }

                return changed;
            }

            for (int k = 0; k < kept.Count; k++)
            {
                int from = kept[k];
                int to = kept[(k + 1) % kept.Count];
                Vector3d a = Positions[loop[from]];
                Vector3d b = Positions[loop[to]];
                bool supported = true;
                for (int i = (from + 1) % loop.Count; i != to; i = (i + 1) % loop.Count)
                {
                    supported &= IsStraight(a, Positions[loop[i]], b);
                }

                if (supported) continue;
                for (int i = (from + 1) % loop.Count; i != to; i = (i + 1) % loop.Count)
                {
                    straight[loop[i]] = false;
                }

                changed = true;
            }

            return changed;
        }

        private static bool IsStraight(Vector3d previous, Vector3d point, Vector3d following)
        {
            Vector3d span = following - previous;
            double length = span.Length;
            if (length <= 0) return false;
            Vector3d toPoint = point - previous;
            double along = Dot(toPoint, span) / length;
            if (along <= 0 || along >= length) return false;
            return Cross(toPoint, span).Length / length <= StraightToleranceMeters;
        }

        private bool TryManifoldNeighbour(int u, int v, out int neighbour)
        {
            neighbour = -1;
            return directedUses.TryGetValue(EdgeKey(u, v), out int forward) && forward == 1
                && directedUses.TryGetValue(EdgeKey(v, u), out int backward) && backward == 1
                && directedOwner.TryGetValue(EdgeKey(v, u), out neighbour);
        }

        private bool OnPlane(Tri tri, Vector3d normal, double offset)
        {
            return Math.Abs(Dot(normal, Positions[tri.A]) - offset) <= PlaneToleranceMeters
                && Math.Abs(Dot(normal, Positions[tri.B]) - offset) <= PlaneToleranceMeters
                && Math.Abs(Dot(normal, Positions[tri.C]) - offset) <= PlaneToleranceMeters;
        }

        private int Weld(Vector3d point)
        {
            long cx = Cell(point.X);
            long cy = Cell(point.Y);
            long cz = Cell(point.Z);
            int best = -1;
            for (long dx = -1; dx <= 1; dx++)
            {
                for (long dy = -1; dy <= 1; dy++)
                {
                    for (long dz = -1; dz <= 1; dz++)
                    {
                        if (!cells.TryGetValue((cx + dx, cy + dy, cz + dz), out List<int>? members)) continue;
                        foreach (int candidate in members)
                        {
                            if ((best < 0 || candidate < best)
                                && (Positions[candidate] - point).Length <= WeldToleranceMeters)
                            {
                                best = candidate;
                            }
                        }
                    }
                }
            }

            if (best >= 0) return best;
            int index = Positions.Count;
            Positions.Add(point);
            if (!cells.TryGetValue((cx, cy, cz), out List<int>? cell))
            {
                cell = new List<int>(1);
                cells.Add((cx, cy, cz), cell);
            }

            cell.Add(index);
            return index;
        }

        private static long Cell(double coordinate) => (long)Math.Floor(coordinate / WeldToleranceMeters);

        private static long EdgeKey(int from, int to) => ((long)from << 32) | (uint)to;
    }

    private readonly struct Basis
    {
        private readonly Vector3d u;
        private readonly Vector3d v;

        public Basis(Vector3d normal)
        {
            Vector3d axis = Math.Abs(normal.X) < 0.9 ? new Vector3d(1, 0, 0) : new Vector3d(0, 1, 0);
            Vector3d first = Cross(axis, normal);
            u = first * (1.0 / first.Length);
            v = Cross(normal, u);
        }

        public (double X, double Y)[] Project(List<Vector3d> positions, IReadOnlyList<int> loop)
        {
            var points = new (double X, double Y)[loop.Count];
            for (int i = 0; i < loop.Count; i++)
            {
                Vector3d p = positions[loop[i]];
                points[i] = (Dot(p, u), Dot(p, v));
            }

            return points;
        }
    }

    private static double SignedArea((double X, double Y)[] points)
    {
        double sum = 0;
        for (int i = 0; i < points.Length; i++)
        {
            (double X, double Y) a = points[i];
            (double X, double Y) b = points[(i + 1) % points.Length];
            sum += (a.X * b.Y) - (b.X * a.Y);
        }

        return sum / 2.0;
    }

    private static bool Inside((double X, double Y)[] polygon, (double X, double Y) point)
    {
        bool inside = false;
        for (int i = 0, j = polygon.Length - 1; i < polygon.Length; j = i++)
        {
            (double X, double Y) a = polygon[i];
            (double X, double Y) b = polygon[j];
            if ((a.Y > point.Y) != (b.Y > point.Y)
                && point.X < ((b.X - a.X) * (point.Y - a.Y) / (b.Y - a.Y)) + a.X)
            {
                inside = !inside;
            }
        }

        return inside;
    }

    /// <summary>True when two boundary edges without a shared vertex touch or cross.</summary>
    private static bool HasCrossingEdges(List<List<int>> loops, List<(double X, double Y)[]> projected)
    {
        var edges = new List<(int From, int To, (double X, double Y) A, (double X, double Y) B)>();
        for (int l = 0; l < loops.Count; l++)
        {
            List<int> loop = loops[l];
            (double X, double Y)[] points = projected[l];
            for (int i = 0; i < loop.Count; i++)
            {
                int j = (i + 1) % loop.Count;
                edges.Add((loop[i], loop[j], points[i], points[j]));
            }
        }

        for (int i = 0; i < edges.Count; i++)
        {
            for (int j = i + 1; j < edges.Count; j++)
            {
                var e = edges[i];
                var f = edges[j];
                if (e.From == f.From || e.From == f.To || e.To == f.From || e.To == f.To) continue;
                if (SegmentsTouch(e.A, e.B, f.A, f.B)) return true;
            }
        }

        return false;
    }

    private static bool SegmentsTouch((double X, double Y) p1, (double X, double Y) p2, (double X, double Y) q1, (double X, double Y) q2)
    {
        if (Math.Max(p1.X, p2.X) + StraightToleranceMeters < Math.Min(q1.X, q2.X)
            || Math.Max(q1.X, q2.X) + StraightToleranceMeters < Math.Min(p1.X, p2.X)
            || Math.Max(p1.Y, p2.Y) + StraightToleranceMeters < Math.Min(q1.Y, q2.Y)
            || Math.Max(q1.Y, q2.Y) + StraightToleranceMeters < Math.Min(p1.Y, p2.Y))
        {
            return false;
        }

        double d1 = Orientation(q1, q2, p1);
        double d2 = Orientation(q1, q2, p2);
        double d3 = Orientation(p1, p2, q1);
        double d4 = Orientation(p1, p2, q2);
        if (((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0))) return true;

        return DistanceToSegment(p1, q1, q2) <= StraightToleranceMeters
            || DistanceToSegment(p2, q1, q2) <= StraightToleranceMeters
            || DistanceToSegment(q1, p1, p2) <= StraightToleranceMeters
            || DistanceToSegment(q2, p1, p2) <= StraightToleranceMeters;
    }

    private static double Orientation((double X, double Y) a, (double X, double Y) b, (double X, double Y) c) =>
        ((b.X - a.X) * (c.Y - a.Y)) - ((b.Y - a.Y) * (c.X - a.X));

    private static double DistanceToSegment((double X, double Y) p, (double X, double Y) a, (double X, double Y) b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        double lengthSquared = (dx * dx) + (dy * dy);
        double t = lengthSquared <= 0 ? 0 : (((p.X - a.X) * dx) + ((p.Y - a.Y) * dy)) / lengthSquared;
        t = t < 0 ? 0 : t > 1 ? 1 : t;
        double ex = a.X + (t * dx) - p.X;
        double ey = a.Y + (t * dy) - p.Y;
        return Math.Sqrt((ex * ex) + (ey * ey));
    }

    private sealed class FeatureIdentity : IEqualityComparer<PlateauTilesetFeature>
    {
        public static readonly FeatureIdentity Instance = new FeatureIdentity();

        public bool Equals(PlateauTilesetFeature? x, PlateauTilesetFeature? y) => ReferenceEquals(x, y);

        public int GetHashCode(PlateauTilesetFeature obj) => RuntimeHelpers.GetHashCode(obj);
    }
}
