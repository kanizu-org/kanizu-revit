using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using RevitGeoSuite.RevitInterop.Storage;

namespace RevitGeoSuite.PlateauImport;

/// <summary>
/// Revit adapter for <see cref="PlateauClayCellRefresh"/>. Must run on the Revit API thread with no transaction
/// open. The per-feature lifecycle and the import state are supplied by the caller.
/// </summary>
internal sealed class PlateauClayCellImporter : IPlateauClayCellHost
{
    private readonly Document document;
    private readonly Func<IReadOnlyList<PlateauClayScope>, ICollection<string>, (int Imported, PlateauReplacementLedger Ledger)> importPerFeature;
    private readonly Action<PlateauClayRunResult> recordState;
    private readonly ICollection<string> warnings;
    private PlateauImportMaterialFactory materials = new PlateauImportMaterialFactory();
    private TransactionGroup? group;
    private Transaction? transaction;

    public PlateauClayCellImporter(
        Document document,
        Func<IReadOnlyList<PlateauClayScope>, ICollection<string>, (int Imported, PlateauReplacementLedger Ledger)> importPerFeature,
        Action<PlateauClayRunResult> recordState,
        ICollection<string> warnings)
    {
        this.document = document ?? throw new ArgumentNullException(nameof(document));
        this.importPerFeature = importPerFeature ?? throw new ArgumentNullException(nameof(importPerFeature));
        this.recordState = recordState ?? throw new ArgumentNullException(nameof(recordState));
        this.warnings = warnings ?? throw new ArgumentNullException(nameof(warnings));
    }

    /// <summary>Revit's short-curve tolerance, which the planner sanitizes footprints with.</summary>
    public static double MinSegmentLengthFeet(Document document) => Math.Max(document.Application.ShortCurveTolerance, 1e-6d);

    public static IReadOnlyList<PlateauContextElementFacts> ReadStampedShapes(Document document)
    {
        List<PlateauContextElementFacts> facts = new List<PlateauContextElementFacts>();
        foreach (DirectShape shape in new FilteredElementCollector(document).OfClass(typeof(DirectShape)).Cast<DirectShape>())
        {
            if (KanizuElementOwnershipStorage.TryRead(shape, out string? owner, out string? key)
                && string.Equals(owner, PlateauContextOwnership.OwnerApplicationId, StringComparison.Ordinal))
            {
                facts.Add(new PlateauContextElementFacts(shape.Id.Value, shape.UniqueId, owner, key, ReadProtections(shape)));
            }
        }

        return facts;
    }

    public IReadOnlyList<PlateauContextElementFacts> ReadStampedShapes() => ReadStampedShapes(document);

    public PlateauClayShapeFacts? ReadShape(long elementId)
        => document.GetElement(new ElementId(elementId)) is DirectShape shape ? ReadShape(shape) : null;

    internal static PlateauClayShapeFacts? ReadShape(DirectShape shape)
    {
        List<Solid> solids = SolidsOf(shape).ToList();
        List<XYZ> points = solids
            .SelectMany(solid => solid.Edges.Cast<Edge>())
            .SelectMany(edge => edge.Tessellate())
            .ToList();
        if (points.Count == 0)
        {
            return null;
        }

        PlateauClayBounds bounds = new PlateauClayBounds(
            points.Min(p => p.X), points.Min(p => p.Y), points.Min(p => p.Z),
            points.Max(p => p.X), points.Max(p => p.Y), points.Max(p => p.Z));
        return new PlateauClayShapeFacts(
            shape.ApplicationId,
            shape.ApplicationDataId,
            solids.Count,
            bounds,
            solids.Sum(solid => solid.Volume),
            Surfaces(solids),
            shape.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString(),
            shape.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString(),
            ReadUserParameters(shape),
            Faces(solids));
    }

    public PlateauClayBounds? ReadExtent(long elementId) => ReadExtent(document, elementId);

    /// <summary>The element's model bounding box, which covers solids, meshes and any other geometry it shows.</summary>
    public static PlateauClayBounds? ReadExtent(Document document, long elementId)
    {
        BoundingBoxXYZ? box = document.GetElement(new ElementId(elementId))?.get_BoundingBox(null);
        return box is null
            ? null
            : new PlateauClayBounds(box.Min.X, box.Min.Y, box.Min.Z, box.Max.X, box.Max.Y, box.Max.Z);
    }

    public void WriteManifest(long elementId, string manifestJson)
    {
        if (Get(elementId) is not DirectShape shape)
        {
            throw new InvalidOperationException($"Element {elementId} is no DirectShape.");
        }

        shape.ApplicationDataId = manifestJson;
    }

    public IReadOnlyList<string> ReadProtections(long elementId)
        => document.GetElement(new ElementId(elementId)) is DirectShape shape ? ReadProtections(shape) : new[] { "it can't be read" };

