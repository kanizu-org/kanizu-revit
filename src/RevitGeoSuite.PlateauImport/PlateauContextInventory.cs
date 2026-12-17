using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.ExtensibleStorage;
using Autodesk.Revit.UI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Storage;
using RevitGeoSuite.PlateauImport.Online;
using RevitGeoSuite.RevitInterop.Storage;

namespace RevitGeoSuite.PlateauImport;

/// <summary>Read-only facts gathered for one candidate element during PLATEAU context inventory inspection.</summary>
public sealed class PlateauContextInventoryElementFacts
{
    public PlateauContextInventoryElementFacts(
        long elementId,
        string uniqueId,
        string? stampOwner,
        string? stampKey,
        bool isLegacyPlateauElement = false)
    {
        ElementId = elementId;
        UniqueId = uniqueId ?? string.Empty;
        StampOwner = stampOwner;
        StampKey = stampKey;
        IsLegacyPlateauElement = isLegacyPlateauElement;
    }

    public long ElementId { get; }

    public string UniqueId { get; }

    public string? StampOwner { get; }

    public string? StampKey { get; }

    /// <summary>True only for identifiable older PLATEAU elements that carry no current context stamp.</summary>
    public bool IsLegacyPlateauElement { get; }

    internal string Kind { get; set; } = "unknown";
    internal bool Pinned { get; set; }
    internal bool InGroup { get; set; }
    internal long? CadTypeId { get; set; }
    internal long? RvtTypeId { get; set; }
    internal bool ManagedLinkHostIneligible { get; set; }
    internal bool SharedLink { get; set; }
    internal string? LinkStatus { get; set; }
}

/// <summary>One grouped PLATEAU context inventory entry with its opaque ID and resolved live element IDs.</summary>
public sealed class PlateauContextInventoryEntry
{
    public PlateauContextInventoryEntry(
        string entryId,
        string contextId,
        string layer,
        string partition,
        string status,
        IReadOnlyList<long> elementIds)
    {
        EntryId = entryId ?? throw new ArgumentNullException(nameof(entryId));
        ContextId = contextId ?? string.Empty;
        Layer = layer ?? string.Empty;
        Partition = partition ?? string.Empty;
        Status = status ?? string.Empty;
        ElementIds = elementIds ?? throw new ArgumentNullException(nameof(elementIds));
    }

    public string EntryId { get; }

    public string ContextId { get; }

    public string Layer { get; }

    public string Partition { get; }

    public string Status { get; }

    public int Count => ElementIds.Count;

    public IReadOnlyList<long> ElementIds { get; }

    // View-specific partitions are redacted for display. Only the in-process verifier sees the raw identity.
    internal PlateauContextIdentity Identity { get; set; }
    public string Representation { get; internal set; } = "unknown";
    public string? LinkStatus { get; internal set; }
    public string? Lod { get; internal set; }
    internal bool ManagedLinkHostIneligible { get; set; }
    public string[] ProtectionReasons { get; internal set; } = Array.Empty<string>();
    public bool IsProtected => ProtectionReasons.Length != 0;
    public string[] SupportedActions => (Representation, LinkStatus) switch
    {
        _ when Status != "original" || IsProtected => new[] { "select" },
        ("linked-rvt", _) when ManagedLinkHostIneligible => new[] { "select" },
        ("linked-rvt", "loaded") => new[] { "select", "reload", "unload", "remove" },
        ("linked-rvt", "unloaded") => new[] { "select", "reload", "remove" },
        ("linked-rvt" or "linked-dxf", "not-found") => new[] { "select", "remove" },
        ("linked-dxf", "loaded" or "unloaded") => new[] { "select", "reload", "refresh", "remove" },
        ("linked-dxf" or "embedded" or "ground", _) => new[] { "select", "refresh", "remove" },
        _ => new[] { "select" },
    };
}

