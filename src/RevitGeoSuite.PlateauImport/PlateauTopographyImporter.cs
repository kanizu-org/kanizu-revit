using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using RevitGeoSuite.RevitInterop.Storage;

namespace RevitGeoSuite.PlateauImport;

/// <summary>
/// Creates or refreshes the native Revit <see cref="Toposolid"/> for PLATEAU ground from model-frame points
/// (internal feet). Must run on the Revit API thread. Ownership rests on the PLATEAU context stamp (see
/// <see cref="PlateauContextOwnership"/>); the policy and its transaction order live in <see cref="PlateauGroundRefresh"/>.
/// </summary>
public sealed class PlateauTopographyImporter
{
    // Older versions marked TopographySurface ground with these comments. A comment is not proof of
    // ownership, so such surfaces are only counted and reported now, never replaced.
    internal const string GroundMarker = "RevitGeoSuite.PlateauGround";
    internal const string KanizuGroundMarker = "KanizuRevit.PlateauGround";

    internal static bool IsOwnedGroundMarker(string? comments)
    {
        return string.Equals(comments, GroundMarker, StringComparison.Ordinal)
            || string.Equals(comments, KanizuGroundMarker, StringComparison.Ordinal);
    }

    /// <param name="sourceGaps">What the DEM source failed to deliver (<c>DemSampler.Gaps</c>). Any gap refuses the import.</param>
    /// <param name="cancellationToken">Checked before the model is changed and again before the previous ground is deleted and the transaction committed; a late cancel rolls back.</param>
    public TopographyImportResult Import(
        Document document,
        IReadOnlyList<ContextShapePoint3D> points,
        IReadOnlyCollection<string> sourceGaps,
        IReadOnlyCollection<string>? initialWarnings,
        CancellationToken cancellationToken,
        Func<bool>? tryCommit = null)
    {
        if (document is null) throw new ArgumentNullException(nameof(document));
        if (points is null) throw new ArgumentNullException(nameof(points));

        if (document.IsFamilyDocument)
        {
            throw new InvalidOperationException("PLATEAU ground import is not supported in family documents.");
        }

        if (document.IsReadOnly)
        {
            throw new InvalidOperationException("This Revit document is read-only. PLATEAU ground import requires an editable project.");
        }

        PlateauGroundPlan plan = PlateauGroundPlan.Create(points, sourceGaps);
        List<string> warnings = new List<string>(initialWarnings ?? Array.Empty<string>());
        PlateauGroundRefreshResult result = PlateauGroundRefresh.Run(new RevitGroundHost(document), plan, warnings, cancellationToken, tryCommit);
        return new TopographyImportResult(
            new ElementId(result.ElementId),
            points.Count,
            result.Outcome == PlateauGroundOutcome.Replaced ? 1 : 0,
            result.Outcome == PlateauGroundOutcome.Unchanged,
            warnings);
    }

    public sealed class TopographyImportResult
    {
        public TopographyImportResult(ElementId surfaceId, int pointCount, int replacedSurfaceCount, bool unchanged, IReadOnlyList<string> warnings)
        {
            SurfaceId = surfaceId;
            PointCount = pointCount;
            ReplacedSurfaceCount = replacedSurfaceCount;
            Unchanged = unchanged;
            Warnings = warnings;
        }

        /// <summary>The toposolid that now represents the ground.</summary>
        public ElementId SurfaceId { get; }

        public int PointCount { get; }

        public int ReplacedSurfaceCount { get; }

        /// <summary>The existing toposolid already matched the points and was kept as it was.</summary>
        public bool Unchanged { get; }

        public IReadOnlyList<string> Warnings { get; }
    }

    internal sealed class RevitGroundHost : IPlateauGroundHost
    {
        private readonly Document document;
        private Transaction? transaction;
        private SubTransaction? outer;
        private SubTransaction? stage;

        public RevitGroundHost(Document document)
        {
            this.document = document;
        }

        public IReadOnlyList<PlateauContextElementFacts> ReadStampedToposolids()
        {
            List<PlateauContextElementFacts> facts = new List<PlateauContextElementFacts>();
            foreach (Toposolid toposolid in new FilteredElementCollector(document).OfClass(typeof(Toposolid)).Cast<Toposolid>())
            {
                if (!KanizuElementOwnershipStorage.TryRead(toposolid, out string? owner, out string? key)
                    || !string.Equals(owner, PlateauContextOwnership.OwnerApplicationId, StringComparison.Ordinal))
                {
                    continue;
                }

                facts.Add(new PlateauContextElementFacts(toposolid.Id.Value, toposolid.UniqueId, owner, key, ReadProtections(toposolid)));
            }

            return facts;
        }

        public int CountCommentMarkedSurfaces()
        {
            int surfaces = new FilteredElementCollector(document)
                .OfClass(typeof(TopographySurface))
                .Count(element => IsOwnedGroundMarker(ReadComments(element)));
            int toposolids = new FilteredElementCollector(document)
                .OfClass(typeof(Toposolid))
                .Count(element => IsOwnedGroundMarker(ReadComments(element)) && !KanizuElementOwnershipStorage.TryRead(element, out _, out _));
            return surfaces + toposolids;
        }

