using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitGeoSuite.Core.Storage;

/// <summary>
/// Child element binding under a composite parent key (e.g. stair <c>assembly</c> flight runs and landings
/// keyed by sticky child label).
/// </summary>
public sealed class KanizuSyncChildBinding
{
    [JsonProperty("label")]
    public string Label { get; set; } = string.Empty;

    [JsonProperty("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonProperty("revitUniqueId")]
    public string RevitUniqueId { get; set; } = string.Empty;
}

/// <summary>
/// Model-owned binding record mapping <c>(stationUuid, modelId, sync.key)</c> to Revit element
/// <c>UniqueId</c>(s), optional composite child bindings, and last-applied canonical facet hashes.
/// </summary>
public sealed class KanizuSyncBindingEntry
{
    [JsonProperty("stationUuid")]
    public string StationUuid { get; set; } = string.Empty;

    [JsonProperty("modelId")]
    public string ModelId { get; set; } = string.Empty;

    [JsonProperty("syncKey")]
    public string SyncKey { get; set; } = string.Empty;

    [JsonProperty("schema")]
    public string Schema { get; set; } = string.Empty;

    [JsonProperty("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonProperty("diagnosticId")]
    public string DiagnosticId { get; set; } = string.Empty;

    [JsonProperty("revitUniqueId")]
    public string RevitUniqueId { get; set; } = string.Empty;

    /// <summary>
    /// <c>Level.UniqueId</c> the element was placed on. Facet hashes exclude the level label, so planning
    /// compares this identity to detect a level-only move.
    /// </summary>
    [JsonProperty("levelUniqueId")]
    public string LevelUniqueId { get; set; } = string.Empty;

    /// <summary>Resolved upper <c>Level.UniqueId</c> for escalators and assemblies, or empty when none was resolved.</summary>
    [JsonProperty("upperLevelUniqueId")]
    public string UpperLevelUniqueId { get; set; } = string.Empty;

    /// <summary>
    /// Placement frame (CRS and adopted anchor) the element was built in. Facet hashes hold projected
    /// coordinates only, so planning compares this to detect a reanchor. Empty on bindings written before
    /// frames were recorded, and omitted from storage while empty so those payloads stay unchanged.
    /// </summary>
    [JsonProperty("frameRevision", DefaultValueHandling = DefaultValueHandling.Ignore)]
    [DefaultValue("")]
    public string FrameRevision { get; set; } = string.Empty;

    [JsonProperty("additionalUniqueIds")]
    public List<string> AdditionalUniqueIds { get; set; } = new();

    [JsonProperty("children")]
    public Dictionary<string, KanizuSyncChildBinding> Children { get; set; } = new(StringComparer.Ordinal);

    [JsonProperty("facetHashes")]
    public Dictionary<string, string> FacetHashes { get; set; } = new(StringComparer.Ordinal);

    [JsonProperty("appliedElementHashes")]
    public Dictionary<string, string> AppliedElementHashes { get; set; } = new(StringComparer.Ordinal);

    public bool ShouldSerializeAppliedElementHashes() => AppliedElementHashes is { Count: > 0 };

    [JsonProperty("buildMode")]
    public string BuildMode { get; set; } = string.Empty;

    [JsonProperty("lastSeq")]
    public ulong LastSeq { get; set; }

    public IReadOnlyList<string> GetAllRevitUniqueIds()
    {
        List<string> uids = new();
        if (!string.IsNullOrWhiteSpace(RevitUniqueId))
        {
            uids.Add(RevitUniqueId.Trim());
        }

        if (AdditionalUniqueIds is not null)
        {
            for (int i = 0; i < AdditionalUniqueIds.Count; i++)
            {
                string uid = (AdditionalUniqueIds[i] ?? string.Empty).Trim();
                if (uid.Length > 0 && !uids.Contains(uid, StringComparer.Ordinal))
                {
                    uids.Add(uid);
                }
            }
        }

        return uids;
    }

    /// <summary>
    /// Every Revit <c>UniqueId</c> this binding owns: the primary element, additional elements, and every
    /// composite child (stair runs, landings, railings). Repeat planning verifies all of them.
    /// </summary>
    public IReadOnlyList<string> GetAllBoundUniqueIds()
    {
        List<string> uids = new(GetAllRevitUniqueIds());
        if (Children is not null)
        {
            foreach (KeyValuePair<string, KanizuSyncChildBinding> child in Children.OrderBy(c => c.Key, StringComparer.Ordinal))
            {
                string uid = (child.Value?.RevitUniqueId ?? string.Empty).Trim();
                if (uid.Length > 0 && !uids.Contains(uid, StringComparer.Ordinal))
                {
                    uids.Add(uid);
                }
            }
        }

        return uids;
    }

    public bool FacetHashesMatch(IReadOnlyDictionary<string, string> incomingHashes)
    {
        if (incomingHashes is null || FacetHashes is null || FacetHashes.Count != incomingHashes.Count)
        {
            return false;
        }

        foreach (KeyValuePair<string, string> kvp in incomingHashes)
        {
            if (!FacetHashes.TryGetValue(kvp.Key, out string? existingHash)
                || !string.Equals(existingHash, kvp.Value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>Last-applied handover metadata for one <c>(stationUuid, modelId, schema)</c> stream.</summary>
public sealed class KanizuSyncStreamState
{
    [JsonProperty("stationUuid")]
    public string StationUuid { get; set; } = string.Empty;

    [JsonProperty("modelId")]
    public string ModelId { get; set; } = string.Empty;

    [JsonProperty("schema")]
    public string Schema { get; set; } = string.Empty;

    [JsonProperty("lastHandoverId")]
    public string LastHandoverId { get; set; } = string.Empty;

    [JsonProperty("lastSeq")]
    public ulong LastSeq { get; set; }

    [JsonProperty("lastSyncedAtUtc")]
    public string LastSyncedAtUtc { get; set; } = string.Empty;
}

/// <summary>
/// Root payload stored in model-owned ExtensibleStorage (<c>kanizu-sync</c> schema on
/// <c>ProjectInformation</c>). Keeps all v2 sync bindings inside the Revit model with zero sidecars in
/// the replaceable bootstrap bundle directory.
/// </summary>
public sealed class KanizuSyncBindingStorePayload
{
    public const int CurrentSchemaVersion = 1;

    [JsonProperty("schemaVersion")]
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    [JsonProperty("streams")]
    public List<KanizuSyncStreamState> Streams { get; set; } = new();

    [JsonProperty("bindings")]
    public List<KanizuSyncBindingEntry> Bindings { get; set; } = new();

    public static string NormalizeScopeToken(string? value) => (value ?? string.Empty).Trim();

    public KanizuSyncBindingEntry? FindBinding(string? stationUuid, string? modelId, string syncKey)
    {
        if (string.IsNullOrWhiteSpace(syncKey))
        {
            return null;
        }

        string normStation = NormalizeScopeToken(stationUuid);
        string normModel = NormalizeScopeToken(modelId);
        string normKey = syncKey.Trim();

        for (int i = 0; i < Bindings.Count; i++)
        {
            KanizuSyncBindingEntry entry = Bindings[i];
            if (string.Equals(NormalizeScopeToken(entry.StationUuid), normStation, StringComparison.OrdinalIgnoreCase)
                && string.Equals(NormalizeScopeToken(entry.ModelId), normModel, StringComparison.OrdinalIgnoreCase)
                && string.Equals((entry.SyncKey ?? string.Empty).Trim(), normKey, StringComparison.Ordinal))
            {
                return entry;
            }
        }

        return null;
    }

    public IReadOnlyList<KanizuSyncBindingEntry> GetBindingsForScope(
        string? stationUuid,
        string? modelId,
        string? schema = null)
    {
        string normStation = NormalizeScopeToken(stationUuid);
        string normModel = NormalizeScopeToken(modelId);
        string? normSchema = string.IsNullOrWhiteSpace(schema) ? null : schema!.Trim();

        List<KanizuSyncBindingEntry> result = new();
        for (int i = 0; i < Bindings.Count; i++)
        {
            KanizuSyncBindingEntry entry = Bindings[i];
            if (string.Equals(NormalizeScopeToken(entry.StationUuid), normStation, StringComparison.OrdinalIgnoreCase)
                && string.Equals(NormalizeScopeToken(entry.ModelId), normModel, StringComparison.OrdinalIgnoreCase)
                && (normSchema is null || string.Equals((entry.Schema ?? string.Empty).Trim(), normSchema, StringComparison.Ordinal)))
            {
                result.Add(entry);
            }
        }

        return result;
    }

    public void UpsertBinding(KanizuSyncBindingEntry entry)
    {
        if (entry is null)
        {
            throw new ArgumentNullException(nameof(entry));
        }

        string normStation = NormalizeScopeToken(entry.StationUuid);
        string normModel = NormalizeScopeToken(entry.ModelId);
        string normKey = (entry.SyncKey ?? string.Empty).Trim();
        entry.StationUuid = normStation;
        entry.ModelId = normModel;
        entry.SyncKey = normKey;

        for (int i = 0; i < Bindings.Count; i++)
        {
            KanizuSyncBindingEntry existing = Bindings[i];
            if (string.Equals(NormalizeScopeToken(existing.StationUuid), normStation, StringComparison.OrdinalIgnoreCase)
                && string.Equals(NormalizeScopeToken(existing.ModelId), normModel, StringComparison.OrdinalIgnoreCase)
                && string.Equals((existing.SyncKey ?? string.Empty).Trim(), normKey, StringComparison.Ordinal))
            {
                Bindings[i] = entry;
                return;
            }
        }

        Bindings.Add(entry);
    }

    public bool RemoveBinding(string? stationUuid, string? modelId, string syncKey) =>
        Bindings.RemoveAll(b => string.Equals(NormalizeScopeToken(b.StationUuid), NormalizeScopeToken(stationUuid), StringComparison.OrdinalIgnoreCase)
            && string.Equals(NormalizeScopeToken(b.ModelId), NormalizeScopeToken(modelId), StringComparison.OrdinalIgnoreCase)
            && NormalizeScopeToken(b.SyncKey) == NormalizeScopeToken(syncKey)) > 0;

    public KanizuSyncStreamState? FindUniqueStreamState(string? stationUuid, string? modelId, string schema, out bool isAmbiguous)
    {
        var matches = Streams.Where(s => string.Equals(NormalizeScopeToken(s.StationUuid), NormalizeScopeToken(stationUuid), StringComparison.OrdinalIgnoreCase)
            && string.Equals(NormalizeScopeToken(s.ModelId), NormalizeScopeToken(modelId), StringComparison.OrdinalIgnoreCase)
            && NormalizeScopeToken(s.Schema) == NormalizeScopeToken(schema)).ToList();
        isAmbiguous = matches.Count > 1;
        return matches.Count == 1 ? matches[0] : null;
    }

    public void UpsertStreamState(KanizuSyncStreamState stream)
    {
        if (stream is null)
        {
            throw new ArgumentNullException(nameof(stream));
        }

        string normStation = NormalizeScopeToken(stream.StationUuid);
        string normModel = NormalizeScopeToken(stream.ModelId);
        string normSchema = (stream.Schema ?? string.Empty).Trim();
        stream.StationUuid = normStation;
        stream.ModelId = normModel;
        stream.Schema = normSchema;

        for (int i = 0; i < Streams.Count; i++)
        {
            KanizuSyncStreamState existing = Streams[i];
            if (string.Equals(NormalizeScopeToken(existing.StationUuid), normStation, StringComparison.OrdinalIgnoreCase)
                && string.Equals(NormalizeScopeToken(existing.ModelId), normModel, StringComparison.OrdinalIgnoreCase)
                && string.Equals((existing.Schema ?? string.Empty).Trim(), normSchema, StringComparison.Ordinal))
            {
                if (existing.LastSeq > stream.LastSeq)
                {
                    stream.LastSeq = existing.LastSeq;
                    stream.LastHandoverId = existing.LastHandoverId;
                }

                Streams[i] = stream;
                return;
            }
        }

        Streams.Add(stream);
    }

    /// <summary>
    /// Serializer settings for every kanizu-sync read. <see cref="DateParseHandling.None"/> keeps ISO-looking
    /// strings (diagnostic ids, timestamps) verbatim instead of round-tripping them through <see cref="DateTime"/>.
    /// </summary>
    public static readonly JsonSerializerSettings StorageSerializerSettings = new()
    {
        DateParseHandling = DateParseHandling.None,
        FloatParseHandling = FloatParseHandling.Double,
    };

    public static string Serialize(KanizuSyncBindingStorePayload payload)
    {
        if (payload is null)
        {
            throw new ArgumentNullException(nameof(payload));
        }

        return JsonConvert.SerializeObject(payload, Formatting.None, StorageSerializerSettings);
    }

    public static KanizuSyncBindingStorePayload? Deserialize(string json) =>
        JsonConvert.DeserializeObject<KanizuSyncBindingStorePayload>(json, StorageSerializerSettings);

    public KanizuSyncBindingStorePayload Clone() =>
        Deserialize(Serialize(this)) ?? new KanizuSyncBindingStorePayload();

    /// <summary>
    /// Order-independent canonical JSON of the full payload: every stream and binding with every key,
    /// <c>UniqueId</c>, level identity, child label map, and facet hash. Two payloads hold the same
    /// content exactly when their canonical forms are equal.
    /// </summary>
    public string ToCanonicalJson()
    {
        JObject root = JObject.FromObject(this, JsonSerializer.Create(StorageSerializerSettings));
        if (root["bindings"] is JArray bindings)
        {
            root["bindings"] = new JArray(bindings
                .OrderBy(b => (string?)b["stationUuid"], StringComparer.Ordinal)
                .ThenBy(b => (string?)b["modelId"], StringComparer.Ordinal)
                .ThenBy(b => (string?)b["syncKey"], StringComparer.Ordinal));
        }

        if (root["streams"] is JArray streams)
        {
            root["streams"] = new JArray(streams
                .OrderBy(st => (string?)st["stationUuid"], StringComparer.Ordinal)
                .ThenBy(st => (string?)st["modelId"], StringComparer.Ordinal)
                .ThenBy(st => (string?)st["schema"], StringComparer.Ordinal));
        }

        return SortProperties(root).ToString(Formatting.None);
    }

    /// <summary>
    /// Compares full stored content with <paramref name="expected"/> and describes the first difference.
    /// Storage read-back and final-state verification use this instead of comparing counts.
    /// </summary>
    public bool ContentEquals(KanizuSyncBindingStorePayload expected, out string difference)
    {
        if (expected is null)
        {
            throw new ArgumentNullException(nameof(expected));
        }

        string actualJson = ToCanonicalJson();
        string expectedJson = expected.ToCanonicalJson();
        if (string.Equals(actualJson, expectedJson, StringComparison.Ordinal))
        {
            difference = string.Empty;
            return true;
        }

        int at = 0;
        int max = Math.Min(actualJson.Length, expectedJson.Length);
        while (at < max && actualJson[at] == expectedJson[at])
        {
            at++;
        }

        int from = Math.Max(0, at - 60);
        difference =
            $"first difference at offset {at}: expected '...{Excerpt(expectedJson, from)}...', read back '...{Excerpt(actualJson, from)}...'";
        return false;
    }

    private static string Excerpt(string text, int from) =>
        from >= text.Length ? string.Empty : text.Substring(from, Math.Min(120, text.Length - from));

    private static JToken SortProperties(JToken token)
    {
        switch (token)
        {
            case JObject obj:
                JObject sorted = new();
                foreach (JProperty prop in obj.Properties().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    sorted[prop.Name] = SortProperties(prop.Value);
                }

                return sorted;
            case JArray arr:
                return new JArray(arr.Select(SortProperties));
            default:
                return token.DeepClone();
        }
    }
}