/// <summary>Complete read-only PLATEAU context inventory for one verified project revision.</summary>
public sealed class PlateauContextInventoryResult
{
    public PlateauContextInventoryResult(IReadOnlyList<PlateauContextInventoryEntry> entries, int legacyCount)
    {
        Entries = entries ?? throw new ArgumentNullException(nameof(entries));
        LegacyCount = legacyCount;
    }

    public IReadOnlyList<PlateauContextInventoryEntry> Entries { get; }

    public int LegacyCount { get; }
}

/// <summary>Thrown when inventory scanning exceeds its safety bound on elements or entries.</summary>
public sealed class PlateauContextInventoryBoundExceededException : InvalidOperationException
{
    public PlateauContextInventoryBoundExceededException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// Pure classifier for identifiable older PLATEAU elements without a current PLATEAU-context stamp.
/// Never counts unrelated DirectShapes, CAD imports, or user terrain.
/// </summary>
public static class PlateauContextLegacyClassifier
{
    public static bool IsLegacyDirectShape(string? applicationId, string? stampOwner, string? stampKey)
    {
        if (!IsLegacyPlateauImporterApplicationId(applicationId))
        {
            return false;
        }

        if (string.Equals(stampOwner, PlateauContextOwnership.OwnerApplicationId, StringComparison.Ordinal))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(stampOwner) && string.IsNullOrWhiteSpace(stampKey))
        {
            return true;
        }

        return IsLegacyPlateauImporterApplicationId(stampOwner);
    }

    public static bool IsLegacyGround(string? comments, bool hasOwnershipStamp)
        => !hasOwnershipStamp && PlateauTopographyImporter.IsOwnedGroundMarker(comments);

    public static bool IsLegacyEmbeddedDxf(bool isLinked, string? displayName, bool hasOwnershipStamp)
        => !isLinked && !hasOwnershipStamp && PlateauLinkedDxfImporter.IsLegacyBasemapName(displayName);

    private static bool IsLegacyPlateauImporterApplicationId(string? applicationId)
        => PlateauContextImporter.IsOwnedApplicationId(applicationId)
            || PlateauTilesImporter.IsOwnedApplicationId(applicationId);
}

/// <summary>
/// Pure, deterministic inventory builder over read-only element facts. Uses <see cref="PlateauContextOwnership.Classify"/>
/// to distinguish originals, duplicate originals (<c>ambiguous</c>), copies, unreadable stamps and legacy counts,
/// redacts paths/filenames/raw UniqueIds from display fields, and produces opaque context-bound entry IDs.
/// </summary>
public static class PlateauContextInventoryReader
{
    public const int DefaultMaxElements = 50_000;
    public const int DefaultMaxEntries = 2_000;
    public const int MaxStampKeyLength = PlateauContextLinkKey.MaxJsonLength;
    public const int MaxDisplayFieldLength = 128;

    public const string StatusOriginal = "original";
    public const string StatusCopy = "copy";
    public const string StatusAmbiguous = "ambiguous";
    public const string StatusUnreadable = "unreadable";

    private const string EntryIdPrefix = "pce1:";
    private const string ViewPartitionMarker = "|view:";

    private static readonly Regex GuidPattern = new(
        @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex FileExtensionPattern = new(
        @"\.(dxf|dwg|rvt|rfa|rte|rft|gml|xml|zip|glb|gltf|json|geojson|csv|shp|dbf|shx|prj|tif|tiff|png|jpg|jpeg|pdf|txt|log|exe|dll|bat|ps1|sh|db|sqlite|gpkg|fgb|gdb)(?:$|[\s|:;,\)\]\}])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly string[] DisallowedSchemes = { "file:", "http:", "https:", "smb:", "ftp:" };

    public static PlateauContextInventoryResult Build(
        string documentId,
        long revision,
        IEnumerable<PlateauContextInventoryElementFacts> elements,
        int maxElements = DefaultMaxElements,
        int maxEntries = DefaultMaxEntries)
    {
        if (string.IsNullOrWhiteSpace(documentId))
        {
            throw new ArgumentException("A documentId is required.", nameof(documentId));
        }

        if (revision < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(revision), revision, "Revision must be non-negative.");
        }

        if (elements is null)
        {
            throw new ArgumentNullException(nameof(elements));
        }

        if (maxElements < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxElements), maxElements, "Element limit must be positive.");
        }

