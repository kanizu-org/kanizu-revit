using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Autodesk.Revit.DB;
using RevitGeoSuite.RevitInterop.Storage;

namespace RevitGeoSuite.PlateauImport;

public static class PlateauContextCodes
{
    public const string NoProject = "PLATEAU_CONTEXT_NO_PROJECT";
    public const string NotGeoreferenced = "PLATEAU_CONTEXT_NOT_GEOREFERENCED";
    public const string DocumentChanged = "PLATEAU_CONTEXT_DOCUMENT_CHANGED";
    public const string Stale = "PLATEAU_CONTEXT_STALE";
    public const string Busy = "PLATEAU_CONTEXT_BUSY";
    public const string ReadOnly = "PLATEAU_CONTEXT_READ_ONLY";
    public const string FamilyDocument = "PLATEAU_CONTEXT_FAMILY_DOCUMENT";
    public const string NotOwned = "PLATEAU_CONTEXT_NOT_OWNED";
    public const string Protected = "PLATEAU_CONTEXT_PROTECTED";
    public const string UnsupportedAction = "PLATEAU_CONTEXT_UNSUPPORTED_ACTION";
    public const string FileMissing = "PLATEAU_CONTEXT_FILE_MISSING";
    public const string UnexpectedDeletion = "PLATEAU_CONTEXT_UNEXPECTED_DELETION";
    public const string Unavailable = "PLATEAU_CONTEXT_UNAVAILABLE";
}

public sealed class PlateauContextRefusal : InvalidOperationException
{
    internal PlateauContextRefusal(string code, string message) : base(message) => Code = code;
    public string Code { get; }
}

internal interface IContextTransaction
{
    bool Start();
    bool IsStarted { get; }
    bool RollBack();
    bool Commit();
    long[] Delete(long id);
    bool TypeExists(long id);
    bool TypeInUse(long id);
    bool Reload();
}

internal static class PlateauContextMutation
{
    internal static string Representation(PlateauContextIdentity identity, string kind) => kind switch
    {
        "embedded" when identity.ContextId == PlateauClayGrid.ContextId && PlateauClayGrid.TryFeatureTypeOf(identity.Layer, out _)
            && PlateauClayGrid.TryParsePartition(identity.Partition, out _, out _)
            && PlateauContextInventoryReader.SanitizePartition(identity.Partition).Length != 0 => kind,
        "ground" when identity.Equals(PlateauContextIdentity.Terrain) => kind,
        "linked-dxf" when TryLink(identity, out _, out _) => kind,
        _ => "unknown",
    };

    internal static bool TryLink(PlateauContextIdentity identity, out PlateauLinkedDxfPlacement placement, out string stem)
    {
        placement = PlateauLinkedDxfPlacement.SiteShared;
        stem = string.Empty;
        if (identity.ContextId is not ("local" or "online") || identity.Layer != PlateauLinkedDxfPartition.Layer
            || !identity.Partition.StartsWith("grid:", StringComparison.Ordinal)) return false;
        string[] parts = identity.Partition.Substring(5).Split('|');
        if (parts.Length != 2 || parts[0].Length == 0 || parts[0].Trim() != parts[0]
            || PlateauContextInventoryReader.SanitizePartition(identity.Partition).Length == 0) return false;
        if (parts[1] != "shared")
        {
            if (!parts[1].StartsWith("view:", StringComparison.Ordinal)) return false;
            string view = parts[1].Substring(5);
            if (view.Length == 0 || view.Trim() != view) return false;
            placement = PlateauLinkedDxfPlacement.ViewSpecific(view);
        }
        var source = identity.ContextId == "online" ? PlateauLinkedDxfSource.Online : PlateauLinkedDxfSource.Local;
        stem = PlateauLinkedDxfPartition.FileStem(source, parts[0], placement);
        return true;
    }

    internal static void RequireCandidate(PlateauContextInventoryEntry entry, string action)
    {
        // Multiple originals for one identity are ambiguous, never a batch deletion.
        if (entry.Status != "original" || entry.Count != 1)
            throw new PlateauContextRefusal(PlateauContextCodes.NotOwned, "Choose one original PLATEAU entry.");
        if (entry.Representation == "unknown" || (action != "remove" && (action != "reload" || entry.Representation != "linked-dxf")))
            throw Unsupported();
        RequireUnprotected(entry.ProtectionReasons);
    }

    internal static PlateauContextRefusal Unsupported() => new(PlateauContextCodes.UnsupportedAction, "Action not available for this entry.");
    internal static PlateauContextRefusal Protected(string reason) => new(PlateauContextCodes.Protected, reason);
    internal static PlateauContextRefusal Unavailable(string message) => new(PlateauContextCodes.Unavailable, message);