        public IReadOnlyList<PlateauGroundLevel> ReadLevels()
            => new FilteredElementCollector(document)
                .OfClass(typeof(Level))
                .Cast<Level>()
                .Select(level => new PlateauGroundLevel(level.Id.Value, level.ProjectElevation))
                .ToList();

        public IReadOnlyList<long> ReadToposolidTypeIds()
            => new FilteredElementCollector(document)
                .OfClass(typeof(ToposolidType))
                .Select(type => type.Id.Value)
                .ToList();

        public long? ReadDefaultToposolidTypeId()
        {
            try
            {
                ElementId id = document.GetDefaultFamilyTypeId(new ElementId(BuiltInCategory.OST_Toposolid));
                return id is null || id == ElementId.InvalidElementId ? null : id.Value;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return null;
            }
        }

        public (long TypeId, long LevelId) ReadTypeAndLevel(long elementId)
        {
            Element element = Get(elementId);
            return (element.GetTypeId().Value, element.LevelId.Value);
        }

        public PlateauGroundShape? ReadShape(long elementId)
        {
            if (document.GetElement(new ElementId(elementId)) is not Toposolid toposolid)
            {
                return null;
            }

            SlabShapeEditor? editor = toposolid.GetSlabShapeEditor();
            if (editor is null || !editor.IsEnabled)
            {
                return null;
            }

            List<ContextShapePoint3D> vertices = new List<ContextShapePoint3D>(editor.SlabShapeVertices.Size);
            foreach (SlabShapeVertex vertex in editor.SlabShapeVertices)
            {
                vertices.Add(new ContextShapePoint3D(vertex.Position.X, vertex.Position.Y, vertex.Position.Z));
            }

            PlateauGroundBounds? bounds = TryReadGeometryBounds(toposolid);
            double levelElevation = document.GetElement(toposolid.LevelId) is Level level ? level.ProjectElevation : 0d;
            Parameter? offset = toposolid.get_Parameter(BuiltInParameter.TOPOSOLID_HEIGHTABOVELEVEL_PARAM);
            if (!bounds.HasValue || offset is null || offset.StorageType != StorageType.Double)
            {
                // Without the offset the instance can't be proven unedited.
                return null;
            }

            return new PlateauGroundShape(
                vertices,
                bounds.Value,
                levelElevation,
                toposolid.GetTypeId().Value,
                toposolid.LevelId.Value,
                offset.AsDouble(),
                ReadComments(toposolid),
                toposolid.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString(),
                ReadUserParameters(toposolid));
        }

        public IReadOnlyCollection<long> ReadIntrinsicIds(long elementId)
        {
            Toposolid toposolid = (Toposolid)Get(elementId);
            return IntrinsicIds(toposolid);
        }

        public IReadOnlyList<string> ReadProtections(long elementId) => ReadProtections((Toposolid)Get(elementId));

        public void BeginTransaction()
        {
            if (document.IsModifiable)
            {
                // The caller owns the transaction; a sub-transaction still lets this import undo itself.
                outer = new SubTransaction(document);
                outer.Start();
                return;
            }

            transaction = new Transaction(document, "Import PLATEAU Ground");
            transaction.Start();
        }

        public bool CommitTransaction()
        {
            if (outer is not null)
            {
                return outer.Commit() == TransactionStatus.Committed;
            }

            return transaction!.Commit() == TransactionStatus.Committed;
        }

        public void RollBackTransaction()
        {
            if (outer is not null)
            {
                if (outer.GetStatus() == TransactionStatus.Started) outer.RollBack();
                return;
            }

            if (transaction is not null && transaction.GetStatus() == TransactionStatus.Started)
            {
                transaction.RollBack();
            }
        }

        public void BeginStage()
        {
            stage = new SubTransaction(document);
            stage.Start();
        }

        public void CommitStage()
        {
            if (stage!.Commit() != TransactionStatus.Committed)
            {
                throw new InvalidOperationException("Revit could not keep the staged toposolid.");
            }
        }

        public void RollBackStage()
        {
            if (stage is not null && stage.GetStatus() == TransactionStatus.Started)
            {
                stage.RollBack();
            }
        }

        public long CreateToposolid(IReadOnlyList<ContextShapePoint3D> points, long typeId, long levelId)
        {
            List<XYZ> xyz = points.Select(point => new XYZ(point.XFeet, point.YFeet, point.ZFeet)).ToList();
            Toposolid toposolid = Toposolid.Create(document, xyz, new ElementId(typeId), new ElementId(levelId));
            return toposolid.Id.Value;
        }

        public PlateauGroundBounds ReadGeometryBounds(long elementId)
            => TryReadGeometryBounds(Get(elementId))
                ?? throw new InvalidOperationException("Revit returned no geometry for the new toposolid, so nothing was changed.");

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

        private Element Get(long elementId)
            => document.GetElement(new ElementId(elementId))
                ?? throw new InvalidOperationException($"Element {elementId.ToString(CultureInfo.InvariantCulture)} is no longer in the model.");