        if (maxEntries < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), maxEntries, "Entry limit must be positive.");
        }

        string trimmedDocId = documentId.Trim();
        HashSet<long> seenElementIds = new();
        Dictionary<PlateauContextIdentity, List<Member>> originals = new();
        Dictionary<PlateauContextIdentity, List<Member>> copies = new();
        Dictionary<DisplayIdentity, List<Member>> unreadable = new();
        int legacyCount = 0;
        int processedCount = 0;

        foreach (PlateauContextInventoryElementFacts facts in elements)
        {
            if (facts is null)
            {
                continue;
            }

            processedCount++;
            if (processedCount > maxElements)
            {
                throw new PlateauContextInventoryBoundExceededException("PLATEAU context inventory exceeded the maximum element scan limit.");
            }

            if (!seenElementIds.Add(facts.ElementId))
            {
                continue;
            }

            bool isCurrentContextOwner = string.Equals(facts.StampOwner, PlateauContextOwnership.OwnerApplicationId, StringComparison.Ordinal);
            if (!isCurrentContextOwner)
            {
                if (facts.IsLegacyPlateauElement)
                {
                    legacyCount++;
                }

                continue;
            }

            if (facts.StampKey is not null && facts.StampKey.Length > MaxStampKeyLength)
            {
                Add(unreadable, new DisplayIdentity(string.Empty, string.Empty, string.Empty), facts);
                continue;
            }

            PlateauContextClaim claim = PlateauContextOwnership.Classify(facts.StampOwner, facts.StampKey, facts.UniqueId);
            switch (claim.Kind)
            {
                case PlateauContextClaimKind.Original:
                    Add(originals, claim.Key!.Identity, facts, claim.Key.Lod);
                    break;
                case PlateauContextClaimKind.Copy:
                    Add(copies, claim.Key!.Identity, facts, claim.Key.Lod);
                    break;
                case PlateauContextClaimKind.Unreadable:
                    Add(unreadable, ReadUnreadableDisplayIdentity(facts.StampKey), facts);
                    break;
            }
        }

        List<PlateauContextInventoryEntry> entries = new();

        foreach (var group in originals)
        {
            string status = group.Value.Count > 1 ? StatusAmbiguous : StatusOriginal;
            AddEntry(
                entries,
                trimmedDocId,
                revision,
                group.Key.ContextId,
                group.Key.Layer,
                group.Key.Partition,
                SanitizeDisplayToken(group.Key.ContextId),
                SanitizeDisplayToken(group.Key.Layer),
                SanitizePartition(group.Key.Partition),
                status,
                group.Value,
                maxEntries);
        }

        foreach (var group in copies)
        {
            AddEntry(
                entries,
                trimmedDocId,
                revision,
                group.Key.ContextId,
                group.Key.Layer,
                group.Key.Partition,
                SanitizeDisplayToken(group.Key.ContextId),
                SanitizeDisplayToken(group.Key.Layer),
                SanitizePartition(group.Key.Partition),
                StatusCopy,
                group.Value,
                maxEntries);
        }

        foreach (var group in unreadable)
        {
            AddEntry(
                entries,
                trimmedDocId,
                revision,
                group.Key.ContextId,
                group.Key.Layer,
                group.Key.Partition,
                group.Key.ContextId,
                group.Key.Layer,
                group.Key.Partition,
                StatusUnreadable,
                group.Value,
                maxEntries);
        }

        entries.Sort(CompareEntries);
        return new PlateauContextInventoryResult(entries, legacyCount);
    }

    private readonly struct Member(PlateauContextInventoryElementFacts facts, string? lod)
    {
        public PlateauContextInventoryElementFacts Facts { get; } = facts;
        public string? Lod { get; } = lod;
    }

    private static void Add<TKey>(Dictionary<TKey, List<Member>> groups, TKey key,
        PlateauContextInventoryElementFacts facts, string? lod = null) where TKey : notnull
    {
        if (!groups.TryGetValue(key, out var list)) groups[key] = list = new List<Member>();
        list.Add(new Member(facts, lod));
    }

    private static void AddEntry(
        List<PlateauContextInventoryEntry> entries,
        string documentId,
        long revision,
        string rawContextId,
        string rawLayer,
        string rawPartition,
        string displayContextId,
        string displayLayer,
        string displayPartition,
        string status,
        List<Member> members,
        int maxEntries)
    {
        if (entries.Count >= maxEntries)
        {
            throw new PlateauContextInventoryBoundExceededException("PLATEAU context inventory exceeded the maximum entry limit.");
        }

        string? firstLod = members[0].Lod;
        string? lod = status != StatusUnreadable && firstLod is not null && members.All(m => m.Lod == firstLod)
            ? firstLod : null;
        List<PlateauContextInventoryElementFacts> sorted = members.Select(m => m.Facts)
            .OrderBy(m => m.UniqueId, StringComparer.Ordinal)
            .ThenBy(m => m.ElementId)
            .ToList();

        string entryId = ComputeEntryId(documentId, revision, rawContextId, rawLayer, rawPartition, status, sorted);
        long[] elementIds = sorted.Select(m => m.ElementId).ToArray();
        var identity = new PlateauContextIdentity(rawContextId, rawLayer, rawPartition);
        string kind = status != StatusUnreadable && sorted.All(m => m.Kind == sorted[0].Kind)
            ? PlateauContextMutation.Representation(identity, sorted[0].Kind) : "unknown";
        string? linkStatus = null;
        var reasons = new List<string>();
        if (sorted.Any(m => m.Pinned)) reasons.Add("pinned");
        if (sorted.Any(m => m.InGroup)) reasons.Add("in-group");
        if (kind is "linked-dxf" or "linked-rvt")
        {
            if (sorted.Any(m => m.SharedLink)) reasons.Add("shared-link");
            string? first = sorted[0].LinkStatus;
            bool known = first is "loaded" or "unloaded" or "not-found" || (kind == "linked-rvt" && first == "locally-unloaded");
            linkStatus = known && sorted.All(m => m.LinkStatus == first) ? first : "unknown";
        }
        entries.Add(new PlateauContextInventoryEntry(entryId, displayContextId, displayLayer, displayPartition, status, elementIds)
        {
            Identity = identity, Representation = kind, LinkStatus = linkStatus, Lod = lod, ProtectionReasons = reasons.ToArray(),
            ManagedLinkHostIneligible = kind == "linked-rvt" && sorted.Any(m => m.ManagedLinkHostIneligible),
        });
    }

    private static string ComputeEntryId(
        string documentId,
        long revision,
        string contextId,
        string layer,
        string partition,
        string status,
        IReadOnlyList<PlateauContextInventoryElementFacts> sortedMembers)
    {
        StringBuilder canonical = new();
        AppendField(canonical, "doc", documentId);
        AppendField(canonical, "rev", revision.ToString(CultureInfo.InvariantCulture));
        AppendField(canonical, "ctx", contextId);
        AppendField(canonical, "layer", layer);
        AppendField(canonical, "part", partition);
        AppendField(canonical, "status", status);
        AppendField(canonical, "count", sortedMembers.Count.ToString(CultureInfo.InvariantCulture));
        foreach (PlateauContextInventoryElementFacts member in sortedMembers)
        {
            AppendField(canonical, "m", member.UniqueId + ":" + member.ElementId.ToString(CultureInfo.InvariantCulture));
        }

        return EntryIdPrefix + PlateauContextOwnership.Sha256Hex(canonical.ToString());
    }

    private static void AppendField(StringBuilder builder, string label, string value)
    {
        builder.Append(label)
            .Append(':')
            .Append(value.Length.ToString(CultureInfo.InvariantCulture))
            .Append(':')
            .Append(value)
            .Append('\n');
    }

    private static int CompareEntries(PlateauContextInventoryEntry left, PlateauContextInventoryEntry right)
    {
        int cmp = CompareDisplayText(left.ContextId, right.ContextId);
        if (cmp != 0) return cmp;
        cmp = CompareDisplayText(left.Layer, right.Layer);
        if (cmp != 0) return cmp;
        cmp = CompareDisplayText(left.Partition, right.Partition);
        if (cmp != 0) return cmp;
        cmp = StatusRank(left.Status).CompareTo(StatusRank(right.Status));
        if (cmp != 0) return cmp;
        return string.CompareOrdinal(left.EntryId, right.EntryId);
    }

    private static int CompareDisplayText(string left, string right)
    {
        bool leftEmpty = string.IsNullOrEmpty(left);
        bool rightEmpty = string.IsNullOrEmpty(right);
        if (leftEmpty != rightEmpty)
        {
            return leftEmpty ? 1 : -1;
        }

        return string.CompareOrdinal(left, right);
    }

    private static int StatusRank(string status) => status switch
    {
        StatusOriginal => 0,
        StatusAmbiguous => 1,
        StatusCopy => 2,
        StatusUnreadable => 3,
        _ => 4,
    };

    private static DisplayIdentity ReadUnreadableDisplayIdentity(string? stampKey)
    {
        if (string.IsNullOrWhiteSpace(stampKey) || stampKey!.Length > MaxStampKeyLength)
        {
            return new DisplayIdentity(string.Empty, string.Empty, string.Empty);
        }

        try
        {
            using JsonTextReader reader = new(new StringReader(stampKey))
            {
                DateParseHandling = DateParseHandling.None,
                FloatParseHandling = FloatParseHandling.Decimal,
                MaxDepth = 4,
            };
            JToken token = JToken.ReadFrom(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            if (token is not JObject obj || reader.Read())
            {
                return new DisplayIdentity(string.Empty, string.Empty, string.Empty);
            }

            string contextId = SanitizeDisplayToken(ReadStringProperty(obj, "contextId"));
            string layer = SanitizeDisplayToken(ReadStringProperty(obj, "layer"));
            string partition = SanitizePartition(ReadStringProperty(obj, "partition"));
            return new DisplayIdentity(contextId, layer, partition);
        }
        catch (JsonException)
        {
            return new DisplayIdentity(string.Empty, string.Empty, string.Empty);
        }
    }

    private static string? ReadStringProperty(JObject obj, string name)
    {
        JProperty? property = obj.Property(name, StringComparison.Ordinal);
        return property?.Value.Type == JTokenType.String ? property.Value.Value<string>() : null;
    }

    internal static string SanitizePartition(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string trimmed = value!.Trim();
        // Cell partitions use slashes. Only accept the grid writer's exact format
        // with a numeric secondary or tertiary mesh, never an arbitrary path.
        if (trimmed.Length <= MaxDisplayFieldLength
            && PlateauClayGrid.TryParsePartition(trimmed, out string mesh, out _)
            && (mesh.Length == 6 || mesh.Length == 8)
            && mesh.All(c => c >= '0' && c <= '9'))
        {
            return trimmed;
        }

        int viewIndex = trimmed.IndexOf(ViewPartitionMarker, StringComparison.Ordinal);
        if (viewIndex > 0)
        {
            string prefix = trimmed.Substring(0, viewIndex);
            string viewToken = trimmed.Substring(viewIndex + ViewPartitionMarker.Length);
            string safePrefix = SanitizeDisplayToken(prefix);
            if (!string.IsNullOrEmpty(safePrefix)
                && !string.IsNullOrWhiteSpace(viewToken)
                && viewToken.Length <= MaxDisplayFieldLength
                && !HasControlCharacters(viewToken)
                && viewToken.IndexOf('/') < 0
                && viewToken.IndexOf('\\') < 0)
            {
                string hashedView = PlateauContextOwnership.Sha256Hex(viewToken).Substring(0, 8);
                return safePrefix + ViewPartitionMarker + hashedView;
            }
        }

        return SanitizeDisplayToken(trimmed);
    }

    internal static string SanitizeDisplayToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string trimmed = value!.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxDisplayFieldLength)
        {
            return string.Empty;
        }

        if (HasControlCharacters(trimmed))
        {
            return string.Empty;
        }

        if (trimmed.IndexOf('/') >= 0 || trimmed.IndexOf('\\') >= 0 || trimmed.IndexOf("..", StringComparison.Ordinal) >= 0)
        {
            return string.Empty;
        }

        if (trimmed.Length >= 2 && IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return string.Empty;
        }

        foreach (string scheme in DisallowedSchemes)
        {
            if (trimmed.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }
        }

        if (FileExtensionPattern.IsMatch(trimmed) || GuidPattern.IsMatch(trimmed))
        {
            return string.Empty;
        }

        return trimmed;
    }

    private static bool HasControlCharacters(string value)
    {
        foreach (char c in value)
        {
            if (char.IsControl(c))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAsciiLetter(char c) => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');

    private readonly struct DisplayIdentity : IEquatable<DisplayIdentity>
    {
        public DisplayIdentity(string contextId, string layer, string partition)
        {
            ContextId = contextId;
            Layer = layer;
            Partition = partition;
        }

        public string ContextId { get; }

        public string Layer { get; }

        public string Partition { get; }

        public bool Equals(DisplayIdentity other)
            => string.Equals(ContextId, other.ContextId, StringComparison.Ordinal)
                && string.Equals(Layer, other.Layer, StringComparison.Ordinal)
                && string.Equals(Partition, other.Partition, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is DisplayIdentity other && Equals(other);

        public override int GetHashCode()
            => StringComparer.Ordinal.GetHashCode(ContextId + "\n" + Layer + "\n" + Partition);
    }
}

/// <summary>
/// Read-only Revit adapter for gathering PLATEAU context element facts via existing storage adapters
/// and applying explicit selection on the Revit API thread without transactions, geometry reads, or disk I/O.
/// </summary>
public static class RevitPlateauContextInventoryAdapter
{
    private static readonly Guid OwnershipSchemaGuid = new(RevitStorageContract.ElementOwnershipSchemaGuid);

    public static IReadOnlyList<PlateauContextInventoryElementFacts> ReadFacts(
        Document document,
        int maxElements = PlateauContextInventoryReader.DefaultMaxElements)
    {
        if (document is null) throw new ArgumentNullException(nameof(document));
        if (maxElements < 1) throw new ArgumentOutOfRangeException(nameof(maxElements), maxElements, "Element limit must be positive.");

        List<PlateauContextInventoryElementFacts> facts = new();
        HashSet<long> currentContextIds = new();
        int scannedCount = 0;
        bool managedLinksEligible;
        try { PlateauLinkedDxfImporter.ResolveDirectory(document); managedLinksEligible = true; }
        catch (PlateauLinkedDxfRefusedException) { managedLinksEligible = false; }

        void CountScan()
        {
            scannedCount++;
            if (scannedCount > maxElements)
            {
                throw new PlateauContextInventoryBoundExceededException("PLATEAU context inventory exceeded the maximum element scan limit.");
            }
        }

        // 1. Stamped PLATEAU context elements: QuickFilter by the existing Kanizu ownership schema.
        Schema? ownershipSchema = Schema.Lookup(OwnershipSchemaGuid);
        if (ownershipSchema is not null)
        {
            foreach (Element element in new FilteredElementCollector(document)
                .WhereElementIsNotElementType()
                .WherePasses(new ExtensibleStorageFilter(ownershipSchema.GUID)))
            {
                CountScan();
                if (!KanizuElementOwnershipStorage.TryRead(element, out string? owner, out string? key)
                    || !string.Equals(owner, PlateauContextOwnership.OwnerApplicationId, StringComparison.Ordinal))
                {
                    continue;
                }

                long id = element.Id.Value;
                if (currentContextIds.Add(id))
                {
                    CADLinkType? type = element is ImportInstance { IsLinked: true }
                        ? document.GetElement(element.GetTypeId()) as CADLinkType : null;
                    var fact = new PlateauContextInventoryElementFacts(id, element.UniqueId, owner, key)
                    {
                        Kind = element switch
                        {
                            DirectShape => "embedded",
                            Toposolid => "ground",
                            ImportInstance when type is not null => "linked-dxf",
                            _ => "unknown",
                        },
                        Pinned = element.Pinned,
                        InGroup = element.GroupId != ElementId.InvalidElementId,
                        CadTypeId = type?.Id.Value,
                        LinkStatus = type is null ? null : PlateauLinkedDxfImporter.RevitLinkedDxfHost.LinkStatus(type) switch
                        {
                            LinkedFileStatus.Loaded => "loaded",
                            LinkedFileStatus.Unloaded => "unloaded",
                            LinkedFileStatus.NotFound => "not-found",
                            _ => "unknown",
                        },
                    };
                    if (element is RevitLinkInstance rvt)
                    {
                        try
                        {
                            if (document.GetElement(rvt.GetTypeId()) is RevitLinkType link && !link.IsNestedLink && link.GetChildIds().Count == 0)
                            {
                                fact.RvtTypeId = link.Id.Value;
                                fact.Kind = "linked-rvt";
                                fact.ManagedLinkHostIneligible = !managedLinksEligible;
                                fact.LinkStatus = RevitLinkOperations.LinkStatus(link);
                            }
                        }
                        catch (Autodesk.Revit.Exceptions.ApplicationException) { fact.Kind = "unknown"; }
                    }
                    facts.Add(fact);
                }
            }
        }

        // 2. Identifiable legacy PLATEAU DirectShapes (no current context stamp).
        foreach (DirectShape directShape in new FilteredElementCollector(document).OfClass(typeof(DirectShape)).Cast<DirectShape>())
        {
            CountScan();
            long id = directShape.Id.Value;
            if (currentContextIds.Contains(id))
            {
                continue;
            }

            string? appId = directShape.ApplicationId;
            if (!PlateauContextImporter.IsOwnedApplicationId(appId) && !PlateauTilesImporter.IsOwnedApplicationId(appId))
            {
                continue;
            }

            KanizuElementOwnershipStorage.TryRead(directShape, out string? owner, out string? key);
            if (PlateauContextLegacyClassifier.IsLegacyDirectShape(appId, owner, key))
            {
                facts.Add(new PlateauContextInventoryElementFacts(id, directShape.UniqueId, owner, key, isLegacyPlateauElement: true));
            }
        }

        // 3. Identifiable legacy PLATEAU ground surfaces (TopographySurface and unstamped Toposolid).
        foreach (Element surface in new FilteredElementCollector(document).OfClass(typeof(TopographySurface)))
        {
            CountScan();
            long id = surface.Id.Value;
            if (currentContextIds.Contains(id))
            {
                continue;
            }

            string? comments = ReadComments(surface);
            if (!PlateauTopographyImporter.IsOwnedGroundMarker(comments))
            {
                continue;
            }

            bool hasStamp = KanizuElementOwnershipStorage.TryRead(surface, out _, out _);
            if (PlateauContextLegacyClassifier.IsLegacyGround(comments, hasStamp))
            {
                facts.Add(new PlateauContextInventoryElementFacts(id, surface.UniqueId, null, null, isLegacyPlateauElement: true));
            }
        }

        foreach (Element toposolid in new FilteredElementCollector(document).OfClass(typeof(Toposolid)))
        {
            CountScan();
            long id = toposolid.Id.Value;
            if (currentContextIds.Contains(id))
            {
                continue;
            }

            string? comments = ReadComments(toposolid);
            if (!PlateauTopographyImporter.IsOwnedGroundMarker(comments))
            {
                continue;
            }

            bool hasStamp = KanizuElementOwnershipStorage.TryRead(toposolid, out _, out _);
            if (PlateauContextLegacyClassifier.IsLegacyGround(comments, hasStamp))
            {
                facts.Add(new PlateauContextInventoryElementFacts(id, toposolid.UniqueId, null, null, isLegacyPlateauElement: true));
            }
        }

        // Count all instances, including unstamped copies, in the existing legacy scan.
        var seenTypes = new HashSet<long>();
        var sharedTypes = new HashSet<long>();
        foreach (ImportInstance instance in new FilteredElementCollector(document).OfClass(typeof(ImportInstance)).Cast<ImportInstance>())
        {
            CountScan();
            long id = instance.Id.Value;
            long typeId = instance.GetTypeId().Value;
            if (!seenTypes.Add(typeId)) sharedTypes.Add(typeId);
            if (currentContextIds.Contains(id) || instance.IsLinked)
            {
                continue;
            }

            string? displayName = instance.Category?.Name ?? instance.Name;
            if (!PlateauLinkedDxfImporter.IsLegacyBasemapName(displayName))
            {
                continue;
            }

            bool hasStamp = KanizuElementOwnershipStorage.TryRead(instance, out _, out _);
            if (PlateauContextLegacyClassifier.IsLegacyEmbeddedDxf(instance.IsLinked, displayName, hasStamp))
            {
                facts.Add(new PlateauContextInventoryElementFacts(id, instance.UniqueId, null, null, isLegacyPlateauElement: true));
            }
        }

        var sharedRvtTypes = new HashSet<long>();
        if (facts.Any(f => f.RvtTypeId.HasValue))
        {
            seenTypes.Clear();
            foreach (Element instance in new FilteredElementCollector(document).OfClass(typeof(RevitLinkInstance)))
            {
                CountScan();
                long typeId = instance.GetTypeId().Value;
                if (!seenTypes.Add(typeId)) sharedRvtTypes.Add(typeId);
            }
        }
        foreach (var fact in facts)
        {
            fact.SharedLink = (fact.CadTypeId is long c && sharedTypes.Contains(c))
                || (fact.RvtTypeId is long r && sharedRvtTypes.Contains(r));
        }
        return facts;
    }

    /// <summary>
    /// Replaces Revit's current selection with the resolved live elements without modifying visibility,
    /// opening views, or starting a transaction. Returns how many requested elements are now selected.
    /// </summary>
    public static int SelectElements(UIDocument uiDocument, IReadOnlyList<long> elementIds)
    {
        if (uiDocument is null) throw new ArgumentNullException(nameof(uiDocument));
        if (elementIds is null) throw new ArgumentNullException(nameof(elementIds));

        Document document = uiDocument.Document;
        List<ElementId> liveIds = new();
        HashSet<long> targetIds = new();
        foreach (long rawId in elementIds)
        {
            if (!targetIds.Add(rawId))
            {
                continue;
            }

            ElementId elementId = new(rawId);
            if (document.GetElement(elementId) is not null)
            {
                liveIds.Add(elementId);
            }
        }

        if (liveIds.Count == 0 || liveIds.Count != targetIds.Count)
        {
            return 0;
        }

        uiDocument.Selection.SetElementIds(liveIds);
        ICollection<ElementId>? selected = uiDocument.Selection.GetElementIds();
        return selected is not null && targetIds.SetEquals(selected.Select(id => id.Value))
            ? targetIds.Count
            : 0;
    }

    private static string? ReadComments(Element element)
        => element.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString();
}
