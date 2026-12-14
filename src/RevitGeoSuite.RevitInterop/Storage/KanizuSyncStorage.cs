using System;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using Newtonsoft.Json;
using RevitGeoSuite.Core.Storage;
using RevitGeoSuite.Core.Workflow;

namespace RevitGeoSuite.RevitInterop.Storage;

/// <summary>
/// Model-owned ExtensibleStorage repository (<c>kanizu-sync</c>) storing
/// <c>(stationUuid, modelId, sync.key)</c> -&gt; Revit <c>UniqueId</c> bindings (including composite
/// child labels under assembly keys) and recorded canonical facet hashes on
/// <see cref="Document.ProjectInformation"/>. Writes occur inside Revit transactions so they roll back
/// atomically with the outer bootstrap <see cref="TransactionGroup"/> and write zero sidecar files
/// inside the replaceable bootstrap bundle directory.
/// </summary>
public sealed class KanizuSyncStorage
{
    private static readonly Guid SchemaGuid = new(RevitStorageContract.KanizuSyncSchemaGuid);
    private const int CurrentSchemaVersion = KanizuSyncBindingStorePayload.CurrentSchemaVersion;

    /// <summary>
    /// Loads the stored <see cref="KanizuSyncBindingStorePayload"/> from <paramref name="document"/>,
    /// returning an empty payload when the document has not yet stored any v2 bindings.
    /// Fails closed (throws) if existing stored JSON is corrupt so a save can never silently erase prior bindings.
    /// </summary>
    public KanizuSyncBindingStorePayload Load(IDocumentHandle document)
    {
        RevitDocumentHandle handle = RequireRevitDocumentHandle(document);
        return LoadFromDocument(handle.Document);
    }

    /// <summary>Loads the stored v2 sync bindings directly from a Revit <see cref="Document"/>.</summary>
    public KanizuSyncBindingStorePayload LoadFromDocument(Document doc)
    {
        if (doc is null)
        {
            throw new ArgumentNullException(nameof(doc));
        }

        if (doc.IsFamilyDocument || doc.ProjectInformation is null)
        {
            return new KanizuSyncBindingStorePayload();
        }

        Schema? schema = Schema.Lookup(SchemaGuid);
        if (schema is null)
        {
            return new KanizuSyncBindingStorePayload();
        }

        Entity entity = doc.ProjectInformation.GetEntity(schema);
        if (entity is null || !entity.IsValid())
        {
            return new KanizuSyncBindingStorePayload();
        }

        int storedVersion = entity.Get<int>(schema.GetField(RevitStorageContract.SchemaVersionFieldName));
        if (storedVersion != CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"Stored kanizu-sync ExtensibleStorage schema version {storedVersion} is not supported (expected {CurrentSchemaVersion}).");
        }

        string? json = entity.Get<string>(schema.GetField(RevitStorageContract.PayloadJsonFieldName));
        return DeserializeStrict(json);
    }

    /// <summary>
    /// Saves <paramref name="payload"/> into model-owned <c>kanizu-sync</c> ExtensibleStorage and
    /// verifies read-back immediately. Must run inside an active Revit transaction.
    /// </summary>
    public void Save(IDocumentHandle document, KanizuSyncBindingStorePayload payload)
    {
        RevitDocumentHandle handle = RequireRevitDocumentHandle(document);
        SaveToDocument(handle.Document, payload);
    }

    /// <summary>Saves <paramref name="payload"/> directly to <paramref name="doc"/> inside an active transaction.</summary>
    public void SaveToDocument(Document doc, KanizuSyncBindingStorePayload payload)
    {
        if (doc is null)
        {
            throw new ArgumentNullException(nameof(doc));
        }

        if (payload is null)
        {
            throw new ArgumentNullException(nameof(payload));
        }

        RevitExtensibleStorageGuard.EnsureWriteAllowed(doc);
        if (doc.IsFamilyDocument || doc.ProjectInformation is null)
        {
            throw new InvalidOperationException("kanizu-sync storage requires a project document with ProjectInformation.");
        }

        if (!doc.IsModifiable)
        {
            throw new InvalidOperationException("Saving kanizu-sync bindings requires an active Revit transaction.");
        }

        Schema schema = GetOrCreateSchema();
        payload.SchemaVersion = CurrentSchemaVersion;
        string serialized = SerializePayload(payload);

        Entity entity = new(schema);
        entity.Set(schema.GetField(RevitStorageContract.SchemaVersionFieldName), CurrentSchemaVersion);
        entity.Set(schema.GetField(RevitStorageContract.PayloadJsonFieldName), serialized);
        doc.ProjectInformation.SetEntity(entity);

        // Read-back verification before transaction commit.
        KanizuSyncBindingStorePayload verified = LoadFromDocument(doc);
        if (verified.Bindings.Count != payload.Bindings.Count || verified.Streams.Count != payload.Streams.Count)
        {
            throw new InvalidOperationException(
                $"kanizu-sync ExtensibleStorage read-back verification failed: wrote {payload.Bindings.Count} binding(s) / {payload.Streams.Count} stream(s), read back {verified.Bindings.Count} / {verified.Streams.Count}.");
        }
    }

    public static string SerializePayload(KanizuSyncBindingStorePayload payload)
    {
        if (payload is null)
        {
            throw new ArgumentNullException(nameof(payload));
        }

        return JsonConvert.SerializeObject(payload, Formatting.None);
    }

    public static KanizuSyncBindingStorePayload DeserializeStrict(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new KanizuSyncBindingStorePayload();
        }

        try
        {
            KanizuSyncBindingStorePayload? parsed = JsonConvert.DeserializeObject<KanizuSyncBindingStorePayload>(json!);
            if (parsed is null)
            {
                throw new InvalidOperationException("Stored kanizu-sync ExtensibleStorage payload deserialized to null.");
            }

            if (parsed.SchemaVersion != CurrentSchemaVersion)
            {
                throw new InvalidOperationException(
                    $"Stored kanizu-sync payload schemaVersion {parsed.SchemaVersion} is not supported (expected {CurrentSchemaVersion}).");
            }

            parsed.Bindings ??= new System.Collections.Generic.List<KanizuSyncBindingEntry>();
            parsed.Streams ??= new System.Collections.Generic.List<KanizuSyncStreamState>();
            return parsed;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Stored kanizu-sync ExtensibleStorage payload is corrupt and cannot be deserialized: {ex.Message}",
                ex);
        }
    }

    private static RevitDocumentHandle RequireRevitDocumentHandle(IDocumentHandle document)
    {
        return document as RevitDocumentHandle
            ?? throw new InvalidOperationException("kanizu-sync storage requires a RevitDocumentHandle.");
    }

    private static Schema GetOrCreateSchema()
    {
        Schema? schema = Schema.Lookup(SchemaGuid);
        if (schema is not null)
        {
            return schema;
        }

        SchemaBuilder builder = new(SchemaGuid);
        builder.SetSchemaName(RevitStorageContract.KanizuSyncSchemaName);
        builder.SetReadAccessLevel(AccessLevel.Public);
        builder.SetWriteAccessLevel(AccessLevel.Public);
        builder.AddSimpleField(RevitStorageContract.SchemaVersionFieldName, typeof(int));
        builder.AddSimpleField(RevitStorageContract.PayloadJsonFieldName, typeof(string));
        return builder.Finish();
    }
}
