using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Autodesk.Revit.DB;
using RevitGeoSuite.Core.Plateau.Tiles3D;
using RevitGeoSuite.RevitInterop.Storage;

namespace RevitGeoSuite.PlateauImport;

/// <summary>Where a document keeps its linked linework, and the frame the files are written in.</summary>
public sealed class PlateauLinkedDxfTarget
{
    internal PlateauLinkedDxfTarget(string directory, PlateauLinkedDxfFrame frame)
    {
        Directory = directory;
        Frame = frame;
    }

    public string Directory { get; }

    public PlateauLinkedDxfFrame Frame { get; }

    /// <summary>Starts the file side of one run. Dispose it; a run that did not commit is rolled back.</summary>
    public PlateauLinkedDxfFiles OpenFiles() => new PlateauLinkedDxfFiles(Directory);
}

/// <summary>
/// Links PLATEAU 2D linework as persistent DXF links placed by shared coordinates, and refreshes them. Must run
/// on the Revit API thread outside any open transaction. Ownership rests on the PLATEAU context stamp on each
/// CAD instance (see <see cref="PlateauContextOwnership"/>); the policy lives in <see cref="PlateauLinkedDxfRefresh"/>.
/// </summary>
public sealed class PlateauLinkedDxfImporter
{
    private const double FeetToMetres = 0.3048d;

    /// <summary>
    /// Resolves the managed folder and the file frame of <paramref name="document"/>, or refuses with what to do.
    /// Reads only. API thread.
    /// </summary>
    public static PlateauLinkedDxfTarget ResolveTarget(Document document)
        => new PlateauLinkedDxfTarget(ResolveDirectory(document), ReadFrame(document));

    /// <summary>The managed folder of <paramref name="document"/> now, or a refusal with what to do. Reads only.</summary>
    internal static string ResolveDirectory(Document document)
    {
        if (document is null) throw new ArgumentNullException(nameof(document));
        if (document.IsFamilyDocument)
        {
            throw new PlateauLinkedDxfRefusedException("Linked PLATEAU linework needs a project; it is not supported in family documents.");
        }

        if (document.IsReadOnly)
        {
            throw new PlateauLinkedDxfRefusedException("This Revit document is read-only. Linked PLATEAU linework needs an editable project.");
        }

        return PlateauLinkedDxfDestination.Resolve(
            document.IsDetached ? null : document.PathName,
            document.IsModelInCloud,
            document.IsWorkshared,
            Path.GetTempPath());
    }

    /// <summary>Whether the grids of <paramref name="plan"/> are complete enough to replace earlier links.</summary>
    public static bool IsComplete(ContextImportPlan plan)
        => plan is not null
            && !plan.IncompleteScan
            && (plan.SkippedFeatures is null || plan.SkippedFeatures.Count == 0);

    /// <summary>Whether <paramref name="tileId"/> in <paramref name="plan"/> is complete enough to replace an earlier link.</summary>
    public static bool IsComplete(ContextImportPlan plan, string tileId)
        => plan is not null
            && !plan.IncompleteScan
            && !string.IsNullOrWhiteSpace(tileId)
            && (plan.SkippedFeatures is null
                || !plan.SkippedFeatures.Any(skipped => SkippedFeatureAffectsTile(skipped.TileId, tileId)));

    internal static bool SkippedFeatureAffectsTile(string? skippedTileId, string tileId)
        => string.IsNullOrWhiteSpace(skippedTileId)
            || string.Equals(skippedTileId, tileId, StringComparison.Ordinal)
            || (skippedTileId!.Length == 6
                && tileId.Length == 8
                && tileId.StartsWith(skippedTileId, StringComparison.Ordinal));

    /// <summary>
    /// Links or refreshes one site link per grid, placed by shared coordinates. The document's folder, its
    /// eligibility and its frame are resolved again and must still be those of <paramref name="target"/>, which
    /// the user reviewed, even when the document is the same one, for example after Save As.
    /// </summary>
    public PlateauLinkedDxfSummary Refresh(
        Document document,
        PlateauLinkedDxfTarget target,
        PlateauLinkedDxfSource source,
        IReadOnlyList<PlateauLinkedDxfGrid> grids,
        PlateauLinkedDxfFiles files,
        CancellationToken ct,
        Func<bool>? tryCommit = null)
        => Refresh(document, target, source, PlateauLinkedDxfPlacement.SiteShared, grids, files, ct, tryCommit);

