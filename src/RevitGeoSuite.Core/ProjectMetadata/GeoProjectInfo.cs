using System;
using Newtonsoft.Json;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.Mesh;
using RevitGeoSuite.Core.Versioning;

namespace RevitGeoSuite.Core.ProjectMetadata;

public sealed class GeoProjectInfo
{
    public int SchemaVersion { get; set; } = RevitGeoSuite.Core.Versioning.SchemaVersion.Current;

    public CrsReference? ProjectCrs { get; set; }

    public ProjectOrigin? Origin { get; set; }

    public double TrueNorthAngle { get; set; }

    public MeshCode? PrimaryMeshCode { get; set; }

    public GeoConfidenceLevel Confidence { get; set; } = GeoConfidenceLevel.Unknown;

    public string SetupSource { get; set; } = string.Empty;

    public DateTime? GeoSetupDate { get; set; }

    /// <summary>
    /// A random id written once into the model, so downstream tools such as Kanizu can
    /// recognise the same model across users, worksharing local copies, Save As and moves.
    /// Unlike a hash of the file path, it never changes. Empty until first needed.
    /// </summary>
    public string? ModelId { get; set; }

    /// <summary>
    /// The station folder on the share this model was last exported into, where its
    /// <c>gis-models/&lt;model id&gt;.gis-model.json</c> settings file lives. Recorded by the Cesium
    /// export into a station folder; empty until then.
    /// </summary>
    public string? GisStationFolder { get; set; }

    /// <summary>
    /// The federation role chosen in New Kanizu Project: <c>standalone</c>, <c>hub</c>, <c>spoke</c>
    /// or <c>independent</c>. Kept in the model so the export can write it into
    /// <c>gis-model.json</c> once a station folder exists. Absent on models that never chose one.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? FederationMode { get; set; }

    /// <summary>The hub's ModelId when <see cref="FederationMode"/> is <c>spoke</c>.</summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? FederationHubModelId { get; set; }

    /// <summary>
    /// Explicit vertical datum EPSG code (<c>6695</c> = JGD2011 / GSIGEO2011 vs
    /// <c>11317</c> = JGD2024 / JPGEO2024). Absent on legacy models.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public int? VerticalDatumEpsg { get; set; }

    /// <summary>
    /// Whether Revit's shared-coordinate "True North" aligns with Zone Grid North
    /// (<see cref="Coordinates.NorthReference.GridNorth"/>) or geodetic True North
    /// (<see cref="Coordinates.NorthReference.TrueNorth"/>). Absent on legacy models.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public NorthReference? NorthReference { get; set; }

    /// <summary>
    /// Stable lowercase hyphenated station UUID bound via Kanizu Bootstrap Sync (P0-3).
    /// Absent on models not yet bound to a Kanizu station identity.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? StationUuid { get; set; }

    /// <summary>
    /// Stable station slug (e.g. <c>synthetic</c>) bound alongside <see cref="StationUuid"/>.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? StationId { get; set; }

    /// <summary>
    /// Display station name recorded at last Kanizu Bootstrap Sync (informational; never grants adoption authority alone).
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? StationName { get; set; }

    /// <summary>
    /// The user's answer to the height question and the frame it was given for. Written only by
    /// <c>project.confirmHeightDatum</c>; absent means unanswered, and a malformed value reads as absent.
    /// Deliberately not carried forward by <see cref="GeoProjectInfoExtensions.CarryForwardIdentity(GeoProjectInfo, GeoProjectInfo?)"/>.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    [JsonConverter(typeof(LenientObjectConverter<HeightDatumVerification>))]
    public HeightDatumVerification? HeightDatumVerification { get; set; }
}
