using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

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

    [JsonProperty("additionalUniqueIds")]
    public List<string> AdditionalUniqueIds { get; set; } = new();

    [JsonProperty("children")]
    public Dictionary<string, KanizuSyncChildBinding> Children { get; set; } = new(StringComparer.Ordinal);

    [JsonProperty("facetHashes")]
    public Dictionary<string, string> FacetHashes { get; set; } = new(StringComparer.Ordinal);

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
                Streams[i] = stream;
                return;
            }
        }

        Streams.Add(stream);
    }

    public KanizuSyncBindingStorePayload Clone()
    {
        string json = JsonConvert.SerializeObject(this);
        return JsonConvert.DeserializeObject<KanizuSyncBindingStorePayload>(json)
            ?? new KanizuSyncBindingStorePayload();
    }
}
