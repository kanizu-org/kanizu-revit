using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using RevitGeoSuite.FloorPlanExport.Core.Standards;

namespace RevitGeoSuite.Shell.Bootstrap;

/// <summary>Samples the built object, not the incoming facets or Revit's changing version GUID.</summary>
internal static class KanizuElementDigestSampler
{
    private const double MmPerFoot = ProjectedHandoverTransform.FeetToMeters * 1000.0;
    private static string Quantize(double value) => checked((long)Math.Round(value, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture);
    private static string Mm(double feet) => Quantize(feet * MmPerFoot);
    private static string Point(XYZ p) => $"{Mm(p.X)},{Mm(p.Y)},{Mm(p.Z)}";
    private static string Direction(XYZ v) => $"{Quantize(v.X * 1000)},{Quantize(v.Y * 1000)},{Quantize(v.Z * 1000)}";
    private static string Sorted(IEnumerable<string> values) => string.Join(";", values.OrderBy(v => v, StringComparer.Ordinal));

    private static string Segment(Curve curve)
    {
        string points = $"{Point(curve.GetEndPoint(0))}/{Point(curve.Evaluate(0.5, true))}/{Point(curve.GetEndPoint(1))}";
        if (curve is NurbSpline spline) points += "/" + string.Join("/", spline.CtrlPoints.Select(Point));
        if (curve is HermiteSpline hermite) points += "/" + string.Join("/", hermite.ControlPoints.Select(Point));
        return curve.GetType().Name + ":" + points;
    }

    private static string Curves(IEnumerable<Curve> curves)
    {
        string result = Sorted(curves.Select(Segment));
        return result.Length > 0 ? result : throw new InvalidOperationException("Empty profile.");
    }

    private static string Profile(Document doc, ElementId id)
    {
        var sketch = (Sketch)doc.GetElement(id);
        // Floor slope arrows/defining edges can change the slab without moving its boundary.
        if (sketch.GetAllElements().Select(doc.GetElement).OfType<CurveElement>().Any(c =>
            c.get_Parameter(BuiltInParameter.SLOPE_ARROW_LEVEL_START)?.HasValue == true
            || c.get_Parameter(BuiltInParameter.CURVE_IS_SLOPE_DEFINING)?.AsInteger() == 1))
            throw new InvalidOperationException("Sloped sketch.");
        var loops = sketch.Profile.Cast<CurveArray>().Select(loop => Curves(loop.Cast<Curve>())).OrderBy(s => s, StringComparer.Ordinal);
        string result = string.Join("|", loops);
        return result.Length > 0 ? result : throw new InvalidOperationException("No sketch boundary.");
    }

    private static string? Length(Parameter? p) => p is { HasValue: true, StorageType: StorageType.Double } ? Mm(p.AsDouble()) : null;
    private static string? LocationOf(Location location) => location switch
    {
        LocationPoint p => Point(p.Point) + ":" + Quantize(p.Rotation * 1000),
        LocationCurve c => Segment(c.Curve),
        _ => null,
    };

    // Optional parameters differ between categories, families and types. Record absence separately
    // from an empty value; required dimensions and geometry must always be readable.
    private static string? OptionalLength(Parameter? p) => p is null || !p.HasValue ? "absent" : Length(p);
    private static string Text(Parameter? p) => p is null ? "absent" : "value:" + p.AsString();

    public static string? TryComputeDigest(Element? elem)
    {
        try
        {
            if (elem is not { IsValidObject: true } || elem.Category is null || elem.Category.BuiltInCategory == BuiltInCategory.INVALID)
                return null;
            var doc = elem.Document;
            string Identity(ElementId id) => id == ElementId.InvalidElementId ? "none" : doc.GetElement(id).UniqueId;
            var typeId = elem.GetTypeId();
            var type = typeId == ElementId.InvalidElementId ? null : (ElementType)doc.GetElement(typeId);
            if (type is null && elem is not (Opening or DirectShape)) return null;
            var parameters = new List<string?>
            {
                type is null ? "untyped" : type.FamilyName, type is null ? "untyped" : type.Name,
                type is HostObjAttributes host ? Mm(host.GetCompoundStructure().GetWidth()) : "none",
                Identity(elem.LevelId), Text(elem.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)),
                Text(elem.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)),
            };
            foreach (string name in new[] { GisSharedParameters.GisKey, GisSharedParameters.Id, GisSharedParameters.Name,
                GisSharedParameters.ShortName, GisSharedParameters.Category })
            {
                Parameter? p = GisSharedParameters.TryGet(name, out var def) ? elem.get_Parameter(def.Guid) : null;
                parameters.Add(Text(p ?? elem.LookupParameter(name)));
            }

            var geometry = new List<string?>();
            switch (elem)
            {
                case Wall wall:
                    geometry.Add(Segment(((LocationCurve)wall.Location).Curve));
                    geometry.Add(Length(wall.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET)));
                    geometry.Add(Length(wall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM)));
                    ElementId top = wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE).AsElementId();
                    geometry.Add(top == ElementId.InvalidElementId ? "unconnected" : Identity(top));
                    geometry.Add(Length(wall.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET)));
                    geometry.Add(Mm(wall.Width));
                    geometry.Add(wall.Flipped.ToString());
                    geometry.Add(wall.StructuralUsage.ToString());
                    if (wall.SketchId != ElementId.InvalidElementId) geometry.Add(Profile(doc, wall.SketchId));
                    break;
                case Floor floor:
                    if (floor.GetSlabShapeEditor()?.IsEnabled == true || floor.SketchId == ElementId.InvalidElementId) return null;
                    geometry.Add(Length(floor.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)));
                    geometry.Add(Length(floor.get_Parameter(BuiltInParameter.FLOOR_ATTR_THICKNESS_PARAM)
                        ?? type?.get_Parameter(BuiltInParameter.FLOOR_ATTR_THICKNESS_PARAM)));
                    // A hosted void changes faces but not this floor's own placement sketch.
                    geometry.Add(Profile(doc, floor.SketchId));
                    break;
                case Opening opening:
                    geometry.Add(opening.Host?.UniqueId);
                    geometry.Add(opening.IsRectBoundary.ToString());
                    if (opening.IsRectBoundary)
                    {
                        var rect = opening.BoundaryRect.Cast<XYZ>().ToList();
                        if (rect.Count != 2) return null;
                        geometry.Add(Sorted(rect.Select(Point)));
                    }
                    else geometry.Add(Curves(opening.BoundaryCurves.Cast<Curve>()));
                    break;
                case FamilyInstance family:
                    geometry.Add(LocationOf(family.Location));
                    geometry.Add(Direction(family.FacingOrientation));
                    geometry.Add(Direction(family.HandOrientation));
                    geometry.Add($"{family.HandFlipped}:{family.FacingFlipped}:{family.Mirrored}");
                    geometry.Add(family.Host?.UniqueId ?? "none");
                    foreach (var id in new[] { BuiltInParameter.INSTANCE_ELEVATION_PARAM, BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM,
                        BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM, BuiltInParameter.DOOR_WIDTH, BuiltInParameter.DOOR_HEIGHT,
                        BuiltInParameter.FAMILY_WIDTH_PARAM, BuiltInParameter.FAMILY_HEIGHT_PARAM })
                        geometry.Add(OptionalLength(family.get_Parameter(id) ?? type?.get_Parameter(id)));
                    foreach (string name in new[] { "Width", "Height", "幅", "高さ", "Sill Height", "下端高さ" })
                        geometry.Add(OptionalLength(family.LookupParameter(name) ?? type?.LookupParameter(name)));
                    break;
                case Stairs stairs:
                    geometry.Add((doc.GetElement(stairs.get_Parameter(BuiltInParameter.STAIRS_BASE_LEVEL_PARAM).AsElementId()) as Level)?.UniqueId);
                    geometry.Add((doc.GetElement(stairs.get_Parameter(BuiltInParameter.STAIRS_TOP_LEVEL_PARAM).AsElementId()) as Level)?.UniqueId);
                    geometry.Add(Mm(stairs.BaseElevation));
                    geometry.Add(Mm(stairs.TopElevation));
                    geometry.Add(stairs.ActualRisersNumber.ToString(CultureInfo.InvariantCulture));
                    geometry.Add(Mm(stairs.ActualTreadDepth));
                    geometry.Add(Mm(stairs.ActualRiserHeight));
                    geometry.Add(Sorted(stairs.GetStairsRuns().Select(Identity)));
                    geometry.Add(Sorted(stairs.GetStairsLandings().Select(Identity)));
                    break;
                case StairsRun run:
                    geometry.Add(Curves(run.GetStairsPath()));
                    geometry.Add(Mm(run.ActualRunWidth));
                    geometry.Add(Mm(run.BaseElevation));
                    geometry.Add(Mm(run.TopElevation));
                    geometry.Add(run.ActualRisersNumber.ToString(CultureInfo.InvariantCulture));
                    break;
                case StairsLanding landing:
                    geometry.Add(Curves(landing.GetFootprintBoundary()));
                    geometry.Add(Mm(landing.BaseElevation));
                    geometry.Add(Mm(landing.Thickness));
                    break;
                case Railing railing:
                    geometry.Add(doc.GetElement(railing.HostId)?.UniqueId);
                    geometry.Add(Curves(railing.GetPath()));
                    geometry.Add(railing.Flipped.ToString());
                    break;
                case DirectShape shape:
                    parameters.Add(shape.ApplicationId);
                    parameters.Add(shape.ApplicationDataId);
                    parameters.Add(shape.Name);
                    geometry.Add(ShapeGeometry(shape));
                    break;
                default:
                    return null;
            }
            return ProjectedHandoverV2ElementDigest.Compute(new ProjectedV2ElementSnapshot(
                elem.GetType().Name, elem.Category.BuiltInCategory.ToString(), parameters, geometry));
        }
        catch (Exception)
        {
            // An unreadable required field never becomes an edit baseline.
            return null;
        }
    }

    private static string? ShapeGeometry(DirectShape shape)
    {
        using var options = new Options { DetailLevel = ViewDetailLevel.Fine, IncludeNonVisibleObjects = false };
        var parts = new List<string>();
        using var sha = SHA256.Create();
        string Hash(string s) => BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(s)));
        foreach (GeometryObject obj in shape.get_Geometry(options))
        {
            if (obj is Solid solid && solid.Faces.Size > 0)
            {
                var box = solid.GetBoundingBox();
                var area = Quantize(solid.SurfaceArea * MmPerFoot * MmPerFoot);
                var volume = Quantize(solid.Volume * MmPerFoot * MmPerFoot * MmPerFoot);
                string edges = Hash(Sorted(solid.Edges.Cast<Edge>().Select(e => Segment(e.AsCurve()))));
                parts.Add($"solid:{volume}:{area}:{Point(solid.ComputeCentroid())}:{Point(box.Transform.OfPoint(box.Min))}:" +
                    $"{Point(box.Transform.OfPoint(box.Max))}:{solid.Faces.Size}:{solid.Edges.Size}:{edges}");
            }
            else if (obj is Mesh mesh && mesh.NumTriangles > 0)
            {
                var triangles = Enumerable.Range(0, mesh.NumTriangles).Select(i => mesh.get_Triangle(i))
                    .Select(t => Sorted(Enumerable.Range(0, 3).Select(j => Point(t.get_Vertex(j)))));
                parts.Add($"mesh:{mesh.NumTriangles}:" + Hash(Sorted(triangles)));
            }
            else return null;
        }
        return parts.Count == 0 ? null : parts.Count.ToString(CultureInfo.InvariantCulture) + ":" + Sorted(parts);
    }
}
