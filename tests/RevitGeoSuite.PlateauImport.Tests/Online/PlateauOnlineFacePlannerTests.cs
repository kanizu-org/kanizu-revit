using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using RevitGeoSuite.Core.Plateau.Tiles3D;
using RevitGeoSuite.PlateauImport.Online;
using Xunit;
using Xunit.Abstractions;

namespace RevitGeoSuite.PlateauImport.Tests.Online;

public sealed class PlateauOnlineFacePlannerTests
{
    private readonly ITestOutputHelper output;

    public PlateauOnlineFacePlannerTests(ITestOutputHelper output)
    {
        this.output = output;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-0.00003)]
    public void A_weld_cannot_erase_or_reverse_a_valid_surface(double anchor)
    {
        // The first panel puts a vertex close enough to snap the tip of the second.
        // Snapping would flatten or turn over a narrow but valid triangular face.
        var panel = new List<PlateauTilesetTriangle>
        {
            new PlateauTilesetTriangle(P(0, anchor, 0), P(3, 0, 3), P(-3, 0, 3)),
            new PlateauTilesetTriangle(P(-5, 0, 0), P(5, 0, 0), P(0, 0.00005, 0))
        };
        var model = Model(Feature("thin", panel), Feature("box", Box(0, 0, 0, 2, 2, 2)));

        PlateauOnlinePreparedFaces prepared = PlateauOnlineFacePlanner.Prepare(model, CancellationToken.None);

        Assert.False(prepared.TryGet(model.Features[0], out _));
        Assert.Contains("thin", Assert.Single(prepared.Warnings));
        Assert.True(prepared.TryGet(model.Features[1], out PlateauOnlineFeatureFaces box));
        Assert.Equal(6, box.Faces.Count);
    }

    [Fact]
    public void Cancellation_takes_priority_over_an_oversized_dataset()
    {
        var model = Model(Feature("box", Box(0, 0, 0, 1, 1, 1)));
        Assert.Throws<OperationCanceledException>(() =>
            PlateauOnlineFacePlanner.Prepare(model, new CancellationToken(true), new PlateauOnlineFaceLimits(10, 10, 64)));
    }

    [Fact]
    public void A_box_becomes_six_faces_on_eight_shared_vertices()
    {
        List<PlateauTilesetTriangle> mesh = Box(0, 0, 0, 10, 6, 3);

        PlateauOnlineFeatureFaces faces = Plan(mesh);

        Assert.Equal(12, faces.SourceTriangleCount);
        Assert.Equal(6, faces.Faces.Count);
        Assert.Equal(8, faces.VertexCount);
        Assert.All(faces.Faces, face => Assert.Equal(4, Assert.Single(face.Loops).Count));
        Assert.Equal(1, faces.Faces.Count(face => face.Kind == PlateauOnlineFaceKind.Roof));
        AssertFaithful(mesh, faces);
    }

    [Fact]
    public void A_gable_house_keeps_its_ridge_and_merges_each_gable_end()
    {
        List<PlateauTilesetTriangle> mesh = GableHouse(0, 0, 10, 6, 3, 5);

        PlateauOnlineFeatureFaces faces = Plan(mesh);

        Assert.Equal(16, faces.SourceTriangleCount);
        Assert.Equal(7, faces.Faces.Count);
        Assert.Equal(2, faces.Faces.Count(face => face.Kind == PlateauOnlineFaceKind.Roof));
        Assert.Equal(2, faces.Faces.Count(face => face.Loops[0].Count == 5));
        AssertFaithful(mesh, faces);
    }

    [Fact]
    public void Straight_vertices_shared_by_merged_faces_are_removed_on_both_sides()
    {
        // Storey bands split every wall; the band vertices lie straight on the wall edges.
        List<PlateauTilesetTriangle> mesh = BandedBox(10, 6, 9, storeys: 3);

        PlateauOnlineFeatureFaces faces = Plan(mesh);

        Assert.Equal(6, faces.Faces.Count);
        Assert.Equal(8, faces.VertexCount);
        AssertFaithful(mesh, faces);
    }

    [Fact]
    public void A_straight_vertex_shared_with_a_kept_triangle_stays_to_avoid_a_crack()
    {
        // A wall of two panels meets two roof triangles on different planes at its top midpoint.
        var mesh = new List<PlateauTilesetTriangle>();
        mesh.AddRange(Quad(P(0, 0, 0), P(5, 0, 0), P(5, 0, 3), P(0, 0, 3)));
        mesh.AddRange(Quad(P(5, 0, 0), P(10, 0, 0), P(10, 0, 3), P(5, 0, 3)));
        mesh.Add(new PlateauTilesetTriangle(P(0, 0, 3), P(5, 0, 3), P(2, 5, 4)));
        mesh.Add(new PlateauTilesetTriangle(P(5, 0, 3), P(10, 0, 3), P(8, 5, 3)));

        PlateauOnlineFeatureFaces faces = Plan(mesh);

        Assert.Equal(3, faces.Faces.Count);
        IReadOnlyList<Vector3d> wall = Assert.Single(faces.Faces, face => face.Kind == PlateauOnlineFaceKind.Wall).Loops[0];
        Assert.Contains(P(5, 0, 3), wall);
        Assert.DoesNotContain(P(5, 0, 0), wall);
        Assert.Equal(5, wall.Count);
        AssertFaithful(mesh, faces);
    }

    [Fact]
    public void Nearly_coincident_vertices_are_shared()
    {
        // The second panel's copy of the shared edge is 0.05 mm away, as float32 tiles can be.
        const double jitter = 5e-5;
        var mesh = new List<PlateauTilesetTriangle>();
        mesh.AddRange(Quad(P(0, 0, 0), P(1, 0, 0), P(1, 1, 0), P(0, 1, 0)));
        mesh.AddRange(Quad(P(1 + jitter, 0, 0), P(2, 0, 0), P(2, 1, 0), P(1 - jitter, 1, 0)));

        PlateauOnlineFeatureFaces faces = Plan(mesh);

        PlateauOnlineFace face = Assert.Single(faces.Faces);
        Assert.Equal(4, face.Loops[0].Count);
        Assert.Equal(4, faces.VertexCount);
    }

    [Fact]
    public void The_largest_triangle_sets_the_plane_even_when_a_sliver_comes_first()
    {
        // The sliver is tilted 0.57° by float noise; seeding from it would reject the far corner.
        const double noise = 1e-4;
        var mesh = new List<PlateauTilesetTriangle>
        {
            new PlateauTilesetTriangle(P(0, 0, noise), P(0.01, 0, 0), P(0, 10, 0)),
            new PlateauTilesetTriangle(P(0.01, 0, 0), P(10, 0, 0), P(10, 10, 0)),
            new PlateauTilesetTriangle(P(0.01, 0, 0), P(10, 10, 0), P(0, 10, 0)),
        };

        PlateauOnlineFace face = Assert.Single(Plan(mesh).Faces);

        Assert.Equal(PlateauOnlineFaceKind.Roof, face.Kind);
    }

    [Fact]
    public void A_wall_opening_stays_a_hole_with_opposite_winding()
    {
        List<PlateauTilesetTriangle> mesh = WallWithOpening();

        PlateauOnlineFeatureFaces faces = Plan(mesh);

        PlateauOnlineFace face = Assert.Single(faces.Faces);
        Assert.Equal(2, face.Loops.Count);
        Assert.Equal(PlateauOnlineFaceKind.Wall, face.Kind);
        Vector3d normal = new Vector3d(0, -1, 0);
        Assert.True(SignedArea(face.Loops[0], normal) > 0);
        Assert.True(SignedArea(face.Loops[1], normal) < 0);
        AssertFaithful(mesh, faces);
    }

    [Fact]
    public void A_shallow_ridge_is_not_flattened()
    {
        // 0.5° between two 10 m roof planes: within the normal tolerance, 87 mm off the plane.
        double rise = 10 * Math.Tan(0.5 * Math.PI / 180);
        var mesh = new List<PlateauTilesetTriangle>();
        mesh.AddRange(Quad(P(0, 0, 0), P(10, 0, rise), P(10, 10, rise), P(0, 10, 0)));
        mesh.AddRange(Quad(P(10, 0, rise), P(20, 0, 0), P(20, 10, 0), P(10, 10, rise)));

        PlateauOnlineFeatureFaces faces = Plan(mesh);

        Assert.Equal(2, faces.Faces.Count);
        AssertFaithful(mesh, faces);
    }

    [Fact]
    public void A_small_fold_is_not_merged_even_within_the_plane_tolerance()
    {
        // A 1 cm square folded 2° along its diagonal: the raised corner is 0.25 mm off the plane.
        double rise = 0.01 * Math.Tan(2 * Math.PI / 180) / Math.Sqrt(2);
        var mesh = new List<PlateauTilesetTriangle>
        {
            new PlateauTilesetTriangle(P(0, 0, 0), P(0.01, 0, 0), P(0, 0.01, 0)),
            new PlateauTilesetTriangle(P(0.01, 0, 0), P(0.01, 0.01, rise), P(0, 0.01, 0)),
        };
        Assert.True(rise < PlateauOnlineFacePlanner.PlaneToleranceMeters);

        PlateauOnlineFeatureFaces faces = Plan(mesh);

        Assert.Equal(2, faces.Faces.Count);
    }

    [Fact]
    public void A_non_manifold_edge_separates_coplanar_faces()
    {
        // A fin standing on the seam of a flat roof: three surfaces share one edge.
        var mesh = new List<PlateauTilesetTriangle>();
        mesh.AddRange(Quad(P(0, 0, 0), P(1, 0, 0), P(1, 1, 0), P(0, 1, 0)));
        mesh.AddRange(Quad(P(1, 0, 0), P(2, 0, 0), P(2, 1, 0), P(1, 1, 0)));
        mesh.AddRange(Quad(P(1, 0, 0), P(1, 1, 0), P(1, 1, 1), P(1, 0, 1)));

        PlateauOnlineFeatureFaces faces = Plan(mesh);

        Assert.Equal(3, faces.Faces.Count);
        Assert.DoesNotContain(faces.Faces, face => face.Loops[0].Any(p => p.X == 0) && face.Loops[0].Any(p => p.X == 2));
        AssertFaithful(mesh, faces);
    }

    [Fact]
    public void Inconsistent_winding_is_not_merged()
    {
        // The second square faces down, so the shared edge runs the same way in both squares.
        var mesh = new List<PlateauTilesetTriangle>
        {
            new PlateauTilesetTriangle(P(0, 0, 0), P(1, 0, 0), P(1, 1, 0)),
            new PlateauTilesetTriangle(P(0, 0, 0), P(1, 1, 0), P(0, 1, 0)),
            new PlateauTilesetTriangle(P(1, 0, 0), P(1, 1, 0), P(2, 1, 0)),
            new PlateauTilesetTriangle(P(1, 0, 0), P(2, 1, 0), P(2, 0, 0)),
        };

        PlateauOnlineFeatureFaces faces = Plan(mesh);

        Assert.Equal(2, faces.Faces.Count);
        Assert.Contains(faces.Faces, face => face.Kind == PlateauOnlineFaceKind.Roof);
        Assert.Contains(faces.Faces, face => face.Kind == PlateauOnlineFaceKind.Wall);
    }

    [Fact]
    public void A_pinched_region_keeps_its_original_triangles()
    {
        // A 3 x 3 grid without the centre and the north-east cell: the hole touches the notch.
        var mesh = new List<PlateauTilesetTriangle>();
        for (int x = 0; x < 3; x++)
        {
            for (int y = 0; y < 3; y++)
            {
                if ((x == 1 && y == 1) || (x == 2 && y == 2)) continue;
                mesh.AddRange(Quad(P(x, y, 0), P(x + 1, y, 0), P(x + 1, y + 1, 0), P(x, y + 1, 0)));
            }
        }

        PlateauOnlineFeatureFaces faces = Plan(mesh);

        Assert.Equal(14, faces.Faces.Count);
        Assert.All(faces.Faces, face => Assert.Equal(3, Assert.Single(face.Loops).Count));
        AssertFaithful(mesh, faces);
    }

    [Theory]
    [InlineData(59.0, PlateauOnlineFaceKind.Roof)]
    [InlineData(61.0, PlateauOnlineFaceKind.Wall)]
    [InlineData(90.0, PlateauOnlineFaceKind.Wall)]
    [InlineData(180.0, PlateauOnlineFaceKind.Wall)]
    public void Faces_up_to_60_degrees_from_horizontal_are_roofs(double slopeDegrees, PlateauOnlineFaceKind expected)
    {
        double angle = slopeDegrees * Math.PI / 180;
        Vector3d up = new Vector3d(0, -Math.Sin(angle), Math.Cos(angle));
        Vector3d along = new Vector3d(1, 0, 0);
        Vector3d across = new Vector3d(0, Math.Cos(angle), Math.Sin(angle));
        Assert.True(Math.Abs(Dot(Cross(along, across), up) - 1) < 1e-12);
        List<PlateauTilesetTriangle> mesh = Quad(Vector3d.Zero, along * 4, along * 4 + across * 3, across * 3);

        PlateauOnlineFace face = Assert.Single(Plan(mesh).Faces);

        Assert.Equal(expected, face.Kind);
    }

    [Fact]
    public void Degenerate_triangles_are_dropped_and_an_all_degenerate_building_is_not_planned()
    {
        var degenerate = new PlateauTilesetTriangle(P(0, 0, 0), P(1, 0, 0), P(2, 0, 0));
        List<PlateauTilesetTriangle> box = Box(0, 0, 0, 1, 1, 1);
        box.Insert(3, degenerate);
        var model = Model(Feature("mixed", box), Feature("flat", new List<PlateauTilesetTriangle> { degenerate }));

        PlateauOnlinePreparedFaces prepared = PlateauOnlineFacePlanner.Prepare(model, CancellationToken.None);

        Assert.True(prepared.TryGet(model.Features[0], out PlateauOnlineFeatureFaces mixed));
        Assert.Equal(12, mixed.SourceTriangleCount);
        Assert.Equal(6, mixed.Faces.Count);
        Assert.False(prepared.TryGet(model.Features[1], out _));
        Assert.Empty(prepared.Warnings);
    }

    [Fact]
    public void A_building_over_the_limit_keeps_its_triangles_and_is_named()
    {
        var model = Model(Feature("big-building", Box(0, 0, 0, 1, 1, 1)), Feature("small", Box(5, 0, 0, 1, 1, 1)));
        var limits = new PlateauOnlineFaceLimits(11, 1000, 64);

        PlateauOnlinePreparedFaces prepared = PlateauOnlineFacePlanner.Prepare(model, CancellationToken.None, limits);

        Assert.False(prepared.TryGet(model.Features[0], out _));
        Assert.False(prepared.TryGet(model.Features[1], out _));
        Assert.Equal(2, prepared.Warnings.Count);
        Assert.Contains("big-building", prepared.Warnings[0]);
        Assert.Contains("12 triangles", prepared.Warnings[0]);

        prepared = PlateauOnlineFacePlanner.Prepare(model, CancellationToken.None, new PlateauOnlineFaceLimits(12, 1000, 64));
        Assert.Equal(2, prepared.PlannedFeatureCount);
        Assert.Empty(prepared.Warnings);
    }

    [Fact]
    public void A_dataset_over_the_limit_is_left_unplanned_with_a_narrowing_hint()
    {
        var model = Model(Feature("a", Box(0, 0, 0, 1, 1, 1)), Feature("b", Box(5, 0, 0, 1, 1, 1)));

        PlateauOnlinePreparedFaces prepared = PlateauOnlineFacePlanner.Prepare(
            model, CancellationToken.None, new PlateauOnlineFaceLimits(100, 23, 64));

        Assert.Equal(0, prepared.PlannedFeatureCount);
        string warning = Assert.Single(prepared.Warnings);
        Assert.Contains("13101 bldg LOD2", warning);
        Assert.Contains("24 triangles", warning);
        Assert.Contains("Select fewer grids", warning);

        prepared = PlateauOnlineFacePlanner.Prepare(model, CancellationToken.None, new PlateauOnlineFaceLimits(100, 24, 64));
        Assert.Equal(2, prepared.PlannedFeatureCount);
    }

    [Fact]
    public void A_face_over_the_vertex_limit_keeps_every_triangle_of_that_region()
    {
        List<PlateauTilesetTriangle> mesh = Prism(RegularPolygon(0, 0, 5, 40), 0, 3);
        var limits = new PlateauOnlineFaceLimits(1000, 1000, 39);

        PlateauOnlineFeatureFaces faces = Assert.IsType<PlateauOnlineFeatureFaces>(PlateauOnlineFacePlanner.PlanFeature(mesh, limits, CancellationToken.None, out _));

        var building = Feature("many-corners", mesh);
        var prepared = PlateauOnlineFacePlanner.Prepare(Model(building), CancellationToken.None, limits);
        Assert.True(prepared.TryGet(building, out _));
        string warning = Assert.Single(prepared.Warnings);
        Assert.Contains("many-corners", warning);
        Assert.Contains("39", warning);

        // 40 wall quads; the roof and floor fans (38 triangles each) are kept as triangles.
        Assert.Equal(40 + 38 + 38, faces.Faces.Count);
        AssertFaithful(mesh, faces);

        faces = Assert.IsType<PlateauOnlineFeatureFaces>(PlateauOnlineFacePlanner.PlanFeature(mesh, new PlateauOnlineFaceLimits(1000, 1000, 40), CancellationToken.None, out _));
        Assert.Equal(42, faces.Faces.Count);
        AssertFaithful(mesh, faces);
    }

    [Fact]
    public void A_gentle_curve_is_not_straightened_beyond_the_tolerance()
    {
        // Each arc vertex is within 0.08 mm of its neighbours' chord; the whole arc bows 0.2 m.
        const double radius = 1000;
        var outline = new List<Vector3d>();
        for (int i = 0; i <= 100; i++)
        {
            double angle = (i - 50) * 0.4 / radius;
            outline.Add(P(radius * Math.Sin(angle), (radius * Math.Cos(angle)) - radius + 5, 0));
        }

        outline.Add(P(outline[outline.Count - 1].X, -5, 0));
        outline.Add(P(outline[0].X, -5, 0));
        outline.Reverse();
        List<PlateauTilesetTriangle> mesh = Fan(outline);

        PlateauOnlineFeatureFaces faces = Plan(mesh);
        IReadOnlyList<Vector3d> loop = Assert.Single(Assert.Single(faces.Faces).Loops);
        Assert.True(loop.Count > 4, "The arc must keep intermediate vertices.");
        foreach (Vector3d point in outline)
        {
            Assert.True(DistanceToLoop(point, loop) <= PlateauOnlineFacePlanner.StraightToleranceMeters + 1e-9);
        }

        AssertFaithful(mesh, faces, areaTolerance: 1e-2);
    }

    [Fact]
    public void Planning_is_deterministic()
    {
        PlateauTilesetModel model = Town(seed: 7, buildings: 40);

        string first = Describe(PlateauOnlineFacePlanner.Prepare(model, CancellationToken.None), model);
        string second = Describe(PlateauOnlineFacePlanner.Prepare(model, CancellationToken.None), model);

        Assert.Equal(first, second);
    }

    [Fact]
    public void Cancellation_stops_preparation()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            PlateauOnlineFacePlanner.Prepare(Town(seed: 1, buildings: 2), source.Token));
        Assert.ThrowsAny<OperationCanceledException>(() =>
            PlateauOnlineFacePlanner.PlanFeature(Box(0, 0, 0, 1, 1, 1), PlateauOnlineFaceLimits.Default, source.Token, out _));
    }

    [Fact]
    public void A_synthetic_town_halves_its_faces_without_losing_any_surface()
    {
        PlateauTilesetModel model = Town(seed: 42, buildings: 200);

        PlateauOnlinePreparedFaces prepared = PlateauOnlineFacePlanner.Prepare(model, CancellationToken.None);

        int triangles = 0, faces = 0, sourceVertices = 0, vertices = 0, roofs = 0;
        foreach (PlateauTilesetFeature feature in model.Features)
        {
            Assert.True(prepared.TryGet(feature, out PlateauOnlineFeatureFaces planned));
            AssertFaithful(feature.Triangles, planned);
            triangles += planned.SourceTriangleCount;
            sourceVertices += feature.Triangles.Count * 3;
            faces += planned.Faces.Count;
            vertices += planned.VertexCount;
            roofs += planned.Faces.Count(face => face.Kind == PlateauOnlineFaceKind.Roof);
        }

        output.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "buildings={0} triangles={1} faces={2} ({3:P1}) source-vertices={4} shared-vertices={5} ({6:P1}) roof-faces={7}",
            model.Features.Count, triangles, faces, (double)faces / triangles, sourceVertices, vertices,
            (double)vertices / sourceVertices, roofs));
        Assert.Empty(prepared.Warnings);
        Assert.True(faces * 2 <= triangles, $"{faces} faces from {triangles} triangles");
        Assert.True(vertices * 4 <= sourceVertices, $"{vertices} vertices from {sourceVertices}");
    }

    private static PlateauOnlineFeatureFaces Plan(IReadOnlyList<PlateauTilesetTriangle> mesh) =>
        Assert.IsType<PlateauOnlineFeatureFaces>(PlateauOnlineFacePlanner.PlanFeature(mesh, PlateauOnlineFaceLimits.Default, CancellationToken.None, out _));

    /// <summary>
    /// The faces cover exactly the source surface: every output vertex is a source vertex, every
    /// source triangle's centroid lies on exactly one face, and the areas agree.
    /// </summary>
    private static void AssertFaithful(
        IReadOnlyList<PlateauTilesetTriangle> source,
        PlateauOnlineFeatureFaces planned,
        double areaTolerance = 1e-6)
    {
        foreach (PlateauOnlineFace face in planned.Faces)
        {
            Assert.All(face.Loops, loop => Assert.True(loop.Count >= 3));
            foreach (Vector3d point in face.Loops.SelectMany(loop => loop))
            {
                Assert.Contains(source, tri => Near(tri.A, point) || Near(tri.B, point) || Near(tri.C, point));
            }
        }

        double sourceArea = 0;
        foreach (PlateauTilesetTriangle tri in source)
        {
            Vector3d cross = Cross(tri.B - tri.A, tri.C - tri.A);
            if (cross.Length <= 1e-8 * 0.3048 * 0.3048) continue;
            sourceArea += cross.Length / 2;
            Vector3d normal = cross * (1 / cross.Length);
            Vector3d centroid = (tri.A + tri.B + tri.C) * (1.0 / 3);
            int covering = planned.Faces.Count(face => Covers(face, centroid, normal));
            Assert.True(covering == 1, $"Centroid {centroid.X},{centroid.Y},{centroid.Z} is covered by {covering} faces.");
        }

        double faceArea = planned.Faces.Sum(FaceArea);
        Assert.True(Math.Abs(faceArea - sourceArea) <= areaTolerance * Math.Max(1, sourceArea),
            $"Face area {faceArea} differs from source area {sourceArea}.");
    }

    private static bool Covers(PlateauOnlineFace face, Vector3d point, Vector3d sourceNormal)
    {
        Vector3d normal = Newell(face.Loops[0]);
        if (Dot(normal, sourceNormal) < 0.999) return false;
        if (Math.Abs(Dot(normal, point - face.Loops[0][0])) > 1e-3) return false;
        bool inside = InsideProjected(face.Loops[0], normal, point);
        for (int i = 1; i < face.Loops.Count; i++)
        {
            inside &= !InsideProjected(face.Loops[i], normal, point);
        }

        return inside;
    }

    private static bool InsideProjected(IReadOnlyList<Vector3d> loop, Vector3d normal, Vector3d point)
    {
        Vector3d axis = Math.Abs(normal.X) < 0.9 ? new Vector3d(1, 0, 0) : new Vector3d(0, 1, 0);
        Vector3d u = Cross(axis, normal);
        u = u * (1 / u.Length);
        Vector3d v = Cross(normal, u);
        double px = Dot(point, u), py = Dot(point, v);
        bool inside = false;
        for (int i = 0, j = loop.Count - 1; i < loop.Count; j = i++)
        {
            double ax = Dot(loop[i], u), ay = Dot(loop[i], v), bx = Dot(loop[j], u), by = Dot(loop[j], v);
            if ((ay > py) != (by > py) && px < ((bx - ax) * (py - ay) / (by - ay)) + ax) inside = !inside;
        }

        return inside;
    }

    private static double FaceArea(PlateauOnlineFace face)
    {
        Vector3d normal = Newell(face.Loops[0]);
        double area = 0;
        foreach (IReadOnlyList<Vector3d> loop in face.Loops)
        {
            area += SignedArea(loop, normal);
        }

        return area;
    }

    private static double SignedArea(IReadOnlyList<Vector3d> loop, Vector3d normal)
    {
        Vector3d sum = Vector3d.Zero;
        for (int i = 0; i < loop.Count; i++)
        {
            sum += Cross(loop[i], loop[(i + 1) % loop.Count]);
        }

        return Dot(sum, normal) / (2 * normal.Length);
    }

    private static Vector3d Newell(IReadOnlyList<Vector3d> loop)
    {
        Vector3d sum = Vector3d.Zero;
        for (int i = 0; i < loop.Count; i++)
        {
            sum += Cross(loop[i], loop[(i + 1) % loop.Count]);
        }

        return sum * (1 / sum.Length);
    }

    private static double DistanceToLoop(Vector3d point, IReadOnlyList<Vector3d> loop)
    {
        double best = double.MaxValue;
        for (int i = 0; i < loop.Count; i++)
        {
            Vector3d a = loop[i], b = loop[(i + 1) % loop.Count];
            Vector3d ab = b - a;
            double t = Math.Max(0, Math.Min(1, Dot(point - a, ab) / ab.LengthSquared));
            best = Math.Min(best, (a + (ab * t) - point).Length);
        }

        return best;
    }

    private static string Describe(PlateauOnlinePreparedFaces prepared, PlateauTilesetModel model)
    {
        var text = new System.Text.StringBuilder();
        foreach (PlateauTilesetFeature feature in model.Features)
        {
            Assert.True(prepared.TryGet(feature, out PlateauOnlineFeatureFaces faces));
            text.Append(feature.Id).Append(':');
            foreach (PlateauOnlineFace face in faces.Faces)
            {
                text.Append(face.Kind).Append('[');
                foreach (Vector3d p in face.Loops.SelectMany(loop => loop.Concat(new[] { new Vector3d(double.NaN, 0, 0) })))
                {
                    text.Append(p.X.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                        .Append(p.Y.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                        .Append(p.Z.ToString("R", CultureInfo.InvariantCulture)).Append(';');
                }

                text.Append(']');
            }

            text.AppendLine();
        }

        return text.ToString();
    }

    private static bool Near(Vector3d a, Vector3d b) => (a - b).Length <= PlateauOnlineFacePlanner.WeldToleranceMeters;

    private static double Dot(Vector3d a, Vector3d b) => (a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z);

    private static Vector3d Cross(Vector3d a, Vector3d b) =>
        new Vector3d((a.Y * b.Z) - (a.Z * b.Y), (a.Z * b.X) - (a.X * b.Z), (a.X * b.Y) - (a.Y * b.X));

    private static Vector3d P(double x, double y, double z) => new Vector3d(x, y, z);

    // Mimics glTF positions: float32 offsets from a tile centre, transformed back to metres.
    private static Vector3d F(double x, double y, double z) =>
        new Vector3d((float)(x - 400) + 400.0, (float)(y + 300) - 300.0, (float)(z + 35) - 35.0);

    private static List<PlateauTilesetTriangle> Quad(Vector3d a, Vector3d b, Vector3d c, Vector3d d) =>
        new List<PlateauTilesetTriangle> { new PlateauTilesetTriangle(a, b, c), new PlateauTilesetTriangle(a, c, d) };

    private static List<PlateauTilesetTriangle> Fan(IReadOnlyList<Vector3d> polygon)
    {
        var triangles = new List<PlateauTilesetTriangle>();
        for (int i = 1; i + 1 < polygon.Count; i++)
        {
            triangles.Add(new PlateauTilesetTriangle(polygon[0], polygon[i], polygon[i + 1]));
        }

        return triangles;
    }

    private static List<PlateauTilesetTriangle> Box(double x, double y, double z, double w, double d, double h)
    {
        return Prism(new List<(double, double)> { (x, y), (x + w, y), (x + w, y + d), (x, y + d) }, z, z + h);
    }

    /// <summary>Counter-clockwise footprint (seen from above), outward-facing triangles.</summary>
    private static List<PlateauTilesetTriangle> Prism(IReadOnlyList<(double X, double Y)> footprint, double bottom, double top)
    {
        var mesh = new List<PlateauTilesetTriangle>();
        int n = footprint.Count;
        for (int i = 0; i < n; i++)
        {
            (double X, double Y) a = footprint[i], b = footprint[(i + 1) % n];
            mesh.AddRange(Quad(P(a.X, a.Y, bottom), P(b.X, b.Y, bottom), P(b.X, b.Y, top), P(a.X, a.Y, top)));
        }

        foreach (PlateauTilesetTriangle roof in Fan(footprint.Select(p => P(p.X, p.Y, top)).ToList()))
        {
            mesh.Add(roof);
            mesh.Add(new PlateauTilesetTriangle(
                P(roof.A.X, roof.A.Y, bottom), P(roof.C.X, roof.C.Y, bottom), P(roof.B.X, roof.B.Y, bottom)));
        }

        return mesh;
    }

    private static List<(double X, double Y)> RegularPolygon(double cx, double cy, double radius, int sides)
    {
        return Enumerable.Range(0, sides)
            .Select(i => (cx + (radius * Math.Cos(2 * Math.PI * i / sides)), cy + (radius * Math.Sin(2 * Math.PI * i / sides))))
            .ToList();
    }

    private static List<PlateauTilesetTriangle> GableHouse(double x, double y, double w, double d, double eaves, double ridge)
    {
        Vector3d a = P(x, y, 0), b = P(x + w, y, 0), c = P(x + w, y + d, 0), e = P(x, y + d, 0);
        Vector3d a1 = P(x, y, eaves), b1 = P(x + w, y, eaves), c1 = P(x + w, y + d, eaves), e1 = P(x, y + d, eaves);
        Vector3d r0 = P(x, y + (d / 2), ridge), r1 = P(x + w, y + (d / 2), ridge);
        var mesh = new List<PlateauTilesetTriangle>();
        mesh.AddRange(Quad(a, e, c, b));                       // floor, facing down
        mesh.AddRange(Quad(a, b, b1, a1));                     // south wall
        mesh.AddRange(Quad(c, e, e1, c1));                     // north wall
        mesh.AddRange(Fan(new[] { b, c, c1, r1, b1 }));        // east gable
        mesh.AddRange(Fan(new[] { e, a, a1, r0, e1 }));        // west gable
        mesh.AddRange(Quad(a1, b1, r1, r0));                   // south slope
        mesh.AddRange(Quad(c1, e1, r0, r1));                   // north slope
        return mesh;
    }

    private static List<PlateauTilesetTriangle> BandedBox(double w, double d, double h, int storeys)
    {
        var footprint = new List<(double X, double Y)> { (0, 0), (w, 0), (w, d), (0, d) };
        var mesh = new List<PlateauTilesetTriangle>();
        for (int i = 0; i < 4; i++)
        {
            (double X, double Y) a = footprint[i], b = footprint[(i + 1) % 4];
            for (int s = 0; s < storeys; s++)
            {
                double z0 = h * s / storeys, z1 = h * (s + 1) / storeys;
                mesh.AddRange(Quad(P(a.X, a.Y, z0), P(b.X, b.Y, z0), P(b.X, b.Y, z1), P(a.X, a.Y, z1)));
            }
        }

        mesh.AddRange(Quad(P(0, 0, h), P(w, 0, h), P(w, d, h), P(0, d, h)));
        mesh.AddRange(Quad(P(0, 0, 0), P(0, d, 0), P(w, d, 0), P(w, 0, 0)));
        return mesh;
    }

    private static List<PlateauTilesetTriangle> WallWithOpening()
    {
        // A wall in the XZ plane facing -Y, with a 2 x 2 opening in its middle.
        Vector3d W(double x, double z) => P(x, 0, z);
        Vector3d o0 = W(0, 0), o1 = W(10, 0), o2 = W(10, 10), o3 = W(0, 10);
        Vector3d i0 = W(4, 4), i1 = W(6, 4), i2 = W(6, 6), i3 = W(4, 6);
        var mesh = new List<PlateauTilesetTriangle>();
        mesh.AddRange(Quad(o0, o1, i1, i0));
        mesh.AddRange(Quad(o1, o2, i2, i1));
        mesh.AddRange(Quad(o2, o3, i3, i2));
        mesh.AddRange(Quad(o3, o0, i0, i3));
        return mesh;
    }

    /// <summary>Flat-roofed polygons, L-shaped blocks and gable houses with float32 positions.</summary>
    private static PlateauTilesetModel Town(int seed, int buildings)
    {
        var random = new Random(seed);
        var features = new List<PlateauTilesetFeature>();
        for (int i = 0; i < buildings; i++)
        {
            double x = (i % 20) * 30, y = (i / 20) * 30;
            List<PlateauTilesetTriangle> mesh = (i % 3) switch
            {
                0 => Prism(RegularPolygon(x + 10, y + 10, 4 + (random.NextDouble() * 6), 4 + random.Next(9)), 0, 6 + (random.NextDouble() * 30)),
                1 => Prism(new List<(double, double)> { (x, y), (x + 20, y), (x + 20, y + 8), (x + 8, y + 8), (x + 8, y + 20), (x, y + 20) }, 0, 9 + random.Next(20)),
                _ => GableHouse(x, y, 8 + random.Next(6), 6 + random.Next(4), 3 + random.NextDouble(), 6 + random.NextDouble()),
            };
            List<PlateauTilesetTriangle> stored = mesh
                .Select(t => new PlateauTilesetTriangle(F(t.A.X, t.A.Y, t.A.Z), F(t.B.X, t.B.Y, t.B.Z), F(t.C.X, t.C.Y, t.C.Z)))
                .ToList();
            features.Add(Feature("bldg-" + i.ToString(CultureInfo.InvariantCulture), stored));
        }

        return new PlateauTilesetModel("https://example.test/bldg/tileset.json", "bldg", "2", false, "13101", features);
    }

    private static PlateauTilesetFeature Feature(string id, List<PlateauTilesetTriangle> triangles) =>
        new PlateauTilesetFeature(id, new Dictionary<string, object?>(), triangles, "53394536");

    private static PlateauTilesetModel Model(params PlateauTilesetFeature[] features) =>
        new PlateauTilesetModel("https://example.test/bldg/tileset.json", "bldg", "2", false, "13101", features);
}
