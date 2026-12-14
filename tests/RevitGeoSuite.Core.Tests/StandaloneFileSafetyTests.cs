using System;
using Newtonsoft.Json;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.ProjectMetadata;
using Xunit;

namespace RevitGeoSuite.Core.Tests;

public sealed class StandaloneFileSafetyTests
{
    // -------------------------------------------------------------------------
    // P1-1: ForgetStationFolder persists cleared GisStationFolder across save/load
    // -------------------------------------------------------------------------

    [Fact]
    public void P1_1_PrepareIdentityForSave_WithCarryForwardFalse_PersistsClearedStationFolderAcrossSaveLoad()
    {
        // Simulate stored GeoProjectInfo in document Extensible Storage.
        GeoProjectInfo stored = new()
        {
            ModelId = "model-guid-123",
            GisStationFolder = @"C:\Stations\SyntheticStation",
            FederationMode = "hub",
            StationUuid = "84ec2d28-ada9-4dd7-b9f8-51c39c21d9f4",
            StationId = "synthetic",
            StationName = "Synthetic Station",
            ProjectCrs = new CrsReference { EpsgCode = 6677, NameSnapshot = "JGD2011 / CS IX" },
        };
        string persistedJson = JsonConvert.SerializeObject(stored);

        GeoProjectInfo? Load() => JsonConvert.DeserializeObject<GeoProjectInfo>(persistedJson);

        // Simulate ForgetStationFolder: load stored info, set GisStationFolder = null, save with carryForwardIdentity: false.
        GeoProjectInfo toSave = Load()!;
        toSave.GisStationFolder = null;
        toSave.PrepareIdentityForSave(Load, carryForwardIdentity: false);
        persistedJson = JsonConvert.SerializeObject(toSave);

        GeoProjectInfo reloaded = Load()!;
        Assert.Null(reloaded.GisStationFolder);
        Assert.Equal("model-guid-123", reloaded.ModelId);
        Assert.Equal("hub", reloaded.FederationMode);
        Assert.Equal("synthetic", reloaded.StationId);
    }

    [Fact]
    public void P1_1_PrepareIdentityForSave_WithCarryForwardTrue_StillPreservesIdentityDuringReGeoreference()
    {
        GeoProjectInfo stored = new()
        {
            ModelId = "model-guid-123",
            GisStationFolder = @"C:\Stations\SyntheticStation",
            FederationMode = "spoke",
            FederationHubModelId = "hub-guid-999",
        };

        GeoProjectInfo freshAfterReGeoref = new()
        {
            ProjectCrs = new CrsReference { EpsgCode = 6677, NameSnapshot = "JGD2011 / CS IX" },
        };
        freshAfterReGeoref.PrepareIdentityForSave(() => stored, carryForwardIdentity: true);

        Assert.Equal("model-guid-123", freshAfterReGeoref.ModelId);
        Assert.Equal(@"C:\Stations\SyntheticStation", freshAfterReGeoref.GisStationFolder);
        Assert.Equal("spoke", freshAfterReGeoref.FederationMode);
        Assert.Equal("hub-guid-999", freshAfterReGeoref.FederationHubModelId);
    }

    [Fact]
    public void P1_1_CarryForwardIdentity_WithCarryForwardStationFolderFalse_KeepsClearedStationFolderNull()
    {
        GeoProjectInfo previous = new()
        {
            ModelId = "model-guid-123",
            GisStationFolder = @"C:\Stations\OldStation",
            FederationMode = "hub",
        };
        GeoProjectInfo updated = new() { GisStationFolder = null };

        updated.CarryForwardIdentity(previous, carryForwardStationFolder: false);

        Assert.Null(updated.GisStationFolder);
        Assert.Equal("model-guid-123", updated.ModelId);
        Assert.Equal("hub", updated.FederationMode);
    }

    // -------------------------------------------------------------------------
    // P1-2: Georeference revert verifies target ProjectLocation.UniqueId & refuses wrong active site
    // -------------------------------------------------------------------------

