using System;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using RevitGeoSuite.Core.Storage;

namespace RevitGeoSuite.RevitInterop.Storage;

/// <summary>
/// Stamps an element created by a Kanizu import with its owner application and exact link key, and reads the
/// stamp back. The stamp is the ownership evidence that lets later imports reuse or delete the element (F12);
/// unlike shared parameters, it works on every element class, including floor openings.
/// </summary>
public static class KanizuElementOwnershipStorage
{
    private static readonly Guid SchemaGuid = new(RevitStorageContract.ElementOwnershipSchemaGuid);

    /// <summary>Writes the stamp. Must run inside an open transaction. Throws if the stamp cannot be written.</summary>
    public static void Stamp(Element element, string ownerApplicationId, string linkKey)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        if (string.IsNullOrWhiteSpace(ownerApplicationId) || string.IsNullOrWhiteSpace(linkKey))
        {
            throw new ArgumentException("Owner application id and link key are required for a Kanizu ownership stamp.");
        }

        RevitExtensibleStorageGuard.EnsureWriteAllowed(element.Document);
        Schema schema = GetOrCreateSchema();
        Entity entity = new(schema);
        entity.Set(schema.GetField(RevitStorageContract.SchemaVersionFieldName), 1);
        entity.Set(schema.GetField(RevitStorageContract.OwnerApplicationIdFieldName), ownerApplicationId.Trim());
        entity.Set(schema.GetField(RevitStorageContract.OwnerLinkKeyFieldName), linkKey.Trim());
        element.SetEntity(entity);

        if (!TryRead(element, out string? readOwner, out string? readKey)
            || !string.Equals(readOwner, ownerApplicationId.Trim(), StringComparison.Ordinal)
            || !string.Equals(readKey, linkKey.Trim(), StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Kanizu ownership stamp for '{linkKey}' could not be read back from element {element.Id}.");
        }
    }

    /// <summary>Reads the stamp. Returns false when the element carries none.</summary>
    public static bool TryRead(Element element, out string? ownerApplicationId, out string? linkKey)
    {
        ownerApplicationId = null;
        linkKey = null;
        Schema? schema = Schema.Lookup(SchemaGuid);
        if (element is null || schema is null)
        {
            return false;
        }

        Entity entity = element.GetEntity(schema);
        if (entity is null || !entity.IsValid())
        {
            return false;
        }

        ownerApplicationId = entity.Get<string>(schema.GetField(RevitStorageContract.OwnerApplicationIdFieldName));
        linkKey = entity.Get<string>(schema.GetField(RevitStorageContract.OwnerLinkKeyFieldName));
        return !string.IsNullOrWhiteSpace(ownerApplicationId) || !string.IsNullOrWhiteSpace(linkKey);
    }

    private static Schema GetOrCreateSchema()
    {
        Schema? schema = Schema.Lookup(SchemaGuid);
        if (schema is not null)
        {
            return schema;
        }

        SchemaBuilder builder = new(SchemaGuid);
        builder.SetSchemaName(RevitStorageContract.ElementOwnershipSchemaName);
        builder.SetReadAccessLevel(AccessLevel.Public);
        builder.SetWriteAccessLevel(AccessLevel.Public);
        builder.AddSimpleField(RevitStorageContract.SchemaVersionFieldName, typeof(int));
        builder.AddSimpleField(RevitStorageContract.OwnerApplicationIdFieldName, typeof(string));
        builder.AddSimpleField(RevitStorageContract.OwnerLinkKeyFieldName, typeof(string));
        return builder.Finish();
    }
}
