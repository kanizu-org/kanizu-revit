using System;
using System.Diagnostics;
using Autodesk.Revit.DB.ExtensibleStorage;
using Newtonsoft.Json;
using RevitGeoSuite.Core.ProjectMetadata;
using RevitGeoSuite.Core.Storage;
using RevitGeoSuite.Core.Versioning;
using RevitGeoSuite.RevitInterop;

namespace RevitGeoSuite.RevitInterop.Storage;

public sealed class GeoProjectInfoStorage : IGeoProjectInfoStore
{
    private static readonly Guid SchemaGuid = new(RevitStorageContract.GeoProjectInfoSchemaGuid);
    private const string SchemaVersionFieldName = RevitStorageContract.SchemaVersionFieldName;
    private const string PayloadTypeFieldName = RevitStorageContract.PayloadTypeFieldName;
    private const string PayloadJsonFieldName = RevitStorageContract.PayloadJsonFieldName;

    public void Save(IDocumentHandle document, GeoProjectInfo info)
    {
        Save(document, info, carryForwardIdentity: true);
    }

    public void Save(IDocumentHandle document, GeoProjectInfo info, bool carryForwardIdentity)
    {
        if (info is null)
        {
            throw new ArgumentNullException(nameof(info));
        }

        RevitDocumentHandle handle = RequireRevitDocumentHandle(document);
        RevitExtensibleStorageGuard.EnsureWriteAllowed(handle.Document);
        // Re-georeferencing builds a fresh GeoProjectInfo and relies on carryForwardIdentity=true;
        // explicit clear operations (such as ForgetStationFolder) pass carryForwardIdentity=false
        // so cleared fields are persisted rather than restored from storage (P1-1).
        info.PrepareIdentityForSave(() => Load(document), carryForwardIdentity);

        Schema schema = GetOrCreateSchema();
        info.SchemaVersion = SchemaVersion.Current;

        StorageEnvelope<string> envelope = new StorageEnvelope<string>
        {
            SchemaVersion = SchemaVersion.Current,
            PayloadType = RevitStorageContract.GeoProjectInfoPayloadType,
            Payload = JsonConvert.SerializeObject(info)
        };

        Entity entity = new Entity(schema);
        entity.Set(schema.GetField(SchemaVersionFieldName), envelope.SchemaVersion);
        entity.Set(schema.GetField(PayloadTypeFieldName), envelope.PayloadType);
        entity.Set(schema.GetField(PayloadJsonFieldName), envelope.Payload ?? string.Empty);
        handle.Document.ProjectInformation.SetEntity(entity);
    }

    /// <summary>
    /// Gives the stored record a <see cref="GeoProjectInfo.ModelId"/> when it has none and returns the id.
    /// Changes nothing else in the stored payload. Needs an open transaction.
    /// </summary>
    public string EnsureModelIdInPayload(IDocumentHandle document)
    {
        string modelId = string.Empty;
        PatchPayload(document, payload => GeoProjectInfoPayload.EnsureModelId(payload, Guid.NewGuid, out modelId));
        return modelId;
    }

    /// <summary>
    /// Writes <paramref name="verification"/> into the stored record. Every other value in the payload,
    /// including values this version does not know, stays as stored. Needs an open transaction.
    /// </summary>
    public void SaveHeightDatumVerification(IDocumentHandle document, HeightDatumVerification verification)
    {
        if (verification is null)
        {
            throw new ArgumentNullException(nameof(verification));
        }

        PatchPayload(document, payload => GeoProjectInfoPayload.WithHeightDatumVerification(payload, verification));
    }