    internal static void RequireUnprotected(IReadOnlyList<string> reasons)
    {
        if (reasons.Count != 0) throw Protected(string.Join(",", reasons));
    }

    internal static void VerifyLink(PlateauLinkedDxfLinkState? state, PlateauLinkedDxfFiles files, string stem,
        string revision, bool reload, bool notFound)
    {
        if (state is null || !state.IsLinked) throw Unsupported();
        if (state.OtherInstancesOfType != 0) throw Protected("shared-link");
        if (!state.PlacementMatches) throw Protected("moved-or-reanchored");
        if (state.LinkPath is not string path || !files.IsRevisionFile(path, stem, revision)) throw Protected("unmanaged-file");
        bool exists = File.Exists(path);
        if (reload && (!exists || notFound)) throw new PlateauContextRefusal(PlateauContextCodes.FileMissing, "Linked DXF file missing.");
        // A missing managed link can still be removed. Existing user-edited files cannot.
        if (exists && files.TryReadRevision(path) != revision) throw Protected("edited");
    }

    internal static bool ReloadVerified(bool success, PlateauLinkedDxfLinkState? after, PlateauLinkedDxfFiles files,
        string path, PlateauContextLinkKey original, PlateauContextLinkKey stamp) =>
        success && after is { IsLinked: true, IsLoaded: true, PlacementMatches: true, OtherInstancesOfType: 0 }
        && files.SamePath(after.LinkPath, path) && stamp.UniqueId == original.UniqueId && stamp.Identity.Equals(original.Identity)
        && stamp.Revision == original.Revision && files.TryReadRevision(path) == original.Revision;

    internal static void Execute(IContextTransaction tx, bool reload, long target, IReadOnlyCollection<long> permitted,
        long? cadType, CancellationToken ct, Func<bool> tryCommit)
    {
        ct.ThrowIfCancellationRequested();
        if (!tx.Start()) throw Unavailable("Revit could not start the transaction.");
        try
        {
            if (reload)
            {
                if (!tx.Reload()) throw Unavailable("Revit could not verify the reloaded DXF.");
            }
            else
            {
                CheckDeleted(target, permitted, tx.Delete(target));
                if (cadType is long type && tx.TypeExists(type))
                {
                    if (tx.TypeInUse(type)) throw Protected("shared-link");
                    CheckDeleted(type, new[] { type }, tx.Delete(type));
                }
            }
            ct.ThrowIfCancellationRequested();
            if (!tryCommit()) throw new OperationCanceledException(ct);
            if (tx.Commit()) return;
        }
        catch
        {
            if (tx.IsStarted) RollBackAndVerify(tx);
            throw;
        }
        if (!tx.IsStarted) throw Unavailable("Revit did not confirm a commit or rollback. Check the model before retrying.");
        RollBackAndVerify(tx);
        throw Unavailable("Revit did not commit. The transaction was rolled back.");
    }

    private static void RollBackAndVerify(IContextTransaction tx)
    {
        bool rolledBack;
        try { rolledBack = tx.RollBack(); }
        catch (Exception) { rolledBack = false; }
        if (!rolledBack) throw Unavailable("Revit could not roll back cleanly. Check the model.");
    }

    private static void CheckDeleted(long target, IEnumerable<long> permitted, long[] deleted)
    {
        if (!deleted.Contains(target) || PlateauContextOwnership.UnexpectedDeletions(permitted, deleted).Count != 0)
            throw new PlateauContextRefusal(PlateauContextCodes.UnexpectedDeletion, "Revit's deletion set did not match the verified elements.");
    }
}

