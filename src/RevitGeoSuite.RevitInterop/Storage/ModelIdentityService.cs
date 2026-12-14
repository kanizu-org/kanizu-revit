using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using RevitGeoSuite.Core.ProjectMetadata;

namespace RevitGeoSuite.RevitInterop.Storage;

/// <summary>
/// Reads the model's stable <see cref="GeoProjectInfo.ModelId"/>, writing a new one into the
/// model the first time it is needed. Must run in a Revit API context with no open transaction.
/// </summary>
/// <remarks>
/// In a workshared model, two users who export before either syncs can each mint an id. After
/// they sync one id wins, so the first packages from the other user carry an id that later
/// disappears. Consumers should treat an unknown id as "maybe this model" and confirm by name.
/// </remarks>
public sealed class ModelIdentityService
{
    private readonly GeoProjectInfoStorage storage;

    public ModelIdentityService(GeoProjectInfoStorage? storage = null)
    {
        this.storage = storage ?? new GeoProjectInfoStorage();
    }

    /// <summary>
    /// The model id, or null when the model has no georeference yet or cannot be written to
    /// (read-only, or the transaction failed). A warning says why in that case.
    /// </summary>
    public string? GetOrCreate(Document document, ICollection<string> warnings)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        var handle = new RevitDocumentHandle(document);
        GeoProjectInfo? info = storage.Load(handle);
        if (info is null)
        {
            warnings?.Add("The model has no georeference yet, so it has no model id. Georeference it to give it one.");
            return null;
        }

        if (!info.EnsureModelId())
        {
            return info.ModelId;
        }

        if (document.IsReadOnly || document.IsModifiable)
        {
            warnings?.Add("The model id could not be saved because the model is read-only or busy; this package carries none.");
            return null;
        }

        using Transaction transaction = new Transaction(document, "Save Model Id");
        try
        {
            transaction.Start();
            storage.Save(handle, info);
            if (transaction.Commit() != TransactionStatus.Committed)
            {
                warnings?.Add("Revit did not commit the model id; this package carries none.");
                return null;
            }
        }
        catch (Exception ex)
        {
            // A workshared model whose Project Information is borrowed by another user lands here.
            // The id is optional for the package, so the export goes on without it.
            if (transaction.GetStatus() == TransactionStatus.Started)
            {
                transaction.RollBack();
            }

            warnings?.Add($"The model id could not be saved ({ex.Message}); this package carries none.");
            return null;
        }

        return info.ModelId;
    }

    /// <summary>
    /// Records <paramref name="stationFolder"/> as the model's station folder
    /// (<see cref="GeoProjectInfo.GisStationFolder"/>), so later exports find its
    /// <c>gis-model.json</c>. Returns false, with a warning, when it could not be saved.
    /// </summary>
    public bool RecordStationFolder(Document document, string stationFolder, ICollection<string> warnings)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        if (string.IsNullOrWhiteSpace(stationFolder))
        {
            return false;
        }

        return SaveStationFolder(document, stationFolder.Trim(), warnings);
    }

    /// <summary>
    /// Clears the model's station folder, for a first send that failed: the model had none before it.
    /// True when the model now records none. Returns false, with a warning, when it could not be saved.
    /// </summary>
    public bool ForgetStationFolder(Document document, ICollection<string> warnings)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        return SaveStationFolder(document, null, warnings);
    }

    private bool SaveStationFolder(Document document, string? folder, ICollection<string> warnings)
    {
        var handle = new RevitDocumentHandle(document);
        GeoProjectInfo? info = storage.Load(handle);
        if (info is null)
        {
            // A model with no GeoSuite record records no folder either.
            return folder is null;
        }

        if (folder is null ? string.IsNullOrWhiteSpace(info.GisStationFolder) : string.Equals(info.GisStationFolder, folder, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (document.IsReadOnly || document.IsModifiable)
        {
            warnings?.Add("The station folder could not be saved in the model because it is read-only or busy.");
            return false;
        }

        info.GisStationFolder = folder;
        using Transaction transaction = new Transaction(document, "Save Station Folder");
        try
        {
            transaction.Start();
            // P1-1: info was just loaded from storage; pass carryForwardIdentity=false when clearing
            // GisStationFolder so GeoProjectInfoStorage.Save does not immediately restore the old folder.
            storage.Save(handle, info, carryForwardIdentity: folder is not null);
            if (transaction.Commit() == TransactionStatus.Committed)
            {
                return true;
            }

            warnings?.Add("Revit did not commit the station folder.");
            return false;
        }
        catch (Exception ex)
        {
            if (transaction.GetStatus() == TransactionStatus.Started)
            {
                transaction.RollBack();
            }

            warnings?.Add($"The station folder could not be saved in the model ({ex.Message}).");
            return false;
        }
    }
}