    [Fact]
    public void P1_2_GeoreferenceUndoSnapshot_RoundTripsProjectLocationIdentity()
    {
        GeoreferenceUndoSnapshot snapshot = new()
        {
            CapturedAtUtc = new DateTime(2026, 12, 14, 8, 0, 0, DateTimeKind.Utc),
            ProjectLocationUniqueId = "loc-uid-internal",
            ProjectLocationName = "Internal",
            SiteLocationUniqueId = "site-uid-1",
            EastWestFeet = 100.5,
            NorthSouthFeet = -250.25,
            ElevationFeet = 12.0,
            AngleRadians = 0.05,
        };

        string json = JsonConvert.SerializeObject(snapshot);
        GeoreferenceUndoSnapshot restored = JsonConvert.DeserializeObject<GeoreferenceUndoSnapshot>(json)!;

        Assert.True(restored.HasProjectLocationIdentity());
        Assert.Equal("loc-uid-internal", restored.ProjectLocationUniqueId);
        Assert.Equal("Internal", restored.ProjectLocationName);
        Assert.Equal("site-uid-1", restored.SiteLocationUniqueId);
    }

    [Fact]
    public void P1_2_ValidateTargetProjectLocation_RefusesDifferentActiveSiteOrRemovedSite()
    {
        GeoreferenceUndoSnapshot snapshot = new()
        {
            ProjectLocationUniqueId = "loc-uid-internal",
            ProjectLocationName = "Internal",
            SiteLocationUniqueId = "site-uid-1",
        };

        // Matching active ProjectLocation and SiteLocation succeeds.
        GeoreferenceUndoSnapshot.ValidateTargetProjectLocation(
            snapshot,
            activeProjectLocationUniqueId: "loc-uid-internal",
            activeProjectLocationName: "Internal",
            capturedLocationStillExists: true,
            activeSiteLocationUniqueId: "site-uid-1");

        // User switched active site to "Site B" -> must refuse cleanly!
        InvalidOperationException mismatchEx = Assert.Throws<InvalidOperationException>(() =>
            GeoreferenceUndoSnapshot.ValidateTargetProjectLocation(
                snapshot,
                activeProjectLocationUniqueId: "loc-uid-site-b",
                activeProjectLocationName: "Site B",
                capturedLocationStillExists: true,
                activeSiteLocationUniqueId: "site-uid-1"));
        Assert.Contains("Site B", mismatchEx.Message);
        Assert.Contains("Internal", mismatchEx.Message);

        // Originally modified site was deleted -> must refuse cleanly!
        InvalidOperationException removedEx = Assert.Throws<InvalidOperationException>(() =>
            GeoreferenceUndoSnapshot.ValidateTargetProjectLocation(
                snapshot,
                activeProjectLocationUniqueId: "loc-uid-site-b",
                activeProjectLocationName: "Site B",
                capturedLocationStillExists: false,
                activeSiteLocationUniqueId: "site-uid-1"));
        Assert.Contains("no longer exists", removedEx.Message);

        // Different SiteLocation UniqueId -> must refuse cleanly!
        InvalidOperationException siteMismatchEx = Assert.Throws<InvalidOperationException>(() =>
            GeoreferenceUndoSnapshot.ValidateTargetProjectLocation(
                snapshot,
                activeProjectLocationUniqueId: "loc-uid-internal",
                activeProjectLocationName: "Internal",
                capturedLocationStillExists: true,
                activeSiteLocationUniqueId: "site-uid-2"));
        Assert.Contains("SiteLocation", siteMismatchEx.Message);
    }

    [Fact]
    public void P1_2_ValidateTargetProjectLocation_RefusesLegacySnapshotWithoutVerifiableLocationIdentity()
    {
        GeoreferenceUndoSnapshot legacyBlank = new()
        {
            Summary = "Legacy snapshot without location identity",
        };

        Assert.False(legacyBlank.HasProjectLocationIdentity());
        InvalidOperationException blankEx = Assert.Throws<InvalidOperationException>(() =>
            GeoreferenceUndoSnapshot.ValidateTargetProjectLocation(
                legacyBlank,
                activeProjectLocationUniqueId: "loc-uid-any",
                activeProjectLocationName: "Internal",
                capturedLocationStillExists: true));
        Assert.Contains("ProjectLocation", blankEx.Message);

        GeoreferenceUndoSnapshot legacyNameOnly = new()
        {
            ProjectLocationName = "Internal",
            Summary = "Legacy snapshot with display name only",
        };

        Assert.False(legacyNameOnly.HasProjectLocationIdentity());
        InvalidOperationException nameOnlyEx = Assert.Throws<InvalidOperationException>(() =>
            GeoreferenceUndoSnapshot.ValidateTargetProjectLocation(
                legacyNameOnly,
                activeProjectLocationUniqueId: "loc-uid-any",
                activeProjectLocationName: "Internal",
                capturedLocationStillExists: true));
        Assert.Contains("ProjectLocation", nameOnlyEx.Message);
    }
}
