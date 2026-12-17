using System;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using RevitGeoSuite.RevitInterop.Storage;
using RevitException = Autodesk.Revit.Exceptions.ApplicationException;

namespace RevitGeoSuite.PlateauImport;

internal enum PlateauLinkedRvtPlacementVerification { Verified, MovedOrReanchored, Unverified }

internal sealed class PlateauLinkedRvtLinkState(
    long typeId, string uniqueId, PlateauContextClaim claim, string? linkStatus, string? linkPath,
    bool isExternalFileReference, bool isNestedLink, bool hasChildLinks, bool isNotLoadedIntoMultipleOpenDocuments,
    bool isLinkedDocModified, bool hasSaveablePositions, PlateauLinkedRvtPlacementVerification placement,
    bool hasUserEdits, int otherInstancesOfType)
{
    public long TypeId { get; } = typeId;
    public string UniqueId { get; } = uniqueId;
    public PlateauContextClaim Claim { get; } = claim;
    public string? LinkStatus { get; } = linkStatus;
    public string? LinkPath { get; } = linkPath;
    public bool IsExternalFileReference { get; } = isExternalFileReference;
    public bool IsNestedLink { get; } = isNestedLink;
    public bool HasChildLinks { get; } = hasChildLinks;
    public bool IsNotLoadedIntoMultipleOpenDocuments { get; } = isNotLoadedIntoMultipleOpenDocuments;
    public bool IsLinkedDocModified { get; } = isLinkedDocModified;
    public bool HasSaveablePositions { get; } = hasSaveablePositions;
    public PlateauLinkedRvtPlacementVerification Placement { get; } = placement;
    public bool HasUserEdits { get; } = hasUserEdits;
    public int OtherInstancesOfType { get; } = otherInstancesOfType;
}

internal interface IRevitLinkOperations
{
    bool IsDocumentModifiable { get; }
    void Unload();
    bool Reload();
    PlateauLinkedRvtLinkState? ReadState();
}

/// <summary>Never retain a Revit element across a link load or unload.</summary>
internal sealed class RevitLinkOperations(Document doc, ElementId instanceId, ElementId typeId) : IRevitLinkOperations
{
    public bool IsDocumentModifiable => doc.IsModifiable;

    public PlateauLinkedRvtLinkState? ReadState()
    {
        if (doc.GetElement(instanceId) is not RevitLinkInstance { IsValidObject: true } instance
            || doc.GetElement(typeId) is not RevitLinkType { IsValidObject: true } type
            || instance.GetTypeId() != typeId) return null;

        KanizuElementOwnershipStorage.TryRead(instance, out string? owner, out string? stamp);
        var claim = PlateauContextOwnership.Classify(owner, stamp, instance.UniqueId);
        string? path = LinkPath(type);
        int others = new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance))
            .Count(i => i.Id != instanceId && i.GetTypeId() == typeId);
        bool userEdits = !string.IsNullOrEmpty(instance.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString())
            || !string.IsNullOrEmpty(instance.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString());

        return new PlateauLinkedRvtLinkState(type.Id.Value, instance.UniqueId, claim, LinkStatus(type), path,
            isExternalFileReference: path is not null,
            isNestedLink: Read(() => type.IsNestedLink, true),
            hasChildLinks: Read(() => type.GetChildIds().Count != 0, true),
            isNotLoadedIntoMultipleOpenDocuments: Read(() => type.IsNotLoadedIntoMultipleOpenDocuments(), false),
            isLinkedDocModified: Read(() => instance.GetLinkDocument()?.IsModified == true, true),
            hasSaveablePositions: Read(() => type.HasSaveablePositions(), true),
            // Without an expected placement fingerprint even a rigid transform proves nothing.
            placement: PlateauLinkedRvtPlacementVerification.Unverified,
            hasUserEdits: userEdits, otherInstancesOfType: others);
    }

    private static T Read<T>(Func<T> read, T fallback)
    {
        try { return read(); }
        catch (RevitException) { return fallback; }
    }

    internal static string LinkStatus(RevitLinkType type) => Read<LinkedFileStatus?>(() => type.GetLinkedFileStatus(), null) switch
    {
        LinkedFileStatus.Loaded => "loaded",
        LinkedFileStatus.Unloaded => "unloaded",
        LinkedFileStatus.NotFound => "not-found",
        LinkedFileStatus.LocallyUnloaded => "locally-unloaded",
        _ => "unknown",
    };

    private static string? LinkPath(RevitLinkType type)
    {
        try
        {
            if (!type.IsExternalFileReference()) return null;
            using ExternalFileReference? reference = type.GetExternalFileReference();
            if (reference is null || reference.PathType is not (PathType.Absolute or PathType.Relative)) return null;
            using ModelPath? modelPath = reference.GetAbsolutePath();
            if (modelPath is null || modelPath.Empty || modelPath.ServerPath || modelPath.CloudPath) return null;
            string visible = ModelPathUtils.ConvertModelPathToUserVisiblePath(modelPath);
            return !string.IsNullOrWhiteSpace(visible) && Path.IsPathRooted(visible) ? visible : null;
        }
        catch (RevitException) { return null; }
    }

    public void Unload()
    {
        try { ((RevitLinkType)doc.GetElement(typeId)).Unload(null); }
        catch (RevitException)
        {
            throw PlateauContextMutation.Unavailable("Finish any open transaction or transaction group in Revit before unloading this linked Revit model.");
        }
    }

    public bool Reload()
    {
        try
        {
            using LinkLoadResult? result = ((RevitLinkType)doc.GetElement(typeId)).Reload();
            return result is not null && LinkLoadResult.IsCodeSuccess(result.LoadResult);
        }
        catch (RevitException)
        {
            throw PlateauContextMutation.Unavailable("Revit could not reload this linked Revit model. Finish any open transaction group and check the model.");
        }
    }
}