    private void PatchPayload(IDocumentHandle document, Func<string, string> patch)
    {
        RevitDocumentHandle handle = RequireRevitDocumentHandle(document);
        RevitExtensibleStorageGuard.EnsureWriteAllowed(handle.Document);
        if (!handle.Document.IsModifiable)
        {
            throw new InvalidOperationException("Changing stored geo project info requires an active Revit transaction.");
        }

        Schema? schema = Schema.Lookup(SchemaGuid);
        Entity? entity = schema is null || handle.Document.ProjectInformation is null
            ? null
            : handle.Document.ProjectInformation.GetEntity(schema);
        if (schema is null || entity is null || !entity.IsValid())
        {
            throw new InvalidOperationException("The model has no stored georeference.");
        }

        string payload = patch(entity.Get<string>(schema.GetField(PayloadJsonFieldName)));
        Entity updated = new Entity(schema);
        updated.Set(schema.GetField(SchemaVersionFieldName), entity.Get<int>(schema.GetField(SchemaVersionFieldName)));
        updated.Set(schema.GetField(PayloadTypeFieldName), entity.Get<string>(schema.GetField(PayloadTypeFieldName)));
        updated.Set(schema.GetField(PayloadJsonFieldName), payload);
        handle.Document.ProjectInformation!.SetEntity(updated);
    }

    public GeoProjectInfo? Load(IDocumentHandle document)
    {
        RevitDocumentHandle handle = RequireRevitDocumentHandle(document);
        if (handle.Document.IsFamilyDocument || handle.Document.ProjectInformation is null)
        {
            return null;
        }

        Schema? schema = Schema.Lookup(SchemaGuid);
        if (schema is null)
        {
            return null;
        }

        Entity entity = handle.Document.ProjectInformation.GetEntity(schema);
        if (!entity.IsValid())
        {
            return null;
        }

        string payload = entity.Get<string>(schema.GetField(PayloadJsonFieldName));
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        try
        {
            GeoProjectInfo? info = JsonConvert.DeserializeObject<GeoProjectInfo>(payload);
            return info is null ? null : MigrationRunner.Migrate(info);
        }
        catch (JsonException ex)
        {
            Trace.WriteLine($"Ignoring corrupt geo project info payload because it could not be deserialized: {ex}");
            return null;
        }
    }

    public bool HasData(IDocumentHandle document)
    {
        RevitDocumentHandle handle = RequireRevitDocumentHandle(document);
        if (handle.Document.IsFamilyDocument || handle.Document.ProjectInformation is null)
        {
            return false;
        }

        Schema? schema = Schema.Lookup(SchemaGuid);
        if (schema is null)
        {
            return false;
        }

        Entity entity = handle.Document.ProjectInformation.GetEntity(schema);
        if (!entity.IsValid())
        {
            return false;
        }

        string payload = entity.Get<string>(schema.GetField(PayloadJsonFieldName));
        return !string.IsNullOrWhiteSpace(payload);
    }

    public void Clear(IDocumentHandle document)
    {
        RevitDocumentHandle handle = RequireRevitDocumentHandle(document);
        RevitExtensibleStorageGuard.EnsureWriteAllowed(handle.Document);
        if (handle.Document.IsFamilyDocument || handle.Document.ProjectInformation is null)
        {
            return;
        }

        if (!handle.Document.IsModifiable)
        {
            throw new InvalidOperationException("Clearing stored geo project info requires an active Revit transaction.");
        }

        Schema? schema = Schema.Lookup(SchemaGuid);
        if (schema is null)
        {
            return;
        }

        Entity entity = handle.Document.ProjectInformation.GetEntity(schema);
        if (!entity.IsValid())
        {
            return;
        }

        handle.Document.ProjectInformation.DeleteEntity(schema);
    }

    private static RevitDocumentHandle RequireRevitDocumentHandle(IDocumentHandle document)
    {
        return document as RevitDocumentHandle
            ?? throw new InvalidOperationException("Revit document storage requires a RevitDocumentHandle.");
    }

    private static Schema GetOrCreateSchema()
    {
        Schema? schema = Schema.Lookup(SchemaGuid);
        if (schema is not null)
        {
            return schema;
        }

        SchemaBuilder builder = new SchemaBuilder(SchemaGuid);
        builder.SetSchemaName(RevitStorageSchemaNames.GeoProjectInfo);
        builder.SetReadAccessLevel(AccessLevel.Public);
        builder.SetWriteAccessLevel(AccessLevel.Public);
        builder.AddSimpleField(SchemaVersionFieldName, typeof(int));
        builder.AddSimpleField(PayloadTypeFieldName, typeof(string));
        builder.AddSimpleField(PayloadJsonFieldName, typeof(string));
        return builder.Finish();
    }
}
