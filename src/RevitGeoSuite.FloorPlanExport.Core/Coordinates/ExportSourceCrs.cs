using RevitGeoSuite.FloorPlanExport.Core.Models;

namespace RevitGeoSuite.FloorPlanExport.Core.Coordinates;

public enum ExportSourceCrsOrigin
{
    None,

    /// <summary>Revit's site coordinate system names the EPSG code.</summary>
    SiteLocation,

    /// <summary>
    /// The project CRS Kanizu saved when it placed the model, which writes shared coordinates as that
    /// CRS's easting and northing and leaves Revit's site coordinate system blank.
    /// </summary>
    SavedProject,
}

/// <summary>
/// The CRS the model's shared coordinates are in. A profile's target is never taken as this: a
/// shared-coordinates export does not move its geometry into the target, so naming the target would
/// label geometry with a CRS it is not in.
/// </summary>
public sealed class ExportSourceCrs
{
    private ExportSourceCrs(int? epsg, ExportSourceCrsOrigin origin, string? conflict)
    {
        Epsg = epsg;
        Origin = origin;
        Conflict = conflict;
    }

    public static ExportSourceCrs Unknown { get; } = new(null, ExportSourceCrsOrigin.None, null);

    /// <summary>The EPSG code of the shared coordinates, when one is known.</summary>
    public int? Epsg { get; }

    public ExportSourceCrsOrigin Origin { get; }

    /// <summary>Why the site CRS and the saved project CRS cannot both be right, when they disagree.</summary>
    public string? Conflict { get; }

    /// <param name="siteEpsg">The EPSG code read from Revit's site coordinate system, if any.</param>
    /// <param name="siteDeclaresCrs">Revit's site has a coordinate system id or definition, read or not.</param>
    /// <param name="savedProjectEpsg">The project CRS saved in the model's geo-placement data, if any.</param>
    public static ExportSourceCrs Resolve(int? siteEpsg, bool siteDeclaresCrs, int? savedProjectEpsg)
    {
        int? site = Normalize(siteEpsg);
        int? saved = Normalize(savedProjectEpsg);
        if (site.HasValue)
        {
            string? conflict = saved.HasValue && saved.Value != site.Value
                ? $"Revit's site coordinate system is EPSG:{site.Value}, but the project CRS saved for this model is EPSG:{saved.Value}."
                : null;
            return new ExportSourceCrs(site, ExportSourceCrsOrigin.SiteLocation, conflict);
        }

        // A site CRS we cannot read may be another CRS than the saved one, and coordinate conversion
        // reads a numeric code before the site definition, so the saved code is not put in its place.
        if (!siteDeclaresCrs && saved.HasValue)
        {
            return new ExportSourceCrs(saved, ExportSourceCrsOrigin.SavedProject, null);
        }

        return Unknown;
    }

    /// <summary>
    /// The EPSG code an export writes its files in: the shared CRS for a shared-coordinates export,
    /// the target for a converting one. A shared-coordinates export without a known shared CRS keeps
    /// the target as its label, as standalone exports always have; an authoritative package refuses
    /// it through <see cref="AuthoritativeOutputProblem"/>.
    /// </summary>
    public static int OutputEpsg(CoordinateExportMode mode, int? sourceEpsg, int targetEpsg) =>
        mode == CoordinateExportMode.SharedCoordinates ? sourceEpsg ?? targetEpsg : targetEpsg;

    /// <summary>
    /// Why a package that Kanizu reads as authoritative cannot say which CRS its GIS is in, or null
    /// when it can. A converting export proves its output by converting (it fails when the source
    /// cannot be built), so only a conflict stops it.
    /// </summary>
    public string? AuthoritativeOutputProblem(CoordinateExportMode mode)
    {
        if (Conflict != null)
        {
            return Conflict + " The GIS cannot be sent until they agree: correct the site coordinate system in Revit, or set the project CRS again in Georeference.";
        }

        if (mode == CoordinateExportMode.SharedCoordinates && !Epsg.HasValue)
        {
            return "The GIS export uses shared coordinates, but their CRS is unknown: Revit's site has no coordinate system with an EPSG code and no project CRS is saved for this model. " +
                   "Set the project CRS in Georeference, or use a profile that converts to a target CRS, then send again.";
        }

        return null;
    }

    private static int? Normalize(int? epsg) =>
        epsg is > 0 ? JapanPlaneRectangular.NormalizeEpsg(epsg.Value) : null;
}
