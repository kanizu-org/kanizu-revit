using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitGeoSuite.PlateauImport;

/// <summary>The logical unit a PLATEAU context element belongs to. Elements are grouped by all three parts.</summary>
internal readonly struct PlateauContextIdentity : IEquatable<PlateauContextIdentity>
{
    public PlateauContextIdentity(string contextId, string layer, string partition)
    {
        ContextId = contextId;
        Layer = layer;
        Partition = partition;
    }

    /// <summary>The current single ground surface.</summary>
    public static PlateauContextIdentity Terrain => new("terrain", "ground", "project");

    public string ContextId { get; }

    public string Layer { get; }

    public string Partition { get; }

    public bool Equals(PlateauContextIdentity other)
        => string.Equals(ContextId, other.ContextId, StringComparison.Ordinal)
            && string.Equals(Layer, other.Layer, StringComparison.Ordinal)
            && string.Equals(Partition, other.Partition, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is PlateauContextIdentity other && Equals(other);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(ContextId + "\n" + Layer + "\n" + Partition);

    public override string ToString() => ContextId + "/" + Layer + "/" + Partition;
}

/// <summary>
/// A PLATEAU context stamp has six required properties and an optional canonical LOD.
/// </summary>
internal sealed class PlateauContextLinkKey
{
    public const int CurrentVersion = 1;

    private static readonly string[] RequiredProperties = { "version", "uniqueId", "contextId", "layer", "partition", "revision" };
    private const string LodProperty = "lod";

    public PlateauContextLinkKey(string uniqueId, PlateauContextIdentity identity, string revision, string? lod = null)
    {
        if (!IsToken(uniqueId)) throw new ArgumentException("A Revit UniqueId is required.", nameof(uniqueId));
        if (!IsToken(identity.ContextId) || !IsToken(identity.Partition)) throw new ArgumentException("A context id and partition are required.", nameof(identity));
        if (!PlateauContextOwnership.IsKnownLayer(identity.Layer)) throw new ArgumentException($"Unknown PLATEAU context layer '{identity.Layer}'.", nameof(identity));
        if (!PlateauContextOwnership.IsRevision(revision)) throw new ArgumentException("The revision must be a lower-case SHA-256.", nameof(revision));
        if (lod is not null && !PlateauContextOwnership.IsKnownLod(lod)) throw new ArgumentException("Unknown PLATEAU LOD.", nameof(lod));
        UniqueId = uniqueId;
        Identity = identity;
        Revision = revision;
        Lod = lod;
    }

    public string UniqueId { get; }

    public PlateauContextIdentity Identity { get; }

    public string Revision { get; }

    public string? Lod { get; }

    /// <summary>Canonical JSON: fixed property order, no whitespace.</summary>
    public string ToJson()
    {
        StringBuilder builder = new StringBuilder();
        using (StringWriter text = new StringWriter(builder, CultureInfo.InvariantCulture))
        using (JsonTextWriter writer = new JsonTextWriter(text) { Formatting = Formatting.None })
        {
            writer.WriteStartObject();
            writer.WritePropertyName("version");
            writer.WriteValue(CurrentVersion);
            writer.WritePropertyName("uniqueId");
            writer.WriteValue(UniqueId);
            writer.WritePropertyName("contextId");
            writer.WriteValue(Identity.ContextId);
            writer.WritePropertyName("layer");
            writer.WriteValue(Identity.Layer);
            writer.WritePropertyName("partition");
            writer.WriteValue(Identity.Partition);
            writer.WritePropertyName("revision");
            writer.WriteValue(Revision);
            if (Lod is not null)
            {
                writer.WritePropertyName(LodProperty);
                writer.WriteValue(Lod);
            }
            writer.WriteEndObject();
        }

        return builder.ToString();
    }

    /// <summary>
    /// Longer keys are never written and never read. Refresh and the ownership inventory classify them alike,
    /// as unreadable, so a key the inventory can't show is never one a refresh may replace or delete.
    /// </summary>
    public const int MaxJsonLength = 4_096;

    /// <summary>
    /// Strict parse: exact names, version 1, non-blank trimmed strings, known layer, optional
    /// allowlisted LOD and lower-case SHA-256 revision. Anything else is invalid.
    /// </summary>
    public static bool TryParse(string? json, out PlateauContextLinkKey? key)
    {
        key = null;
        if (string.IsNullOrWhiteSpace(json) || json!.Length > MaxJsonLength)
        {
            return false;
        }

        JObject obj;
        try
        {
            using JsonTextReader reader = new JsonTextReader(new StringReader(json!)) { DateParseHandling = DateParseHandling.None, FloatParseHandling = FloatParseHandling.Decimal };
            JToken token = JToken.ReadFrom(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            if (token is not JObject parsed || reader.Read())
            {
                return false;
            }

            obj = parsed;
        }
        catch (JsonException)
        {
            return false;
        }

        JProperty? lodProperty = obj.Property(LodProperty, StringComparison.Ordinal);
        string? lod = StringOf(lodProperty?.Value);
        if (obj.Count != (lodProperty is null ? RequiredProperties.Length : RequiredProperties.Length + 1)
            || RequiredProperties.Any(name => obj.Property(name, StringComparison.Ordinal) is null)
            || (lodProperty is not null && !PlateauContextOwnership.IsKnownLod(lod)))
        {
            return false;
        }

        if (obj["version"] is not JValue { Type: JTokenType.Integer } versionValue
            || !IsCurrentVersion(versionValue.Value))
        {
            return false;
        }

        string? uniqueId = StringOf(obj["uniqueId"]);
        string? contextId = StringOf(obj["contextId"]);
        string? layer = StringOf(obj["layer"]);
        string? partition = StringOf(obj["partition"]);
        string? revision = StringOf(obj["revision"]);
        if (!IsToken(uniqueId) || !IsToken(contextId) || !IsToken(partition)
            || !PlateauContextOwnership.IsKnownLayer(layer) || !PlateauContextOwnership.IsRevision(revision))
        {
            return false;
        }

        key = new PlateauContextLinkKey(uniqueId!, new PlateauContextIdentity(contextId!, layer!, partition!), revision!, lod);
        return true;
    }

    // Newtonsoft can materialize oversized integers as BigInteger. Never narrow them.
    private static bool IsCurrentVersion(object? value) => value switch
    {
        long l => l == CurrentVersion,
        int i => i == CurrentVersion,
        short s => s == CurrentVersion,
        sbyte sb => sb == CurrentVersion,
        byte b => b == CurrentVersion,
        ushort us => us == CurrentVersion,
        uint ui => ui == CurrentVersion,
        ulong ul => ul == CurrentVersion,
        _ => false,
    };

    private static string? StringOf(JToken? token) => token?.Type == JTokenType.String ? token.Value<string>() : null;

    private static bool IsToken(string? value)
        => !string.IsNullOrWhiteSpace(value) && string.Equals(value, value!.Trim(), StringComparison.Ordinal);
}

/// <summary>What a stamp says about one element.</summary>
internal enum PlateauContextClaimKind
{
    /// <summary>No stamp, or a stamp from another owner. Not ours to touch.</summary>
    Unowned,

    /// <summary>Our stamp, and it names this element's own UniqueId.</summary>
    Original,

    /// <summary>Our stamp, but it names another element: a copy, or a member of a copied group.</summary>
    Copy,

    /// <summary>Our owner id with a missing, malformed or unsupported key.</summary>
    Unreadable
}

internal readonly struct PlateauContextClaim
{
    public PlateauContextClaim(PlateauContextClaimKind kind, PlateauContextLinkKey? key)
    {
        Kind = kind;
        Key = key;
    }

    public PlateauContextClaimKind Kind { get; }

    public PlateauContextLinkKey? Key { get; }
}

/// <summary>Everything the refresh decision needs to know about one existing element. Gathered read-only.</summary>
internal sealed class PlateauContextElementFacts
{
    public PlateauContextElementFacts(
        long elementId,
        string uniqueId,
        string? stampOwner,
        string? stampKey,
        IReadOnlyList<string>? protections = null)
    {
        ElementId = elementId;
        UniqueId = uniqueId ?? string.Empty;
        StampOwner = stampOwner;
        StampKey = stampKey;
        Protections = protections ?? Array.Empty<string>();
    }

    public long ElementId { get; }

    public string UniqueId { get; }

    public string? StampOwner { get; }

    public string? StampKey { get; }

    /// <summary>
    /// Reasons the element must not be retired automatically, in plain words: pinned, in a group, hosts
    /// other elements, and so on. Empty when nothing protects it.
    /// </summary>
    public IReadOnlyList<string> Protections { get; }
}

internal enum PlateauContextRefreshAction
{
    /// <summary>No owned element exists for the identity: create one.</summary>
    Create,

    /// <summary>The owned element is unedited and already matches the revision: keep it as is.</summary>
    Reuse,

    /// <summary>Stage a new element, verify it, then retire the owned one.</summary>
    Replace,

    /// <summary>Change nothing and tell the user why.</summary>
    Refuse
}

internal sealed class PlateauContextRefreshDecision
{
    private PlateauContextRefreshDecision(PlateauContextRefreshAction action, long? existingElementId, string? refusal, IReadOnlyList<string> notices)
    {
        Action = action;
        ExistingElementId = existingElementId;
        Refusal = refusal;
        Notices = notices;
    }

    public PlateauContextRefreshAction Action { get; }

    /// <summary>The owned element to reuse or retire.</summary>
    public long? ExistingElementId { get; }

    /// <summary>Why nothing may change; set only for <see cref="PlateauContextRefreshAction.Refuse"/>.</summary>
    public string? Refusal { get; }

    /// <summary>Elements kept on purpose that the user should know about.</summary>
    public IReadOnlyList<string> Notices { get; }

    internal static PlateauContextRefreshDecision Of(PlateauContextRefreshAction action, long? existing, IReadOnlyList<string> notices)
        => new(action, existing, null, notices);

    internal static PlateauContextRefreshDecision Refused(string reason, long? existing, IReadOnlyList<string> notices)
        => new(PlateauContextRefreshAction.Refuse, existing, reason, notices);
}

/// <summary>
/// Ownership policy for PLATEAU context elements (terrain, linked DXF placements, batched 3D shapes).
/// Elements carry the existing <c>KanizuElementOwnershipStorage</c> stamp with owner
/// <see cref="OwnerApplicationId"/> and a <see cref="PlateauContextLinkKey"/>. Only an element whose
/// stamp names its own UniqueId can be reused or retired, and only when nothing else protects it.
/// Everything here is pure; Revit adapters gather the facts and carry out the decision.
/// </summary>
internal static class PlateauContextOwnership
{
    public const string OwnerApplicationId = "KanizuRevit.PlateauContext.v1";

    private static readonly HashSet<string> KnownLayers = new(StringComparer.Ordinal)
    {
        "ground", "dxf", "rvt",
        "building", "bridge", "road", "sidewalk", "vegetation", "relief", "landUse",
        "railway", "waterBody", "square", "cityFurniture"
    };

    private static readonly HashSet<string> KnownLods = new(StringComparer.Ordinal) { "LOD0", "LOD1", "LOD2", "LOD3", "LOD4" };

    public static bool IsKnownLod(string? lod) => lod is not null && KnownLods.Contains(lod);

    public static bool IsKnownLayer(string? layer) => layer is not null && KnownLayers.Contains(layer);

    public static bool IsRevision(string? value)
        => value is not null && value.Length == 64 && value.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));

    /// <summary>
    /// Lower-case SHA-256 over the processing version, the canonical plan-and-geometry text and, when
    /// known, the source year and LOD. Callers keep paths, station data and titles out of the text.
    /// </summary>
    public static string ComputeRevision(string processingVersion, string canonicalPlanAndGeometry, int? sourceYear = null, string? lod = null)
    {
        if (string.IsNullOrWhiteSpace(processingVersion)) throw new ArgumentException("A processing version is required.", nameof(processingVersion));
        if (canonicalPlanAndGeometry is null) throw new ArgumentNullException(nameof(canonicalPlanAndGeometry));

        StringBuilder text = new StringBuilder();
        text.Append("processing=").Append(processingVersion).Append('\n');
        if (sourceYear.HasValue) text.Append("year=").Append(sourceYear.Value.ToString(CultureInfo.InvariantCulture)).Append('\n');
        if (!string.IsNullOrWhiteSpace(lod)) text.Append("lod=").Append(lod!.Trim()).Append('\n');
        text.Append(canonicalPlanAndGeometry);
        return Sha256Hex(text.ToString());
    }

    public static string Sha256Hex(string text)
    {
        using SHA256 sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
        StringBuilder hex = new StringBuilder(hash.Length * 2);
        foreach (byte b in hash)
        {
            hex.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        }

        return hex.ToString();
    }

    public static PlateauContextClaim Classify(string? stampOwner, string? stampKey, string elementUniqueId)
    {
        if (!string.Equals(stampOwner, OwnerApplicationId, StringComparison.Ordinal))
        {
            return new PlateauContextClaim(PlateauContextClaimKind.Unowned, null);
        }

        if (!PlateauContextLinkKey.TryParse(stampKey, out PlateauContextLinkKey? key) || string.IsNullOrEmpty(elementUniqueId))
        {
            return new PlateauContextClaim(PlateauContextClaimKind.Unreadable, null);
        }

        return string.Equals(key!.UniqueId, elementUniqueId, StringComparison.Ordinal)
            ? new PlateauContextClaim(PlateauContextClaimKind.Original, key)
            : new PlateauContextClaim(PlateauContextClaimKind.Copy, key);
    }

    /// <summary>
    /// Decides how one identity is refreshed.
    /// <paramref name="isUnedited"/> is asked only about the single owned original, and must answer false
    /// whenever it cannot prove that the element still is exactly what the import created.
    /// </summary>
    public static PlateauContextRefreshDecision Decide(
        PlateauContextIdentity identity,
        string newRevision,
        IEnumerable<PlateauContextElementFacts> existing,
        Func<PlateauContextElementFacts, PlateauContextLinkKey, bool> isUnedited)
    {
        if (!IsRevision(newRevision)) throw new ArgumentException("The revision must be a lower-case SHA-256.", nameof(newRevision));
        if (existing is null) throw new ArgumentNullException(nameof(existing));
        if (isUnedited is null) throw new ArgumentNullException(nameof(isUnedited));

        List<string> notices = new List<string>();
        List<(PlateauContextElementFacts Facts, PlateauContextLinkKey Key)> originals = new();
        List<long> copies = new List<long>();
        List<long> unreadable = new List<long>();
        foreach (PlateauContextElementFacts facts in existing)
        {
            PlateauContextClaim claim = Classify(facts.StampOwner, facts.StampKey, facts.UniqueId);
            switch (claim.Kind)
            {
                case PlateauContextClaimKind.Original when claim.Key!.Identity.Equals(identity):
                    originals.Add((facts, claim.Key));
                    break;
                case PlateauContextClaimKind.Copy when claim.Key!.Identity.Equals(identity):
                    copies.Add(facts.ElementId);
                    break;
                case PlateauContextClaimKind.Unreadable:
                    unreadable.Add(facts.ElementId);
                    break;
            }
        }

        if (copies.Count > 0)
        {
            notices.Add(string.Format(
                CultureInfo.InvariantCulture,
                "Kept {0} copied PLATEAU element(s) ({1}); a copy is never refreshed or removed automatically.",
                copies.Count,
                FormatIds(copies)));
        }

        if (unreadable.Count > 0)
        {
            notices.Add(string.Format(
                CultureInfo.InvariantCulture,
                "Kept {0} element(s) ({1}) whose PLATEAU ownership stamp is unreadable or from an unsupported version.",
                unreadable.Count,
                FormatIds(unreadable)));
        }

        if (originals.Count == 0)
        {
            return PlateauContextRefreshDecision.Of(PlateauContextRefreshAction.Create, null, notices);
        }

        if (originals.Count > 1)
        {
            return PlateauContextRefreshDecision.Refused(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Elements {0} all claim to be the imported {1}, so none of them can be refreshed automatically. Delete the ones you don't need and import again.",
                    FormatIds(originals.Select(o => o.Facts.ElementId)),
                    identity),
                null,
                notices);
        }

        (PlateauContextElementFacts current, PlateauContextLinkKey currentKey) = originals[0];
        bool unedited = isUnedited(current, currentKey);
        bool sameRevision = string.Equals(currentKey.Revision, newRevision, StringComparison.Ordinal);
        if (unedited && sameRevision)
        {
            return PlateauContextRefreshDecision.Of(PlateauContextRefreshAction.Reuse, current.ElementId, notices);
        }

        List<string> reasons = new List<string>(current.Protections);
        if (!unedited)
        {
            reasons.Insert(0, "it was changed after the import, or the change can't be ruled out");
        }

        if (reasons.Count > 0)
        {
            return PlateauContextRefreshDecision.Refused(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "The imported {0} (element {1}) was kept unchanged because {2}. Delete it or undo those changes, then import again.",
                    identity,
                    current.ElementId.ToString(CultureInfo.InvariantCulture),
                    string.Join("; ", reasons)),
                current.ElementId,
                notices);
        }

        return PlateauContextRefreshDecision.Of(PlateauContextRefreshAction.Replace, current.ElementId, notices);
    }

    /// <summary>The element <see cref="Decide"/> would refresh for <paramref name="identity"/>: the only owned original, else null.</summary>
    public static long? SingleOriginal(PlateauContextIdentity identity, IEnumerable<PlateauContextElementFacts> existing)
    {
        List<long> originals = existing
            .Where(facts =>
            {
                PlateauContextClaim claim = Classify(facts.StampOwner, facts.StampKey, facts.UniqueId);
                return claim.Kind == PlateauContextClaimKind.Original && claim.Key!.Identity.Equals(identity);
            })
            .Select(facts => facts.ElementId)
            .ToList();
        return originals.Count == 1 ? originals[0] : null;
    }

    /// <summary>Deleted ids Revit removed beyond <paramref name="allowed"/>. Non-empty means roll back.</summary>
    public static IReadOnlyList<long> UnexpectedDeletions(IEnumerable<long> allowed, IEnumerable<long> deleted)
    {
        HashSet<long> permitted = new HashSet<long>(allowed);
        return deleted.Where(id => !permitted.Contains(id)).Distinct().OrderBy(id => id).ToList();
    }

    internal static string FormatIds(IEnumerable<long> ids)
    {
        List<long> list = ids.OrderBy(id => id).ToList();
        string shown = string.Join(", ", list.Take(5).Select(id => id.ToString(CultureInfo.InvariantCulture)));
        return list.Count > 5 ? shown + ", …" : shown;
    }
}