        // The toposolid, its sketch and the sketch's own parts, and uncategorized internals. Anything else
        // that depends on it is someone's work and protects it.
        private HashSet<long> IntrinsicIds(Toposolid toposolid)
        {
            HashSet<long> ids = new HashSet<long> { toposolid.Id.Value };
            if (toposolid.SketchId != ElementId.InvalidElementId && document.GetElement(toposolid.SketchId) is Element sketch)
            {
                ids.Add(sketch.Id.Value);
                foreach (ElementId id in sketch.GetDependentElements(null))
                {
                    ids.Add(id.Value);
                }
            }

            foreach (ElementId id in toposolid.GetDependentElements(null))
            {
                if (document.GetElement(id) is Element dependent && dependent.Category is null && dependent is not ElementType)
                {
                    ids.Add(id.Value);
                }
            }

            return ids;
        }

        internal IReadOnlyList<string> ReadProtections(Toposolid toposolid, bool codes = false)
        {
            List<string> reasons = new List<string>();
            if (toposolid.Pinned) reasons.Add(codes ? "pinned" : "it is pinned");
            if (toposolid.GroupId != ElementId.InvalidElementId) reasons.Add(codes ? "in-group" : "it is in a group");

            int subdivisions = toposolid.GetSubDivisionIds().Count;
            if (subdivisions > 0) reasons.Add(codes ? "has-subdivisions" : Count(subdivisions, "subdivision") + " belong to it");

            int inserts = toposolid.FindInserts(true, true, true, true).Count;
            if (inserts > 0) reasons.Add(codes ? "has-inserts" : "it hosts " + Count(inserts, "insert"));

#if REVIT2027
            int excavations = toposolid.GetIntersectingElementData().Count(data => data.IntersectionType == IntersectionType.Excavate);
            if (excavations > 0) reasons.Add(codes ? "has-excavations" : Count(excavations, "element") + " excavate it");
#endif

            HashSet<long> intrinsic = IntrinsicIds(toposolid);
            HashSet<long> subdivisionIds = new HashSet<long>(toposolid.GetSubDivisionIds().Select(id => id.Value));
            int dependents = toposolid.GetDependentElements(null).Count(id => !intrinsic.Contains(id.Value) && !subdivisionIds.Contains(id.Value));
            if (dependents > 0) reasons.Add(codes ? "has-dependents" : Count(dependents, "other element") + " depend on it");

            return reasons;
        }

        private PlateauGroundBounds? TryReadGeometryBounds(Element element)
        {
            if (document.IsModifiable)
            {
                // Outside a transaction the geometry is already current, and Regenerate is not allowed.
                document.Regenerate();
            }

            GeometryElement? geometry = element.get_Geometry(new Options { ComputeReferences = false, DetailLevel = ViewDetailLevel.Fine });
            if (geometry is null)
            {
                return null;
            }

            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
            bool any = false;
            void Add(XYZ p)
            {
                any = true;
                minX = Math.Min(minX, p.X);
                minY = Math.Min(minY, p.Y);
                maxX = Math.Max(maxX, p.X);
                maxY = Math.Max(maxY, p.Y);
                maxZ = Math.Max(maxZ, p.Z);
            }

            foreach (GeometryObject item in geometry)
            {
                switch (item)
                {
                    case Solid solid:
                        foreach (Edge edge in solid.Edges)
                        {
                            foreach (XYZ p in edge.Tessellate()) Add(p);
                        }

                        break;
                    case Mesh mesh:
                        foreach (XYZ p in mesh.Vertices) Add(p);
                        break;
                }
            }

            return any ? new PlateauGroundBounds(minX, minY, maxX, maxY, maxZ) : null;
        }

        // Project and shared parameters have positive ids; built-in ones are negative and handled above.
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
                parameters.Add(ReadParameter(parameter, key, name));
            }

            return parameters;
        }

        private static PlateauGroundParameter ReadParameter(Parameter parameter, string key, string name)
        {
            try
            {
                if (!parameter.HasValue)
                {
                    return new PlateauGroundParameter(key, name, null);
                }

                return parameter.StorageType switch
                {
                    StorageType.String => new PlateauGroundParameter(key, name, parameter.AsString()),
                    StorageType.Integer => new PlateauGroundParameter(key, name, parameter.AsInteger().ToString(CultureInfo.InvariantCulture)),
                    StorageType.Double => new PlateauGroundParameter(key, name, parameter.AsDouble().ToString("R", CultureInfo.InvariantCulture)),
                    StorageType.ElementId => new PlateauGroundParameter(key, name, parameter.AsElementId().Value.ToString(CultureInfo.InvariantCulture)),
                    _ => PlateauGroundParameter.Unreadable(key, name)
                };
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return PlateauGroundParameter.Unreadable(key, name);
            }
        }

        private static string Count(int count, string noun)
            => count.ToString(CultureInfo.InvariantCulture) + " " + noun + (count == 1 ? string.Empty : "s");

        private static string? ReadComments(Element element)
            => element.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString();
    }
}
