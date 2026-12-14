using RevitGeoSuite.FloorPlanExport.Core.Coordinates;
using RevitGeoSuite.FloorPlanExport.Core.Models;

namespace RevitGeoSuite.FloorPlanExport.Core;

public sealed class ModelCoordinateInfo
{
    public string DisplayLengthUnitLabel { get; init; } = "Unknown";

    public string ActiveProjectLocationName { get; init; } = string.Empty;

    public string SharedCoordinateSummary { get; init; } = string.Empty;

    public string SiteCoordinateSystemId { get; init; } = string.Empty;

    public string SiteCoordinateSystemDefinition { get; init; } = string.Empty;

    /// <summary>The shared coordinates' EPSG code: <see cref="SourceCrs"/>'s, from the site CRS or the saved project CRS.</summary>
    public int? ResolvedSourceEpsg { get; init; }

    /// <summary>Where <see cref="ResolvedSourceEpsg"/> came from, and whether the site and saved CRS disagree.</summary>
    public ExportSourceCrs SourceCrs { get; init; } = ExportSourceCrs.Unknown;

    public string ResolvedSourceLabel { get; init; } = string.Empty;

    public Point2D? SurveyPointSharedCoordinates { get; init; }

    public bool CanConvert => ResolvedSourceEpsg.HasValue || SiteCoordinateSystemDefinition.Length > 0;
}