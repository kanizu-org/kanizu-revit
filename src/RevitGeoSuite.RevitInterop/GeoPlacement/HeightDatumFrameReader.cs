using System;
using System.Diagnostics;
using Autodesk.Revit.DB;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.ProjectMetadata;
using RevitGeoSuite.RevitInterop.Storage;

namespace RevitGeoSuite.RevitInterop.GeoPlacement;

/// <summary>
/// Reads, without changing anything, the placement a height answer describes and the answer stored in the
/// document's georeference. Works for the host and for a linked document. Runs on the Revit API thread.
/// Old 3D Tiles export history is never read: only a confirmed answer for the current frame counts.
/// </summary>
public static class HeightDatumFrameReader
{
    /// <summary>The project's height status now. Anything unreadable means unanswered or stale, never T.P.</summary>
    public static HeightDatumStatus Evaluate(Document document) => Evaluate(document, out _);

    /// <summary>The project's height status now, and the placement it was evaluated against.</summary>
    public static HeightDatumStatus Evaluate(Document document, out HeightDatumPlacement? placement)
    {
        GeoProjectInfo? info = TryLoad(document);
        placement = Read(document, info);
        return HeightDatumStatus.Evaluate(info?.HeightDatumVerification, placement);
    }

    public static GeoProjectInfo? TryLoad(Document document)
    {
        try
        {
            return new GeoProjectInfoStorage().Load(new RevitDocumentHandle(document));
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Kanizu could not read the stored georeference for the height check: {ex.Message}");
            return null;
        }
    }

    /// <summary>The current placement, or null when the document has no georeference or a value cannot be read.</summary>
    public static HeightDatumPlacement? Read(Document document, GeoProjectInfo? info)
    {
        if (document is null || info?.ProjectCrs is null)
        {
            return null;
        }

        try
        {
            ProjectLocation location = document.ActiveProjectLocation;
            Transform internalToShared = ProjectLocationTransformHelper.GetInternalToSharedTransform(location);
            XYZ origin = internalToShared.OfPoint(XYZ.Zero);
            SiteLocation? site = document.SiteLocation;
            return new HeightDatumPlacement
            {
                ModelId = info.ModelId?.Trim() ?? string.Empty,
                CreationGuid = document.CreationGUID.ToString("D"),
                StationUuid = info.StationUuid,
                StationId = info.StationId,
                LocationUniqueId = location?.UniqueId ?? string.Empty,
                SiteCoordinateSystemId = site?.GeoCoordinateSystemId,
                SiteLatitudeRadians = site?.Latitude ?? double.NaN,
                SiteLongitudeRadians = site?.Longitude ?? double.NaN,
                HorizontalEpsg = info.ProjectCrs.EpsgCode,
                VerticalEpsg = info.VerticalDatumEpsg,
                InternalOriginShared = new[] { origin.X, origin.Y, origin.Z },
                AngleRadians = ProjectLocationTransformHelper.GetTrueNorthAngleRadians(internalToShared),
                SurveyPoint = Point(BasePoint.GetSurveyPoint(document), internalToShared),
                ProjectBasePoint = Point(BasePoint.GetProjectBasePoint(document), internalToShared),
                Anchor = info.Origin is null
                    ? Array.Empty<double>()
                    : new[] { info.Origin.Latitude, info.Origin.Longitude, info.Origin.ElevationMeters, info.TrueNorthAngle },
                NorthReference = info.NorthReference?.ToContractString(),
            };
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Kanizu could not read the project placement for the height check: {ex.Message}");
            return null;
        }
    }

    private static double[] Point(BasePoint point, Transform internalToShared)
    {
        XYZ position = point.Position;
        XYZ shared = internalToShared.OfPoint(position);
        return new[] { position.X, position.Y, position.Z, shared.X, shared.Y, shared.Z };
    }
}