/// <summary>Runs entirely on the API thread. No transaction or Revit object survives the callback.</summary>
public static class RevitPlateauContextMutationAdapter
{
    public static void Apply(Document doc, PlateauContextInventoryEntry entry, string action, CancellationToken ct, Func<bool> tryCommit)
    {
        PlateauContextMutation.RequireCandidate(entry, action);
        long id = entry.ElementIds[0];
        var element = doc.GetElement(new ElementId(id));
        var key = Original(element, entry.Identity);
        if (PlateauContextMutation.Representation(key.Identity, entry.Representation) != entry.Representation)
            throw PlateauContextMutation.Unsupported();
        bool reload = action == "reload";
        IReadOnlyCollection<long> permitted = new[] { id };
        long? cadType = null;
        Func<bool>? reloadLink = null;
        switch (element)
        {
            case DirectShape clay when entry.Representation == "embedded":
                PlateauContextMutation.RequireUnprotected(PlateauClayCellImporter.ReadProtections(clay, codes: true));
                var cell = PlateauClayCellImporter.ReadShape(clay);
                if (cell is null || !PlateauClayCellRefresh.IsUnedited(cell, key.Revision)
                    || PlateauClayCellRefresh.UserEdits(cell).Count != 0 || PlateauClayCellRefresh.ParametersANewCellLacks(cell, null).Count != 0)
                    throw PlateauContextMutation.Protected("edited");
                break;
            case Toposolid ground when entry.Representation == "ground":
                var host = new PlateauTopographyImporter.RevitGroundHost(doc);
                PlateauContextMutation.RequireUnprotected(host.ReadProtections(ground, codes: true));
                var shape = host.ReadShape(id);
                if (shape is null || !PlateauGroundRefresh.IsUnedited(shape, key.Revision)
                    || PlateauGroundRefresh.UserEdits(shape).Count != 0 || PlateauGroundRefresh.ParametersANewToposolidLacks(shape, null).Count != 0)
                    throw PlateauContextMutation.Protected("edited");
                permitted = host.ReadIntrinsicIds(id);
                break;
            case ImportInstance { IsLinked: true } instance when entry.Representation == "linked-dxf"
                && doc.GetElement(instance.GetTypeId()) is CADLinkType type:
                if (instance.Pinned) throw PlateauContextMutation.Protected("pinned");
                if (instance.GroupId != ElementId.InvalidElementId) throw PlateauContextMutation.Protected("in-group");
                cadType = type.Id.Value;
                permitted = new[] { id, cadType.Value };
                reloadLink = VerifyDxf(doc, type, id, key, reload);
                break;
            default:
                throw PlateauContextMutation.Unsupported();
        }
        if (!entry.SupportedActions.Contains(action)) throw PlateauContextMutation.Unsupported();
        using var tx = new Transaction(doc, reload ? "Reload PLATEAU Linked DXF" : "Remove PLATEAU Context");
        PlateauContextMutation.Execute(new RevitTransaction(doc, tx, reloadLink), reload, id, permitted, cadType, ct, tryCommit);
    }

    private static PlateauContextLinkKey Original(Element? element, PlateauContextIdentity identity)
    {
        if (element is null || !KanizuElementOwnershipStorage.TryRead(element, out string? owner, out string? stamp))
            throw new PlateauContextRefusal(PlateauContextCodes.Stale, "The PLATEAU element no longer exists.");
        var claim = PlateauContextOwnership.Classify(owner, stamp, element.UniqueId);
        if (claim.Kind != PlateauContextClaimKind.Original || !claim.Key!.Identity.Equals(identity))
            throw new PlateauContextRefusal(PlateauContextCodes.NotOwned, "The PLATEAU ownership stamp changed.");
        return claim.Key;
    }

    private static Func<bool> VerifyDxf(Document doc, CADLinkType type, long id, PlateauContextLinkKey key, bool reload)
    {
        if (!type.IsExternalFileReference() || !PlateauContextMutation.TryLink(key.Identity, out var placement, out string stem))
            throw PlateauContextMutation.Protected("unmanaged-file");
        var host = new PlateauLinkedDxfImporter.RevitLinkedDxfHost(doc);
        PlateauLinkedDxfFiles files;
        try { files = new PlateauLinkedDxfFiles(host.ResolveDirectory(), readOnly: true); }
        catch (PlateauLinkedDxfRefusedException) { throw PlateauContextMutation.Protected("unmanaged-file"); }
        var state = host.ReadLinkState(id, placement);
        PlateauContextMutation.VerifyLink(state, files, stem, key.Revision, reload,
            PlateauLinkedDxfImporter.RevitLinkedDxfHost.LinkStatus(type) == LinkedFileStatus.NotFound);
        return () =>
        {
            using LinkLoadResult? result = type.Reload();
            bool success = result is not null && LinkLoadResult.IsCodeSuccess(result.LoadResult);
            var current = doc.GetElement(new ElementId(id));
            return current is ImportInstance && current.GetTypeId() == type.Id
                && PlateauContextMutation.ReloadVerified(success, host.ReadLinkState(id, placement), files,
                    state!.LinkPath!, key, Original(current, key.Identity));
        };
    }

    private sealed class RevitTransaction(Document doc, Transaction tx, Func<bool>? reload) : IContextTransaction
    {
        public bool Start() => tx.Start() == TransactionStatus.Started;
        public bool IsStarted => tx.GetStatus() == TransactionStatus.Started;
        public bool RollBack() => tx.RollBack() == TransactionStatus.RolledBack;
        public bool Commit() => tx.Commit() == TransactionStatus.Committed;
        public long[] Delete(long id) => doc.Delete(new ElementId(id)).Select(e => e.Value).ToArray();
        public bool TypeExists(long id) => doc.GetElement(new ElementId(id)) is CADLinkType;
        public bool TypeInUse(long id) => new FilteredElementCollector(doc).OfClass(typeof(ImportInstance))
            .Any(instance => instance.GetTypeId().Value == id);
        public bool Reload() => reload!();
    }
}