    /// <summary>
    /// Links or refreshes one link per grid with the given placement. A view-specific placement links into
    /// exactly the requested view; it is not offered to users yet.
    /// </summary>
    internal PlateauLinkedDxfSummary Refresh(
        Document document,
        PlateauLinkedDxfTarget target,
        PlateauLinkedDxfSource source,
        PlateauLinkedDxfPlacement placement,
        IReadOnlyList<PlateauLinkedDxfGrid> grids,
        PlateauLinkedDxfFiles files,
        CancellationToken ct,
        Func<bool>? tryCommit = null)
    {
        if (document is null) throw new ArgumentNullException(nameof(document));
        if (target is null) throw new ArgumentNullException(nameof(target));
        if (files is null) throw new ArgumentNullException(nameof(files));
        if (!string.Equals(files.Directory, Path.GetFullPath(target.Directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The files belong to another folder.", nameof(files));
        }

        if (document.IsModifiable)
        {
            throw new InvalidOperationException("Linked PLATEAU linework must be refreshed outside an open transaction.");
        }

        return PlateauLinkedDxfRefresh.Run(new RevitLinkedDxfHost(document), files, source, placement, target.Frame, grids, ct, tryCommit);
    }

    internal static PlateauLinkedDxfFrame ReadFrame(Document document)
    {
        ProjectLocation location = document.ActiveProjectLocation
            ?? throw new PlateauLinkedDxfRefusedException("The project has no active location, so linework can't be placed by shared coordinates. Check the georeference.");
        Transform internalToShared = location.GetTotalTransform().Inverse;
        if (Math.Abs(internalToShared.BasisX.Z) > 1e-6d
            || Math.Abs(internalToShared.BasisY.Z) > 1e-6d
            || Math.Abs(internalToShared.BasisZ.X) > 1e-6d
            || Math.Abs(internalToShared.BasisZ.Y) > 1e-6d
            || Math.Abs(internalToShared.BasisZ.Z - 1d) > 1e-6d)
        {
            throw new PlateauLinkedDxfRefusedException("The project's shared coordinates are tilted or mirrored, so linework can't be linked by shared coordinates. Check the georeference.");
        }

        return new PlateauLinkedDxfFrame(
            internalToShared.BasisX.X,
            internalToShared.BasisY.X,
            internalToShared.BasisX.Y,
            internalToShared.BasisY.Y,
            internalToShared.Origin.X * FeetToMetres,
            internalToShared.Origin.Y * FeetToMetres,
            internalToShared.Origin.Z * FeetToMetres);
    }

    internal sealed class RevitLinkedDxfHost : IPlateauLinkedDxfHost
    {
        // About 3 mm. The file origin of a link placed by shared coordinates must land here.
        private const double PositionToleranceFeet = 0.01d;
        private const double DirectionTolerance = 1e-6d;

        private readonly Document document;
        private TransactionGroup? group;
        private Transaction? transaction;

        public RevitLinkedDxfHost(Document document)
        {
            this.document = document;
        }

        public PlateauLinkedDxfFrame ReadFrame() => PlateauLinkedDxfImporter.ReadFrame(document);

        public string ResolveDirectory() => PlateauLinkedDxfImporter.ResolveDirectory(document);

        public IReadOnlyList<PlateauContextElementFacts> ReadStampedLinks()
        {
            List<PlateauContextElementFacts> facts = new List<PlateauContextElementFacts>();
            foreach (ImportInstance instance in Instances())
            {
                if (!KanizuElementOwnershipStorage.TryRead(instance, out string? owner, out string? key)
                    || !string.Equals(owner, PlateauContextOwnership.OwnerApplicationId, StringComparison.Ordinal))
                {
                    continue;
                }

                facts.Add(new PlateauContextElementFacts(instance.Id.Value, instance.UniqueId, owner, key, ReadProtections(instance)));
            }

            return facts;
        }

        public int CountLegacyBasemapImports()
            => Instances().Count(instance =>
                !instance.IsLinked
                && !KanizuElementOwnershipStorage.TryRead(instance, out _, out _)
                && IsLegacyBasemapName(instance.Category?.Name ?? instance.Name));

        public PlateauLinkedDxfLinkState? ReadLinkState(long elementId, PlateauLinkedDxfPlacement expected)
        {
            if (document.GetElement(new ElementId(elementId)) is not ImportInstance instance)
            {
                return null;
            }

            CADLinkType? type = document.GetElement(instance.GetTypeId()) as CADLinkType;
            string? path = type is null ? null : LinkPath(type);
            bool loaded = type is not null && LinkStatus(type) == LinkedFileStatus.Loaded;
            int others = Instances().Count(other => other.Id != instance.Id && other.GetTypeId() == instance.GetTypeId());
            return new PlateauLinkedDxfLinkState(instance.IsLinked, loaded, path, PlacementMatches(instance, expected), others);
        }

        public bool IsPathLinked(string path)
        {
            string full = Path.GetFullPath(path);
            return new FilteredElementCollector(document)
                .OfClass(typeof(CADLinkType))
                .Cast<CADLinkType>()
                .Select(LinkPath)
                .Any(linked => linked is not null && string.Equals(SafeFullPath(linked), full, StringComparison.OrdinalIgnoreCase));
        }

        public bool CanHostViewLink(string viewUniqueId)
            => document.GetElement(viewUniqueId) is View view && !view.IsTemplate && IsViewLinkType(view.ViewType);

        public void BeginGroup()
        {
            group = new TransactionGroup(document, "Link PLATEAU 2D Linework");
            if (group.Start() != TransactionStatus.Started)
            {
                throw new InvalidOperationException("Revit could not start linking the PLATEAU linework.");
            }
        }

        public bool AssimilateGroup() => group!.Assimilate() == TransactionStatus.Committed;

        public bool RollBackGroup()
        {
            if (group is null)
            {
                return true;
            }

            TransactionStatus status = group.GetStatus();
            if (status == TransactionStatus.Started)
            {
                status = group.RollBack();
            }

            return status == TransactionStatus.RolledBack || status == TransactionStatus.Uninitialized;
        }

        public void BeginTransaction()
        {
            transaction = new Transaction(document, "Link PLATEAU 2D Linework");
            if (transaction.Start() != TransactionStatus.Started)
            {
                throw new InvalidOperationException("Revit could not start the link transaction");
            }
        }

        public bool CommitTransaction() => transaction!.Commit() == TransactionStatus.Committed;

        public bool RollBackTransaction()
        {
            if (transaction is null)
            {
                return true;
            }

            TransactionStatus status = transaction.GetStatus();
            if (status == TransactionStatus.Started)
            {
                status = transaction.RollBack();
            }

            return status == TransactionStatus.RolledBack || status == TransactionStatus.Uninitialized;
        }

        public long CreateLink(string path, PlateauLinkedDxfPlacement placement)
        {
            View? view = null;
            if (placement.IsViewSpecific)
            {
                view = document.GetElement(placement.ViewUniqueId!) as View
                    ?? throw new InvalidOperationException("the requested view no longer exists");
            }

            // The importer falls back to another view only for site links; the readback checks the owner view.
            ElementId id = new PlateauContextDxfImporter().LinkDxf(document, path, view, ImportPlacement.Shared, placement.IsViewSpecific);

            // A pin is the user's way to protect a link, so the import's own link starts unpinned whatever Revit
            // does by default; a pinned link is then always the user's choice and is never reloaded.
            Element created = Get(id.Value);
            if (created.Pinned)
            {
                created.Pinned = false;
            }

            if (created.Pinned)
            {
                throw new InvalidOperationException("Revit kept the new link pinned");
            }

            return id.Value;
        }

        public void Reload(long elementId, string path)
        {
            ImportInstance instance = document.GetElement(new ElementId(elementId)) as ImportInstance
                ?? throw new InvalidOperationException("the linked CAD instance is no longer in the model");
            CADLinkType type = document.GetElement(instance.GetTypeId()) as CADLinkType
                ?? throw new InvalidOperationException("the CAD instance has no link type");

            // Loads the new revision file into the same link type, which repaths it; the caller reads back the path.
            LinkLoadResult? result = type.LoadFrom(path);
            if (result is null || !LinkLoadResult.IsCodeSuccess(result.LoadResult))
            {
                throw new InvalidOperationException("Revit could not reload " + path + " (" + (result?.LoadResult.ToString() ?? "no result") + ")");
            }
        }

        public string ReadUniqueId(long elementId) => Get(elementId).UniqueId;

        public void Stamp(long elementId, string ownerApplicationId, string linkKey)
            => KanizuElementOwnershipStorage.Stamp(Get(elementId), ownerApplicationId, linkKey);

        public (string? Owner, string? Key) ReadStamp(long elementId)
        {
            KanizuElementOwnershipStorage.TryRead(Get(elementId), out string? owner, out string? key);
            return (owner, key);
        }

        private IEnumerable<ImportInstance> Instances()
            => new FilteredElementCollector(document).OfClass(typeof(ImportInstance)).Cast<ImportInstance>();

        private Element Get(long elementId)
            => document.GetElement(new ElementId(elementId))
                ?? throw new InvalidOperationException("element " + elementId.ToString(CultureInfo.InvariantCulture) + " is no longer in the model");

        private IReadOnlyList<string> ReadProtections(ImportInstance instance)
        {
            List<string> reasons = new List<string>();
            if (instance.Pinned)
            {
                reasons.Add("it is pinned");
            }

            if (instance.GroupId != ElementId.InvalidElementId)
            {
                reasons.Add("it is in a group");
            }

            int others = Instances().Count(other => other.Id != instance.Id && other.GetTypeId() == instance.GetTypeId());
            if (others > 0)
            {
                reasons.Add(others.ToString(CultureInfo.InvariantCulture) + " other CAD instance(s) show the same linked file, and a reload would change them too");
            }

            // Unloading a link is the user's choice; a reload would load it again. A status that can't be read
            // can't rule that out.
            LinkedFileStatus? status = document.GetElement(instance.GetTypeId()) is CADLinkType type ? LinkStatus(type) : null;
            if (!status.HasValue)
            {
                reasons.Add("its link status can't be read");
            }
            else if (status.Value != LinkedFileStatus.Loaded)
            {
                reasons.Add("its link is " + status.Value.ToString().ToLowerInvariant());
            }

            return reasons;
        }

        // The file origin of a link placed by shared coordinates lands where the shared origin is in the model,
        // with the file's axes along shared east and north.
        private bool PlacementMatches(ImportInstance instance, PlateauLinkedDxfPlacement expected)
        {
            if (instance.ViewSpecific != expected.IsViewSpecific)
            {
                return false;
            }

            if (expected.IsViewSpecific
                && !(document.GetElement(instance.OwnerViewId) is View owner && string.Equals(owner.UniqueId, expected.ViewUniqueId, StringComparison.Ordinal)))
            {
                return false;
            }

            ProjectLocation? activeLocation = document.ActiveProjectLocation;
            if (activeLocation is null)
            {
                return false;
            }

            Transform sharedToInternal = activeLocation.GetTotalTransform();
            Transform placed = instance.GetTotalTransform();
            return PlateauLinkedDxfFrame.PlacementTransformMatches(
                new Vector3d(placed.Origin.X, placed.Origin.Y, placed.Origin.Z),
                new Vector3d(placed.BasisX.X, placed.BasisX.Y, placed.BasisX.Z),
                new Vector3d(placed.BasisY.X, placed.BasisY.Y, placed.BasisY.Z),
                new Vector3d(placed.BasisZ.X, placed.BasisZ.Y, placed.BasisZ.Z),
                new Vector3d(sharedToInternal.Origin.X, sharedToInternal.Origin.Y, sharedToInternal.Origin.Z),
                new Vector3d(sharedToInternal.BasisX.X, sharedToInternal.BasisX.Y, sharedToInternal.BasisX.Z),
                new Vector3d(sharedToInternal.BasisY.X, sharedToInternal.BasisY.Y, sharedToInternal.BasisY.Z),
                new Vector3d(sharedToInternal.BasisZ.X, sharedToInternal.BasisZ.Y, sharedToInternal.BasisZ.Z),
                PositionToleranceFeet,
                DirectionTolerance);
        }

        private static string? LinkPath(CADLinkType type)
        {
            try
            {
                if (!type.IsExternalFileReference())
                {
                    return null;
                }

                ExternalFileReference? reference = type.GetExternalFileReference();
                ModelPath? modelPath = reference?.GetAbsolutePath() ?? reference?.GetPath();
                return modelPath is null ? null : ModelPathUtils.ConvertModelPathToUserVisiblePath(modelPath);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return null;
            }
        }

        internal static LinkedFileStatus? LinkStatus(CADLinkType type)
        {
            try
            {
                return type.IsExternalFileReference() ? type.GetExternalFileReference().GetLinkedFileStatus() : null;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return null;
            }
        }

        private static string SafeFullPath(string path)
        {
            try
            {
                return Path.GetFullPath(path);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                return path;
            }
        }

        private static bool IsViewLinkType(ViewType type)
        {
            switch (type)
            {
                case ViewType.FloorPlan:
                case ViewType.CeilingPlan:
                case ViewType.EngineeringPlan:
                case ViewType.AreaPlan:
                case ViewType.Section:
                case ViewType.Elevation:
                case ViewType.Detail:
                    return true;
                default:
                    return false;
            }
        }
    }

    /// <summary>Names the embedding importer gave its files: "PLATEAU &lt;grid&gt;.dxf" and "PLATEAU Online Basemap.dxf".</summary>
    internal static bool IsLegacyBasemapName(string? name)
        => name is not null
            && name.StartsWith("PLATEAU ", StringComparison.Ordinal)
            && name.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase);
}