    /// <summary>
    /// Each solid's faces as outward triangles, wound by the planar face's normal. Null when a face isn't planar or
    /// can't be triangulated: then the shape can't be proven unedited.
    /// </summary>
    private static IReadOnlyList<IReadOnlyList<PlateauClayTriangle>>? Surfaces(IReadOnlyList<Solid> solids)
    {
        List<IReadOnlyList<PlateauClayTriangle>> surfaces = new List<IReadOnlyList<PlateauClayTriangle>>();
        try
        {
            foreach (Solid solid in solids)
            {
                List<PlateauClayTriangle> triangles = new List<PlateauClayTriangle>();
                foreach (Face face in solid.Faces)
                {
                    if (face is not PlanarFace planar)
                    {
                        return null;
                    }

                    Mesh mesh = planar.Triangulate();
                    for (int i = 0; i < mesh.NumTriangles; i++)
                    {
                        MeshTriangle triangle = mesh.get_Triangle(i);
                        XYZ a = triangle.get_Vertex(0), b = triangle.get_Vertex(1), c = triangle.get_Vertex(2);
                        bool outward = (b - a).CrossProduct(c - a).DotProduct(planar.FaceNormal) >= 0;
                        triangles.Add(outward
                            ? new PlateauClayTriangle((a.X, a.Y, a.Z), (b.X, b.Y, b.Z), (c.X, c.Y, c.Z))
                            : new PlateauClayTriangle((a.X, a.Y, a.Z), (c.X, c.Y, c.Z), (b.X, b.Y, b.Z)));
                    }
                }

                surfaces.Add(triangles);
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return null;
        }

        return surfaces;
    }

    /// <summary>
    /// Each solid's faces with their edge loops, every curve as Revit tessellates it. Null when Revit can't read
    /// them: then the shape can't be proven unedited.
    /// </summary>
    private static IReadOnlyList<IReadOnlyList<PlateauClayFace>>? Faces(IReadOnlyList<Solid> solids)
    {
        List<IReadOnlyList<PlateauClayFace>> faces = new List<IReadOnlyList<PlateauClayFace>>();
        try
        {
            foreach (Solid solid in solids)
            {
                List<PlateauClayFace> solidFaces = new List<PlateauClayFace>();
                foreach (Face face in solid.Faces)
                {
                    List<IReadOnlyList<(double X, double Y, double Z)>> loops = new List<IReadOnlyList<(double X, double Y, double Z)>>();
                    foreach (CurveLoop loop in face.GetEdgesAsCurveLoops())
                    {
                        List<(double X, double Y, double Z)> points = new List<(double X, double Y, double Z)>();
                        foreach (Curve curve in loop)
                        {
                            IList<XYZ> tessellated = curve.Tessellate();
                            points.AddRange(tessellated.Take(tessellated.Count - 1).Select(p => (p.X, p.Y, p.Z)));
                        }

                        loops.Add(points);
                    }

                    solidFaces.Add(new PlateauClayFace(loops));
                }

                faces.Add(solidFaces);
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return null;
        }

        return faces;
    }

    // Project and shared parameters have positive ids; built-in ones are negative. The import writes none of them.
    private static IReadOnlyList<PlateauGroundParameter> ReadUserParameters(Element element)
    {
        List<PlateauGroundParameter> parameters = new List<PlateauGroundParameter>();
        foreach (Parameter parameter in element.Parameters)
        {
            if (parameter.Id.Value <= 0)
            {
                continue;
            }

            string key = parameter.IsShared
                ? "shared:" + parameter.GUID.ToString("D")
                : "project:" + parameter.Id.Value.ToString(CultureInfo.InvariantCulture);
            string name = parameter.Definition?.Name ?? key;
            try
            {
                parameters.Add(!parameter.HasValue
                    ? new PlateauGroundParameter(key, name, null)
                    : parameter.StorageType switch
                    {
                        StorageType.String => new PlateauGroundParameter(key, name, parameter.AsString()),
                        StorageType.Integer => new PlateauGroundParameter(key, name, parameter.AsInteger().ToString(CultureInfo.InvariantCulture)),
                        StorageType.Double => new PlateauGroundParameter(key, name, parameter.AsDouble().ToString("R", CultureInfo.InvariantCulture)),
                        StorageType.ElementId => new PlateauGroundParameter(key, name, parameter.AsElementId().Value.ToString(CultureInfo.InvariantCulture)),
                        _ => PlateauGroundParameter.Unreadable(key, name)
                    });
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                parameters.Add(PlateauGroundParameter.Unreadable(key, name));
            }
        }

        return parameters;
    }

    public IReadOnlyCollection<(string TileId, PlateauFeatureType Type)> ReadPerFeatureScopes()
        => PlateauContextImporter.ReadExistingImports(document)
            .Select(item => (item.Metadata.TileId, item.Metadata.FeatureType))
            .Distinct()
            .ToList();

    public void BeginGroup()
    {
        group = new TransactionGroup(document, "Import PLATEAU Context");
        group.Start();
    }

    public bool AssimilateGroup() => group!.Assimilate() == TransactionStatus.Committed;

    public bool RollBackGroup()
    {
        if (group is null || group.GetStatus() != TransactionStatus.Started)
        {
            return true;
        }

        return group.RollBack() == TransactionStatus.RolledBack;
    }

    public void BeginTransaction(string name)
    {
        transaction = new Transaction(document, name);
        transaction.Start();
    }

    public bool CommitTransaction() => transaction!.Commit() == TransactionStatus.Committed;

    public bool RollBackTransaction()
    {
        if (transaction is null || transaction.GetStatus() != TransactionStatus.Started)
        {
            return true;
        }

        bool rolledBack = transaction.RollBack() == TransactionStatus.RolledBack;

        // Material ids created inside the rolled-back transaction no longer exist.
        materials = new PlateauImportMaterialFactory();
        return rolledBack;
    }

    public long CreateShape(PlateauClayCell cell, string manifestJson)
    {
        ElementId materialId = materials.GetMaterialId(document, cell.FeatureType);
        List<GeometryObject> solids = new List<GeometryObject>(cell.Members.Count);
        foreach (PlateauClayMember member in cell.Members)
        {
            // Any member Revit rejects fails the whole cell: the caller keeps the earlier one.
            solids.Add(PlateauContextImporter.BuildSolid(member.Profile, member.BaseElevationFeet, member.HeightFeet, materialId));
        }

        DirectShape shape = DirectShape.CreateElement(document, PlateauContextImporter.ResolveCategoryId(document, cell.FeatureType, warnings));
        shape.ApplicationId = PlateauContextOwnership.OwnerApplicationId;
        shape.ApplicationDataId = manifestJson;
        shape.Name = cell.DisplayName;
        shape.SetShape(solids);
        return shape.Id.Value;
    }

    public string ReadUniqueId(long elementId) => Get(elementId).UniqueId;

    public void Stamp(long elementId, string ownerApplicationId, string linkKey)
        => KanizuElementOwnershipStorage.Stamp(Get(elementId), ownerApplicationId, linkKey);

    public (string? Owner, string? Key) ReadStamp(long elementId)
    {
        KanizuElementOwnershipStorage.TryRead(Get(elementId), out string? owner, out string? key);
        return (owner, key);
    }

    public IReadOnlyCollection<long> Delete(long elementId)
        => document.Delete(new ElementId(elementId)).Select(id => id.Value).ToList();

    public (int Imported, PlateauReplacementLedger Ledger) ImportPerFeature(IReadOnlyList<PlateauClayScope> scopes, ICollection<string> runWarnings)
        => importPerFeature(scopes, runWarnings);

    public void RecordState(PlateauClayRunResult result) => recordState(result);

    private Element Get(long elementId)
        => document.GetElement(new ElementId(elementId)) ?? throw new InvalidOperationException($"Element {elementId} no longer exists.");

    private static IEnumerable<Solid> SolidsOf(Element element, bool computeReferences = false)
    {
        GeometryElement? geometry = element.get_Geometry(new Options { ComputeReferences = computeReferences, DetailLevel = ViewDetailLevel.Fine });
        return geometry is null ? Enumerable.Empty<Solid>() : SolidsOf(geometry);
    }

    private static IEnumerable<Solid> SolidsOf(GeometryElement geometry)
    {
        foreach (GeometryObject item in geometry)
        {
            if (item is Solid solid && solid.Volume > 0)
            {
                yield return solid;
            }
            else if (item is GeometryInstance instance)
            {
                foreach (Solid nested in SolidsOf(instance.GetInstanceGeometry()))
                {
                    yield return nested;
                }
            }
        }
    }

    internal static IReadOnlyList<string> ReadProtections(DirectShape shape, bool codes = false)
    {
        List<string> reasons = new List<string>();
        if (shape.Pinned) reasons.Add(codes ? "pinned" : "it is pinned");
        if (shape.GroupId != ElementId.InvalidElementId) reasons.Add(codes ? "in-group" : "it is in a group");

        try
        {
            int painted = SolidsOf(shape, computeReferences: true).SelectMany(solid => solid.Faces.Cast<Face>()).Count(face => shape.Document.IsPainted(shape.Id, face));
            if (painted > 0) reasons.Add(codes ? "painted" : $"{painted} of its faces are painted");
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            // Paint is user work; when Revit can't say, assume there is some.
            reasons.Add(codes ? "painted" : "Revit can't tell whether its faces are painted");
        }

        int dependents = shape.GetDependentElements(null).Count(id => id != shape.Id);
        if (dependents > 0) reasons.Add(codes ? "has-dependents" : $"{dependents} other element(s) depend on it");

        return reasons;
    }
}
