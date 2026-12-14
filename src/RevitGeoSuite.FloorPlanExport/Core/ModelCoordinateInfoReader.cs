using System;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using RevitGeoSuite.FloorPlanExport.Core.Coordinates;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.RevitInterop;
using RevitGeoSuite.RevitInterop.Storage;

namespace RevitGeoSuite.FloorPlanExport.Core;

public sealed class ModelCoordinateInfoReader
{
    public ModelCoordinateInfo Read(Document document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        ProjectLocation? location = document.ActiveProjectLocation;
        SiteLocation? siteLocation = document.SiteLocation;
        string siteCoordinateSystemId = siteLocation?.GeoCoordinateSystemId?.Trim() ?? string.Empty;
        string siteCoordinateSystemDefinition = siteLocation?.GeoCoordinateSystemDefinition?.Trim() ?? string.Empty;
        ExportSourceCrs sourceCrs = ExportSourceCrs.Resolve(
            SiteCrsEpsg.TryResolve(siteCoordinateSystemId, siteCoordinateSystemDefinition),
            siteCoordinateSystemId.Length > 0 || siteCoordinateSystemDefinition.Length > 0,
            TryReadSavedProjectEpsg(document));
        int? resolvedSourceEpsg = sourceCrs.Epsg;

        return new ModelCoordinateInfo
        {
            DisplayLengthUnitLabel = ReadDisplayLengthUnitLabel(document),
            ActiveProjectLocationName = location?.Name?.Trim() ?? string.Empty,
            SharedCoordinateSummary = BuildSharedCoordinateSummary(location),
            SiteCoordinateSystemId = siteCoordinateSystemId,
            SiteCoordinateSystemDefinition = siteCoordinateSystemDefinition,
            ResolvedSourceEpsg = resolvedSourceEpsg,
            SourceCrs = sourceCrs,
            ResolvedSourceLabel = sourceCrs.Origin == ExportSourceCrsOrigin.SavedProject
                ? BuildResolvedSourceLabel(siteCoordinateSystemId, resolvedSourceEpsg) + " (saved project CRS)"
                : BuildResolvedSourceLabel(siteCoordinateSystemId, resolvedSourceEpsg),
            SurveyPointSharedCoordinates = ReadSurveyPointSharedCoordinates(document, location),
        };
    }

    private static string ReadDisplayLengthUnitLabel(Document document)
    {
        try
        {
            Units units = document.GetUnits();
            FormatOptions formatOptions = units.GetFormatOptions(SpecTypeId.Length);
            ForgeTypeId unitTypeId = formatOptions.GetUnitTypeId();
            string? label = LabelUtils.GetLabelForUnit(unitTypeId);
            return string.IsNullOrWhiteSpace(label) ? unitTypeId.TypeId : label.Trim();
        }
        catch
        {
            return "Unknown";
        }
    }

    private static string BuildSharedCoordinateSummary(ProjectLocation? location)
    {
        if (location == null)
        {
            return "Unavailable";
        }

        Transform internalToShared = location.GetTotalTransform().Inverse;
        XYZ sharedOrigin = internalToShared.Origin;
        XYZ basisX = internalToShared.BasisX;
        double eastWestMeters = sharedOrigin.X * CrsTransformer.FeetToMetersFactor;
        double northSouthMeters = sharedOrigin.Y * CrsTransformer.FeetToMetersFactor;
        // Use the same shared elevation as GIS level export, sampled at the model origin.
        using ProjectPosition position = location.GetProjectPosition(XYZ.Zero);
        double elevationMeters = position.Elevation * CrsTransformer.FeetToMetersFactor;
        double angleDegrees = Math.Atan2(basisX.Y, basisX.X) * (180d / Math.PI);
        return string.Format(
            CultureInfo.InvariantCulture,
            "EW {0:0.###} m, NS {1:0.###} m, Elev {2:0.###} m, Angle {3:0.###}°",
            eastWestMeters,
            northSouthMeters,
            elevationMeters,
            angleDegrees);
    }

    /// <summary>
    /// The project CRS Kanizu's georeference placement saved in the model. Placement writes shared
    /// coordinates as this CRS's easting and northing, so it names their CRS when Revit's site does not.
    /// </summary>
    private static int? TryReadSavedProjectEpsg(Document document)
    {
        try
        {
            int? epsg = new GeoProjectInfoStorage().Load(new RevitDocumentHandle(document))?.ProjectCrs?.EpsgCode;
            return epsg is > 0 ? epsg : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string BuildResolvedSourceLabel(string siteCoordinateSystemId, int? resolvedSourceEpsg)
    {
        if (resolvedSourceEpsg.HasValue)
        {
            return JapanPlaneRectangular.DescribeEpsg(resolvedSourceEpsg.Value);
        }

        if (!string.IsNullOrWhiteSpace(siteCoordinateSystemId))
        {
            return siteCoordinateSystemId.Trim();
        }

        return "Not resolved";
    }

    private static Point2D? ReadSurveyPointSharedCoordinates(Document document, ProjectLocation? location)
    {
        if (location == null)
        {
            return null;
        }

        try
        {
            BasePoint? surveyPoint = new FilteredElementCollector(document)
                .OfClass(typeof(BasePoint))
                .Cast<BasePoint>()
                .FirstOrDefault(basePoint => basePoint.IsShared);
            if (surveyPoint == null)
            {
                return null;
            }

            SharedCoordinateProjector projector = new(location);
            return projector.ProjectPoint(surveyPoint.Position);
        }
        catch
        {
            return null;
        }
    }
}